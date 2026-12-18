using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Configuration;
using Microsoft.Extensions.Options;
using Sekiban.Dcb.Storage.Checkpoints;
using Orleans.Runtime.Hosting;
using Orleans.Storage;
using Orleans.TestingHost;
using ResultBoxes;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Orleans.Serialization;
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.Queries;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.Runtime.Native;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;
using Xunit;
using Sekiban.Dcb.TestSupport;

namespace Sekiban.Dcb.Orleans.Tests;

/// <summary>
///     Production activation-path tests for the integrity-watermark retirement contract. The tests use the real
///     Orleans grain, activation restore path, enumerable catch-up path, coordinated provider writes, and external
///     checkpoint store. They deliberately do not invoke the private persist guard or decision function in isolation.
/// </summary>
[Collection("watermark-retirement")]
public sealed class MultiProjectionGrainWatermarkRetirementTests : IAsyncLifetime
{
    private static WatermarkHarness? ActiveHarness;
    private readonly WatermarkHarness _harness = new();
    private TestCluster _cluster = null!;

    public async Task InitializeAsync()
    {
        _harness.Reset();
        ActiveHarness = _harness;
        var builder = new TestClusterBuilder();
        builder.Options.InitialSilosCount = 1;
        var id = Guid.NewGuid().ToString("N")[..8];
        builder.Options.ClusterId = $"G38-wm-{id}";
        builder.Options.ServiceId = $"G38-wm-{id}";
        ConfigureTestPorts(builder);
        builder.AddSiloBuilderConfigurator<SiloConfigurator>();
        _cluster = builder.Build();
        await _cluster.DeployAsync();
    }

    public async Task DisposeAsync()
    {
        await _cluster.StopAllSilosAsync();
        _cluster.Dispose();
    }

