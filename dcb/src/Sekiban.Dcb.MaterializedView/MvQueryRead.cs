using System.Data.Common;
using System.Transactions;

namespace Sekiban.Dcb.MaterializedView;

// Flow through IMvRegistryStore decorators without changing the public registry contract.
// Each read ends before grain startup or the next validation read.
internal static class MvQueryRead
{
    internal enum ReadKind { Default, Committed, TombstonesOnly, CheckRetirementFirst }
    private static readonly AsyncLocal<ReadKind> Kind = new();

    internal static Task<IReadOnlyList<MvRegistryEntry>> GetCommittedEntriesAsync(
        this IMvRegistryStore store, string serviceId, string viewName, int version, CancellationToken ct,
        ReadKind kind = ReadKind.CheckRetirementFirst) =>
        RunAsync(() => store.GetEntriesAsync(serviceId, viewName, version, ct), kind);

    internal static Task<IReadOnlyList<MvRegistryEntry>> InspectCommittedEntriesAsync(
        this IMvReadOnlyMvInspector inspector, string serviceId, string viewName, int version, CancellationToken ct,
        ReadKind kind = ReadKind.CheckRetirementFirst) =>
        RunAsync(() => inspector.ReadRegistryEntriesAsync(serviceId, viewName, version, ct), kind);

    internal static async Task<bool> IsRetiredAsync(IMvRegistryStore store, MvModeCapabilities capabilities,
        MvTransitionIdentity id, CancellationToken ct)
    {
        if (capabilities.UsesReadOnlyInspection && store is not IMvReadOnlyMvInspector)
            throw new MvInitializationException(new MvInitializationFailure(
                MvInitializationFailureReason.UnsupportedProviderCapability,
                "The configured materialized-view provider does not expose a dedicated read-only inspector."));

        var entries = capabilities.RequiresVerification && store is IMvReadOnlyMvInspector inspector
            ? await inspector.InspectCommittedEntriesAsync(id.ServiceId, id.ViewName, id.ViewVersion, ct, ReadKind.TombstonesOnly).ConfigureAwait(false)
            : await store.GetCommittedEntriesAsync(id.ServiceId, id.ViewName, id.ViewVersion, ct, ReadKind.TombstonesOnly).ConfigureAwait(false);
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

    internal static async Task<T> RunAsync<T>(Func<Task<T>> read, ReadKind kind = ReadKind.Committed)
    {
        using var scope = SuppressAmbient();
        var previous = Kind.Value;
        Kind.Value = kind;
        try
        {
            return await read().ConfigureAwait(false);
        }
        finally
        {
            Kind.Value = previous;
        }
    }

    // Keep the provider's connection and inspection principal. Only a live version with
    // CheckRetirementFirst should continue to the full checkpoint-bearing projection.
    internal static async Task<IReadOnlyList<MvRegistryEntry>?> ReadTombstonesAsync(
        DbConnection connection, string serviceId, string viewName, int version, Action<string>? record,
        CancellationToken ct, bool sqlite = false)
    {
        if (Kind.Value is not (ReadKind.TombstonesOnly or ReadKind.CheckRetirementFirst)) return null;

        const string sql = """
            SELECT logical_table, status FROM sekiban_mv_registry
            WHERE service_id = @ServiceId AND view_name = @ViewName
              AND view_version = @ViewVersion AND status = 'retired';
            """;
        record?.Invoke(sql);
        // SQLite's implicit statement transaction reads committed data without acquiring a writer lock.
        var rows = await RowsAsync(connection, sql, serviceId, viewName, version,
            row => new MvRegistryEntry
            {
                ServiceId = serviceId, ViewName = viewName, ViewVersion = version,
                LogicalTable = (string)row["logical_table"]!, Status = MvStatus.Retired
            }, ct, sqlite).ConfigureAwait(false);
        return rows.Count > 0 || Kind.Value == ReadKind.TombstonesOnly ? rows : null;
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
        Func<IReadOnlyDictionary<string, object?>, T> map, CancellationToken ct, bool sqlite = false)
    {
        // Disposal ends this single read. Ordinary registry and inspector calls keep their defaults.
        await using var tx = !sqlite && Kind.Value != ReadKind.Default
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
