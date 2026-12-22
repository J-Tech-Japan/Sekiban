using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime;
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
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.Queries;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Storage.Checkpoints;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;
using Xunit;
using Sekiban.Dcb.TestSupport;
namespace Sekiban.Dcb.Orleans.Tests;

/// <summary>SEK-G95: marker clearing, stuck-marker repair, and the failed-reset live-host guard.</summary>
public partial class DurableRebuildMarkerPersistTests : IAsyncLifetime
{
    private TestCluster? _cluster;
    private IClusterClient Client => _cluster!.Client;
    public Task InitializeAsync() => Task.CompletedTask;

    private async Task StartAsync(bool streaming, int persistIntervalSeconds = 3600, bool skipUnchanged = true, int catchUpBatchSize = 1000, int waitMs = 0, string store = "cas", int fallback = 60)
    {
        Env.Reset();
        Env.Store = store;
        Env.Fallback = fallback;
        Env.WaitMs = waitMs;
        Env.Streaming = streaming;
        Env.PersistIntervalSeconds = persistIntervalSeconds;
        Env.SkipUnchanged = skipUnchanged;
        Env.CatchUpBatchSize = catchUpBatchSize;
        MarkerGrainStorage.Reset();
        var builder = new TestClusterBuilder();
        MultiProjectionGrainWatermarkRetirementTests.ConfigureTestPorts(builder);
        builder.Options.InitialSilosCount = 1;
        var id = Guid.NewGuid().ToString("N")[..8];
        builder.Options.ClusterId = $"G95-marker-{id}";
        builder.Options.ServiceId = $"G95-marker-{id}";
        builder.AddSiloBuilderConfigurator<Configurator>();
        _cluster = builder.Build();
        await _cluster.DeployAsync();
    }

    public async Task DisposeAsync()
    {
        if (_cluster is null) return;
        await _cluster.StopAllSilosAsync();
        _cluster.Dispose();
    }