    [Theory]
    [InlineData("throw", false)]
    [InlineData("throw", true)]
    [InlineData("fault", false)]
    [InlineData("fault", true)]
    [InlineData("absent", false)]
    [InlineData("absent", true)]
    [InlineData("absent", false, "created")]
    [InlineData("absent", false, "tombstone")]
    [InlineData("fault", false, "created")]
    [InlineData("fault", false, "tombstone")]
    [InlineData("position", false)]
    [InlineData("count", false)]
    [InlineData("updated", false)]
    [InlineData("updated", true)]
    [InlineData("offload", false)]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("between", false)]
    public async Task RestoreFence_ReplaysWithoutUnverifiedPayloadAndRejectsPeerOverwrite(
        string race, bool external, string stage = "rebuilt")
    {
        const string name = "restore-fence";
        _harness.UseCapableStore = true;
        _harness.ExternalValues = external;
        _harness.SkipUnchanged = false;
        var events = BuildEvents(10);
        await _harness.SeedKnownPresentCheckpointAsync(name, 1, events);
        var store = _harness.CapableStore;
        if (race is "absent" or "fault")
            Assert.True(await _harness.StateStore.Inner.DeleteAsync(name, "v1"));
        store.Race = race;
        store.PeerStage = stage;
        store.Replayed = () => _harness.Hosts.Any(h => h.AppliedEventIds.Count > 0);
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        var health = await grain.GetHealthStatusAsync();
        Assert.Equal(race switch
        {
            "absent" => StateRestoreSource.FullCatchUp,
            "between" => StateRestoreSource.ExternalStore,
            _ => StateRestoreSource.Failed
        }, health.StateRestoreSource);
        if (race != "between") await WaitUntilAsync(store.Replayed, TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => _harness.LoggerProvider.Messages.Any(m => m.Contains("Catch-up completed")),
            TimeSpan.FromSeconds(30), () => string.Join(" | ", _harness.LoggerProvider.Messages.TakeLast(8)));
        var host = Assert.Single(_harness.Hosts);
        Assert.Equal(race == "between" ? 1 : 0, host.RestoreCalls);
        if (race != "between") Assert.Equal(events.Select(e => e.Id), host.AppliedEventIds);
        Assert.Equal(race is "throw" or "fault" or "absent" ? 0 : 1, store.RestoreReads);
        host.ForceSafeVersion(11);
        _ = await grain.PersistStateAsync().AsResultBoxAsync();
        var attempt = Assert.Single(store.Attempts);
        Assert.Equal(race != "between", attempt.Expected.ExpectAbsent);
        Assert.Equal(CheckpointCasStatus.ConditionRejected, attempt.Result.Status);
        Assert.Equal(store.Peer, attempt.Result.CurrentSlot);
        _ = await grain.PersistStateAsync().AsResultBoxAsync();
        Assert.Single(store.Attempts);
        Assert.Equal(store.Peer, await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1"));
    }

    [Fact]
    public async Task RestoreFence_ActiveSlotWithoutRecordOrPayloadResetsWatermarkAndAdoptsToken()
    {
        const string name = "restore-no-record";
        _harness.UseCapableStore = true;
        _harness.SkipUnchanged = false;
        await _harness.SeedKnownPresentCheckpointAsync(name, 1, BuildEvents(10));
        var active = await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1");
        Assert.True(active.IsActive);
        var store = _harness.CapableStore;
        store.Race = "no-record";
        store.Replayed = () => _harness.Hosts.Any(h => h.AppliedEventIds.Count > 0);

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        Assert.Equal(StateRestoreSource.FullCatchUp, (await grain.GetHealthStatusAsync()).StateRestoreSource);
        Assert.Equal(1, store.RestoreReads);
        Assert.True(IsRetiredState(_harness.ProviderStorage.Get(name)!));
        await WaitUntilAsync(() => !store.Attempts.IsEmpty, TimeSpan.FromSeconds(15));
        var first = store.Attempts.First();
        Assert.Equal(CheckpointExpectation.FromSlot(active), first.Expected);
        Assert.Equal(CheckpointCasStatus.Committed, first.Result.Status);
    }

    [Fact]
    public async Task RestoreFence_NewVersionClearsOldWatermarkAndCanPersist()
    {
        const string name = "restore-new-version";
        _harness.UseCapableStore = true;
        _harness.Version = "v2";
        await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, BuildEvents(10));
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        Assert.NotEqual(StateRestoreSource.Failed, (await grain.GetHealthStatusAsync()).StateRestoreSource);
        await WaitUntilAsync(() => _harness.Hosts.Any(h => h.AppliedEventIds.Count == 10), TimeSpan.FromSeconds(15));
        Assert.True(_harness.ProviderStorage.Get(name)!.LastGoodSafeVersion < 10_000);
        Assert.Single(_harness.Hosts).ForceSafeVersion(11);
        await grain.PersistStateAsync();
        Assert.Equal(11, (await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v2")).Record!.EventsProcessed);
    }

    [Theory]
    [InlineData("query-result", false, false)]
    [InlineData("query-throw", false, false)]
    [InlineData("open-result", false, false)]
    [InlineData("open-throw", false, false)]
    [InlineData("host-result", false, false)]
    [InlineData("host-throw", false, false)]
    [InlineData("dispose", false, false)]
    [InlineData("slot-result", false, false)]
    [InlineData("slot-throw", false, false)]
    [InlineData("host-result", false, true)]
    [InlineData("host-throw", false, true)]
    [InlineData("dispose", true, false)]
    public async Task Cancelled_restore_fails_without_mutation_and_next_activation_restores(
        string site, bool hostFailure, bool disposalFailure)
    {
        const string name = "g149-cancel";
        _harness.UseCapableStore = true;
        var seed = await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, []);
        var before = (await _harness.CapableStore.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
        _harness.StateStore.CancellationSite = site;
        _harness.RestoreBehavior = hostFailure ? RestoreBehavior.ReportedFailure : RestoreBehavior.None;
        _harness.StreamBehavior = disposalFailure ? StateStreamBehavior.DisposeThrows : StateStreamBehavior.Success;
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => grain.GetStatusAsync());
        Assert.True(ContainsCancellation(failure), failure.ToString());
        Assert.Equal(before, (await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue());
        AssertWatermarkUnchanged(name);
        Assert.Empty(_harness.EventStore.SnapshotReadSinceValues());
        Assert.Single(_harness.Hosts);
        Assert.Equal(0, _harness.ProviderStorage.WriteCalls);
        Assert.Single(_harness.LoggerProvider.Entries, log => log.LogLevel == LogLevel.Warning && log.Message.Contains("Snapshot restore cancelled"));
        _harness.StateStore.CancellationSite = null;
        _harness.RestoreBehavior = RestoreBehavior.None;
        _harness.StreamBehavior = StateStreamBehavior.Success;
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.EventStore.SnapshotReadSinceValues().Count > 0, TimeSpan.FromSeconds(10));
        Assert.All(_harness.EventStore.SnapshotReadSinceValues(), since => Assert.Equal(seed.OldPosition, since));
        Assert.Equal(2, _harness.Hosts.Count);
        AssertWatermarkUnchanged(name);
    }

    [Fact]
    public async Task Activation_timeout_does_not_retire_after_ignored_token_read_finishes_and_longer_timeout_restores()
    {
        const string name = "g149-timeout";
        _harness.UseCapableStore = true;
        var seed = await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, []);
        var options = ((InProcessSiloHandle)_cluster.Silos[0]).ServiceProvider
            .GetRequiredService<IOptions<GrainCollectionOptions>>().Value;
        options.ActivationTimeout = TimeSpan.FromMilliseconds(200);
        _harness.StateStore.OpenDelay = TimeSpan.FromMilliseconds(800);
        var before = (await _harness.CapableStore.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        await Assert.ThrowsAnyAsync<Exception>(() => grain.GetStatusAsync());
        await _harness.StateStore.SlowReadFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => _harness.LoggerProvider.Entries.Any(log => log.Message.Contains("needs a larger activation timeout")), TimeSpan.FromSeconds(10));
        Assert.True(_harness.StateStore.SlowStreamDisposed.Task.IsCompletedSuccessfully);
        AssertWatermarkUnchanged(name);
        Assert.Equal(before, (await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue());
        Assert.Empty(_harness.EventStore.SnapshotReadSinceValues());
        Assert.Single(_harness.Hosts);
        Assert.Equal(0, _harness.ProviderStorage.WriteCalls);
        options.ActivationTimeout = TimeSpan.FromSeconds(10);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.EventStore.SnapshotReadSinceValues().Count > 0, TimeSpan.FromSeconds(10));
        Assert.All(_harness.EventStore.SnapshotReadSinceValues(), since => Assert.Equal(seed.OldPosition, since));
        AssertWatermarkUnchanged(name);
    }

    [Fact]
    public async Task Activation_timeout_during_invalidation_read_preserves_checkpoint_and_watermark()
    {
        const string name = "g149-invalidation-timeout";
        _harness.UseCapableStore = true;
        var seed = await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, []);
        var before = (await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
        var options = ((InProcessSiloHandle)_cluster.Silos[0]).ServiceProvider
            .GetRequiredService<IOptions<GrainCollectionOptions>>().Value;
        options.ActivationTimeout = TimeSpan.FromMilliseconds(200);
        _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;
        _harness.CapableStore.InvalidationReadDelay = TimeSpan.FromMilliseconds(800);
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);

        await Assert.ThrowsAnyAsync<Exception>(() => grain.GetStatusAsync());
        await _harness.CapableStore.InvalidationReadFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => _harness.LoggerProvider.Entries.Any(log =>
            log.Message.Contains("needs a larger activation timeout")), TimeSpan.FromSeconds(10));
        Assert.True(_harness.CapableStore.InvalidationReadWasCancelled);
        Assert.Equal(0, _harness.CapableStore.InvalidationCalls);
        Assert.Equal(before, (await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue());
        AssertWatermarkUnchanged(name);
        Assert.Empty(_harness.EventStore.SnapshotReadSinceValues());
        Assert.Single(_harness.Hosts);

        options.ActivationTimeout = TimeSpan.FromSeconds(10);
        _harness.RestoreBehavior = RestoreBehavior.None;
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.EventStore.SnapshotReadSinceValues().Count > 0, TimeSpan.FromSeconds(10));
        Assert.All(_harness.EventStore.SnapshotReadSinceValues(), since => Assert.Equal(seed.OldPosition, since));
        AssertWatermarkUnchanged(name);
    }

    [Fact]
    public async Task Activation_timeout_during_provider_tombstone_read_preserves_checkpoint_and_watermark()
    {
        const string name = "g149-provider-invalidation-timeout";
        _harness.UseCapableStore = true;
        var seed = await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, []);
        var before = (await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
        var options = ((InProcessSiloHandle)_cluster.Silos[0]).ServiceProvider
            .GetRequiredService<IOptions<GrainCollectionOptions>>().Value;
        options.ActivationTimeout = TimeSpan.FromSeconds(1);
        _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;
        _harness.CapableStore.ProviderTombstoneReadDelay = TimeSpan.FromSeconds(3);
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);

        await Assert.ThrowsAnyAsync<Exception>(() => grain.GetStatusAsync());
        await _harness.CapableStore.ProviderTombstoneReadFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => _harness.LoggerProvider.Entries.Any(log =>
            log.Message.Contains("needs a larger activation timeout")), TimeSpan.FromSeconds(10));
        Assert.Equal(1, _harness.CapableStore.InvalidationCalls);
        Assert.True(_harness.CapableStore.ProviderTombstoneReadWasCancelled);
        var after = (await _harness.StateStore.Inner.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
        Assert.False(after.IsTombstoned);
        Assert.Equal(before, after);
        AssertWatermarkUnchanged(name);
        Assert.Empty(_harness.EventStore.SnapshotReadSinceValues());
        Assert.Single(_harness.Hosts);

        options.ActivationTimeout = TimeSpan.FromSeconds(10);
        _harness.RestoreBehavior = RestoreBehavior.None;
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.EventStore.SnapshotReadSinceValues().Count > 0, TimeSpan.FromSeconds(10));
        Assert.All(_harness.EventStore.SnapshotReadSinceValues(), since => Assert.Equal(seed.OldPosition, since));
        AssertWatermarkUnchanged(name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Store_ahead_skip_builds_no_snapshot_or_blob_and_keeps_metadata_and_compaction_tail(bool streaming, bool capable)
    {
        const string name = "g149-skip";
        _harness.UseCapableStore = capable;
        _harness.Streaming = streaming;
        _harness.SkipUnchanged = false;
        var seed = await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, []);
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.EventStore.SnapshotReadSinceValues().Count > 0, TimeSpan.FromSeconds(10));
        var host = Assert.Single(_harness.Hosts);
        host.ForceSafeVersion(10_001);
        // A peer advances the external record beyond our local safe checkpoint after restore.
        var record = (await _harness.StateStore.GetLatestForVersionAsync(name, "v1").AsOptionalResultBoxAsync()).GetValue().GetValue();
        await ReplaceCheckpointCountAsync(_harness.StateStore.Inner, record, 20_000);
        var writes = _harness.ProviderStorage.WriteCalls;
        var compactions = host.CompactionCalls;
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).GetValue());
        Assert.Equal(0, host.SnapshotBuildCalls);
        Assert.Equal(0, _harness.Blobs.StoredObjectCount);
        Assert.Equal(writes + 1, _harness.ProviderStorage.WriteCalls);
        Assert.Equal(compactions + 1, host.CompactionCalls);
        AssertWatermarkUnchanged(name);
        host.FailCompaction = true;
        Assert.False((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Equal(0, host.SnapshotBuildCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Capable_store_fresh_rebuild_commits_below_tombstoned_count_and_reactivation_restores(
        bool adoptTombstone, bool durableMarker)
    {
        const string name = "g149-rebuild";
        _harness.UseCapableStore = true;
        var seed = await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, BuildEvents(10));
        if (adoptTombstone)
        {
            var slot = (await _harness.CapableStore.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
            await _harness.CapableStore.InvalidateWithTombstoneAsync(name, "v1", CheckpointExpectation.FromSlot(slot));
            var state = _harness.ProviderStorage.Get(name)!;
            state.RebuildRequired = durableMarker;
            _harness.ProviderStorage.Seed(name, state);
        }
        else
        {
            _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;
        }
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.CapableStore.RebuiltCounts.Count > 0, TimeSpan.FromSeconds(15));
        var slotAfter = (await _harness.CapableStore.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
        Assert.True(slotAfter.IsActive);
        Assert.All(_harness.CapableStore.RebuiltCounts, count => Assert.InRange(count, 1, seed.OldSafeVersion - 1));
        _harness.RestoreBehavior = RestoreBehavior.None;
        await grain.RequestDeactivationAsync();
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.EventStore.SnapshotReadSinceValues().Contains(slotAfter.Record!.LastSortableUniqueId), TimeSpan.FromSeconds(10));
        Assert.Contains(_harness.Hosts, host => host.RestoreCalls > 0 && host.AppliedEventIds.Count == 0);
    }

    [Fact]
    public async Task Capable_fault_reset_recreates_host_and_commits_below_old_count()
    {
        const string name = "g149-fault-reset";
        _harness.UseCapableStore = true;
        var seed = await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, BuildEvents(10));
        var state = _harness.ProviderStorage.Get(name)!;
        state.FaultEventId = Guid.NewGuid().ToString();
        state.FaultPosition = seed.OldPosition;
        state.FaultEventType = "test";
        state.FaultMessage = "recoverable fault";
        state.FaultedAtUtcTicks = DateTime.UtcNow.Ticks;
        _harness.ProviderStorage.Seed(name, state);
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        await grain.GetStatusAsync();
        Assert.True((await grain.ResetProjectionFaultAsync(new ResetProjectionFaultRequest(
            name, state.FaultEventId, state.FaultPosition)).AsResultBoxAsync()).GetValue());
        var query = grain.RefreshAsync();
        await WaitUntilAsync(() => _harness.CapableStore.RebuiltCounts.Count > 0, TimeSpan.FromSeconds(15));
        await query;
        Assert.All(_harness.CapableStore.RebuiltCounts, count => Assert.InRange(count, 1, 9_999));
        Assert.True((await _harness.CapableStore.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue().IsActive);
    }

    [Fact]
    public async Task Tombstone_watermark_reset_write_failure_preserves_guard_and_cannot_commit_rebuild()
    {
        const string name = "g149-reset-failure";
        _harness.UseCapableStore = true;
        await _harness.SeedKnownPresentCheckpointAsync(name, 10_000, BuildEvents(10));
        var slot = (await _harness.CapableStore.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue();
        await _harness.CapableStore.InvalidateWithTombstoneAsync(name, "v1", CheckpointExpectation.FromSlot(slot));
        _harness.ProviderStorage.FailWrites = true;
        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(name);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.Hosts.Any(host => host.AppliedEventIds.Count > 0), TimeSpan.FromSeconds(10));
        Assert.False((await grain.PersistStateAsync().AsResultBoxAsync()).GetValue());
        AssertWatermarkUnchanged(name);
        Assert.Empty(_harness.CapableStore.RebuiltCounts);
        Assert.True((await _harness.CapableStore.ReadCheckpointSlotAsync(name, "v1").AsResultBoxAsync()).GetValue().IsTombstoned);
    }

    internal static async Task ReplaceCheckpointCountAsync(
        IMultiProjectionStateStore store, MultiProjectionStateRecord record, long count)
    {
        await using var payload = (await store.OpenStateDataReadStreamAsync(record).AsResultBoxAsync()).GetValue();
        var request = new MultiProjectionStateWriteRequest(
            record.ProjectorName, record.ProjectorVersion, record.PayloadType, record.LastSortableUniqueId,
            count, record.IsOffloaded, record.OffloadKey, record.OffloadProvider,
            record.OriginalSizeBytes, record.CompressedSizeBytes, record.SafeWindowThreshold,
            record.CreatedAt, record.UpdatedAt, record.BuildSource, record.BuildHost);
        Assert.True((await store.UpsertFromStreamAsync(request, payload, 1_000_000).AsResultBoxAsync()).IsSuccess);
    }

    private void AssertWatermarkUnchanged(string name)
    {
        var state = _harness.ProviderStorage.Get(name)!;
        Assert.Equal(10_000, state.LastGoodSafeVersion);
        Assert.Equal(701, state.LastGoodPayloadBytes);
        Assert.Equal(702, state.LastGoodOriginalSizeBytes);
        Assert.Equal(703, state.LastGoodEventsProcessed);
    }

    [Fact]
    public async Task Known_present_restore_failure_retires_watermark_and_durably_converges_below_old_w()
    {
        const string projectorName = "g38-convergence";
        var events = BuildEvents(5_000);
        var seed = await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 10_000, events);
        _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.StateStore.Records.Any(record => record.EventsProcessed > 0),
            TimeSpan.FromSeconds(15),
            () => $"hosts={_harness.Hosts.Count}, writes={_harness.ProviderStorage.WriteCalls}, attempts={_harness.ProviderStorage.WriteAttempts}, upserts={_harness.StateStore.UpsertCalls}, records={_harness.StateStore.Records.Count}, reads={_harness.EventStore.SnapshotReadSinceValues().Count}");

        var intermediate = Assert.Single(
            _harness.StateStore.Records,
            record => record.EventsProcessed > 0);
        Assert.True(intermediate.EventsProcessed > 0);
        Assert.True(intermediate.EventsProcessed < seed.OldSafeVersion);
        Assert.Equal(intermediate.LastSortableUniqueId, _harness.StateStore.LatestRecord!.LastSortableUniqueId);

        await WaitUntilAsync(
            () => _harness.Hosts.Any(host => host.AppliedEventIds.Count > 0),
            TimeSpan.FromSeconds(10),
            () => $"Expected a host with applied events; hosts={_harness.Hosts.Count}");
        var firstCheckpointHost = _harness.Hosts.First(host => host.AppliedEventIds.Count > 0);
        Assert.True(firstCheckpointHost.AppliedEventIds.Count > 0);

        // Force a genuine activation replacement. The replacement must restore the durable intermediate record and
        // start its authoritative read strictly after that record, rather than merely returning a persist success.
        _harness.RestoreBehavior = RestoreBehavior.None;
        await grain.RequestDeactivationAsync();

        var fresh = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await fresh.GetStatusAsync();
        await WaitUntilAsync(() => _harness.Hosts.Count >= 2, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(
            () => _harness.Hosts.Skip(1).Any(host => host.RestoreCalls > 0),
            TimeSpan.FromSeconds(10));

        var replacementHost = _harness.Hosts.Skip(1).First(host => host.RestoreCalls > 0);
        Assert.True(replacementHost.RestoreCalls > 0);
        await WaitUntilAsync(
            () => _harness.EventStore.SnapshotReadSinceValues()
                .Any(since => string.Equals(since, intermediate.LastSortableUniqueId, StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10),
            () => $"Expected read-since position {intermediate.LastSortableUniqueId}; observed={string.Join(" | ", _harness.EventStore.SnapshotReadSinceValues())}");
        Assert.Contains(
            _harness.EventStore.SnapshotReadSinceValues(),
            since => string.Equals(since, intermediate.LastSortableUniqueId, StringComparison.Ordinal));
        Assert.NotEqual(seed.OldSafeVersion, intermediate.EventsProcessed);
        Assert.True(_harness.ProviderStorage.WriteCalls > 0);
        Assert.True((await fresh.GetHealthStatusAsync()).IsHealthy);
    }

    [Fact]
    public async Task Known_present_restore_failure_convergence_compacts_the_real_dual_state_safe_event_history_after_durable_checkpoint()
    {
        var projectorName = G38Projector.MultiProjectorName;
        var events = BuildEvents(5_000);
        var seed = await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 10_000, events);
        _harness.UseNativeHost = true;
        _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.NativeHosts
                .SelectMany(host => host.CompactionObservations)
                .Any(observation => observation.RealAllSafeEventsCountBeforeCompaction > 0),
            TimeSpan.FromSeconds(15),
            () => $"nativeHosts={_harness.NativeHosts.Count}, writes={_harness.ProviderStorage.WriteCalls}, records={_harness.StateStore.Records.Count}, logs={string.Join(" | ", _harness.LoggerProvider.Messages.TakeLast(12))}");

        var observation = Assert.Single(
            _harness.NativeHosts
                .SelectMany(host => host.CompactionObservations),
            observation => observation.RealAllSafeEventsCountBeforeCompaction > 0);
        Assert.Equal(
            typeof(SortedDictionary<,>),
            observation.RealAllSafeEventsCollection.GetType().GetGenericTypeDefinition());
        Assert.True(observation.DurableIntermediateCheckpointWasCommittedBeforeCompaction);
        Assert.True(observation.RealAllSafeEventsCountBeforeCompaction > 0);
        Assert.Equal(0, observation.RealAllSafeEventsCountAfterCompaction);

        await WaitUntilAsync(
            () => _harness.StateStore.Records.Any(record => record.EventsProcessed > 0),
            TimeSpan.FromSeconds(10),
            () => $"Expected an intermediate checkpoint with processed events; records={string.Join(" | ", _harness.StateStore.Records.Select(record => record.EventsProcessed))}");
        var intermediate = Assert.Single(
            _harness.StateStore.Records,
            record => record.EventsProcessed > 0);
        Assert.InRange(intermediate.EventsProcessed, 1, seed.OldSafeVersion - 1);
        Assert.Equal(intermediate.LastSortableUniqueId, _harness.StateStore.LatestRecord!.LastSortableUniqueId);
    }

    [Fact]
    public async Task Stream_open_and_host_restore_resultbox_failures_each_retire_all_four_fields()
    {
        await AssertReportedFailureRetiresAllFourFieldsAsync(
            "g38-open-resultbox",
            StateStreamBehavior.ReportedFailure,
            RestoreBehavior.None);
        await AssertReportedFailureRetiresAllFourFieldsAsync(
            "g38-restore-resultbox",
            StateStreamBehavior.Success,
            RestoreBehavior.ReportedFailure);
    }

    [Theory]
    [InlineData(StateStreamBehavior.Throw)]
    [InlineData(StateStreamBehavior.CanSeekThrows)]
    [InlineData(StateStreamBehavior.LengthThrows)]
    [InlineData(StateStreamBehavior.PositionThrows)]
    [InlineData(StateStreamBehavior.ReadThrows)]
    [InlineData(StateStreamBehavior.DisposeThrows)]
    public async Task Known_present_stream_and_restore_throws_retire_durably(StateStreamBehavior streamBehavior)
    {
        var projectorName = $"g38-throw-{streamBehavior}";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(20));
        _harness.StreamBehavior = streamBehavior;
        _harness.RestoreBehavior = RestoreBehavior.None;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.ProviderStorage.CommittedStates.Any(IsRetiredState),
            TimeSpan.FromSeconds(10));
        await WaitUntilAsync(
            () => _harness.StateStore.Records.Any(record => record.EventsProcessed > 0),
            TimeSpan.FromSeconds(10));

        await AssertRetiredCommittedStateAsync(projectorName);
        var intermediate = Assert.Single(
            _harness.StateStore.Records,
            record => record.EventsProcessed > 0);
        Assert.True(intermediate.EventsProcessed < 700);
        await WaitUntilAsync(
            () => _harness.Hosts.Any(host => host.ProjectorName == projectorName && host.AppliedEventIds.Count > 0),
            TimeSpan.FromSeconds(10),
            () => $"Expected applied events for {projectorName}; hosts={_harness.Hosts.Count}");
        Assert.Contains(
            _harness.Hosts,
            host => host.ProjectorName == projectorName && host.AppliedEventIds.Count > 0);
        Assert.True((await grain.GetHealthStatusAsync()).IsHealthy == false);
    }

    [Fact]
    public async Task Known_present_host_restore_throw_retires_durably()
    {
        const string projectorName = "g38-restore-throw";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(20));
        _harness.StreamBehavior = StateStreamBehavior.Success;
        _harness.RestoreBehavior = RestoreBehavior.Throw;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.ProviderStorage.CommittedStates.Any(IsRetiredState),
            TimeSpan.FromSeconds(10));
        await WaitUntilAsync(
            () => _harness.StateStore.Records.Any(record => record.EventsProcessed > 0),
            TimeSpan.FromSeconds(10));

        await AssertRetiredCommittedStateAsync(projectorName);
        var intermediate = Assert.Single(
            _harness.StateStore.Records,
            record => record.EventsProcessed > 0);
        Assert.True(intermediate.EventsProcessed < 700);
        await WaitUntilAsync(
            () => _harness.Hosts.Any(host => host.ProjectorName == projectorName && host.AppliedEventIds.Count > 0),
            TimeSpan.FromSeconds(10),
            () => $"Expected applied events for {projectorName}; hosts={_harness.Hosts.Count}");
        Assert.Contains(
            _harness.Hosts,
            host => host.ProjectorName == projectorName && host.AppliedEventIds.Count > 0);
        Assert.False((await grain.GetHealthStatusAsync()).IsHealthy);
    }

    [Fact]
    public async Task Pre_record_query_failure_does_not_retire_the_existing_watermark()
    {
        const string projectorName = "g38-pre-record-failure";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(0));
        _harness.GetLatestBehavior = GetLatestBehavior.Throw;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await Task.Delay(300);

        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.Equal(700, provider!.LastGoodSafeVersion);
        Assert.Equal(701, provider.LastGoodPayloadBytes);
        Assert.Equal(702, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(703, provider.LastGoodEventsProcessed);
        await WaitUntilAsync(
            () => _harness.Hosts.Any(host => host.ProjectorName == projectorName),
            TimeSpan.FromSeconds(10));
        Assert.Empty(_harness.Hosts.Single(host => host.ProjectorName == projectorName).AppliedEventIds);
        Assert.False((await grain.GetHealthStatusAsync()).IsHealthy);
    }

    [Fact]
    public async Task Pre_record_query_resultbox_error_does_not_retire_the_existing_watermark()
    {
        const string projectorName = "g38-pre-record-resultbox-error";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(0));
        _harness.GetLatestBehavior = GetLatestBehavior.ReportedFailure;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await Task.Delay(300);

        await WaitUntilAsync(
            () => _harness.ProviderStorage.CommittedStates.Any(
                state => string.Equals(state.ProjectorName, projectorName, StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10));
        var committed = Assert.Single(
            _harness.ProviderStorage.CommittedStates,
            state => string.Equals(state.ProjectorName, projectorName, StringComparison.Ordinal));
        Assert.Equal(700, committed.LastGoodSafeVersion);
        Assert.Equal(701, committed.LastGoodPayloadBytes);
        Assert.Equal(702, committed.LastGoodOriginalSizeBytes);
        Assert.Equal(703, committed.LastGoodEventsProcessed);

        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.Equal(700, provider!.LastGoodSafeVersion);
        Assert.Equal(701, provider.LastGoodPayloadBytes);
        Assert.Equal(702, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(703, provider.LastGoodEventsProcessed);
        Assert.Equal(0, _harness.ProviderStorage.RetirementMetadataMaintenanceCommitCount);
        Assert.Equal(0, _harness.ProviderStorage.WriteAttempts);
        Assert.Equal(0, _harness.ProviderStorage.WriteCalls);
        Assert.DoesNotContain(
            _harness.LoggerProvider.Messages,
            message => message.Contains("Integrity watermark retired", StringComparison.Ordinal));
        Assert.False((await grain.GetHealthStatusAsync()).IsHealthy);
    }

    [Fact]
    public async Task Retirement_write_failure_rolls_back_and_does_not_start_rebuild_or_claim_checkpoint()
    {
        const string projectorName = "g38-retirement-write-failure";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(20));
        _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;
        _harness.ProviderStorage.FailWrites = true;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.ProviderStorage.WriteAttempts > 0,
            TimeSpan.FromSeconds(10));
        await Task.Delay(300);

        await WaitUntilAsync(
            () => _harness.Hosts.Any(candidate => candidate.ProjectorName == projectorName),
            TimeSpan.FromSeconds(10));
        var host = Assert.Single(_harness.Hosts, candidate => candidate.ProjectorName == projectorName);
        Assert.Empty(host.AppliedEventIds);
        Assert.Equal(0, _harness.StateStore.UpsertCalls);
        Assert.Equal(700, _harness.ProviderStorage.Get(projectorName)!.LastGoodSafeVersion);
        Assert.Equal(701, _harness.ProviderStorage.Get(projectorName)!.LastGoodPayloadBytes);
        Assert.Equal(702, _harness.ProviderStorage.Get(projectorName)!.LastGoodOriginalSizeBytes);
        Assert.Equal(703, _harness.ProviderStorage.Get(projectorName)!.LastGoodEventsProcessed);

        var health = await grain.GetHealthStatusAsync();
        Assert.False(health.IsHealthy);
        Assert.Contains("retirement", health.LastError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await WaitUntilAsync(
            () => _harness.LoggerProvider.Messages.Any(
                message => message.Contains("Integrity watermark retirement failed", StringComparison.Ordinal) &&
                           message.Contains("no durable checkpoint", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10),
            () => $"Expected retirement failure log; logs={string.Join(" | ", _harness.LoggerProvider.Messages)}");
        Assert.Contains(
            _harness.LoggerProvider.Messages,
            message => message.Contains("Integrity watermark retirement failed", StringComparison.Ordinal) &&
                       message.Contains("no durable checkpoint", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Retirement_write_then_replacement_reads_zero_and_durably_checkpoints_fresh_events_below_old_w()
    {
        const string projectorName = "g38-crash-window";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(20));
        _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;
        _harness.EventStore.BlockReads = true;
        _harness.EventStore.ReturnEmptyAfterBlockedRead = true;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () =>
            {
                var provider = _harness.ProviderStorage.Get(projectorName);
                return provider is not null &&
                       provider.LastGoodSafeVersion == 0 &&
                       provider.LastGoodPayloadBytes == 0 &&
                       provider.LastGoodOriginalSizeBytes == 0 &&
                       provider.LastGoodEventsProcessed == 0;
            },
            TimeSpan.FromSeconds(10));
        await _harness.EventStore.WaitForBlockedReadStartedAsync();

        // Stop at the retirement/rebuild boundary: the blocked authoritative read has not delivered an event yet.
        var deactivation = grain.RequestDeactivationAsync();
        _harness.EventStore.ReleaseBlockedRead();
        await deactivation;
        await WaitUntilAsync(
            () => _harness.StateStore.Records.Any(record => record.EventsProcessed == 0),
            TimeSpan.FromSeconds(10));

        var zeroCheckpoint = _harness.StateStore.Records.Last(record => record.EventsProcessed == 0);
        Assert.Equal(0, zeroCheckpoint.EventsProcessed);
        Assert.NotEqual(700, zeroCheckpoint.EventsProcessed);
        await WaitUntilAsync(
            () => _harness.Hosts.Any(host => host.ProjectorName == projectorName),
            TimeSpan.FromSeconds(10));
        Assert.Empty(_harness.Hosts.First(host => host.ProjectorName == projectorName).AppliedEventIds);

        var hostsBeforeFreshActivation = _harness.Hosts.ToHashSet();
        var externalRecordsBeforeReplacement = _harness.StateStore.Records.Count;
        var committedStatesBeforeReplacement = _harness.ProviderStorage.CommittedStates.Count;
        var providerWritesBeforeReplacement = _harness.ProviderStorage.WriteCalls;
        var providerReadsBeforeReplacement = _harness.ProviderStorage.ReadStates.Count;
        _harness.RestoreBehavior = RestoreBehavior.None;
        _harness.EventStore.BlockReads = false;
        _harness.EventStore.SetEvents([]);
        var fresh = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await fresh.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.Hosts.Any(host => !hostsBeforeFreshActivation.Contains(host) && host.RestoreCalls > 0),
            TimeSpan.FromSeconds(10));

        await WaitUntilAsync(
            () => _harness.ProviderStorage.ReadStates
                .Skip(providerReadsBeforeReplacement)
                .Any(IsRetiredState),
            TimeSpan.FromSeconds(10),
            () => string.Join(
                "; ",
                _harness.ProviderStorage.ReadStates
                    .Skip(providerReadsBeforeReplacement)
                    .Select(state => $"{state.LastGoodSafeVersion}/{state.LastGoodPayloadBytes}/{state.LastGoodOriginalSizeBytes}/{state.LastGoodEventsProcessed}")));
        var replacementRead = _harness.ProviderStorage.ReadStates
            .Skip(providerReadsBeforeReplacement)
            .Last(IsRetiredState);
        Assert.Equal(0, replacementRead.LastGoodSafeVersion);
        Assert.Equal(0, replacementRead.LastGoodPayloadBytes);
        Assert.Equal(0, replacementRead.LastGoodOriginalSizeBytes);
        Assert.Equal(0, replacementRead.LastGoodEventsProcessed);

        var replacementHost = _harness.Hosts.Single(
            host => !hostsBeforeFreshActivation.Contains(host) && host.RestoreCalls > 0);
        var freshEvents = BuildEvents(3);
        await fresh.AddEventsAsync(freshEvents);
        var persistResult = await fresh.PersistStateAsync().AsResultBoxAsync();
        Assert.True(persistResult.IsSuccess);
        Assert.True(persistResult.GetValue());

        await WaitUntilAsync(
            () => _harness.StateStore.Records
                .Skip(externalRecordsBeforeReplacement)
                .Any(record => record.EventsProcessed > 0),
            TimeSpan.FromSeconds(10));
        var replacementCheckpoint = _harness.StateStore.Records
            .Skip(externalRecordsBeforeReplacement)
            .Last(record => record.EventsProcessed > 0);
        Assert.InRange(replacementCheckpoint.EventsProcessed, 1, 699);
        Assert.Equal(freshEvents[^1].SortableUniqueIdValue, replacementCheckpoint.LastSortableUniqueId);
        await WaitUntilAsync(
            () => replacementHost.AppliedEventIds.SequenceEqual(freshEvents.Select(item => item.Id)),
            TimeSpan.FromSeconds(10));
        Assert.Equal(
            freshEvents.Select(item => item.Id),
            replacementHost.AppliedEventIds);

        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.InRange(provider!.LastGoodSafeVersion, 1, 699);
        Assert.InRange(provider.LastGoodEventsProcessed, 1, 699);
        Assert.True(provider.LastGoodPayloadBytes > 0);
        Assert.True(provider.LastGoodOriginalSizeBytes > 0);
        Assert.True(_harness.ProviderStorage.WriteCalls > providerWritesBeforeReplacement);
        await WaitUntilAsync(
            () => _harness.ProviderStorage.CommittedStates.Skip(committedStatesBeforeReplacement)
                .Any(state => state.EventsProcessed == replacementCheckpoint.EventsProcessed &&
                              state.LastGoodSafeVersion == provider.LastGoodSafeVersion &&
                              state.LastGoodEventsProcessed == provider.LastGoodEventsProcessed),
            TimeSpan.FromSeconds(10),
            () => $"Expected committed replacement checkpoint with events={replacementCheckpoint.EventsProcessed}, safeVersion={provider.LastGoodSafeVersion}, lastGoodEvents={provider.LastGoodEventsProcessed}; commits={_harness.ProviderStorage.CommittedStates.Count}");
        Assert.Contains(
            _harness.ProviderStorage.CommittedStates.Skip(committedStatesBeforeReplacement),
            state => state.EventsProcessed == replacementCheckpoint.EventsProcessed &&
                     state.LastGoodSafeVersion == provider.LastGoodSafeVersion &&
                     state.LastGoodEventsProcessed == provider.LastGoodEventsProcessed);
    }

    [Fact]
    public async Task Absent_external_snapshot_keeps_zero_reset_and_existing_log_reason()
    {
        const string projectorName = "g38-absent-compatibility";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(0));
        _harness.GetLatestBehavior = GetLatestBehavior.Absent;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.ProviderStorage.WriteCalls > 0, TimeSpan.FromSeconds(10));

        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.Equal(0, provider!.LastGoodSafeVersion);
        Assert.Equal(0, provider.LastGoodPayloadBytes);
        Assert.Equal(0, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(0, provider.LastGoodEventsProcessed);
        await WaitUntilAsync(
            () => _harness.LoggerProvider.Messages.Any(
                message => message.Contains("Resetting integrity guard", StringComparison.Ordinal) &&
                           message.Contains("external snapshot is missing", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10),
            () => $"Expected missing snapshot reset log; logs={string.Join(" | ", _harness.LoggerProvider.Messages)}");
        Assert.Contains(
            _harness.LoggerProvider.Messages,
            message => message.Contains("Resetting integrity guard", StringComparison.Ordinal) &&
                       message.Contains("external snapshot is missing", StringComparison.Ordinal));
        Assert.DoesNotContain(
            _harness.LoggerProvider.Messages,
            message => message.Contains("Integrity watermark retired", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("v0")]
    [InlineData("v2")]
    public async Task Absent_external_snapshot_after_version_change_logs_informational_rebuild(string previousVersion)
    {
        const string projectorName = "g93-version-change";
        await _harness.SeedKnownPresentCheckpointAsync(
            projectorName, oldSafeVersion: 700, BuildEvents(0), previousVersion);
        _harness.GetLatestBehavior = GetLatestBehavior.Absent;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.ProviderStorage.WriteCalls > 0, TimeSpan.FromSeconds(10));

        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.Equal(0, provider.LastGoodSafeVersion);
        Assert.Equal(0, provider.LastGoodPayloadBytes);
        Assert.Equal(0, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(0, provider.LastGoodEventsProcessed);
        Assert.True(_harness.ProviderStorage.WriteCalls > 0);
        var entry = Assert.Single(
            _harness.LoggerProvider.Entries,
            entry => entry.LogLevel == LogLevel.Information && entry.EventId.Id == 1029);
        Assert.Equal("VersionChangeRebuildFromEvents", entry.EventId.Name);
        Assert.Contains($"No snapshot for {projectorName} vv1 yet", entry.Message, StringComparison.Ordinal);
        Assert.Contains($"previous committed version {previousVersion}", entry.Message, StringComparison.Ordinal);
        Assert.Contains("rebuilding from events", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            _harness.LoggerProvider.Entries,
            entry => entry.LogLevel == LogLevel.Warning &&
                     entry.Message.Contains("external snapshot is missing", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Absent_external_snapshot_with_unknown_previous_version_keeps_warning(string? previousVersion)
    {
        const string projectorName = "g93-unknown-version";
        await _harness.SeedKnownPresentCheckpointAsync(
            projectorName, oldSafeVersion: 700, BuildEvents(0), previousVersion);
        _harness.GetLatestBehavior = GetLatestBehavior.Absent;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.ProviderStorage.WriteCalls > 0, TimeSpan.FromSeconds(10));

        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.Equal(0, provider.LastGoodSafeVersion);
        Assert.Equal(0, provider.LastGoodPayloadBytes);
        Assert.Equal(0, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(0, provider.LastGoodEventsProcessed);
        Assert.True(_harness.ProviderStorage.WriteCalls > 0);
        Assert.Contains(
            _harness.LoggerProvider.Entries,
            entry => entry.LogLevel == LogLevel.Warning &&
                     entry.Message == $"Resetting integrity guard: LastGoodSafeVersion was 700 but external snapshot is missing. "
                         + $"This allows catch-up to rebuild and persist a new snapshot. {projectorName}");
        Assert.DoesNotContain(_harness.LoggerProvider.Entries, entry => entry.EventId.Id == 1029);
    }

    [Fact]
    public async Task Normal_regression_still_uses_the_unchanged_guard_without_a_provider_write()
    {
        const string projectorName = "g38-normal-regression";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(0));
        _harness.RestoreBehavior = RestoreBehavior.None;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.Hosts.Any(candidate => candidate.ProjectorName == projectorName),
            TimeSpan.FromSeconds(10));
        var host = Assert.Single(_harness.Hosts, candidate => candidate.ProjectorName == projectorName);
        host.ForceSafeVersion(699);
        var writesBefore = _harness.ProviderStorage.WriteCalls;

        var result = await grain.PersistStateAsync().AsResultBoxAsync();

        Assert.True(result.IsSuccess);
        Assert.False(result.GetValue());
        Assert.Equal(writesBefore, _harness.ProviderStorage.WriteCalls);
        var provider = _harness.ProviderStorage.Get(projectorName)!;
        Assert.Equal(700, provider.LastGoodSafeVersion);
        Assert.Equal(701, provider.LastGoodPayloadBytes);
        Assert.Equal(702, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(703, provider.LastGoodEventsProcessed);
    }

    [Fact]
    public async Task Fresh_recovery_establishes_w2_and_the_guard_is_rearmed_for_a_later_regression()
    {
        const string projectorName = "g38-do-it-twice";
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(10));
        _harness.RestoreBehavior = RestoreBehavior.ReportedFailure;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(
            () => _harness.StateStore.Records.Any(record => record.EventsProcessed > 0),
            TimeSpan.FromSeconds(10));
        var w2 = _harness.StateStore.LatestRecord!.EventsProcessed;
        Assert.True(w2 > 0);

        await WaitUntilAsync(
            () => _harness.Hosts.Any(candidate => candidate.ProjectorName == projectorName),
            TimeSpan.FromSeconds(10));
        var host = _harness.Hosts
            .Where(candidate => candidate.ProjectorName == projectorName)
            .OrderByDescending(candidate => candidate.AppliedEventIds.Count)
            .First();
        Assert.Equal(w2, _harness.ProviderStorage.Get(projectorName)!.LastGoodSafeVersion);
        host.ForceSafeVersion(Math.Max(0, (int)w2 - 1));
        var writesBefore = _harness.ProviderStorage.WriteCalls;
        var blocked = await grain.PersistStateAsync().AsResultBoxAsync();
        Assert.True(blocked.IsSuccess);
        Assert.False(blocked.GetValue());
        Assert.Equal(writesBefore, _harness.ProviderStorage.WriteCalls);

        host.ForceSafeVersion((int)w2);
        var atWatermark = await grain.PersistStateAsync().AsResultBoxAsync();
        Assert.True(atWatermark.IsSuccess);
        Assert.True(atWatermark.GetValue());
    }

    [Fact]
    public async Task No_public_or_serialized_surface_was_added_for_retirement()
    {
        var grainType = typeof(MultiProjectionGrain);
        Assert.Null(grainType.GetMethod("RetireIntegrityWatermarkAsync", BindingFlags.Public | BindingFlags.Instance));
        Assert.Null(grainType.GetProperty("RestoreRetirementFailed", BindingFlags.Public | BindingFlags.Instance));
        Assert.Null(typeof(MultiProjectionGrainState).GetProperty("RestoreRetirementFailed"));
        Assert.Null(typeof(GeneralMultiProjectionActorOptions).GetProperty("IntegrityWatermark"));
    }

    private async Task AssertReportedFailureRetiresAllFourFieldsAsync(
        string projectorName,
        StateStreamBehavior streamBehavior,
        RestoreBehavior restoreBehavior)
    {
        await _harness.SeedKnownPresentCheckpointAsync(projectorName, oldSafeVersion: 700, BuildEvents(0));
        _harness.StreamBehavior = streamBehavior;
        _harness.RestoreBehavior = restoreBehavior;

        var grain = _cluster.Client.GetGrain<IMultiProjectionGrain>(projectorName);
        await grain.GetStatusAsync();
        await WaitUntilAsync(() => _harness.ProviderStorage.WriteCalls > 0, TimeSpan.FromSeconds(10));

        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.Equal(0, provider!.LastGoodSafeVersion);
        Assert.Equal(0, provider.LastGoodPayloadBytes);
        Assert.Equal(0, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(0, provider.LastGoodEventsProcessed);
        await AssertRetiredWatermarkAsync(projectorName);
        Assert.False((await grain.GetHealthStatusAsync()).IsHealthy);
    }

    private async Task AssertRetiredWatermarkAsync(string projectorName)
    {
        var provider = _harness.ProviderStorage.Get(projectorName);
        Assert.NotNull(provider);
        Assert.Equal(0, provider.LastGoodSafeVersion);
        Assert.Equal(0, provider.LastGoodPayloadBytes);
        Assert.Equal(0, provider.LastGoodOriginalSizeBytes);
        Assert.Equal(0, provider.LastGoodEventsProcessed);

        await AssertRetiredCommittedStateAsync(projectorName);
    }

    private async Task AssertRetiredCommittedStateAsync(string projectorName)
    {
        await WaitUntilAsync(
            () => _harness.ProviderStorage.CommittedStates.Any(
                state => string.Equals(state.ProjectorName, projectorName, StringComparison.Ordinal) &&
                         IsRetiredState(state)),
            TimeSpan.FromSeconds(10));
        var committed = Assert.Single(
            _harness.ProviderStorage.CommittedStates,
            state => string.Equals(state.ProjectorName, projectorName, StringComparison.Ordinal) &&
                    IsRetiredState(state));
        Assert.Equal(0, committed.LastGoodSafeVersion);
        Assert.Equal(0, committed.LastGoodPayloadBytes);
        Assert.Equal(0, committed.LastGoodOriginalSizeBytes);
        Assert.Equal(0, committed.LastGoodEventsProcessed);
    }

    private static bool IsRetiredState(MultiProjectionGrainState state) =>
        state.LastGoodSafeVersion == 0 &&
        state.LastGoodPayloadBytes == 0 &&
        state.LastGoodOriginalSizeBytes == 0 &&
        state.LastGoodEventsProcessed == 0;

    private sealed class TestProjectionPayload : IMultiProjectionPayload
    {
    }

    private static IReadOnlyList<SerializableEvent> BuildEvents(int count)
    {
        return Enumerable.Range(0, count)
            .Select(index => new SerializableEvent(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new G38Event(index.ToString())),
                SortableUniqueId.GetTickString(1_000 + index) + SortableUniqueId.GetIdString(Guid.NewGuid()),
                Guid.NewGuid(),
                new EventMetadata("g38", "test", "watermark"),
                [],
                "G38Event"))
            .ToArray();
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        Func<string>? diagnostic = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(condition(), "Timed out waiting for the production-path condition. " + diagnostic?.Invoke());
    }

    private sealed class SiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder
                .ConfigureServices(services =>
                {
                    services.AddSingleton(_ => TestDomainTypes.Create());
                    services.AddSingleton<IEventStore>(ActiveHarness!.EventStore);
                    services.AddSingleton<IMultiProjectionStateStore>(_ => ActiveHarness.UseCapableStore ? ActiveHarness.CapableStore : ActiveHarness.StateStore);
                    services.AddSingleton<IEventSubscriptionResolver>(
                        new DefaultOrleansEventSubscriptionResolver("EventStreamProvider", "AllEvents", Guid.Empty));
                    services.AddSingleton<IBlobStorageSnapshotAccessor>(ActiveHarness.Blobs);
                    services.AddTransient<IMultiProjectionEventStatistics, NoOpMultiProjectionEventStatistics>();
                    services.AddLogging(builder => builder.AddProvider(ActiveHarness!.LoggerProvider));
                    services.AddTransient(_ => new GeneralMultiProjectionActorOptions
                    {
                        SafeWindowMs = 20_000,
                        PersistIntervalSeconds = 0,
                        SkipPersistWhenSafeCheckpointUnchanged = ActiveHarness.SkipUnchanged,
                        UseStreamingSnapshotIO = ActiveHarness.Streaming
                    });
                    services.AddSekibanDcbNativeRuntime();
                    // The test factory must be registered after the native runtime's default factory so each test can
                    // select either the deterministic host or an observing wrapper around the real native host.
                    services.AddSingleton<IProjectionActorHostFactory>(sp => ActiveHarness!.CreateHostFactory(sp));
                    services.AddGrainStorage("OrleansStorage", (_, _) => ActiveHarness!.ProviderStorage);
                })
                .AddMemoryGrainStorageAsDefault()
                .AddMemoryGrainStorage("PubSubStore")
                .AddMemoryStreams("EventStreamProvider")
                .AddMemoryGrainStorage("EventStreamProvider");
        }
    }

    internal static void ConfigureTestPorts(TestClusterBuilder builder, int offset = 0)
    {
        var portBase = 30_000 + (Environment.ProcessId % 800) * 32 + offset;
        builder.PortAllocator = new FixedPortAllocator(portBase, portBase + 1);
        builder.Options.BaseSiloPort = portBase;
        builder.Options.BaseGatewayPort = portBase + 1;
    }

    private sealed class FixedPortAllocator(int baseSiloPort, int baseGatewayPort) : ITestClusterPortAllocator
    {
        public (int, int) AllocateConsecutivePortPairs(int numPorts) => (baseSiloPort, baseGatewayPort);

        public void Dispose() { }
    }

    private enum RestoreBehavior
    {
        None,
        ReportedFailure,
        Throw
    }

    public enum StateStreamBehavior
    {
        Success,
        ReportedFailure,
        Throw,
        CanSeekThrows,
        LengthThrows,
        PositionThrows,
        ReadThrows,
        DisposeThrows
    }

    private enum GetLatestBehavior
    {
        Success,
        Absent,
        ReportedFailure,
        Throw
    }

    private sealed record SeededCheckpoint(int OldSafeVersion, string OldPosition);

    private sealed class WatermarkHarness
    {
        public bool UseCapableStore { get; set; }
        public bool Streaming { get; set; }
        public bool SkipUnchanged { get; set; } = true;
        public MockBlobStorageSnapshotAccessor Blobs { get; } = new();
        public CapableWatermarkStore CapableStore { get; }
        public WatermarkHarness() => CapableStore = new(StateStore);
        public WatermarkEventStore EventStore { get; } = new();
        public WatermarkStateStore StateStore { get; } = new();
        public WatermarkGrainStorage ProviderStorage { get; } = new();
        public ConcurrentBag<WatermarkProjectionHost> Hosts { get; } = new();
        public ConcurrentBag<ObservingNativeProjectionHost> NativeHosts { get; } = new();
        public RecordingLoggerProvider LoggerProvider { get; } = new();
        public RestoreBehavior RestoreBehavior { get; set; }
        public bool ExternalValues { get; set; }
        public string Version { get; set; } = "v1";
        public bool UseNativeHost { get; set; }
        public StateStreamBehavior StreamBehavior
        {
            get => StateStore.StreamBehavior;
            set => StateStore.StreamBehavior = value;
        }

        public GetLatestBehavior GetLatestBehavior
        {
            get => StateStore.GetLatestBehavior;
            set => StateStore.GetLatestBehavior = value;
        }

        public void Reset()
        {
            EventStore.Reset();
            StateStore.Reset();
            ProviderStorage.Reset();
            while (Hosts.TryTake(out _)) { }
            while (NativeHosts.TryTake(out _)) { }
            LoggerProvider.Clear();
            RestoreBehavior = RestoreBehavior.None;
            UseNativeHost = false;
            StreamBehavior = StateStreamBehavior.Success;
            GetLatestBehavior = GetLatestBehavior.Success;
        }

        public IProjectionActorHostFactory CreateHostFactory(IServiceProvider serviceProvider) =>
            new WatermarkHostFactory(
                this,
                serviceProvider.GetRequiredService<DcbDomainTypes>(),
                serviceProvider,
                serviceProvider.GetRequiredService<NativeMultiProjectionProjectionPrimitive>());

        public async Task<SeededCheckpoint> SeedKnownPresentCheckpointAsync(
            string projectorName,
            int oldSafeVersion,
            IReadOnlyList<SerializableEvent> events,
            string? previousVersion = "v1")
        {
            EventStore.SetEvents(events);
            var oldPosition = SortableUniqueId.GetTickString(10_000) + SortableUniqueId.GetIdString(Guid.Empty);
            var request = new MultiProjectionStateWriteRequest(
                projectorName,
                "v1",
                typeof(SerializableMultiProjectionStateEnvelope).FullName!,
                oldPosition,
                oldSafeVersion,
                false,
                null,
                null,
                100,
                100,
                SortableUniqueId.GetTickString(9_000) + SortableUniqueId.GetIdString(Guid.Empty),
                DateTime.UtcNow,
                DateTime.UtcNow,
                "G38_TEST_SEED",
                "test");
            CapableStore.Seed = request;
            await StateStore.SeedAsync(request, [1]);
            ProviderStorage.Seed(
                projectorName,
                new MultiProjectionGrainState
                {
                    ProjectorName = projectorName,
                    ProjectorVersion = previousVersion,
                    LastSortableUniqueId = oldPosition,
                    EventsProcessed = oldSafeVersion,
                    LastGoodSafeVersion = oldSafeVersion,
                    LastGoodPayloadBytes = 701,
                    LastGoodOriginalSizeBytes = 702,
                    LastGoodEventsProcessed = 703
                });
            return new SeededCheckpoint(oldSafeVersion, oldPosition);
        }
    }

    private sealed class WatermarkHostFactory(
        WatermarkHarness harness,
        DcbDomainTypes domainTypes,
        IServiceProvider serviceProvider,
        NativeMultiProjectionProjectionPrimitive primitive) : IProjectionActorHostFactory
    {
        public IProjectionActorHost Create(
            string projectorName,
            GeneralMultiProjectionActorOptions? options = null,
            ILogger? logger = null)
        {
            if (harness.UseNativeHost)
            {
                var nativeHost = new ObservingNativeProjectionHost(
                    harness,
                    projectorName,
                    new NativeProjectionActorHost(
                        domainTypes,
                        serviceProvider,
                        primitive,
                        projectorName,
                        options,
                        logger));
                harness.NativeHosts.Add(nativeHost);
                return nativeHost;
            }

            var host = new WatermarkProjectionHost(harness, projectorName);
            harness.Hosts.Add(host);
            return host;
        }
    }

    private sealed class ObservingNativeProjectionHost(
        WatermarkHarness harness,
        string projectorName,
        NativeProjectionActorHost inner) : IProjectionActorHost
    {
        public ConcurrentQueue<NativeCompactionObservation> CompactionObservations { get; } = new();

        public Sekiban.Dcb.Actors.ProjectionFaultDescriptor? CurrentFault => inner.CurrentFault;

        public Task AddSerializableEventsAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp = true) =>
            inner.AddSerializableEventsAsync(events, finishedCatchUp);

        public Task<ProjectionStateMetadata> GetStateMetadataAsync(bool includeUnsafe = true) =>
            inner.GetStateMetadataAsync(includeUnsafe);

        public Task<MultiProjectionState> GetStateAsync(bool canGetUnsafeState = true) =>
            inner.GetStateAsync(canGetUnsafeState);

        public Task<ProjectionHeadStatus> GetProjectionHeadStatusAsync() => inner.GetProjectionHeadStatusAsync();

        public Task<bool> WriteSnapshotToStreamAsync(
            Stream target,
            bool canGetUnsafeState,
            CancellationToken cancellationToken) =>
            inner.WriteSnapshotToStreamAsync(target, canGetUnsafeState, cancellationToken);

        public Task<bool> WriteSnapshotForPersistenceToStreamAsync(
            Stream target,
            bool canGetUnsafeState,
            int offloadThresholdBytes,
            CancellationToken cancellationToken) =>
            inner.WriteSnapshotForPersistenceToStreamAsync(
                target,
                canGetUnsafeState,
                offloadThresholdBytes,
                cancellationToken);

        public Task<bool> RestoreSnapshotFromStreamAsync(Stream source, CancellationToken cancellationToken)
        {
            if (harness.RestoreBehavior == RestoreBehavior.ReportedFailure)
            {
                return Task.FromException<bool>(
                    new InvalidOperationException("injected native host restore reported failure"));
            }

            if (harness.RestoreBehavior == RestoreBehavior.Throw)
            {
                throw new InvalidOperationException("injected native host restore throw");
            }

            return inner.RestoreSnapshotFromStreamAsync(source, cancellationToken);
        }

        public Task<SerializableQueryResult> ExecuteQueryAsync(
            SerializableQueryParameter query,
            int? safeVersion,
            string? safeThreshold,
            DateTime? safeThresholdTime,
            int? unsafeVersion) =>
            inner.ExecuteQueryAsync(query, safeVersion, safeThreshold, safeThresholdTime, unsafeVersion);

        public Task<SerializableListQueryResult> ExecuteListQueryAsync(
            SerializableQueryParameter query,
            int? safeVersion,
            string? safeThreshold,
            DateTime? safeThresholdTime,
            int? unsafeVersion) =>
            inner.ExecuteListQueryAsync(query, safeVersion, safeThreshold, safeThresholdTime, unsafeVersion);

        public void ForcePromoteBufferedEvents() => inner.ForcePromoteBufferedEvents();

        public void CompactSafeHistory()
        {
            var realAllSafeEvents = GetRealAllSafeEventsCollection();
            var before = GetCollectionCount(realAllSafeEvents);
            var durableIntermediateCheckpointWasCommitted =
                harness.StateStore.Records.Any(record =>
                    string.Equals(record.ProjectorName, projectorName, StringComparison.Ordinal) &&
                    record.EventsProcessed > 0) &&
                harness.ProviderStorage.Get(projectorName) is { } provider &&
                provider.LastGoodSafeVersion > 0 &&
                provider.LastGoodEventsProcessed > 0;

            inner.CompactSafeHistory();

            CompactionObservations.Enqueue(new NativeCompactionObservation(
                realAllSafeEvents,
                before,
                GetCollectionCount(realAllSafeEvents),
                durableIntermediateCheckpointWasCommitted));
        }

        public void ForcePromoteAllBufferedEvents() => inner.ForcePromoteAllBufferedEvents();

        public Task<string> GetSafeLastSortableUniqueIdAsync() => inner.GetSafeLastSortableUniqueIdAsync();

        public Task<bool> IsSortableUniqueIdReceivedAsync(string sortableUniqueId) =>
            inner.IsSortableUniqueIdReceivedAsync(sortableUniqueId);

        public long EstimateStateSizeBytes(bool includeUnsafeDetails) => inner.EstimateStateSizeBytes(includeUnsafeDetails);

        public string PeekCurrentSafeWindowThreshold() => inner.PeekCurrentSafeWindowThreshold();

        public string GetProjectorVersion() => inner.GetProjectorVersion();

        public Task<bool> RewriteSnapshotVersionAsync(
            Stream source,
            Stream target,
            string newVersion,
            CancellationToken cancellationToken) =>
            inner.RewriteSnapshotVersionAsync(source, target, newVersion, cancellationToken);

        public void RestoreFault(Sekiban.Dcb.Actors.ProjectionFaultDescriptor fault) => inner.RestoreFault(fault);

        public void ClearFaultForRebuild() => inner.ClearFaultForRebuild();

        private object GetRealAllSafeEventsCollection()
        {
            var actorField = typeof(NativeProjectionActorHost).GetField(
                "_actor",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var actor = actorField?.GetValue(inner) ?? throw new InvalidOperationException("Native actor was not found.");
            var accessorField = actor.GetType().GetField(
                "_singleStateAccessor",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var wrapper = accessorField?.GetValue(actor) ??
                throw new InvalidOperationException("Native dual-state wrapper was not found.");
            if (!wrapper.GetType().IsGenericType ||
                wrapper.GetType().GetGenericTypeDefinition() != typeof(DualStateProjectionWrapper<>))
            {
                throw new InvalidOperationException("Native host did not create a DualStateProjectionWrapper.");
            }

            var allSafeEventsField = wrapper.GetType().GetField(
                "_allSafeEvents",
                BindingFlags.Instance | BindingFlags.NonPublic);
            return allSafeEventsField?.GetValue(wrapper) ??
                throw new InvalidOperationException("Native wrapper _allSafeEvents collection was not found.");
        }

        private static int GetCollectionCount(object collection)
        {
            var countProperty = collection.GetType().GetProperty("Count");
            return countProperty?.GetValue(collection) is int count
                ? count
                : throw new InvalidOperationException("Native wrapper _allSafeEvents collection has no count.");
        }
    }

    private sealed record NativeCompactionObservation(
        object RealAllSafeEventsCollection,
        int RealAllSafeEventsCountBeforeCompaction,
        int RealAllSafeEventsCountAfterCompaction,
        bool DurableIntermediateCheckpointWasCommittedBeforeCompaction);

    private sealed class WatermarkProjectionHost(WatermarkHarness harness, string projectorName) : IProjectionActorHost, IRebuildSignalingHost
    {
        public bool UsesExternalValues => harness.ExternalValues;
        public bool RebuildRequired => false;
        public string? RebuildOffendingEventId => null;
        public string? RebuildOffendingPosition => null;
        private readonly object _gate = new();
        private readonly List<Guid> _appliedEventIds = [];
        private string? _safePosition;
        private int _forcedSafeVersion = -1;

        public string ProjectorName { get; } = projectorName;
        public int RestoreCalls { get; private set; }
        public int SnapshotBuildCalls { get; private set; }
        public int CompactionCalls { get; private set; }
        public bool FailCompaction { get; set; }
        public IReadOnlyList<Guid> AppliedEventIds
        {
            get
            {
                lock (_gate)
                {
                    return _appliedEventIds.ToArray();
                }
            }
        }

        public void ForceSafeVersion(int version) => _forcedSafeVersion = version;

        public Task AddSerializableEventsAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp = true)
        {
            lock (_gate)
            {
                _appliedEventIds.AddRange(events.Select(item => item.Id));
            }
            if (events.Count > 0)
            {
                _safePosition = events[^1].SortableUniqueIdValue;
            }

            return Task.CompletedTask;
        }

        public Task<ProjectionStateMetadata> GetStateMetadataAsync(bool includeUnsafe = true)
        {
            var safeVersion = _forcedSafeVersion >= 0 ? _forcedSafeVersion : _appliedEventIds.Count;
            return Task.FromResult(new ProjectionStateMetadata(
                ProjectorName,
                harness.Version,
                true,
                0,
                null,
                null,
                safeVersion,
                _safePosition));
        }

        public Task<MultiProjectionState> GetStateAsync(bool canGetUnsafeState = true) =>
            Task.FromResult<MultiProjectionState>(new MultiProjectionState(
                new TestProjectionPayload(),
                ProjectorName,
                harness.Version,
                _safePosition ?? string.Empty,
                Guid.Empty,
                _forcedSafeVersion >= 0 ? _forcedSafeVersion : _appliedEventIds.Count));

        public Task<ProjectionHeadStatus> GetProjectionHeadStatusAsync() => throw new NotSupportedException();

        public Task<bool> WriteSnapshotToStreamAsync(
            Stream target,
            bool canGetUnsafeState,
            CancellationToken cancellationToken) => WriteSnapshotAsync(target, cancellationToken);

        public Task<bool> WriteSnapshotForPersistenceToStreamAsync(
            Stream target,
            bool canGetUnsafeState,
            int offloadThresholdBytes,
            CancellationToken cancellationToken) => WriteSnapshotAsync(target, cancellationToken);

        private async Task<bool> WriteSnapshotAsync(Stream target, CancellationToken cancellationToken)
        {
            SnapshotBuildCalls++;
            await harness.Blobs.WriteAsync(new MemoryStream([1]), ProjectorName, cancellationToken);
            await target.WriteAsync(new byte[] { 1 }, cancellationToken);
            return true;
        }

        public async Task<bool> RestoreSnapshotFromStreamAsync(Stream source, CancellationToken cancellationToken)
        {
            RestoreCalls++;
            if (harness.StateStore.CancellationSite == "host-result")
                throw CancellationFailure();
            if (harness.StateStore.CancellationSite == "host-throw")
                throw CancellationFailure();
            if (harness.RestoreBehavior == RestoreBehavior.ReportedFailure)
            {
                throw new InvalidOperationException("injected host restore reported failure");
            }

            if (harness.RestoreBehavior == RestoreBehavior.Throw)
            {
                throw new InvalidOperationException("injected host restore throw");
            }

            var buffer = new byte[16];
            while (await source.ReadAsync(buffer, cancellationToken) > 0) { }
            if (harness.UseCapableStore)
            {
                var restored = (await harness.StateStore.Inner.GetLatestForVersionAsync(ProjectorName, harness.Version).AsOptionalResultBoxAsync()).GetValue().GetValue();
                _forcedSafeVersion = (int)restored.EventsProcessed;
                _safePosition = restored.LastSortableUniqueId;
            }
            return true;
        }

        public Task<SerializableQueryResult> ExecuteQueryAsync(
            SerializableQueryParameter query,
            int? safeVersion,
            string? safeThreshold,
            DateTime? safeThresholdTime,
            int? unsafeVersion) => throw new NotSupportedException();

        public Task<SerializableListQueryResult> ExecuteListQueryAsync(
            SerializableQueryParameter query,
            int? safeVersion,
            string? safeThreshold,
            DateTime? safeThresholdTime,
            int? unsafeVersion) => throw new NotSupportedException();

        public void ForcePromoteBufferedEvents() { }

        public void CompactSafeHistory()
        {
            CompactionCalls++;
            if (FailCompaction) throw new InvalidOperationException("deferred repair failed during compaction");
        }

        public void ForcePromoteAllBufferedEvents() { }

        public Task<string> GetSafeLastSortableUniqueIdAsync() => Task.FromResult(_safePosition ?? string.Empty);

        public Task<bool> IsSortableUniqueIdReceivedAsync(string sortableUniqueId) => Task.FromResult(false);

        public long EstimateStateSizeBytes(bool includeUnsafeDetails) => 1;

        public string PeekCurrentSafeWindowThreshold() =>
            SortableUniqueId.GetTickString(20_000) + SortableUniqueId.GetIdString(Guid.Empty);

        public string GetProjectorVersion() => harness.Version;

        public Task<bool> RewriteSnapshotVersionAsync(
            Stream source,
            Stream target,
            string newVersion,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class WatermarkEventStore : IEventStore
    {
        private readonly object _gate = new();
        private IReadOnlyList<SerializableEvent> _events = [];
        private TaskCompletionSource<bool> _blockedReadStarted = CreateSignal();
        private TaskCompletionSource<bool> _releaseBlockedRead = CreateSignal();
        public List<string?> ReadSinceValues { get; } = [];
        public IReadOnlyList<string?> SnapshotReadSinceValues()
        {
            lock (_gate)
            {
                return ReadSinceValues.ToArray();
            }
        }

        public bool BlockReads { get; set; }
        public bool ReturnEmptyAfterBlockedRead { get; set; }

        private static TaskCompletionSource<bool> CreateSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset()
        {
            lock (_gate)
            {
                _events = [];
                ReadSinceValues.Clear();
                _blockedReadStarted = CreateSignal();
                _releaseBlockedRead = CreateSignal();
            }

            BlockReads = false;
            ReturnEmptyAfterBlockedRead = false;
        }

        public void SetEvents(IReadOnlyList<SerializableEvent> events)
        {
            lock (_gate)
            {
                _events = events;
                ReadSinceValues.Clear();
            }
        }

        public Task WaitForBlockedReadStartedAsync() => _blockedReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void ReleaseBlockedRead() => _releaseBlockedRead.TrySetResult(true);

        public Task<string> GetLatestSortableUniqueIdAsync()
        {
            lock (_gate)
            {
                return Task.FromResult(_events.LastOrDefault()?.SortableUniqueIdValue ?? string.Empty);
            }
        }

        public Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since = null) =>
            ReadAllSerializableEventsAsync(since, null);

        public async Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(
            SortableUniqueId? since,
            int? maxCount)
        {
            IReadOnlyList<SerializableEvent> events;
            Task? releaseTask = null;
            bool returnEmpty = false;
            lock (_gate)
            {
                ReadSinceValues.Add(since?.Value);
                events = _events.ToArray();
                if (BlockReads)
                {
                    _blockedReadStarted.TrySetResult(true);
                    releaseTask = _releaseBlockedRead.Task;
                    returnEmpty = ReturnEmptyAfterBlockedRead;
                }
            }

            if (releaseTask is not null)
            {
                await releaseTask;
                if (returnEmpty)
                {
                    return [];
                }
            }

            var result = events.Where(item => since is null ||
                string.Compare(item.SortableUniqueIdValue, since.Value, StringComparison.Ordinal) > 0);
            if (maxCount.HasValue)
            {
                result = result.Take(maxCount.Value);
            }

            return result.ToArray();
        }

        public Task<IEnumerable<TagStream>> ReadTagsAsync(ITag tag) => throw new NotSupportedException();
        public Task<TagState> GetLatestTagAsync(ITag tag) => throw new NotSupportedException();
        public Task<bool> TagExistsAsync(ITag tag) => throw new NotSupportedException();
        public Task<long> GetEventCountAsync(SortableUniqueId? since = null) => throw new NotSupportedException();
        public Task<IEnumerable<TagInfo>> GetAllTagsAsync(string? tagGroup = null) => throw new NotSupportedException();
        public Task<SerializableEvent?> ReadSerializableEventAsync(Guid eventId) => throw new NotSupportedException();
        public Task<IEnumerable<SerializableEvent>> ReadSerializableEventsByTagAsync(ITag tag, SortableUniqueId? since = null) => throw new NotSupportedException();
        public Task<(IReadOnlyList<SerializableEvent> Events, IReadOnlyList<TagWriteResult> TagWrites)> WriteSerializableEventsAsync(IEnumerable<SerializableEvent> events) => throw new NotSupportedException();
    }

    private sealed class WatermarkStateStore : IMultiProjectionStateStore
    {
        private readonly InMemoryMultiProjectionStateStore _inner = new();
        public InMemoryMultiProjectionStateStore Inner => _inner;
        public string? CancellationSite { get; set; }
        public TimeSpan OpenDelay { get; set; }
        public TaskCompletionSource SlowStreamDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SlowReadFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private int _upsertCalls;
        public int UpsertCalls => Volatile.Read(ref _upsertCalls);
        private readonly List<MultiProjectionStateRecord> _records = [];
        public IReadOnlyList<MultiProjectionStateRecord> Records
        {
            get
            {
                lock (_gate)
                {
                    return _records.ToArray();
                }
            }
        }
        public List<MultiProjectionStateRecord> OpenedRecords { get; } = [];
        public MultiProjectionStateRecord? LatestRecord { get; private set; }
        public GetLatestBehavior GetLatestBehavior { get; set; }
        public StateStreamBehavior StreamBehavior { get; set; }

        public void Reset()
        {
            _inner.Clear();
            lock (_gate)
            {
                Volatile.Write(ref _upsertCalls, 0);
                _records.Clear();
                OpenedRecords.Clear();
                LatestRecord = null;
            }
            GetLatestBehavior = GetLatestBehavior.Success;
            StreamBehavior = StateStreamBehavior.Success;
        }

        public async Task SeedAsync(MultiProjectionStateWriteRequest request, byte[] payload)
        {
            Assert.True(await _inner.UpsertFromStreamAsync(request, new MemoryStream(payload), payload.Length));
        }

        public Task<MultiProjectionStateRecord?> GetLatestForVersionAsync(
            string projectorName,
            string projectorVersion,
            CancellationToken cancellationToken = default)
        {
            if (CancellationSite == "query-result")
                return Task.FromException<MultiProjectionStateRecord?>(CancellationFailure());
            if (CancellationSite == "query-throw") throw CancellationFailure();
            if (GetLatestBehavior == GetLatestBehavior.ReportedFailure)
            {
                return Task.FromException<MultiProjectionStateRecord?>(
                    new InvalidOperationException("injected GetLatestForVersionAsync reported failure"));
            }

            if (GetLatestBehavior == GetLatestBehavior.Throw)
            {
                throw new InvalidOperationException("injected GetLatestForVersionAsync throw");
            }

            if (GetLatestBehavior == GetLatestBehavior.Absent)
            {
                return Task.FromResult<MultiProjectionStateRecord?>(null);
            }

            return _inner.GetLatestForVersionAsync(projectorName, projectorVersion, cancellationToken);
        }

        public Task<MultiProjectionStateRecord?> GetLatestAnyVersionAsync(
            string projectorName,
            CancellationToken cancellationToken = default) => _inner.GetLatestAnyVersionAsync(projectorName, cancellationToken);

        public Task<bool> UpsertAsync(
            MultiProjectionStateRecord record,
            int offloadThresholdBytes = 1_000_000,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _upsertCalls);
            lock (_gate)
            {
                _records.Add(record);
                LatestRecord = record;
            }
            return _inner.UpsertAsync(record, offloadThresholdBytes, cancellationToken);
        }

        public Task<IReadOnlyList<ProjectorStateInfo>> ListAllAsync(CancellationToken cancellationToken = default) =>
            _inner.ListAllAsync(cancellationToken);

        public Task<bool> DeleteAsync(
            string projectorName,
            string projectorVersion,
            CancellationToken cancellationToken = default) => _inner.DeleteAsync(projectorName, projectorVersion, cancellationToken);

        public Task<int> DeleteAllAsync(string? projectorName = null, CancellationToken cancellationToken = default) =>
            _inner.DeleteAllAsync(projectorName, cancellationToken);

        public Task<Stream> OpenStateDataReadStreamAsync(
            MultiProjectionStateRecord record,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                OpenedRecords.Add(record);
            }

            if (CancellationSite == "open-result") return Task.FromException<Stream>(CancellationFailure());
            if (CancellationSite == "open-throw") throw CancellationFailure();
            if (CancellationSite == "dispose") return Task.FromResult<Stream>(new CancelledDisposeStream());
            if (OpenDelay > TimeSpan.Zero) return SlowOpenAsync(record);
            switch (StreamBehavior)
            {
                case StateStreamBehavior.ReportedFailure:
                    return Task.FromException<Stream>(new InvalidOperationException("injected stream-open reported failure"));
                case StateStreamBehavior.Throw:
                    throw new InvalidOperationException("injected stream-open throw");
                case StateStreamBehavior.CanSeekThrows:
                case StateStreamBehavior.LengthThrows:
                case StateStreamBehavior.PositionThrows:
                case StateStreamBehavior.ReadThrows:
                case StateStreamBehavior.DisposeThrows:
                    return Task.FromResult<Stream>(new ThrowingReadStream(StreamBehavior));
                default:
                    return _inner.OpenStateDataReadStreamAsync(record, cancellationToken);
            }
        }

        private async Task<Stream> SlowOpenAsync(MultiProjectionStateRecord record)
        {
            // Deliberately ignores the activation token, like an abandoned dependency operation.
            await Task.Delay(OpenDelay);
            SlowReadFinished.TrySetResult();
            var stream = await _inner.OpenStateDataReadStreamAsync(record);
            return new DisposalTrackingStream(stream, SlowStreamDisposed);
        }

        public Task<bool> UpsertFromStreamAsync(
            MultiProjectionStateWriteRequest request,
            Stream stream,
            int offloadThresholdBytes,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _upsertCalls);
            var record = request.ToRecord();
            lock (_gate)
            {
                _records.Add(record);
                LatestRecord = record;
            }
            return _inner.UpsertFromStreamAsync(request, stream, offloadThresholdBytes, cancellationToken);
        }
    }

    private static bool ContainsCancellation(Exception exception) =>
        exception is OperationCanceledException ||
        (exception is AggregateException aggregate && aggregate.InnerExceptions.Any(ContainsCancellation)) ||
        (exception.InnerException is { } inner && ContainsCancellation(inner));

    private static Exception CancellationFailure() => new AggregateException(
        new InvalidOperationException("unrelated"),
        new InvalidOperationException("wrapped", new TaskCanceledException("injected restore cancellation")));

    private sealed class DisposalTrackingStream(Stream inner, TaskCompletionSource disposed) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            disposed.TrySetResult();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class CancelledDisposeStream() : MemoryStream([1])
    {
        public override ValueTask DisposeAsync() => ValueTask.FromException(CancellationFailure());
    }

    private sealed class CapableWatermarkStore(WatermarkStateStore store) : DelegatingCheckpointStore(store.Inner), IMultiProjectionStateStore
    {
        public ConcurrentQueue<long> RebuiltCounts { get; } = new();
        public TimeSpan InvalidationReadDelay { get; set; }
        public TaskCompletionSource InvalidationReadFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _slotReads;
        public int InvalidationCalls { get; private set; }
        public bool InvalidationReadWasCancelled { get; private set; }
        public TimeSpan ProviderTombstoneReadDelay { get; set; }
        public TaskCompletionSource ProviderTombstoneReadFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ProviderTombstoneReadWasCancelled { get; private set; }
        public string? Race { get; set; }
        public string PeerStage { get; set; } = "rebuilt";
        private MultiProjectionStateRecord? _older;
        public Func<bool>? Replayed { get; set; }
        public int RestoreReads { get; private set; }
        public MultiProjectionStateWriteRequest Seed { get; set; } = null!;
        public CheckpointSlot? Peer { get; private set; }
        public ConcurrentQueue<(CheckpointExpectation Expected, CheckpointCasOutcome Result)> Attempts { get; } = new();

        public override Task<CheckpointSlot> ReadCheckpointSlotAsync(string p, string v, CancellationToken ct = default)
        {
            if (store.CancellationSite == "slot-throw") throw CancellationFailure();
            if (Race == "throw") throw new IOException("sync");
            if (Race == "fault") return Task.FromException<CheckpointSlot>(new IOException("async"));
            return ReadCoreAsync(p, v, ct);
        }

        private async Task<CheckpointSlot> ReadCoreAsync(string p, string v, CancellationToken ct)
        {
            if (store.CancellationSite == "slot-result") throw CancellationFailure();
            if (Interlocked.Increment(ref _slotReads) == 2 && InvalidationReadDelay > TimeSpan.Zero)
            {
                // Ignore cancellation to exercise the coordinator's check after an abandoned provider read.
                await Task.Delay(InvalidationReadDelay);
                var result = await base.ReadCheckpointSlotAsync(p, v);
                InvalidationReadWasCancelled = ct.IsCancellationRequested;
                InvalidationReadFinished.TrySetResult();
                return result;
            }
            var slot = await base.ReadCheckpointSlotAsync(p, v, ct);
            if (Race == null) return slot;
            if (Race == "no-record") return slot with { Record = null };
            _older = slot.Record;
            await MovePeerAsync(slot);
            return Race is "absent" or "between" ? slot : Peer!;
        }

        private async Task MovePeerAsync(CheckpointSlot slot)
        {
            if (!slot.Exists)
            {
                slot = (await store.Inner.ConditionalUpsertAsync(Seed, new MemoryStream([1]),
                    CheckpointExpectation.Absent, 100)).ResultingSlot!;
                Peer = slot;
                if (PeerStage == "created") return;
            }
            var tomb = await store.Inner.InvalidateWithTombstoneAsync(Seed.ProjectorName, Seed.ProjectorVersion,
                CheckpointExpectation.FromSlot(slot));
            Peer = tomb.ResultingSlot!;
            if (Race == "between" || PeerStage == "tombstone") return;
            var rebuilt = Seed with { UpdatedAt = Seed.UpdatedAt.AddMinutes(1) };
            Peer = (await store.Inner.CommitRebuiltAsync(rebuilt, new MemoryStream([2]),
                CheckpointExpectation.FromSlot(Peer), 100)).ResultingSlot!;
        }

        public override async Task<CheckpointCasOutcome> ConditionalUpsertAsync(MultiProjectionStateWriteRequest r,
            Stream stream, CheckpointExpectation e, int o, CancellationToken ct = default)
        {
            if (Race is "throw" or "fault" && Peer == null)
                await MovePeerAsync(await store.Inner.ReadCheckpointSlotAsync(r.ProjectorName, r.ProjectorVersion, ct));
            var result = await base.ConditionalUpsertAsync(r, stream, e, o, ct);
            Attempts.Enqueue((e, result));
            return result;
        }
        public override async Task<CheckpointCasOutcome> InvalidateWithTombstoneAsync(
            string p, string v, CheckpointExpectation e, CancellationToken ct = default)
        {
            InvalidationCalls++;
            if (ProviderTombstoneReadDelay > TimeSpan.Zero)
            {
                try
                {
                    // Like Cosmos, read the document with the supplied token before attempting the tombstone CAS.
                    await Task.Delay(ProviderTombstoneReadDelay, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    ProviderTombstoneReadWasCancelled = true;
                    throw;
                }
                finally
                {
                    ProviderTombstoneReadFinished.TrySetResult();
                }
            }
            return await base.InvalidateWithTombstoneAsync(p, v, e, ct);
        }
        public new async Task<MultiProjectionStateRecord?> GetLatestForVersionAsync(string p, string v, CancellationToken ct = default)
        {
            var record = await store.GetLatestForVersionAsync(p, v, ct);
            if (Replayed == null || Replayed()) return record;
            RestoreReads++;
            return Race switch
            {
                "position" => record! with { LastSortableUniqueId = "older" },
                "count" => record! with { EventsProcessed = 0 },
                "updated" => _older,
                "offload" => record! with { OffloadKey = "older" },
                "missing" or "no-record" => null,
                _ => record
            };
        }
        public new Task<Stream> OpenStateDataReadStreamAsync(MultiProjectionStateRecord r, CancellationToken ct = default) =>
            store.OpenStateDataReadStreamAsync(r, ct);
        public override async Task<CheckpointCasOutcome> CommitRebuiltAsync(MultiProjectionStateWriteRequest r, Stream stream, CheckpointExpectation e, int o, CancellationToken ct = default)
        {
            var result = await base.CommitRebuiltAsync(r, stream, e, o, ct);
            if (result.Status == CheckpointCasStatus.Committed) RebuiltCounts.Enqueue(r.EventsProcessed);
            return result;
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ConcurrentQueue<RecordedLog> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Messages, Entries);

        public void Clear()
        {
            while (Messages.TryDequeue(out _)) { }
            while (Entries.TryDequeue(out _)) { }
        }

        public void Dispose() { }
    }

    private sealed record RecordedLog(LogLevel LogLevel, EventId EventId, string Message);

    private sealed class RecordingLogger(
        ConcurrentQueue<string> messages,
        ConcurrentQueue<RecordedLog> entries) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            messages.Enqueue(message);
            entries.Enqueue(new RecordedLog(logLevel, eventId, message));
        }

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();

            public void Dispose() { }
        }
    }

    private sealed class ThrowingReadStream(StateStreamBehavior behavior) : MemoryStream([1])
    {
        public override bool CanSeek => behavior == StateStreamBehavior.CanSeekThrows
            ? throw new InvalidOperationException("injected stream CanSeek throw")
            : base.CanSeek;

        public override long Length => behavior == StateStreamBehavior.LengthThrows
            ? throw new InvalidOperationException("injected stream Length throw")
            : base.Length;

        public override long Position
        {
            get => base.Position;
            set
            {
                if (behavior == StateStreamBehavior.PositionThrows)
                {
                    throw new InvalidOperationException("injected stream Position throw");
                }

                base.Position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            behavior == StateStreamBehavior.ReadThrows
                ? throw new InvalidOperationException("injected stream Read throw")
                : base.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            behavior == StateStreamBehavior.ReadThrows
                ? ValueTask.FromException<int>(new InvalidOperationException("injected stream ReadAsync throw"))
                : base.ReadAsync(buffer, cancellationToken);

        public override ValueTask DisposeAsync() =>
            behavior == StateStreamBehavior.DisposeThrows
                ? ValueTask.FromException(new InvalidOperationException("injected stream DisposeAsync throw"))
                : base.DisposeAsync();
    }

    private sealed class WatermarkGrainStorage : IGrainStorage
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, MultiProjectionGrainState> _states = new(StringComparer.Ordinal);
        private int _writeCalls;
        private int _writeAttempts;
        private int _retirementMetadataMaintenanceCommitCount;
        public bool FailWrites { get; set; }
        public int WriteCalls => Volatile.Read(ref _writeCalls);
        public int WriteAttempts => Volatile.Read(ref _writeAttempts);
        public int RetirementMetadataMaintenanceCommitCount => Volatile.Read(ref _retirementMetadataMaintenanceCommitCount);
        private readonly List<MultiProjectionGrainState> _committedStates = [];
        private readonly List<MultiProjectionGrainState> _readStates = [];
        public IReadOnlyList<MultiProjectionGrainState> CommittedStates
        {
            get
            {
                lock (_gate)
                {
                    return _committedStates.ToArray();
                }
            }
        }
        public IReadOnlyList<MultiProjectionGrainState> ReadStates
        {
            get
            {
                lock (_gate)
                {
                    return _readStates.ToArray();
                }
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _states.Clear();
                _committedStates.Clear();
                _readStates.Clear();
                Volatile.Write(ref _writeCalls, 0);
                Volatile.Write(ref _writeAttempts, 0);
                Volatile.Write(ref _retirementMetadataMaintenanceCommitCount, 0);
            }
            FailWrites = false;
        }

        public void Seed(string grainKey, MultiProjectionGrainState state)
        {
            lock (_gate)
            {
                _states[grainKey] = state.Clone();
                _committedStates.Add(state.Clone());
            }
        }

        public MultiProjectionGrainState? Get(string grainKey)
        {
            lock (_gate)
            {
                var pair = _states
                    .Where(item =>
                    string.Equals(item.Key, grainKey, StringComparison.Ordinal) ||
                    item.Key.EndsWith("/" + grainKey, StringComparison.Ordinal) ||
                    item.Key.EndsWith("@" + grainKey, StringComparison.Ordinal))
                    .OrderByDescending(item => item.Key.Length)
                    .FirstOrDefault();
                return pair.Value?.Clone();
            }
        }

        public Task ReadStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        {
            lock (_gate)
            {
                var key = grainId.ToString();
                var pair = _states
                    .Where(item =>
                        string.Equals(item.Key, key, StringComparison.Ordinal) ||
                        key.EndsWith("/" + item.Key, StringComparison.Ordinal) ||
                        key.EndsWith("@" + item.Key, StringComparison.Ordinal))
                    .OrderByDescending(item => item.Key.Length)
                    .FirstOrDefault();
                if (pair.Value is { } state && grainState.State is MultiProjectionGrainState)
                {
                    grainState.State = (T)(object)state.Clone();
                    grainState.RecordExists = true;
                    _readStates.Add(state.Clone());
                }
                else
                {
                    grainState.RecordExists = false;
                }
            }

            return Task.CompletedTask;
        }

        public Task WriteStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        {
            Interlocked.Increment(ref _writeAttempts);
            if (FailWrites)
            {
                throw new InvalidOperationException("injected Orleans retirement write failure");
            }

            if (grainState.State is MultiProjectionGrainState state)
            {
                lock (_gate)
                {
                    _states[grainId.ToString()] = state.Clone();
                    _committedStates.Add(state.Clone());
                    if (IsRetiredState(state))
                    {
                        Interlocked.Increment(ref _retirementMetadataMaintenanceCommitCount);
                    }
                    Interlocked.Increment(ref _writeCalls);
                }
            }

            return Task.CompletedTask;
        }

        public Task ClearStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        {
            lock (_gate)
            {
                _states.Remove(grainId.ToString());
            }

            return Task.CompletedTask;
        }
    }

    private sealed class TestDomainTypes
    {
        public static DcbDomainTypes Create()
        {
            var eventTypes = new SimpleEventTypes();
            eventTypes.RegisterEventType<G38Event>("G38Event");
            var multiProjectors = new SimpleMultiProjectorTypes();
            multiProjectors.RegisterProjector<G38Projector>();
            return new DcbDomainTypes(
                eventTypes,
                new SimpleTagTypes(),
                new SimpleTagProjectorTypes(),
                new SimpleTagStatePayloadTypes(),
                multiProjectors,
                new SimpleQueryTypes(),
                new System.Text.Json.JsonSerializerOptions());
        }
    }

    public record G38Event(string Value) : IEventPayload;

    [GenerateSerializer]
    public record G38Projector : IMultiProjector<G38Projector>
    {
        [Id(0)]
        public int Count { get; init; }
        public static string MultiProjectorName => "g38-unused-projector";
        public static string MultiProjectorVersion => "v1";
        public static G38Projector GenerateInitialPayload() => new();
        public static ResultBox<G38Projector> Project(
            G38Projector payload,
            Event ev,
            List<ITag> tags,
            DcbDomainTypes domainTypes,
            SortableUniqueId safeWindowThreshold) => ResultBox.FromValue(payload with { Count = payload.Count + 1 });
    }
}

[CollectionDefinition("watermark-retirement", DisableParallelization = true)]
public sealed class WatermarkRetirementCollection : ICollectionFixture<object> { }
