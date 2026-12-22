using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Storage;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Orleans.Serialization;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Testing;
using Sekiban.Dcb.TestSupport;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    private sealed class ConcurrentWriter
    {
        public readonly RecordingPersistentState<MultiProjectionGrainState> Provider = new();
        public int Reads;
        public bool FailRead;
        public readonly InconsistentStateException Conflict = new("concurrent writer");

        public void Stage(Action<MultiProjectionGrainState> change, int conflicts = 1)
        {
            var durable = Provider.State.Clone();
            Provider.ReadProvider = () =>
            {
                Reads++;
                if (FailRead) throw new IOException("read failed");
                Provider.State = durable.Clone();
                return Task.CompletedTask;
            };
            Task Race()
            {
                if (conflicts == 1) change(durable);
                if (--conflicts > 0) Provider.NextWrite = Race;
                throw Conflict;
            }
            Provider.NextWrite = Race;
        }
    }

    private static DeactivationOnlyRuntime ObserveRuntime(MultiProjectionGrain grain)
    {
        AttachDeactivationRuntime(grain);
        return Assert.IsAssignableFrom<DeactivationOnlyRuntime>(
            typeof(Grain).GetField("<Runtime>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(grain));
    }

    [Fact]
    public async Task Conflict_failed_refresh_preserves_exception_and_refreshes_before_guard()
    {
        var peer = new ConcurrentWriter { FailRead = true };
        var store = new CoordinatedGrainStateStore(peer.Provider, () => false);
        peer.Stage(s => s.EventsProcessed = 7);
        Assert.Same(peer.Conflict, await Assert.ThrowsAsync<InconsistentStateException>(() =>
            store.ExecuteWriteAsync(GrainStateWriteKind.MetadataMaintenance, s => s.EventsProcessed = 1)));
        peer.FailRead = false;
        Assert.Equal(GrainStateWriteOutcome.Committed, await store.ExecuteGuardedWriteAsync(
            GrainStateWriteKind.MetadataMaintenance, s => s.EventsProcessed == 7, s => s.EventsProcessed++));
        Assert.Equal(8, store.Committed.EventsProcessed);
        Assert.Equal(2, peer.Reads);
    }

    [Fact]
    public async Task Conflict_read_waits_for_guarded_write_to_publish()
    {
        var peer = new ConcurrentWriter();
        var store = new CoordinatedGrainStateStore(peer.Provider, () => false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Provider.NextWrite = () => release.Task;
        var write = store.ExecuteGuardedWriteAsync(GrainStateWriteKind.OperatorReset, _ => true, s => s.EventsProcessed++);
        var read = store.ReadStateAsync();
        Assert.False(read.IsCompleted);
        Assert.Equal(0, store.Committed.EventsProcessed);
        release.SetResult();
        await Task.WhenAll(write, read);
        Assert.Equal(1, store.Committed.EventsProcessed);
    }

    [Fact]
    public async Task Conflict_queued_write_accepts_own_checkpoint_committed_before_gate_entry()
    {
        var peer = new ConcurrentWriter();
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), persistentState: peer.Provider);
        var runtime = ObserveRuntime(grain);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Provider.NextWrite = () => release.Task;
        Task<bool> Checkpoint(long count) => (Task<bool>)InvokePrivateTaskAsync(grain,
            "WriteOrleansStateWithRetryAsync", [GetPrivateField<object>(grain, "_host"), (Action<MultiProjectionGrainState>)(s => s.EventsProcessed = count)]);

        var first = Checkpoint(1);
        var queued = Checkpoint(2);
        Assert.False(queued.IsCompleted);
        release.SetResult();
        Assert.True(await first);
        Assert.True(await queued);
        Assert.Equal(2, peer.Provider.State.EventsProcessed);
        Assert.Equal(2, peer.Provider.State.CheckpointRevision);
        Assert.DoesNotContain("deactivate", runtime.Calls);
    }

    [Theory]
    [InlineData(1, "first-fault")]
    [InlineData(3, "first-fault")]
    [InlineData(1, "metadata")]
    [InlineData(3, "metadata")]
    [InlineData(1, "marker")]
    [InlineData(1, "new-marker")]
    [InlineData(1, "completed")]
    [InlineData(3, "completed")]
    [InlineData(1, "revision")]
    [InlineData(3, "revision")]
    [InlineData(1, "fault")]
    [InlineData(1, "both")]
    [InlineData(3, "both")]
    public async Task Conflict_marker_respects_peer_state_across_query_reentry(int conflicts, string change)
    {
        var peer = new ConcurrentWriter();
        var host = new ProductionCatchUpProjectionHost { RebuildRequired = true };
        var snapshots = new InMemoryMultiProjectionStateStore();
        using var payload = new MemoryStream([1]);
        await snapshots.UpsertFromStreamAsync(new MultiProjectionStateWriteRequest(
            "production-catch-up", "v1", "payload", "old", 1, false, null, null, 1, 1, "",
            DateTime.UtcNow, DateTime.UtcNow, "test", null), payload, 1000);
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), host, persistentState: peer.Provider,
            checkpointStore: snapshots);
        var runtime = ObserveRuntime(grain);
        peer.Stage(s =>
        {
            if (change == "metadata") s.LastPersistTime = DateTime.UtcNow;
            if (change is "revision" or "new-marker") s.CheckpointRevision++;
            if (change == "completed") s.LastSortableUniqueId = "newer";
            if (change is "marker" or "both" or "new-marker")
            {
                s.RebuildRequired = true;
                s.RebuildOffendingEventId = "peer";
                s.RebuildOffendingPosition = "peer-position";
            }
            if (change == "first-fault")
            {
                s.ProjectorVersion = "v1";
                s.CheckpointRevision++;
                SetPeerFault(s);
            }
            if (change is "fault" or "both") SetPeerFault(s);
        }, conflicts);
        Task<Exception?> QueryGate() => (Task<Exception?>)InvokePrivateTaskAsync(grain, "ResolveRebuildBeforeQueryAsync");
        if (conflicts == 3)
        {
            Assert.NotNull(await QueryGate());
            Assert.Equal(["pin"], runtime.Calls);
            Assert.Equal(3, peer.Provider.WriteCalls);
        }
        var failure = await QueryGate();
        Assert.Equal(conflicts, peer.Reads);
        var slot = await snapshots.ReadCheckpointSlotAsync("production-catch-up", "v1");
        Assert.Equal(change is "metadata" or "marker", slot.IsTombstoned);
        if (change is "metadata" or "marker")
        {
            Assert.Null(failure);
            Assert.NotSame(host, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            Assert.True(peer.Provider.State.RebuildRequired);
            Assert.Equal(1, peer.Provider.State.CheckpointRevision);
            Assert.Null(typeof(MultiProjectionGrain).GetField("_lastError", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(grain));
            Assert.DoesNotContain("deactivate", runtime.Calls);
            if (change == "marker") Assert.Equal("peer", peer.Provider.State.RebuildOffendingEventId);
            Assert.Equal(conflicts + (change == "marker" ? 1 : 2), peer.Provider.WriteCalls);
            return;
        }
        Assert.NotNull(failure);
        Assert.Same(host, GetPrivateField<IProjectionActorHost>(grain, "_host"));
        Assert.Equal(conflicts, peer.Provider.WriteCalls);
        if (change is "revision" or "new-marker" or "completed")
            Assert.Equal(["release", "deactivate"], runtime.Calls.TakeLast(2));
        else
            Assert.Equal("peer fault", Assert.IsType<SekibanProjectionFaultException>(failure).Fault.Message);
    }

    [Fact]
    public async Task Conflict_pinned_marker_recovers_on_public_query_and_replays_without_restart()
    {
        var peer = new ConcurrentWriter();
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var events = CreateNativeRebuildEvents();
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var grain = CreateGrain(new CursorAwareProductionCatchUpEventStore(events),
            new ProductionCatchUpProjectionHost { RebuildRequired = true },
            persistentState: peer.Provider, actorOptions: options, hostFactory: factory,
            checkpointStore: new InMemoryMultiProjectionStateStore());
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_mergedActorOptions", options);
        SetPrivateField(grain, "_subscriptionResolver", new InProcessSubscriptionResolver());
        SetPrivateField(grain, "_testCatchUpTimer", (Func<IDisposable>)(() => new ManuallyTickedCatchUpTimer(grain)));
        var runtime = ObserveRuntime(grain);
        peer.Stage(s => s.LastPersistTime = DateTime.UtcNow, 3);
        Assert.False((await grain.GetStateAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Contains("pin", runtime.Calls);
        var answer = await grain.GetStateAsync(false);
        Assert.Equal(2, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(answer.Payload).Count);
        Assert.Equal(3, peer.Reads);
        Assert.DoesNotContain("deactivate", runtime.Calls);
        Assert.False(peer.Provider.State.RebuildRequired);
        Assert.True(peer.Provider.State.CheckpointRevision >= 2);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("maintenance")]
    [InlineData("marker")]
    public async Task Conflict_new_checkpoint_survives_and_is_served_by_next_activation(string kind)
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var events = CreateNativeRebuildEvents();
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var snapshots = new InMemoryMultiProjectionStateStore();
        var storage = new RecordingPersistentState<MultiProjectionGrainState>();
        MultiProjectionGrain Create(IProjectionActorHost host, RecordingPersistentState<MultiProjectionGrainState> provider)
        {
            var instance = CreateGrain(new CursorAwareProductionCatchUpEventStore(events), host, actorOptions: options,
                persistentState: provider, checkpointStore: snapshots, hostFactory: factory);
            SetPrivateField(instance, "_projectorName", name);
            SetPrivateField(instance, "_grainKey", name);
            SetPrivateField(instance, "_mergedActorOptions", options);
            SetPrivateField(instance, "_subscriptionResolver", new InProcessSubscriptionResolver());
            return instance;
        }
        var staleHost = new ProductionCatchUpProjectionHost { RebuildRequired = kind == "marker" };
        var stale = Create(staleHost, storage);
        var runtime = ObserveRuntime(stale);
        if (kind == "reset") SetPrivateField(stale, "_staleCheckpointHost", staleHost);
        var durable = new RecordingPersistentState<MultiProjectionGrainState>();
        var winnerHost = factory.Create(name, options);
        var winner = Create(winnerHost, durable);
        await winnerHost.AddSerializableEventsAsync(events);
        SetPrivateField(winner, "_hostIsPristine", false);
        SetPrivateField(winner, "_eventsProcessed", 2L);
        storage.NextWrite = async () =>
        {
            Assert.True(await winner.PersistStateAsync());
            throw new InconsistentStateException("checkpoint won");
        };
        storage.ReadProvider = () =>
        {
            storage.State = durable.State.Clone();
            return Task.CompletedTask;
        };
        if (kind == "maintenance")
            Assert.False(await (Task<bool>)InvokePrivateTaskAsync(stale, "RetireIntegrityWatermarkAsync",
                [name, "restore failed", CancellationToken.None]));
        else
            Assert.NotNull(await (Task<Exception?>)InvokePrivateTaskAsync(stale, "ResolveRebuildBeforeQueryAsync"));
        Assert.Equal(["release", "deactivate"], runtime.Calls);
        Assert.Equal(1, storage.WriteCalls);
        Assert.Equal(2, storage.State.LastGoodSafeVersion);
        Assert.Equal(events[^1].SortableUniqueIdValue, storage.State.LastSortableUniqueId);
        Assert.False(storage.State.RebuildRequired);

        var next = Create(factory.Create(name, options), storage);
        SetPrivateField(next, "_host", null);
        SetPrivateField(next, "_restoreRetirementFailed", true); // suppress the background poll
        await next.OnActivateAsync(CancellationToken.None);
        SetPrivateField(next, "_restoreRetirementFailed", false);
        SetActiveCatchUp(next, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        SetPrivateField(next, "_catchUpTimer", new NoOpDisposable());
        var answer = await next.GetStateAsync(false);
        Assert.Equal(2, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(answer.Payload).Count);
    }

    private static void SetPeerFault(MultiProjectionGrainState s)
    {
        s.FaultEventId = Guid.NewGuid().ToString();
        s.FaultMessage = "peer fault";
        s.FaultPosition = "peer";
    }

    [Theory]
    [InlineData("etag")]
    [InlineData("fault")]
    [InlineData("reset")]
    public async Task Conflict_descriptor_retry_keeps_peer_fault_or_reset(string change)
    {
        var peer = new ConcurrentWriter();
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), persistentState: peer.Provider);
        var runtime = ObserveRuntime(grain);
        SetPrivateField(grain, "_faultPersistFailed", true);
        SetPrivateField(grain, "_projectionFault", new ProjectionFaultDescriptor(Guid.NewGuid(), "event",
            "production-catch-up", "position", "original", 1));
        peer.Stage(s =>
        {
            if (change == "fault") SetPeerFault(s);
            if (change == "reset") s.CheckpointRevision++;
        });
        await InvokePrivateTaskAsync(grain, "RetryFaultPersistAsync");
        Assert.Equal(change == "etag" ? 2 : 1, peer.Provider.WriteCalls);
        Assert.Equal(change switch { "etag" => "original", "fault" => "peer fault", _ => null },
            peer.Provider.State.FaultMessage);
        Assert.Equal(change == "fault" ? 0 : 1, peer.Provider.State.CheckpointRevision);
        if (change == "reset") Assert.Contains("deactivate", runtime.Calls);
    }

    [Theory]
    [InlineData("etag")]
    [InlineData("fault")]
    [InlineData("revision")]
    public async Task Conflict_guarded_reset_invalidates_once_and_never_erases_peer_changes(string change)
    {
        var peer = new ConcurrentWriter();
        var external = new CheckpointNonCapableFailClosedTests.NonCapableStore();
        var id = Guid.NewGuid().ToString();
        const string name = "production-catch-up";
        peer.Provider.State = new() { ProjectorName = name, FaultEventId = id, FaultPosition = "position" };
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), persistentState: peer.Provider,
            checkpointStore: external);
        var runtime = ObserveRuntime(grain);
        peer.Stage(s =>
        {
            if (change == "fault") SetPeerFault(s);
            if (change == "revision") s.CheckpointRevision++;
        });
        var race = peer.Provider.NextWrite!;
        peer.Provider.NextWrite = async () =>
        {
            using var payload = new MemoryStream([1]);
            await external.UpsertFromStreamAsync(new MultiProjectionStateWriteRequest(name, "v1", "payload", "next", 1,
                false, null, null, 1, 1, "", DateTime.UtcNow, DateTime.UtcNow, "test", null), payload, 1000);
            await race();
        };
        var result = await grain.ResetProjectionFaultAsync(new ResetProjectionFaultRequest(name, id, "position"))
            .AsResultBoxAsync();
        Assert.Equal(change == "etag", result.IsSuccess);
        Assert.NotNull(await external.GetLatestForVersionAsync(name, "v1"));
        if (change == "etag")
        {
            Assert.Null(peer.Provider.State.FaultEventId);
            Assert.Equal(1, peer.Provider.State.CheckpointRevision);
        }
        else
        {
            Assert.Equal(1, peer.Provider.WriteCalls);
            Assert.Contains("deactivate", runtime.Calls);
            Assert.NotNull(peer.Provider.State.FaultEventId);
        }
    }

    [Theory]
    [InlineData(false, "prior")]
    [InlineData(true, "prior")]
    [InlineData(false, "checkpoint")]
    [InlineData(true, "checkpoint")]
    [InlineData(false, "marker")]
    [InlineData(true, "marker")]
    [InlineData(false, "revision")]
    [InlineData(false, "exhaust")]
    public async Task Conflict_completion_preserves_replay_and_checkpoint(bool streaming, string change)
    {
        var peer = new ConcurrentWriter();
        var store = new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true, FailInitialStateRead = false, SafeVersion = 43,
            SafePosition = store.Events[0].SortableUniqueIdValue
        };
        var manager = streaming ? new TempFileSnapshotManager(new SnapshotTempFileOptions
        {
            TempDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        }, NullLogger<TempFileSnapshotManager>.Instance) : null;
        var grain = CreateGrain(store, host, persistentState: peer.Provider, tempFileSnapshotManager: manager,
            actorOptions: new GeneralMultiProjectionActorOptions
            {
                PersistIntervalSeconds = 0, SkipPersistWhenSafeCheckpointUnchanged = false,
                UseStreamingSnapshotIO = streaming
            });
        var runtime = ObserveRuntime(grain);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(new SortableUniqueId(host.SafePosition),
            CatchUpStartPositionSource.RestoredCheckpoint), hadNewEvents: true);
        peer.Stage(s =>
        {
            if (change == "marker") s.RebuildRequired = true;
            if (change == "revision") s.CheckpointRevision++;
            if (change is "checkpoint" or "prior")
            {
                s.LastSortableUniqueId = "newer";
                s.LastGoodSafeVersion = 42;
            }
        }, change == "exhaust" ? 3 : 1);
        if (change == "prior")
            await Assert.ThrowsAsync<InconsistentStateException>(() =>
                GetPrivateField<CoordinatedGrainStateStore>(grain, "_stateStore").ExecuteWriteAsync(
                    GrainStateWriteKind.MetadataMaintenance, s => s.LastPersistTime = DateTime.UtcNow));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InvokePrivateTaskAsync(grain, "CompleteCatchUp"));
        Assert.Empty(host.AddCalls);
        var progress = GetPrivateField<object>(grain, "_catchUpProgress");
        Assert.Equal(true, progress.GetType().GetProperty("HadNewEvents")!.GetValue(progress));
        Assert.Equal(change == "exhaust" ? 3 : 1, peer.Provider.WriteCalls);
        Assert.Equal(peer.Provider.WriteCalls, peer.Reads);
        if (change != "exhaust") Assert.Contains("deactivate", runtime.Calls);
        if (change == "marker") Assert.True(peer.Provider.State.RebuildRequired);
        if (change is "checkpoint" or "prior")
        {
            Assert.Equal("newer", peer.Provider.State.LastSortableUniqueId);
            Assert.Equal(42, peer.Provider.State.LastGoodSafeVersion);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflict_prior_metadata_refresh_cannot_authorize_stale_reset_or_marker(bool marker)
    {
        var peer = new ConcurrentWriter();
        var host = new ProductionCatchUpProjectionHost { RebuildRequired = marker };
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), host, persistentState: peer.Provider);
        var runtime = ObserveRuntime(grain);
        if (!marker) SetPrivateField(grain, "_staleCheckpointHost", host);
        peer.Stage(s => s.CheckpointRevision++);
        var store = GetPrivateField<CoordinatedGrainStateStore>(grain, "_stateStore");
        await Assert.ThrowsAsync<InconsistentStateException>(() => store.ExecuteWriteAsync(
            GrainStateWriteKind.MetadataMaintenance, s => s.LastPersistTime = DateTime.UtcNow));
        await InvokePrivateTaskAsync(grain, "ResolveRebuildBeforeQueryAsync");
        Assert.Equal(1, peer.Provider.WriteCalls);
        Assert.Equal(["release", "deactivate"], runtime.Calls);
        Assert.Same(host, GetPrivateField<IProjectionActorHost>(grain, "_host"));
    }
}