    [Theory]
    [InlineData(false, "operator")]
    [InlineData(true, "operator")]
    [InlineData(false, "tombstone")]
    [InlineData(true, "tombstone")]
    [InlineData(false, "marker-tombstone")]
    [InlineData(true, "marker-tombstone")]
    public async Task FreshOrderedReplay_NormalIntervalCommitsBelowOldCount_QueriesRemainClosed(
        bool streaming, string route)
    {
        await StartAsync(streaming, catchUpBatchSize: 2);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        var active = await SlotAsync();
        // A retained old checkpoint is ahead of the available replay. Keep its valid native snapshot payload.
        await MultiProjectionGrainWatermarkRetirementTests.ReplaceCheckpointCountAsync(Env.StateStore, active.Record!, 10_000);
        var events = Enumerable.Range(0, 8)
            .Select(i => ToSerializable(CreateEvent(new Counted($"tail{i}"), t0.AddSeconds(-29 + i)))).ToArray();
        await Env.EventStore.WriteSerializableEventsAsync(events).AsResultBoxAsync();
        if (route == "operator")
        {
            await AddEarlierAsync(grain, t0);
        }
        else
        {
            await grain.RequestDeactivationAsync();
            await Task.Delay(1000);
            active = await SlotAsync();
            Assert.Equal(10_000, active.Record!.EventsProcessed);
            Assert.Equal(CheckpointCasStatus.Committed, (await Env.StateStore.InvalidateWithTombstoneAsync(
                CountProjector.MultiProjectorName, CountProjector.MultiProjectorVersion,
                CheckpointExpectation.FromSlot(active))).Status);
            MarkerGrainStorage.SeedRetainedWatermark(route == "marker-tombstone");
        }
        var pause = Env.Counting.PauseNextContinuation();
        try
        {
            var query = grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await FirstQueryBoundedWaitClusterTests.PollUntilAsync(async () => (await SlotAsync()).IsActive);
            var intermediate = await SlotAsync();
            Assert.InRange(intermediate.Record!.EventsProcessed, 1, 9_999);
            Assert.True((await grain.GetStatusAsync()).IsCatchUpActive);
            Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
            var guarded = grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
            await Task.WhenAny(guarded, Task.Delay(100));
            if (guarded.IsCompleted) Assert.False((await guarded).IsSuccess);
            pause.Release.TrySetResult();
            await guarded.WaitAsync(TimeSpan.FromSeconds(20));
            await query.WaitAsync(TimeSpan.FromSeconds(20));
            await AssertCountAndIdleAsync(grain, route == "operator" ? 10 : 9);
            await AssertReactivationWithoutFullReplayAsync(grain, route == "operator" ? 10 : 9);
        }
        finally
        {
            pause.Release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rebuild_ClearsMarker_ReactivationRestoresWithoutFullReplay(bool streaming)
    {
        await StartAsync(streaming);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        await AddEarlierAsync(grain, t0);
        await AssertCountAndIdleAsync(grain, 2); // Fail-closed queries drive the full rebuild.
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        AssertMarkerCleared();
        Assert.True((await SlotAsync()).IsActive);
        await AssertUnchangedPersistDoesNotWriteAsync(grain);
        await AssertReactivationWithoutFullReplayAsync(grain, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StuckMarker_UnchangedCleanHost_PersistRepairsOnce_ThenSkips(bool streaming)
    {
        await StartAsync(streaming);
        // Model the old streaming persist: an Active snapshot is saved, but its metadata write retains the marker.
        // The provider mutates the candidate before commit, so the grain's committed view has the same stuck marker.
        MarkerGrainStorage.RetainMarkerOnCheckpointWrites = true;
        var grain = await SeedAsync(DateTime.UtcNow);
        Assert.True(MarkerGrainStorage.Read().RebuildRequired);
        Assert.True((await SlotAsync()).IsActive);
        var safePosition = MarkerGrainStorage.Read().LastSortableUniqueId;
        var safeVersion = MarkerGrainStorage.Read().LastGoodSafeVersion;
        MarkerGrainStorage.RetainMarkerOnCheckpointWrites = false;
        var externalBefore = Env.StateStore.WriteCount;
        var metadataBefore = MarkerGrainStorage.WriteCount;
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Equal(externalBefore + 1, Env.StateStore.WriteCount);
        Assert.Equal(metadataBefore + 1, MarkerGrainStorage.WriteCount);
        AssertMarkerCleared();
        Assert.Equal(safePosition, MarkerGrainStorage.Read().LastSortableUniqueId);
        Assert.Equal(safeVersion, MarkerGrainStorage.Read().LastGoodSafeVersion);
        await AssertUnchangedPersistDoesNotWriteAsync(grain);
        await AssertReactivationWithoutFullReplayAsync(grain, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarkerFalse_UnchangedCheckpoint_StillSkips(bool streaming)
    {
        await StartAsync(streaming);
        var grain = await SeedAsync(DateTime.UtcNow);
        AssertMarkerCleared();
        await AssertUnchangedPersistDoesNotWriteAsync(grain);
        Assert.Null((await grain.GetStatusAsync()).LastError);
        Assert.DoesNotContain(Env.Log.Entries, e => e.Item2 == 1030);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetWriteFailsAfterTombstone_ContaminatedPersistKeepsMarker_ReactivationFullyReplays(bool streaming)
    {
        // Exercise explicit, timer and deactivation persists with the unchanged-checkpoint skip disabled.
        await StartAsync(streaming, persistIntervalSeconds: 1, skipUnchanged: false);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        MarkerGrainStorage.FailResetWrites = true;
        await AddEarlierAsync(grain, t0);
        // The reset failure leaves the old host alive; status reads alone cannot advance its rebuild.
        Assert.False((await grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync()).IsSuccess);
        Assert.True(MarkerGrainStorage.ResetFailures > 0);
        Assert.True(Env.StateStore.InvalidateCount > 0);
        Assert.True((await SlotAsync()).IsTombstoned);
        var marker = MarkerGrainStorage.Read();
        Assert.True(marker.RebuildRequired);
        Assert.NotNull(marker.RebuildOffendingEventId);
        Assert.NotNull(marker.RebuildOffendingPosition);
        var writes = Env.StateStore.WriteCount;
        var failuresBeforePersist = MarkerGrainStorage.ResetFailures;
        var persist = await grain.PersistStateAsync().AsResultBoxAsync();
        Assert.True(persist.IsSuccess);
        Assert.False(persist.GetValue());
        Assert.True(MarkerGrainStorage.ResetFailures > failuresBeforePersist);
        // Item 1c retries the transition, but must never snapshot the still-signalling host.
        Assert.Equal(writes, Env.StateStore.WriteCount);
        Assert.True((await SlotAsync()).IsTombstoned);
        var resetFailures = MarkerGrainStorage.ResetFailures;
        await FirstQueryBoundedWaitClusterTests.PollUntilAsync(() =>
            Task.FromResult(MarkerGrainStorage.ResetFailures > resetFailures)); // A timer persist also retried.
        Assert.Equal(writes, Env.StateStore.WriteCount);
        Assert.True((await SlotAsync()).IsTombstoned);
        var afterPersist = MarkerGrainStorage.Read();
        Assert.True(afterPersist.RebuildRequired);
        Assert.Equal(marker.RebuildOffendingEventId, afterPersist.RebuildOffendingEventId);
        Assert.Equal(marker.RebuildOffendingPosition, afterPersist.RebuildOffendingPosition);
        var readsBeforeDeactivation = MarkerGrainStorage.ReadCount;
        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        // Deactivation records the same obligation without saving a snapshot or retrying the reset.
        var afterDeactivation = MarkerGrainStorage.Read();
        Assert.True(afterDeactivation.RebuildRequired);
        Assert.Equal(marker.RebuildOffendingEventId, afterDeactivation.RebuildOffendingEventId);
        Assert.Equal(marker.RebuildOffendingPosition, afterDeactivation.RebuildOffendingPosition);
        Assert.Equal(writes, Env.StateStore.WriteCount);
        Assert.True((await SlotAsync()).IsTombstoned);
        MarkerGrainStorage.FailResetWrites = false;
        var before = Env.Counting.FullReads;
        grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        await AssertCountAndIdleAsync(grain, 2);
        Assert.True(MarkerGrainStorage.ReadCount > readsBeforeDeactivation, "Expected a fresh activation.");
        Assert.True(Env.Counting.FullReads > before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimerPersist_HostSwappedDuringExternalSave_KeepsMarker_ReactivationFullyReplays(
        bool streaming)
    {
        await StartAsync(streaming, persistIntervalSeconds: 1, skipUnchanged: false);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        var recreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.HostRecreated) recreated.TrySetResult();
                return Task.CompletedTask;
            });
        var saveGate = Env.StateStore.ParkNextSave();
        try
        {
            // The Interleave=true persist timer has captured A's snapshot, but has not acquired the mutation gate.
            await saveGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await AddEarlierAsync(grain, t0);
            await grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
            await recreated.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var marker = MarkerGrainStorage.Read();
            Assert.True(marker.RebuildRequired);
            Assert.NotNull(marker.RebuildOffendingEventId);
            Assert.NotNull(marker.RebuildOffendingPosition);
            Assert.True((await SlotAsync()).IsTombstoned);
            var writes = Env.StateStore.WriteCount;
            saveGate.Release.TrySetResult();
            // A's snapshot was captured while A was clean, so A is not a signalling host (item 1c does not apply), but
            // A was swapped out while its persist was parked (SEK-G156: a superseded host never writes). In both modes the
            // resumed persist stops without an external write, A's old snapshot never commits over B's tombstone, and
            // the marker survives.
            await WaitForIdleAsync(grain);
            await Task.Delay(2000); // Let the released timer persist finish; it must not write.
            Assert.True((await SlotAsync()).IsTombstoned);
            Assert.NotEqual(1, MarkerGrainStorage.Read().LastGoodSafeVersion);
            var expectedWrites = writes;
            Assert.Equal(expectedWrites, Env.StateStore.WriteCount);
            var metadata = MarkerGrainStorage.Read();
            Assert.True(metadata.RebuildRequired);
            Assert.Equal(marker.RebuildOffendingEventId, metadata.RebuildOffendingEventId);
            Assert.Equal(marker.RebuildOffendingPosition, metadata.RebuildOffendingPosition);
            await WaitForIdleAsync(grain);
            var readsBeforeDeactivation = MarkerGrainStorage.ReadCount;
            await grain.RequestDeactivationAsync();
            await Task.Delay(1000);
            var afterDeactivation = MarkerGrainStorage.Read();
            Assert.True(afterDeactivation.RebuildRequired);
            Assert.Equal(marker.RebuildOffendingEventId, afterDeactivation.RebuildOffendingEventId);
            Assert.Equal(marker.RebuildOffendingPosition, afterDeactivation.RebuildOffendingPosition);
            Assert.Equal(expectedWrites, Env.StateStore.WriteCount);
            Env.StateStore.RejectOtherSaves = false;
            var fullReads = Env.Counting.FullReads;
            grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
            await AssertCountAndIdleAsync(grain, 2);
            Assert.True(MarkerGrainStorage.ReadCount > readsBeforeDeactivation);
            Assert.True(Env.Counting.FullReads > fullReads);
        }
        finally
        {
            saveGate.Release.TrySetResult();
            MarkerGrainStorage.FailResetWrites = false;
            Env.StateStore.RejectOtherSaves = false;
        }
    }

    // SEK-G96 B/D: leave the durable marker and tombstone across a failed rebuilt commit.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarkerAndTombstone_ReactivationAdoptsAndCommits_ThenRestores(bool streaming)
    {
        await StartAsync(streaming);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        Env.StateStore.FailCommitRebuilt = true;
        await AddEarlierAsync(grain, t0);
        await AssertCountAndIdleAsync(grain, 2);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess); // Return contract is unchanged.
        Assert.True(MarkerGrainStorage.Read().RebuildRequired);
        Assert.True((await SlotAsync()).IsTombstoned);
        Assert.NotNull((await grain.GetStatusAsync()).LastError);
        Assert.Contains(Env.Log.Entries, e => e == (LogLevel.Warning, 1030));

        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        Env.StateStore.FailCommitRebuilt = false;
        var commits = Env.StateStore.RebuiltAttempts;
        grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        await AssertCountAndIdleAsync(grain, 2);
        Assert.True(Env.StateStore.RebuiltAttempts > commits);
        Assert.True((await SlotAsync()).IsActive);
        AssertMarkerCleared();
        Assert.Null((await grain.GetStatusAsync()).LastError);
        await AssertReactivationWithoutFullReplayAsync(grain, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedRebuiltSave_RetainsError_SuccessClearsItInSameActivation(bool streaming)
    {
        await StartAsync(streaming);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        Env.StateStore.FailCommitRebuilt = true;
        await AddEarlierAsync(grain, t0);
        await AssertCountAndIdleAsync(grain, 2);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        var status = await grain.GetStatusAsync();
        Assert.NotNull(status.LastError);
        Assert.True(status.HasError);
        Assert.True((await grain.GetHealthStatusAsync()).IsHealthy);
        Assert.Contains(Env.Log.Entries, e => e == (LogLevel.Warning, 1030));
        Env.StateStore.FailCommitRebuilt = false;
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Null((await grain.GetStatusAsync()).LastError);
        Assert.True((await SlotAsync()).IsActive);
        AssertMarkerCleared();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarkerAndActive_ReactivationUsesAdoptedToken_WithoutRestoringPayload(bool streaming)
    {
        await StartAsync(streaming);
        MarkerGrainStorage.RetainMarkerOnCheckpointWrites = true;
        var grain = await SeedAsync(DateTime.UtcNow);
        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        var active = await SlotAsync();
        Assert.True(active.IsActive);
        MarkerGrainStorage.RetainMarkerOnCheckpointWrites = false;
        Env.StateStore.Expectations.Clear();
        var fullReads = Env.Counting.FullReads;
        var slotReads = Env.StateStore.SlotReads;
        Env.Counting.SlotReadsAtFullReplay.Clear();
        grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        await AssertCountAndIdleAsync(grain, 1);
        Assert.Contains(Env.Counting.SlotReadsAtFullReplay, reads => reads > slotReads);
        Assert.True(Env.Counting.FullReads > fullReads); // Marker skips payload restore.
        Assert.Contains(CheckpointExpectation.FromSlot(active), Env.StateStore.Expectations);
        AssertMarkerCleared();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TombstoneWithoutNewEvents_CommitsUnchangedCheckpoint_ThenRestores(bool streaming)
    {
        await StartAsync(streaming);
        var grain = await SeedAsync(DateTime.UtcNow);
        var active = await SlotAsync();
        Assert.Equal(CheckpointCasStatus.Committed, (await Env.StateStore.InvalidateWithTombstoneAsync(
            CountProjector.MultiProjectorName, CountProjector.MultiProjectorVersion,
            CheckpointExpectation.FromSlot(active))).Status);
        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        Assert.True((await SlotAsync()).IsTombstoned);
        var commits = Env.StateStore.RebuiltAttempts;
        grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        await AssertCountAndIdleAsync(grain, 1);
        Assert.True(Env.StateStore.RebuiltAttempts > commits);
        Assert.True((await SlotAsync()).IsActive);
        Assert.Equal(active.Record!.LastSortableUniqueId, (await SlotAsync()).Record!.LastSortableUniqueId);
        await AssertReactivationWithoutFullReplayAsync(grain, 1, assertNoTombstoneGate: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContaminatedCapturedHost_DoesNotBypassUnchangedTombstoneSkip(bool streaming)
    {
        await StartAsync(streaming);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        MarkerGrainStorage.FailResetWrites = true;
        await AddEarlierAsync(grain, t0);
        Assert.False((await grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync()).IsSuccess);
        Assert.True(MarkerGrainStorage.ResetFailures > 0);
        Assert.True((await SlotAsync()).IsTombstoned);
        var writes = Env.StateStore.WriteCount;
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Equal(writes, Env.StateStore.WriteCount);
        Assert.True((await SlotAsync()).IsTombstoned);
        Assert.DoesNotContain(Env.Log.Entries, e => e.Item2 == 1030);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task AheadDuringReplay_TimerAndBatchPersistsAreIntermediate_CompletionSettlesObligation(
        bool streaming, bool marker, bool aheadAtCompletion)
    {
        await StartAsync(streaming, persistIntervalSeconds: 1, catchUpBatchSize: 2);
        var t0 = DateTime.UtcNow;
        // Retain a marker with an Active row, or adopt a plain tombstone.
        MarkerGrainStorage.RetainMarkerOnCheckpointWrites = marker;
        var events = Enumerable.Range(0, 8)
            .Select(i => ToSerializable(CreateEvent(new Counted($"e{i}"), t0.AddSeconds(-60 + i)))).ToArray();
        await Env.EventStore.WriteSerializableEventsAsync(events).AsResultBoxAsync();
        var grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        await AssertCountAndIdleAsync(grain, 8);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        var active = await SlotAsync();
        if (!marker)
            Assert.Equal(CheckpointCasStatus.Committed, (await Env.StateStore.InvalidateWithTombstoneAsync(
                CountProjector.MultiProjectorName, CountProjector.MultiProjectorVersion,
                CheckpointExpectation.FromSlot(active))).Status);
        MarkerGrainStorage.RetainMarkerOnCheckpointWrites = false;
        // Model already-retired grain metadata at the crash boundary, keeping the shared row ahead.
        // This isolates external-store ordering from G14's separate local watermark regression guard.
        MarkerGrainStorage.RetireSafeWatermark();
        // Expose the retained row under a tombstone too. Normal replay catches up to eight;
        // the retrograde control stays ahead at completion and must surface the unmet obligation.
        Env.StateStore.AheadRecord = active.Record! with { EventsProcessed = aheadAtCompletion ? 9 : 8 };
        var pause = Env.Counting.PauseNextContinuation();
        Env.Log.Entries.Clear();
        try
        {
            grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
            // Marker queries can wait for the first-query gate; keep that request in flight while
            // the interleaving timer persists the partially rebuilt host.
            var query = grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True((await grain.GetStatusAsync()).IsCatchUpActive);
            Assert.Equal(!marker, (await grain.GetStatusAsync()).TombstoneFailClosedPending);
            var metadataWrites = MarkerGrainStorage.WriteCount;
            // The interleaving timer must actually complete a persist while the replay read is parked.
            await FirstQueryBoundedWaitClusterTests.PollUntilAsync(() =>
                Task.FromResult(MarkerGrainStorage.WriteCount > metadataWrites));
            Assert.True((await grain.GetStatusAsync()).IsCatchUpActive);
            Assert.Null((await grain.GetStatusAsync()).LastError);
            Assert.DoesNotContain(Env.Log.Entries, e => e.Item2 == 1030);
            pause.Release.TrySetResult();
            await query.WaitAsync(TimeSpan.FromSeconds(20));
            await AssertCountAndIdleAsync(grain, 8);
            if (aheadAtCompletion)
            {
                Assert.NotNull((await grain.GetStatusAsync()).LastError);
                Assert.Contains(Env.Log.Entries, e => e == (LogLevel.Warning, 1030));
            }
            else
            {
                Assert.Null((await grain.GetStatusAsync()).LastError);
                Assert.DoesNotContain(Env.Log.Entries, e => e.Item2 == 1030);
            }
            Env.StateStore.AheadRecord = null;
            Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
            Assert.Null((await grain.GetStatusAsync()).LastError);
            Assert.True((await SlotAsync()).IsActive);
            AssertMarkerCleared();
        }
        finally
        {
            pause.Release.TrySetResult();
            Env.StateStore.AheadRecord = null;
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 100)]
    [InlineData(true, 0)]
    [InlineData(true, 100)]
    public async Task Runtime_and_marker_replays_keep_queries_closed_until_background_replay_finishes(bool resumeMarker, int waitMs)
    {
        await StartAsync(false, waitMs: waitMs);
        var t0 = DateTime.UtcNow;
        var grain = await SeedAsync(t0);
        if (resumeMarker)
        {
            await grain.RequestDeactivationAsync();
            await Task.Delay(1000);
            // Leave the old external snapshot intact. Activation must skip it and start at null.
            MarkerGrainStorage.SeedRetainedWatermark(true);
            MarkerGrainStorage.RetireSafeWatermark();
            await Env.EventStore.WriteSerializableEventsAsync(new[]
            {
                ToSerializable(CreateEvent(new Counted("earlier"), t0.AddSeconds(-31)))
            }).AsResultBoxAsync();
        }
        else
        {
            await AddEarlierAsync(grain, t0);
            Assert.Single(Env.Log.Entries, entry => entry == (LogLevel.Warning, 1031));
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CatchUpStartPositionLease? start = null;
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            async (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundEnteredGate ||
                    (waitMs == 0 && point == CatchUpProductionHookPoint.InvocationBeforeRead))
                {
                    start = observation.Start;
                    entered.TrySetResult();
                    await release.Task;
                }
            });
        try
        {
            var query = grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(start);
            Assert.Null(start!.StartPosition);
            if (waitMs > 0)
            {
                var result = await query.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(result.IsSuccess);
                Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, result.GetException().Message);
                Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
            }
            else
            {
                await Task.Delay(200);
                Assert.False(query.IsCompleted);
            }
            release.TrySetResult();
            await query.WaitAsync(TimeSpan.FromSeconds(20));
            await AssertCountAndIdleAsync(grain, 2);
            AssertMarkerCleared();
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ParkedHead_DoesNotExtendBudgetOrTriggerEarlyCompletion()
    {
        await StartAsync(false, waitMs: 1500);
        var grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        var ev = ToSerializable(CreateEvent(new Counted("one"), DateTime.UtcNow.AddMinutes(-1)));
        await Env.EventStore.WriteSerializableEventsAsync([ev]).AsResultBoxAsync();
        var parked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Env.Counting.ReadHead = () =>
        {
            Interlocked.Increment(ref reads);
            return parked.Task;
        };
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var result = await grain.GetStateAsync().AsResultBoxAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, result.GetException().Message);
                Assert.True((await grain.GetStatusAsync()).IsCatchUpActive);
            }
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally { parked.TrySetResult(ev.SortableUniqueIdValue); }
    }

    [Fact]
    public async Task SynchronouslyBlockingHead_DoesNotExtendBudget()
    {
        await StartAsync(false, waitMs: 1500);
        var grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        var ev = ToSerializable(CreateEvent(new Counted("one"), DateTime.UtcNow.AddMinutes(-1)));
        await Env.EventStore.WriteSerializableEventsAsync([ev]).AsResultBoxAsync();
        using var release = new ManualResetEventSlim(false);
        Env.Counting.ReadHead = () =>
        {
            release.Wait(TimeSpan.FromSeconds(20));
            return Task.FromResult(ev.SortableUniqueIdValue);
        };
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await grain.GetStateAsync().AsResultBoxAsync().WaitAsync(TimeSpan.FromSeconds(10));
            watch.Stop();
            if (!result.IsSuccess)
                Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, result.GetException().Message);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"query took {watch.Elapsed}");
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Marker_EarlyCompletion_RetryDependsOnWhetherEnsureReplacedProgress(bool replaced)
    {
        await StartAsync(false, waitMs: 4000);
        var grain = await SeedAsync(DateTime.UtcNow);
        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        MarkerGrainStorage.SeedRetainedWatermark(true);
        MarkerGrainStorage.RetireSafeWatermark();
        var reads = 0;
        var ticks = 0;
        var attempts = 0;
        var retryTicks = -1;
        Env.Counting.ReadHead = () =>
            Interlocked.Increment(ref reads) == 2 && !replaced
                ? Task.FromException<string>(new InvalidOperationException("transient head failure"))
                : Env.EventStore.GetLatestSortableUniqueIdAsync();
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundEnteredGate) Interlocked.Increment(ref ticks);
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead)
                {
                    if (Interlocked.Increment(ref attempts) == 1 && replaced)
                        throw new InvalidOperationException("transient traversal failure");
                    Interlocked.CompareExchange(ref retryTicks, Volatile.Read(ref ticks), -1);
                }
                return Task.CompletedTask;
            });
        var failed = await grain.GetStateAsync().AsResultBoxAsync();
        Assert.Contains("transient", failed.GetException().Message);
        Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
        Assert.Equal(2, Volatile.Read(ref ticks));
        var retry = await grain.GetStateAsync().AsResultBoxAsync();
        Assert.Equal(1, ((CountProjector)retry.GetValue().Payload).Count);
        // A failed head read retains the five-empty counter. Replacement reset it,
        // so only the latter needs another timer run before the retry invocation.
        if (replaced) Assert.True(Volatile.Read(ref retryTicks) > 2);
        else Assert.Equal(2, Volatile.Read(ref retryTicks));
        Assert.False((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
    }

    private async Task<IMultiProjectionGrain> SeedAsync(DateTime t0)
    {
        var grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        var later = ToSerializable(CreateEvent(new Counted("later"), t0.AddSeconds(-30)));
        await Env.EventStore.WriteSerializableEventsAsync(new[] { later }).AsResultBoxAsync();
        // Activation/query can start catch-up. Refresh is a no-op until that catch-up finishes.
        await AssertCountAndIdleAsync(grain, 1);
        await grain.RefreshAsync();
        await WaitForIdleAsync(grain);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        return grain;
    }

    private static async Task AddEarlierAsync(IMultiProjectionGrain grain, DateTime t0)
    {
        await WaitForIdleAsync(grain);
        var earlier = ToSerializable(CreateEvent(new Counted("earlier"), t0.AddSeconds(-31)));
        await Env.EventStore.WriteSerializableEventsAsync(new[] { earlier }).AsResultBoxAsync();
        await RebuildTestTrigger.DeliverAsync(grain, earlier);
    }

    private static Task WaitForIdleAsync(IMultiProjectionGrain grain) =>
        FirstQueryBoundedWaitClusterTests.PollUntilAsync(async () => !(await grain.GetStatusAsync()).IsCatchUpActive);

    private static async Task AssertCountAndIdleAsync(IMultiProjectionGrain grain, int count)
    {
        await FirstQueryBoundedWaitClusterTests.PollUntilAsync(async () =>
        {
            var result = await grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
            return result.IsSuccess && ((CountProjector)result.GetValue().Payload).Count == count;
        });
        await WaitForIdleAsync(grain);
        var state = await grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
        Assert.True(state.IsSuccess);
        Assert.Equal(count, ((CountProjector)state.GetValue().Payload).Count);
        await WaitForIdleAsync(grain);
    }

    private static void AssertMarkerCleared()
    {
        var state = MarkerGrainStorage.Read();
        Assert.False(state.RebuildRequired);
        Assert.Null(state.RebuildOffendingEventId);
        Assert.Null(state.RebuildOffendingPosition);
    }

    private static async Task AssertUnchangedPersistDoesNotWriteAsync(IMultiProjectionGrain grain)
    {
        await WaitForIdleAsync(grain);
        var external = Env.StateStore.WriteCount;
        var metadata = MarkerGrainStorage.WriteCount;
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Equal(external, Env.StateStore.WriteCount);
        Assert.Equal(metadata, MarkerGrainStorage.WriteCount);
    }

    private async Task AssertReactivationWithoutFullReplayAsync(IMultiProjectionGrain grain, int count, bool assertNoTombstoneGate = false)
    {
        var readsBeforeDeactivation = MarkerGrainStorage.ReadCount;
        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        var before = Env.Counting.FullReads;
        grain = Client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        if (assertNoTombstoneGate)
        {
            var first = await grain.GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false).AsResultBoxAsync();
            Assert.True(first.IsSuccess);
            Assert.False((await grain.GetStatusAsync()).TombstoneFailClosedPending);
        }
        await AssertCountAndIdleAsync(grain, count);
        Assert.True(MarkerGrainStorage.ReadCount > readsBeforeDeactivation, "Expected a fresh activation.");
        Assert.Equal(before, Env.Counting.FullReads);
    }

    private static async Task<CheckpointSlot> SlotAsync() =>
        (await Env.StateStore.ReadCheckpointSlotAsync(CountProjector.MultiProjectorName, "1.0.0").AsResultBoxAsync()).GetValue();

    private static Event CreateEvent(IEventPayload payload, DateTime timestamp) => new(
        payload, SortableUniqueId.Generate(timestamp, Guid.NewGuid()), payload.GetType().Name,
        Guid.NewGuid(), new EventMetadata(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "test"), new List<string>());

    private static SerializableEvent ToSerializable(Event ev) => new(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ev.Payload, ev.Payload.GetType())),
        ev.SortableUniqueIdValue, ev.Id, ev.EventMetadata, ev.Tags.ToList(), ev.EventType);

    public record Counted(string Tag) : IEventPayload;
    [global::Orleans.GenerateSerializer]
    public record CountProjector : IMultiProjector<CountProjector>
    {
        [global::Orleans.Id(0)]
        public int Count { get; init; }
        public static string MultiProjectorName => "g95-marker-count";
        public static string MultiProjectorVersion => "1.0.0";
        public static CountProjector GenerateInitialPayload() => new();
        public static ResultBox<CountProjector> Project(
            CountProjector payload, Event ev, List<ITag> tags, DcbDomainTypes domainTypes, SortableUniqueId safeWindowThreshold) =>
            ResultBox.FromValue(payload with { Count = payload.Count + 1 });
    }

    private sealed class MarkerGrainStorage : IGrainStorage
    {
        private static readonly Dictionary<string, MultiProjectionGrainState> Store = new();
        private static readonly object Gate = new();
        public static bool FailResetWrites;
        public static bool RetainMarkerOnCheckpointWrites;
        public static int WriteCount;
        public static int ReadCount;
        public static int ResetFailures;

        public static void Reset()
        {
            lock (Gate) Store.Clear();
            FailResetWrites = false;
            RetainMarkerOnCheckpointWrites = false;
            WriteCount = 0;
            ReadCount = 0;
            ResetFailures = 0;
        }

        public static void SeedRetainedWatermark(bool marker)
        {
            lock (Gate)
            {
                foreach (var state in Store.Values)
                {
                    state.LastGoodSafeVersion = 10_000;
                    state.LastGoodPayloadBytes = 701;
                    state.LastGoodOriginalSizeBytes = 702;
                    state.LastGoodEventsProcessed = 10_000;
                    state.RebuildRequired = marker;
                }
            }
        }

        public static void RetireSafeWatermark()
        {
            lock (Gate)
            {
                foreach (var state in Store.Values)
                {
                    state.LastGoodSafeVersion = 0;
                    state.LastGoodEventsProcessed = 0;
                }
            }
        }

        public static MultiProjectionGrainState Read()
        {
            lock (Gate) return Assert.Single(Store.Values).Clone();
        }

        public Task ReadStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        {
            Interlocked.Increment(ref ReadCount);
            lock (Gate)
            {
                if (Store.TryGetValue(grainId.ToString(), out var state))
                {
                    grainState.State = (T)(object)state.Clone();
                    grainState.RecordExists = true;
                }
                else grainState.RecordExists = false;
            }
            return Task.CompletedTask;
        }

        public Task WriteStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        {
            var state = Assert.IsType<MultiProjectionGrainState>(grainState.State);
            lock (Gate)
            {
                // Only the derived-state reset has this shape. The preceding marker write retains its checkpoint.
                if (FailResetWrites && state.RebuildRequired && state.LastSortableUniqueId is null &&
                    state.LastGoodSafeVersion == 0 && Env.StateStore.InvalidateCount > 0)
                {
                    Interlocked.Increment(ref ResetFailures);
                    throw new InvalidOperationException("injected: derived-state reset write after tombstone");
                }
                if (RetainMarkerOnCheckpointWrites && state.LastGoodSafeVersion > 0)
                {
                    state.RebuildRequired = true;
                    state.RebuildOffendingEventId = "old-marker";
                    state.RebuildOffendingPosition = state.LastSortableUniqueId;
                }
                Store[grainId.ToString()] = state.Clone();
                Interlocked.Increment(ref WriteCount);
            }
            return Task.CompletedTask;
        }

        public Task ClearStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        {
            lock (Gate) Store.Remove(grainId.ToString());
            return Task.CompletedTask;
        }
    }

    internal sealed class CountingEventStore(IEventStore inner) : IEventStore
    {
        private int _fullReads;
        public int FullReads => Volatile.Read(ref _fullReads);
        public ConcurrentQueue<int> SlotReadsAtFullReplay { get; } = new();
        public CountingStateStore.SaveGate? FullPause;
        private CountingStateStore.SaveGate? _pause;
        public CountingStateStore.SaveGate PauseNextContinuation()
        {
            var pause = new CountingStateStore.SaveGate();
            _pause = pause;
            return pause;
        }
        public Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since = null) =>
            ReadAllSerializableEventsAsync(since, null);
        public async Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since, int? maxCount)
        {
            if (since is null)
            {
                SlotReadsAtFullReplay.Enqueue(Env.StateStore.SlotReads);
                Interlocked.Increment(ref _fullReads);
                if (Interlocked.Exchange(ref FullPause, null) is { } full)
                {
                    full.Entered.TrySetResult();
                    await full.Release.Task.WaitAsync(TimeSpan.FromSeconds(45));
                }
            }
            else if (Interlocked.Exchange(ref _pause, null) is { } pause)
            {
                pause.Entered.TrySetResult();
                await pause.Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            // In-memory storage returns insertion order; full G18 replay must read event position order.
            var result = await inner.ReadAllSerializableEventsAsync(since, null);
            var sorted = result.OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal);
            return (maxCount is { } count ? sorted.Take(count) : sorted).ToArray();
        }
        public Task<IEnumerable<TagStream>> ReadTagsAsync(ITag tag) => inner.ReadTagsAsync(tag);
        public Task<TagState> GetLatestTagAsync(ITag tag) => inner.GetLatestTagAsync(tag);
        public Task<bool> TagExistsAsync(ITag tag) => inner.TagExistsAsync(tag);
        public Task<long> GetEventCountAsync(SortableUniqueId? since = null) => inner.GetEventCountAsync(since);
        public Task<IEnumerable<TagInfo>> GetAllTagsAsync(string? tagGroup = null) => inner.GetAllTagsAsync(tagGroup);
        public Task<SerializableEvent?> ReadSerializableEventAsync(Guid id) => inner.ReadSerializableEventAsync(id);
        public Task<IEnumerable<SerializableEvent>> ReadSerializableEventsByTagAsync(ITag tag, SortableUniqueId? since = null) => inner.ReadSerializableEventsByTagAsync(tag, since);
        public Task<(IReadOnlyList<SerializableEvent> Events, IReadOnlyList<TagWriteResult> TagWrites)> WriteSerializableEventsAsync(IEnumerable<SerializableEvent> events) => inner.WriteSerializableEventsAsync(events);
        public Func<Task<string>>? ReadHead { get; set; }
        public Task<string> GetLatestSortableUniqueIdAsync() => ReadHead?.Invoke() ?? inner.GetLatestSortableUniqueIdAsync();
    }

    internal sealed partial class CountingStateStore : IMultiProjectionStateStore, IGenerationAwareCheckpointStore, MultiProjectionGrain.IPersistTestObserver
    {
        private readonly InMemoryMultiProjectionStateStore _inner = new();
        private int _writeCount;
        private int _invalidateCount;
        public int WriteCount => Volatile.Read(ref _writeCount);
        public int InvalidateCount => Volatile.Read(ref _invalidateCount);

        public volatile bool FailCommitRebuilt;
        public int RebuiltAttempts;
        public int SlotReads;
        public MultiProjectionStateRecord? AheadRecord;
        public ConcurrentQueue<CheckpointExpectation> Expectations { get; } = new();
        private SaveGate? _nextSave;
        public volatile bool RejectOtherSaves;
        internal sealed class SaveGate
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int ReadsToSkip { get; set; }
        }
        public SaveGate ParkNextSave()
        {
            // Park the retained post-build ordering check, after the new pre-build check has passed.
            var gate = new SaveGate { ReadsToSkip = 1 };
            Interlocked.Exchange(ref _nextSave, gate);
            return gate;
        }
        public async Task<MultiProjectionStateRecord?> GetLatestForVersionAsync(string p, string v, CancellationToken ct = default)
        {
            if (AheadRecord is { } ahead) return ahead;
            var gate = Interlocked.Exchange(ref _nextSave, null);
            if (gate is not null)
            {
                if (gate.ReadsToSkip-- > 0)
                {
                    Interlocked.Exchange(ref _nextSave, gate);
                    return await _inner.GetLatestForVersionAsync(p, v, ct);
                }
                var captured = await _inner.GetLatestForVersionAsync(p, v, ct);
                // Prevent later clean persists (including deactivation) from repairing the marker under test.
                RejectOtherSaves = true;
                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                return captured;
            }
            if (RejectOtherSaves)
                throw new InvalidOperationException("injected: prevent subsequent marker repair");
            return await _inner.GetLatestForVersionAsync(p, v, ct);
        }
        public Task<MultiProjectionStateRecord?> GetLatestAnyVersionAsync(string p, CancellationToken ct = default) => _inner.GetLatestAnyVersionAsync(p, ct);
        public Task<bool> UpsertAsync(MultiProjectionStateRecord r, int off = 1_000_000, CancellationToken ct = default) { Interlocked.Increment(ref _writeCount); return _inner.UpsertAsync(r, off, ct); }
        public Task<IReadOnlyList<ProjectorStateInfo>> ListAllAsync(CancellationToken ct = default) => _inner.ListAllAsync(ct);
        public Task<bool> DeleteAsync(string p, string v, CancellationToken ct = default) => _inner.DeleteAsync(p, v, ct);
        public Task<int> DeleteAllAsync(string? p = null, CancellationToken ct = default) => _inner.DeleteAllAsync(p, ct);
        public Task<Stream> OpenStateDataReadStreamAsync(MultiProjectionStateRecord r, CancellationToken ct = default) => _inner.OpenStateDataReadStreamAsync(r, ct);
        public Task<bool> UpsertFromStreamAsync(MultiProjectionStateWriteRequest req, Stream s, int off, CancellationToken ct = default) { Interlocked.Increment(ref _writeCount); return _inner.UpsertFromStreamAsync(req, s, off, ct); }

        public CheckpointStoreCapabilityDescriptor DescribeCheckpointCapability() => Env.Store == "legacy" ? CheckpointStoreCapabilityDescriptor.None("legacy") : _inner.DescribeCheckpointCapability();
        public Task<CheckpointSlot> ReadCheckpointSlotAsync(string p, string v, CancellationToken ct = default)
        {
            Interlocked.Increment(ref SlotReads);
            return _inner.ReadCheckpointSlotAsync(p, v, ct);
        }
        public Task<CheckpointCasOutcome> ConditionalUpsertAsync(MultiProjectionStateWriteRequest req, Stream s, CheckpointExpectation e, int off, CancellationToken ct = default) { Expectations.Enqueue(e); Interlocked.Increment(ref _writeCount); return _inner.ConditionalUpsertAsync(req, s, e, off, ct); }
        public async Task<CheckpointCasOutcome> InvalidateWithTombstoneAsync(string p, string v, CheckpointExpectation e, CancellationToken ct = default)
        {
            if (Invalidation == "doubt") return CheckpointCasOutcome.Doubt(CheckpointInDoubtReason.VerificationUnavailable);
            if (Invalidation == "active") return CheckpointCasOutcome.Rejected(await _inner.ReadCheckpointSlotAsync(p, v, ct));
            if (Invalidation == "throw") throw new InvalidOperationException("injected invalidation failure");
            var outcome = await _inner.InvalidateWithTombstoneAsync(p, v, e, ct);
            if (outcome.Status == CheckpointCasStatus.Committed) Interlocked.Increment(ref _invalidateCount);
            return outcome;
        }
        public Task<CheckpointCasOutcome> CommitRebuiltAsync(MultiProjectionStateWriteRequest req, Stream s, CheckpointExpectation e, int off, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _writeCount);
            Interlocked.Increment(ref RebuiltAttempts);
            if (FailCommitRebuilt) return Task.FromResult(CheckpointCasOutcome.ProviderFailed(new InvalidOperationException("injected: rebuilt commit failure")));
            return _inner.CommitRebuiltAsync(req, s, e, off, ct);
        }
    }

