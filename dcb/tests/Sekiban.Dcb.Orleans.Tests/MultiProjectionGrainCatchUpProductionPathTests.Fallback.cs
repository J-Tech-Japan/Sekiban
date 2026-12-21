using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.Testing;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    private static Task TickAsync(MultiProjectionGrain grain) =>
        InvokePrivateTaskAsync(grain, "FallbackEventCheckAsync");

    [Theory]
    [InlineData(60, null, 60)]
    [InlineData(7, null, 7)]
    [InlineData(7, 0, 0)]
    [InlineData(0, 3, 3)]
    [InlineData(7, -1, 60)]
    public void Fallback_schedule_uses_resolved_interval(int global, int? local, int expected)
    {
        var options = new GeneralMultiProjectionActorOptions();
        Assert.Equal(60, options.FallbackCheckIntervalSeconds);
        options.FallbackCheckIntervalSeconds = global;
        options.ProjectorPersistenceOverrides["p"] = new() { FallbackCheckIntervalSeconds = local };
        var grain = CreateGrain(new ProductionCatchUpEventStore([]), actorOptions: options);
        var policy = Assert.IsType<MultiProjectionGrain.PersistPolicySettings>(
            InvokePrivate(grain, "ResolvePersistPolicySettings", ["p"]));
        Assert.Equal(expected, MultiProjectionGrain.MergeActorOptions(options, policy).FallbackCheckIntervalSeconds);
        foreach (double sample in new[] { 0, 0.25, 1 })
        {
            var schedule = MultiProjectionGrain.FallbackSchedule(expected, sample);
            if (expected == 0) Assert.Null(schedule);
            else
            {
                Assert.NotNull(schedule);
                Assert.Equal(expected, schedule.Value.Period.TotalSeconds);
                Assert.Equal(expected * (0.5 + sample), schedule.Value.DueTime.TotalSeconds);
            }
        }
    }

    [Fact]
    public async Task Fallback_idle_and_failed_store_heads_never_materialize_or_read_ranges()
    {
        var ev = CreatePendingEvent(100);
        var host = new ProductionCatchUpProjectionHost { SafePosition = ev.SortableUniqueIdValue };
        var store = new CursorAwareProductionCatchUpEventStore([ev]);
        var grain = CreateGrain(store, host);
        await TickAsync(grain);
        SetPrivateField(grain, "_resolvedCatchUpEventStore", new ProductionCatchUpEventStore([]));
        await TickAsync(grain);
        Assert.Equal(2, GetPrivateField<long>(grain, "_fallbackChecks"));
        Assert.Equal(0, GetPrivateField<long>(grain, "_fallbackRefreshes"));
        Assert.Null(GetPrivateFieldValue(grain, "_projectionFault"));
        Assert.Empty(store.ReadSinceValues);
        Assert.Equal(0, host.StateCalls + host.StateMetadataCalls + host.SafeCheckpointCalls);
    }

    private sealed class ParkedHeadStore() : ProductionCatchUpEventStore([1])
    {
        internal TaskCompletionSource<string> Head { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<string> GetLatestSortableUniqueIdAsync() => Head.Task;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fallback_revalidates_after_head_and_gate_and_rejects_overlap(bool parkHead)
    {
        var store = new ParkedHeadStore();
        var grain = CreateGrain(store);
        if (!parkHead) store.Head.SetResult("later");
        var gate = GetPrivateField<CatchUpRunExecutionGate>(grain, "_catchUpExecutionGate");
        Task tick;
        await using (await gate.EnterAsync())
        {
            tick = TickAsync(grain);
            Assert.False(tick.IsCompleted);
            await TickAsync(grain).WaitAsync(TimeSpan.FromSeconds(5));
            if (parkHead)
            {
                SetPrivateField(grain, "_host", new ProductionCatchUpProjectionHost());
                store.Head.SetResult("later");
                await tick.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else SetPrivateField(grain, "_isDeactivating", true);
        }
        await tick.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, GetPrivateField<long>(grain, "_fallbackChecks"));
        Assert.Equal(0, GetPrivateField<long>(grain, "_fallbackRefreshes"));
        Assert.Empty(store.ReadSinceValues);
        Assert.Equal(0, store.PersistentState.WriteCalls);
    }

    [Fact]
    public async Task Fallback_guards_precede_check_accounting()
    {
        var host = new ProductionCatchUpProjectionHost { UsesExternalValues = true };
        var grain = CreateGrain(new ProductionCatchUpEventStore([]), host);
        foreach (var field in new[] { "_reloadInProgress", "_retryExternalReplay", "_restoreRetirementFailed", "_isDeactivating" })
        {
            SetPrivateField(grain, field, true);
            await TickAsync(grain);
            SetPrivateField(grain, field, false);
        }
        SetActiveCatchUp(grain, new(null, CatchUpStartPositionSource.InferredCheckpoint));
        await TickAsync(grain);
        SetActiveCatchUp(grain, null);
        SetPrivateField(grain, "_host", null);
        await TickAsync(grain);
        Assert.Equal(0, GetPrivateField<long>(grain, "_fallbackChecks"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fallback_head_fault_survives_reactivation(bool failWrite)
    {
        var fault = new ProjectionFaultDescriptor(Guid.NewGuid(), "Counted", "production-catch-up", "pos", "promotion", 123);
        var host = new ProductionCatchUpProjectionHost { HeadFault = fault };
        var store = new CursorAwareProductionCatchUpEventStore([]);
        var grain = CreateGrain(store, host);
        var runtime = ObserveRuntime(grain);
        store.PersistentState.FailNextFaultWrite = failWrite;
        if (failWrite)
        {
            // The direct grain fixture has no Orleans timer registry. Drive the retry callback explicitly.
            _ = await Record.ExceptionAsync(() => TickAsync(grain));
            Assert.True(GetPrivateField<bool>(grain, "_faultPersistFailed"));
            Assert.Contains("pin", runtime.Calls);
            await InvokePrivateTaskAsync(grain, "RetryFaultPersistAsync");
            Assert.False(GetPrivateField<bool>(grain, "_faultPersistFailed"));
        }
        else await TickAsync(grain);
        await TickAsync(grain);
        Assert.Equal(1, GetPrivateField<long>(grain, "_fallbackChecks"));
        Assert.Equal(0, GetPrivateField<long>(grain, "_fallbackRefreshes"));
        Assert.Equal(fault.Message, store.PersistentState.State.FaultMessage);
        var restored = new ProductionCatchUpProjectionHost();
        var next = CreateGrain(store, restored, persistentState: store.PersistentState);
        await InvokePrivateTaskAsync(next, "RestoreProjectionFaultIfPersistedAsync");
        Assert.Equal(fault, restored.CurrentFault);

        var manualHost = new ProductionCatchUpProjectionHost { HeadFault = fault, ThrowSafePromotion = true };
        var manualStore = new CursorAwareProductionCatchUpEventStore([]);
        var manual = CreateGrain(manualStore, manualHost);
        await Assert.ThrowsAnyAsync<Exception>(manual.RefreshAsync);
        Assert.Equal(restored.CurrentFault, manualHost.CurrentFault);
        Assert.Equal(store.PersistentState.State.FaultEventId, manualStore.PersistentState.State.FaultEventId);
        Assert.Equal(store.PersistentState.State.FaultMessage, manualStore.PersistentState.State.FaultMessage);
    }

    [Fact]
    public async Task Fallback_counts_only_new_store_events_and_leaves_manual_completion_persist_intact()
    {
        var missed = CreatePendingEvent(100);
        var seen = CreatePendingEvent(200);
        var buffered = CreatePendingEvent(300);
        var store = new CursorAwareProductionCatchUpEventStore([missed, seen]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true, FailInitialStateRead = false, SafeVersion = 5 };
        var grain = CreateGrain(store, host, processedEvents: [seen], checkpointStore: new InMemoryMultiProjectionStateStore());
        store.AfterRead = async () =>
        {
            store.AfterRead = null;
            await grain.ProcessEventBatch([buffered, buffered]);
        };
        await TickAsync(grain);
        Assert.Equal([missed.Id, buffered.Id], host.AppliedEventIds);
        Assert.Equal(1, GetPrivateField<long>(grain, "_fallbackAppliedEvents"));
        Assert.Equal(0, host.SnapshotWriteCalls);
        var manual = CreatePendingEvent(400);
        SetPrivateField(grain, "_resolvedCatchUpEventStore", new CursorAwareProductionCatchUpEventStore([manual]));
        host.FailSnapshotWrite = true;
        await Assert.ThrowsAsync<InvalidOperationException>(grain.RefreshAsync);
        Assert.Equal(1, host.SnapshotWriteCalls);
        host.FailSnapshotWrite = false;
        await TickAsync(grain);
        Assert.Equal(2, host.SnapshotWriteCalls);
        Assert.Equal(2, GetPrivateField<long>(grain, "_fallbackRefreshes"));
        Assert.Equal(1, GetPrivateField<long>(grain, "_fallbackAppliedEvents"));
    }

    [Fact]
    public async Task Fallback_refreshes_on_nonfaulting_head_exception_even_when_empty()
    {
        var host = new ProductionCatchUpProjectionHost { FailHeadWithoutFault = true };
        var grain = CreateGrain(new CursorAwareProductionCatchUpEventStore([]), host);
        await TickAsync(grain);
        Assert.Equal(1, (await grain.GetStatusAsync()).FallbackRefreshes);
        Assert.Null(host.CurrentFault);
    }

    [Fact]
    public async Task Fallback_streaming_reader_counts_chunks_once_and_keeps_hot_persist_policy()
    {
        var store = new ProductionStreamingCatchUpEventStore([3]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true, SafeVersion = 5 };
        var grain = CreateGrain(store, host, processedEvents: [store.Events[1]],
            checkpointStore: new InMemoryMultiProjectionStateStore());
        SetPrivateField(grain, "_hotCatchUpPersistMaxFetchedEvents", 3);
        await TickAsync(grain);
        Assert.Equal(2, (await grain.GetStatusAsync()).FallbackAppliedEvents);
        Assert.Equal(1, host.SnapshotWriteCalls);
    }

    [Fact]
    public async Task Fallback_native_unsafe_head_equal_to_store_head_still_recovers_gap()
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 15000 };
        var host = factory.Create(name, options);
        var now = DateTime.UtcNow;
        var events = CreateNativeRebuildEvents().Select((ev, i) => ev with
        {
            SortableUniqueIdValue = SortableUniqueId.Generate(now.AddMilliseconds(i - 2), ev.Id)
        }).ToArray();
        var store = new CursorAwareProductionCatchUpEventStore(events);
        var grain = CreateGrain(store, host, processedEvents: [], actorOptions: options, hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        await grain.ProcessEventBatch([events[1]]);
        Assert.Equal(events[1].SortableUniqueIdValue, (await host.GetProjectionHeadStatusAsync()).Current.LastSortableUniqueId);
        await TickAsync(grain);
        await TickAsync(grain);
        var status = await grain.GetStatusAsync();
        Assert.Equal(2, status.FallbackRefreshes);
        Assert.Equal(1, status.FallbackAppliedEvents);
        Assert.Equal(2, Assert.IsType<ForceFullResumeClusterTests.CountProjector>((await host.GetStateAsync()).Payload).Count);
        Assert.Equal(0, store.PersistentState.WriteCalls);
    }

    [Fact]
    public async Task Fallback_cannot_detect_permanent_omission_or_cursor_filtered_delivery()
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var host = factory.Create(name, options);
        var events = CreateNativeRebuildEvents();
        var store = new CursorAwareProductionCatchUpEventStore(events);
        var grain = CreateGrain(store, host, processedEvents: [], actorOptions: options, hostFactory: factory,
            checkpointStore: new InMemoryMultiProjectionStateStore());
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        await grain.AddEventsAsync([events[1]]);
        host.ForcePromoteAllBufferedEvents();
        Assert.True(await grain.PersistStateAsync());
        await TickAsync(grain);
        var first = GetPrivateField<DateTime>(grain, "_lastFallbackCheckTime");
        await TickAsync(grain);
        Assert.True(GetPrivateField<DateTime>(grain, "_lastFallbackCheckTime") >= first);
        Assert.Equal(2, GetPrivateField<long>(grain, "_fallbackChecks"));
        Assert.Empty(store.ReadSinceValues);
        Assert.Equal(0, GetPrivateField<long>(grain, "_fallbackAppliedEvents"));
        var cursor = new SortableUniqueId(events[1].SortableUniqueIdValue);
        SetActiveCatchUp(grain, new(cursor, CatchUpStartPositionSource.InferredCheckpoint));
        SetPrivateProperty(GetPrivateFieldValue(grain, "_catchUpProgress")!, "CurrentPosition", cursor);
        await grain.ProcessEventBatch([events[0]]);
        Assert.Equal(0, GetPrivateField<long>(grain, "_eventsSkippedBeforeSafeHead"));
        SetActiveCatchUp(grain, null);
        await grain.ProcessEventBatch([events[0]]);
        Assert.Equal(1, GetPrivateField<long>(grain, "_eventsSkippedBeforeSafeHead"));
        Assert.Equal(1, Assert.IsType<ForceFullResumeClusterTests.CountProjector>((await host.GetStateAsync(false)).Payload).Count);
    }
}
