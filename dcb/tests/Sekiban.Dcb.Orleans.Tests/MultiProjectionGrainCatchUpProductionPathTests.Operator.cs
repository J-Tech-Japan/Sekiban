using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.Tags;
using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Storage;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    private sealed class SeedableRebuildStore(List<SerializableEvent> history) : ParkedRebuildStore(history)
    {
        public override Task<(IReadOnlyList<SerializableEvent> Events, IReadOnlyList<TagWriteResult> TagWrites)>
            WriteSerializableEventsAsync(IEnumerable<SerializableEvent> events)
        {
            var added = events.ToArray();
            history.AddRange(added);
            history.Sort((a, b) => string.CompareOrdinal(a.SortableUniqueIdValue, b.SortableUniqueIdValue));
            return Task.FromResult<(IReadOnlyList<SerializableEvent>, IReadOnlyList<TagWriteResult>)>((added, []));
        }
    }

    [Fact]
    public async Task Operator_without_external_store_replays_promoted_gap_and_clears_marker()
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var host = factory.Create(name, options);
        var events = CreateNativeRebuildEvents();
        var store = new SeedableRebuildStore([events[1]]);
        await host.AddSerializableEventsAsync([events[1]]);
        host.ForcePromoteAllBufferedEvents();
        var grain = CreateGrain(store, host, actorOptions: options, hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_eventsProcessed", 1L);
        SetPrivateField(grain, "_hostIsPristine", false);
        SetPrivateField(grain, "_mergedActorOptions", options);
        ObserveRuntime(grain);
        var timer = new ManuallyTickedCatchUpTimer(grain);
        grain._testCatchUpTimer = () => timer;
        Assert.True(await grain.PersistStateAsync());
        Assert.Equal(events[1].SortableUniqueIdValue, store.PersistentState.State.LastSortableUniqueId);
        await grain.SeedEventsAsync([events[0]]);
        await grain.RebuildFromEventsAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Same(timer, GetPrivateField<object>(grain, "_catchUpTimer"));
        var tick = timer.TickAsync();
        await store.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(store.PersistentState.State.RebuildRequired);
        store.ReleaseRead.SetResult();
        await tick;
        for (var i = 0; i < 12 && !timer.IsDisposed; i++) await timer.TickAsync();
        Assert.True(timer.IsDisposed);
        Assert.False(store.PersistentState.State.RebuildRequired);
        Assert.Equal(2, store.PersistentState.State.EventsProcessed);
        var rebuilt = GetPrivateField<IProjectionActorHost>(grain, "_host");
        Assert.Equal(2, Assert.IsType<ForceFullResumeClusterTests.CountProjector>((await rebuilt.GetStateAsync()).Payload).Count);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("absent")]
    [InlineData("retained")]
    [InlineData("throw")]
    public async Task Operator_legacy_coordinator_fences_only_confirmed_deletes(string scenario)
    {
        var store = new CheckpointNonCapableFailClosedTests.NonCapableStore();
        if (scenario != "absent")
            await store.UpsertFromStreamAsync(new MultiProjectionStateWriteRequest("p", "v", "type", "pos", 1,
                false, null, null, 1, 1, "safe", DateTime.UtcNow, DateTime.UtcNow, "test", null),
                new MemoryStream([1]), 100);
        if (scenario == "retained") store.DeleteOverride = () => Task.FromResult(false);
        if (scenario == "throw") store.DeleteOverride = () => Task.FromException<bool>(new IOException());
        var fences = 0;
        var type = typeof(IMultiProjectionStateStore).Assembly.GetType(
            "Sekiban.Dcb.Storage.Checkpoints.CheckpointMutationCoordinator", true)!;
        var coordinator = Activator.CreateInstance(type, store, (Action)(() => fences++));
        Task Delete() => (Task)type.GetMethod("InvalidateAsync")!.Invoke(coordinator, ["p", "v", CancellationToken.None])!;
        if (scenario is "throw" or "retained")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Delete);
            Assert.Equal(0, fences);
            Assert.NotNull(await store.GetLatestForVersionAsync("p", "v"));
        }
        else
        {
            await Delete();
            Assert.Equal(1, fences);
            Assert.Null(await store.GetLatestForVersionAsync("p", "v"));
        }
    }

    [Theory]
    [InlineData("_restoreRetirementFailed")]
    [InlineData("_reloadInProgress")]
    [InlineData("_isDeactivating")]
    [InlineData("_stateSuperseded")]
    public async Task Operator_unavailable_refuses_without_writing(string flag)
    {
        var store = new ProductionCatchUpEventStore([]);
        var grain = CreateGrain(store);
        SetPrivateField(grain, flag, true);
        await Assert.ThrowsAsync<InvalidOperationException>(grain.RebuildFromEventsAsync);
        Assert.Equal(0, store.PersistentState.WriteCalls);
    }

    [Fact]
    public async Task Operator_refuses_grain_only_G20_fault_when_descriptor_write_failed()
    {
        var host = new ProductionCatchUpProjectionHost { RebuildRequired = true };
        var store = new ProductionCatchUpEventStore([]);
        var grain = CreateGrain(store, host, checkpointStore: new CheckpointNonCapableFailClosedTests.NonCapableStore());
        ObserveRuntime(grain);
        store.PersistentState.FailNextFaultWrite = true;
        await InvokePrivateTaskAsync(grain, "TriggerDurableFullRebuildAsync", ["stream"]);
        Assert.Equal(1, store.PersistentState.FailedFaultWrites);
        Assert.Null(host.CurrentFault);
        Assert.Null(store.PersistentState.State.FaultEventId);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(grain.RebuildFromEventsAsync);
        Assert.Contains(nameof(grain.ResetProjectionFaultAsync), error.Message);
        Assert.Equal(1, store.PersistentState.WriteCalls);
    }

    [Fact]
    public async Task Operator_marker_conflict_adopting_peer_fault_is_not_success()
    {
        var peer = new ConcurrentWriter();
        var grain = CreateGrain(new ProductionCatchUpEventStore([]), persistentState: peer.Provider);
        peer.Stage(SetPeerFault);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(grain.RebuildFromEventsAsync);
        Assert.Contains(nameof(grain.ResetProjectionFaultAsync), error.Message);
        Assert.Equal("peer fault", peer.Provider.State.FaultMessage);
        Assert.False(peer.Provider.State.RebuildRequired);
    }

    [Fact]
    public async Task Operator_marker_failure_leaves_live_host_and_snapshot_alone()
    {
        var writer = new FenceWriter();
        Assert.True(await writer.Save());
        var active = await writer.Read();
        var host = GetPrivateField<object>(writer.Grain, "_host");
        var store = GetPrivateField<ProductionCatchUpEventStore>(writer.Grain, "_eventStore");
        store.PersistentState.NextWrite = () => throw new IOException();
        await Assert.ThrowsAsync<IOException>(writer.Grain.RebuildFromEventsAsync);
        Assert.Same(host, GetPrivateField<object>(writer.Grain, "_host"));
        Assert.Null(GetPrivateFieldValue(writer.Grain, "_staleCheckpointHost"));
        Assert.False(store.PersistentState.State.RebuildRequired);
        Assert.Equal(active, await writer.Read());
        writer.AssertLive();
    }

    [Fact]
    public async Task Operator_writer_queued_behind_marker_cannot_clear_it_on_failed_invalidation()
    {
        var writer = new FenceWriter();
        Assert.True(await writer.Save());
        var grain = writer.Grain;
        var state = GetPrivateField<ProductionCatchUpEventStore>(grain, "_eventStore").PersistentState;
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.NextWrite = () => pause.Task;
        writer.Store.BeforeInvalidate = () => throw new IOException();
        var rebuild = grain.RebuildFromEventsAsync();
        Assert.False(rebuild.IsCompleted);
        var queued = InvokePrivateTaskAsync(grain, "PersistStateCoreAsync", [false]);
        Assert.False(queued.IsCompleted);
        Assert.Equal(2, writer.Store.Attempts.Count);
        pause.SetResult();
        await Assert.ThrowsAsync<IOException>(() => rebuild);
        await queued.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(state.State.RebuildRequired);
        Assert.Equal(1, state.WriteCalls);
        Assert.Equal(0, state.State.CheckpointRevision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Operator_mid_transition_fault_survives_until_token_reset(bool marker)
    {
        var writer = new FenceWriter();
        Assert.True(await writer.Save());
        var grain = writer.Grain;
        var host = GetPrivateField<ProductionCatchUpProjectionHost>(grain, "_host");
        var state = GetPrivateField<ProductionCatchUpEventStore>(grain, "_eventStore").PersistentState;
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (marker) state.NextWrite = () => pause.Task;
        else writer.Store.BeforeInvalidate = () => pause.Task;
        var rebuild = grain.RebuildFromEventsAsync();
        Assert.False(rebuild.IsCompleted);
        var fault = new ProjectionFaultDescriptor(Guid.NewGuid(), "event", "production-catch-up", "pos", "fault", DateTime.UtcNow.Ticks);
        host.RestoreFault(fault);
        var descriptor = InvokePrivateTaskAsync(grain, "CaptureAndPersistProjectionFaultIfAnyAsync");
        pause.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => rebuild);
        await descriptor;
        Assert.Same(host, GetPrivateField<object>(grain, "_host"));
        Assert.Equal(fault.EventId.ToString(), state.State.FaultEventId);
        var writes = state.WriteCalls;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(grain.RebuildFromEventsAsync);
        Assert.Contains(nameof(grain.ResetProjectionFaultAsync), error.Message);
        Assert.Equal(writes, state.WriteCalls);
        Assert.True(await grain.ResetProjectionFaultAsync(new(fault.ProjectorName, fault.EventId.ToString(), fault.Position)));
        Assert.Null(state.State.FaultEventId);
        Assert.NotSame(host, GetPrivateField<object>(grain, "_host"));
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("stream")]
    [InlineData("fallback")]
    public async Task Operator_discards_interleaved_work_without_waiting_for_read(string source)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var head = new ParkedHeadStore();
        var store = source == "fallback" ? head : new ProductionCatchUpEventStore([1, 0], entered, resume);
        var original = new ProductionCatchUpProjectionHost { AllowApply = true, ApplyPause = resume.Task };
        var replacement = new ProductionCatchUpProjectionHost { AllowApply = true };
        var grain = CreateGrain(store, original, processedEvents: [], hostFactory: new ProductionCatchUpProjectionHostFactory(replacement));
        ObserveRuntime(grain);
        SetPrivateField(grain, "_testCatchUpTimer", (Func<IDisposable>)(() => new NoOpDisposable()));
        var pending = source switch
        {
            "refresh" => grain.RefreshAsync(),
            "stream" => FlushAsync(),
            _ => TickAsync(grain)
        };
        if (source == "refresh") await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(pending.IsCompleted);
        await grain.RebuildFromEventsAsync().WaitAsync(TimeSpan.FromSeconds(20));
        resume.SetResult();
        head.Head.SetResult("later");
        await pending.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Empty(replacement.AppliedEventIds);
        Assert.Equal(0, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.True(store.PersistentState.State.RebuildRequired);
        Assert.Equal(2, store.PersistentState.WriteCalls);

        async Task FlushAsync()
        {
            SetPrivateField(grain, "_immediateFlushTimer", new NoOpDisposable());
            await grain.EnqueueStreamEventsAsync(store.Events);
            await InvokePrivateTaskAsync(grain, "FlushEventBufferAsync", [false, false]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Operator_fallback_clamps_once_before_jitter(bool local)
    {
        var options = new GeneralMultiProjectionActorOptions();
        if (local) options.ProjectorPersistenceOverrides["p"] = new() { FallbackCheckIntervalSeconds = int.MaxValue };
        else options.FallbackCheckIntervalSeconds = int.MaxValue;
        var logger = new DurableRebuildMarkerPersistTests.ObligationLogger();
        var grain = CreateGrain(new ProductionCatchUpEventStore([]), actorOptions: options, logger: logger);
        for (var i = 0; i < 2; i++) InvokePrivate(grain, "ApplyPersistPolicySettings", ["p"]);
        var seconds = GetPrivateField<int>(grain, "_fallbackCheckIntervalSeconds");
        Assert.Equal(2_863_311, seconds);
        Assert.Single(logger.Entries, e => e.Item1 == LogLevel.Warning);
        var schedule = MultiProjectionGrain.FallbackSchedule(seconds, Math.BitDecrement(1d))!.Value;
        Assert.True(schedule.DueTime.TotalMilliseconds <= 0xFFFFFFFE);
        Assert.Equal(seconds, schedule.Period.TotalSeconds);
    }
}