    internal static class Env
    {
        public static string Store = "cas";
        public static int Fallback;
        public static ObligationLogger Log { get; private set; } = new();
        public static bool Streaming { get; set; }
        public static int WaitMs { get; set; }
        public static int PersistIntervalSeconds { get; set; } = 3600;
        public static int CatchUpBatchSize { get; set; } = 1000;
        public static bool SkipUnchanged { get; set; } = true;
        public static DcbDomainTypes Domain { get; private set; } = BuildDomain();
        public static InMemoryEventStore EventStore { get; private set; } = new(Domain.EventTypes);
        public static CountingEventStore Counting { get; private set; } = new(EventStore);
        public static CountingStateStore StateStore { get; private set; } = new();

        public static void Reset()
        {
            Log = new ObligationLogger();
            SkipUnchanged = true;
            Domain = BuildDomain();
            EventStore = new InMemoryEventStore(Domain.EventTypes);
            StateStore = new CountingStateStore();
            Counting = new CountingEventStore(EventStore);
        }

        private static DcbDomainTypes BuildDomain()
        {
            var eventTypes = new SimpleEventTypes();
            eventTypes.RegisterEventType<Counted>("Counted");
            var mp = new SimpleMultiProjectorTypes();
            mp.RegisterProjector<CountProjector>();
            var q = new SimpleQueryTypes();
            return new DcbDomainTypes(eventTypes, new SimpleTagTypes(), new SimpleTagProjectorTypes(),
                new SimpleTagStatePayloadTypes(), mp, q, new JsonSerializerOptions());
        }
    }

