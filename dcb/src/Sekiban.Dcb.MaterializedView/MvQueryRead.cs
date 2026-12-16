using System.Data.Common;
using System.Transactions;

namespace Sekiban.Dcb.MaterializedView;

// Flow through IMvRegistryStore decorators without changing the public registry contract.
// Each read ends before grain startup or the next validation read.
internal static class MvQueryRead
{
    private static readonly AsyncLocal<bool> Committed = new();

    internal static Task<IReadOnlyList<MvRegistryEntry>> GetCommittedEntriesAsync(
        this IMvRegistryStore store, string serviceId, string viewName, int version, CancellationToken ct) =>
        RunAsync(() => store.GetEntriesAsync(serviceId, viewName, version, ct));

    internal static Task<IReadOnlyList<MvRegistryEntry>> InspectCommittedEntriesAsync(
        this IMvReadOnlyMvInspector inspector, string serviceId, string viewName, int version, CancellationToken ct) =>
        RunAsync(() => inspector.ReadRegistryEntriesAsync(serviceId, viewName, version, ct));

    internal static async Task<bool> IsRetiredAsync(IMvRegistryStore store, MvModeCapabilities capabilities,
        MvTransitionIdentity id, CancellationToken ct)
    {
        if (capabilities.UsesReadOnlyInspection && store is not IMvReadOnlyMvInspector)
            throw new MvInitializationException(new MvInitializationFailure(
                MvInitializationFailureReason.UnsupportedProviderCapability,
                "The configured materialized-view provider does not expose a dedicated read-only inspector."));

        var entries = capabilities.RequiresVerification && store is IMvReadOnlyMvInspector inspector
            ? await inspector.InspectCommittedEntriesAsync(id.ServiceId, id.ViewName, id.ViewVersion, ct).ConfigureAwait(false)
            : await store.GetCommittedEntriesAsync(id.ServiceId, id.ViewName, id.ViewVersion, ct).ConfigureAwait(false);
        return entries.Any(row => row.Status == MvStatus.Retired);
    }

    // Owned locking transactions choose their isolation explicitly. Suppress auto-enlistment
    // on open so the read and the protected mutation stay on that same transaction.
    internal static async Task OpenOutsideAmbientAsync(DbConnection connection, CancellationToken ct)
    {
        using var scope = SuppressAmbient();
        await connection.OpenAsync(ct).ConfigureAwait(false);
    }

    private static TransactionScope SuppressAmbient() =>
        new(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

    internal static async Task<T> RunAsync<T>(Func<Task<T>> read)
    {
        using var scope = SuppressAmbient();
        var previous = Committed.Value;
        Committed.Value = true;
        try
        {
            return await read().ConfigureAwait(false);
        }
        finally
        {
            Committed.Value = previous;
        }
    }

    internal static async Task<MvActiveEntry?> ActiveAsync(
        DbConnection connection, string serviceId, string viewName,
        Func<IReadOnlyDictionary<string, object?>, MvActiveEntry> map, CancellationToken ct)
    {
        const string sql = """
            SELECT service_id AS ServiceId,
                   view_name AS ViewName,
                   active_version AS ActiveVersion,
                   active_generation AS Generation,
                   activated_at AS ActivatedAt,
                   switch_kind AS SwitchKind,
                   switch_reason AS SwitchReason,
                   switched_at_utc AS SwitchedAtUtc
            FROM sekiban_mv_active
            WHERE service_id = @ServiceId
              AND view_name = @ViewName;
            """;

        var rows = await RowsAsync(connection, sql, serviceId, viewName, null, map, ct).ConfigureAwait(false);
        return rows.SingleOrDefault();
    }

    internal static async Task<IReadOnlyList<T>> RowsAsync<T>(
        DbConnection connection, string sql, string serviceId, string viewName, int? version,
        Func<IReadOnlyDictionary<string, object?>, T> map, CancellationToken ct)
    {
        // Disposal ends this single read. Ordinary registry and inspector calls keep their defaults.
        await using var tx = Committed.Value
            ? await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct).ConfigureAwait(false)
            : null;
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        MvApplyRegistryLockReader.AddParameter(command, "ServiceId", serviceId);
        MvApplyRegistryLockReader.AddParameter(command, "ViewName", viewName);
        if (version.HasValue) MvApplyRegistryLockReader.AddParameter(command, "ViewVersion", version.Value);
        return await MvApplyRegistryLockReader.ReadRowsAsync(command, map, ct).ConfigureAwait(false);
    }
}
