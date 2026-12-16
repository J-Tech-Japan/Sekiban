using System.Transactions;
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.ServiceId;

namespace Sekiban.Dcb.MaterializedView.Orleans;

public sealed class MvOrleansQueryContext
{
    public MvOrleansQueryContext(
        string serviceId,
        MvDbType databaseType,
        string connectionString,
        IMaterializedViewGrain grain,
        IReadOnlyList<MvRegistryEntry> entries)
    {
        ServiceId = serviceId;
        DatabaseType = databaseType;
        ConnectionString = connectionString;
        Grain = grain;
        Entries = entries;
        ViewVersion = entries.FirstOrDefault()?.ViewVersion;
    }

    public string ServiceId { get; }
    public MvDbType DatabaseType { get; }
    public string ConnectionString { get; }
    public IMaterializedViewGrain Grain { get; }
    public IReadOnlyList<MvRegistryEntry> Entries { get; }
    public int? ViewVersion { get; }
    public MvActiveEntry? ActivePointer { get; init; }

    public MvRegistryEntry GetRequiredTable(string logicalTable)
    {
        var entry = Entries.FirstOrDefault(candidate =>
            string.Equals(candidate.LogicalTable, logicalTable, StringComparison.Ordinal));
        if (entry is null)
        {
            throw new InvalidOperationException($"Materialized view table '{logicalTable}' is not registered.");
        }

        return entry;
    }
}

/// <summary>Final validation determines issuance. A subsequent retirement does not revoke an issued context.</summary>
public interface IMvOrleansQueryAccessor
{
    Task<MvOrleansQueryContext> GetAsync(
        IMaterializedViewProjector projector,
        string? serviceId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Explicit version-pinned diagnostics. Ordinary reads must use <see cref="GetAsync"/>.</summary>
    Task<MvOrleansQueryContext> GetPinnedAsync(
        IMaterializedViewProjector projector,
        string? serviceId = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This accessor does not support explicit version-pinned diagnostics.");
}

public sealed class MvOrleansQueryAccessor : IMvOrleansQueryAccessor
{
    private readonly IClusterClient _client;
    private readonly IMvRegistryStore _registryStore;
    private readonly IServiceIdProvider _serviceIdProvider;
    private readonly IMvStorageInfoProvider _storageInfoProvider;

    public MvOrleansQueryAccessor(
        IClusterClient client,
        IMvRegistryStore registryStore,
        IServiceIdProvider serviceIdProvider,
        IMvStorageInfoProvider storageInfoProvider)
    {
        _client = client;
        _registryStore = registryStore;
        _serviceIdProvider = serviceIdProvider;
        _storageInfoProvider = storageInfoProvider;
    }

    public async Task<MvOrleansQueryContext> GetAsync(
        IMaterializedViewProjector projector,
        string? serviceId = null,
        CancellationToken cancellationToken = default)
    {
        serviceId = string.IsNullOrWhiteSpace(serviceId)
            ? _serviceIdProvider.GetCurrentServiceId()
            : serviceId;

        var active = await ReadPointerAsync().ConfigureAwait(false);
        for (var restarts = 0; ; restarts++)
        {
            var version = active.ActiveVersion;
            await ReadLiveAsync(serviceId, projector.ViewName, version, cancellationToken).ConfigureAwait(false);
            var grain = _client.GetGrain<IMaterializedViewGrain>(MvGrainKey.Build(serviceId, projector.ViewName, version));
            await grain.EnsureStartedAsync().ConfigureAwait(false);

            var entries = await ReadEntriesAsync(serviceId, projector.ViewName, version, cancellationToken)
                .ConfigureAwait(false);
            var final = await ReadPointerAsync().ConfigureAwait(false);
            if (final.ActiveVersion != version || final.Generation != active.Generation)
            {
                if (restarts >= MaxPointerRestarts)
                {
                    MvVersionRetiredException.ThrowIfRetired(entries);
                    throw new InvalidOperationException("The active materialized-view generation keeps changing.");
                }
                active = final;
                continue;
            }

            Validate(entries, version);
            var storage = _storageInfoProvider.GetStorageInfo();
            return new MvOrleansQueryContext(serviceId, storage.DatabaseType, storage.ConnectionString, grain, entries)
            {
                ActivePointer = final
            };
        }

        async Task<MvActiveEntry> ReadPointerAsync()
        {
            using var scope = SuppressCallerTransaction();
            return await _registryStore.GetActiveAsync(serviceId, projector.ViewName, cancellationToken).ConfigureAwait(false) ??
                throw new InvalidOperationException($"Materialized view '{projector.ViewName}' has no active generation.");
        }
    }

    private const int MaxPointerRestarts = 3;

    private async Task<IReadOnlyList<MvRegistryEntry>> ReadLiveAsync(
        string serviceId, string viewName, int version, CancellationToken ct)
    {
        var entries = await ReadEntriesAsync(serviceId, viewName, version, ct).ConfigureAwait(false);
        Validate(entries, version);
        return entries;
    }

    // A caller's repeatable-read snapshot can hide a retirement committed during grain startup.
    private static TransactionScope SuppressCallerTransaction() =>
        new(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

    private async Task<IReadOnlyList<MvRegistryEntry>> ReadEntriesAsync(
        string serviceId, string viewName, int version, CancellationToken ct)
    {
        using var scope = SuppressCallerTransaction();
        return await _registryStore.GetEntriesAsync(serviceId, viewName, version, ct).ConfigureAwait(false);
    }

    private static void Validate(IReadOnlyList<MvRegistryEntry> entries, int version)
    {
        MvVersionRetiredException.ThrowIfRetired(entries);
        if (entries.Count == 0 || entries.Any(entry => entry.ViewVersion != version))
            throw new InvalidOperationException($"Materialized view version {version} does not exist or has inconsistent entries.");
    }

    public async Task<MvOrleansQueryContext> GetPinnedAsync(
        IMaterializedViewProjector projector,
        string? serviceId = null,
        CancellationToken cancellationToken = default)
    {
        serviceId = string.IsNullOrWhiteSpace(serviceId)
            ? _serviceIdProvider.GetCurrentServiceId()
            : serviceId;
        await ReadLiveAsync(serviceId, projector.ViewName, projector.ViewVersion, cancellationToken).ConfigureAwait(false);
        var grain = _client.GetGrain<IMaterializedViewGrain>(
            MvGrainKey.Build(serviceId, projector.ViewName, projector.ViewVersion));
        await grain.EnsureStartedAsync().ConfigureAwait(false);
        var entries = await ReadLiveAsync(serviceId, projector.ViewName, projector.ViewVersion, cancellationToken)
            .ConfigureAwait(false);
        var storageInfo = _storageInfoProvider.GetStorageInfo();
        return new MvOrleansQueryContext(serviceId, storageInfo.DatabaseType, storageInfo.ConnectionString, grain, entries);
    }
}