    internal sealed class ObligationLogger : ILoggerProvider, ILogger<MultiProjectionGrain>
    {
        public ConcurrentQueue<(LogLevel, int)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Dispose() { }
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((level, eventId.Id));
    }

    private class Configurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder.ConfigureLogging(logging => logging.AddProvider(Env.Log))
                .ConfigureServices(services =>
                {
                    services.AddSingleton<DcbDomainTypes>(Env.Domain);
                    services.AddSingleton<IEventStore>(Env.Counting);
                    services.AddSingleton<IMultiProjectionStateStore>(Env.StateStore);
                    services.AddSingleton<IEventSubscriptionResolver>(
                        new DefaultOrleansEventSubscriptionResolver("EventStreamProvider", "AllEvents", Guid.Empty));
                    services.AddSingleton<IBlobStorageSnapshotAccessor, MockBlobStorageSnapshotAccessor>();
                    services.AddTransient<IMultiProjectionEventStatistics, NoOpMultiProjectionEventStatistics>();
                    services.AddTransient(_ => new GeneralMultiProjectionActorOptions { FallbackCheckIntervalSeconds = Env.Fallback, SafeWindowMs = 3000, FirstQueryCatchUpMaxWaitMs = Env.WaitMs, CatchUpBatchSize = Env.CatchUpBatchSize, HotCatchUpPersistMaxFetchedEvents = Env.CatchUpBatchSize, UseStreamingSnapshotIO = Env.Streaming, SkipPersistWhenSafeCheckpointUnchanged = Env.SkipUnchanged, PersistIntervalSeconds = Env.PersistIntervalSeconds });
                    services.AddSekibanDcbNativeRuntime();
                    services.AddGrainStorage("OrleansStorage", (sp, name) => new MarkerGrainStorage());
                })
                .AddMemoryGrainStorageAsDefault()
                .AddMemoryGrainStorage("PubSubStore")
                .AddMemoryStreams("EventStreamProvider")
                .AddMemoryGrainStorage("EventStreamProvider");
        }
    }
}
