using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Orleans;
using Microsoft.Extensions.Logging;
using ResultBoxes;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.Runtime.Native;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Storage.Checkpoints;
using Sekiban.Dcb.Testing;
using Xunit;

using Sekiban.Dcb.TestSupport;
namespace Sekiban.Dcb.Orleans.Tests;

public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Superseded_parked_read_cannot_apply_account_or_persist_on_replacement(bool streaming, bool inCall)
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var host = factory.Create(name, options);
        var events = Enumerable.Range(0, 3).Select(i => new SerializableEvent(
            System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new ForceFullResumeClusterTests.Counted($"e{i}"))),
            SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-3).AddSeconds(i), Guid.NewGuid()), Guid.NewGuid(),
            new EventMetadata("aggregate", "command", "test"), [], "Counted")).ToArray();
        await host.AddSerializableEventsAsync([events[1]]);
        host.ForcePromoteAllBufferedEvents();
        host.CompactSafeHistory();
        var store = streaming ? new ParkedStreamingRebuildStore(events) : new ParkedRebuildStore(events);
        var checkpoints = new RecordingRebuildCheckpointStore();
        var grain = CreateGrain(store, host, actorOptions: options, processedEvents: [events[1]],
            checkpointStore: checkpoints, hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_eventsProcessed", 1L);
        AttachDeactivationRuntime(grain);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(new SortableUniqueId(events[1].SortableUniqueIdValue),
            CatchUpStartPositionSource.InferredCheckpoint));
        var oldRead = inCall
            ? InvokePrivateTaskAsync(grain, "RefreshWithAuthoritativeCursorAsync", [true])
            : InvokePrivateTaskAsync(grain, "ProcessSingleCatchUpBatch", []);
        try
        {
            await store.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Signal an explicit rebuild on the held host while the read is parked. The interleaving
            // persist must observe that signal and recreate the host before it captures any snapshot.
            Assert.IsType<NativeProjectionActorHost>(host).SignalRebuildForTest(events[0]);
            Assert.True(Assert.IsAssignableFrom<IRebuildSignalingHost>(host).RebuildRequired);
            await grain.PersistStateAsync().AsResultBoxAsync();
            var replacement = GetPrivateField<IProjectionActorHost>(grain, "_host");
            Assert.NotSame(host, replacement);
            var progress = GetPrivateField<object>(grain, "_catchUpProgress");
            var saves = checkpoints.SnapshotSaveCalls;
            Assert.Equal(0, saves);
            store.ReleaseRead.TrySetResult();
            await oldRead.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Same(progress, GetPrivateField<object>(grain, "_catchUpProgress"));
            Assert.Null(progress.GetType().GetProperty("CurrentPosition")!.GetValue(progress));
            Assert.Equal(0, progress.GetType().GetProperty("BatchesProcessed")!.GetValue(progress));
            Assert.Equal(false, progress.GetType().GetProperty("HadNewEvents")!.GetValue(progress));
            Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsProcessed"));
            Assert.True(GetPrivateField<bool>(grain, "_hostIsPristine"));
            Assert.Empty(GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds"));
            Assert.Equal(saves, checkpoints.SnapshotSaveCalls);
            Assert.Equal(0, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(
                (await replacement.GetStateAsync(false).AsResultBoxAsync()).GetValue().Payload).Count);

            await InvokePrivateTaskAsync(grain, "RefreshWithAuthoritativeCursorAsync", [true]);
            Assert.Equal(3, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(
                (await replacement.GetStateAsync(false).AsResultBoxAsync()).GetValue().Payload).Count);
            Assert.Equal(3L, GetPrivateField<long>(grain, "_eventsProcessed"));
        }
        finally { store.ReleaseRead.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Superseded_throwing_background_read_cannot_stop_or_fail_replacement_replay(bool streaming)
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var options = new GeneralMultiProjectionActorOptions
        {
            SafeWindowMs = 0, PersistIntervalSeconds = 0, CatchUpMaxConsecutiveFailures = 1
        };
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var host = factory.Create(name, options);
        var events = CreateNativeRebuildEvents();
        await host.AddSerializableEventsAsync([events[1]]);
        host.ForcePromoteAllBufferedEvents();
        host.CompactSafeHistory();
        var store = streaming ? new ParkedStreamingRebuildStore(events) : new ParkedRebuildStore(events);
        var checkpoints = new RecordingRebuildCheckpointStore();
        var grain = CreateGrain(store, host, actorOptions: options, processedEvents: [events[1]],
            checkpointStore: checkpoints, hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_eventsProcessed", 1L);
        // CreateGrain bypasses activation's option merge. Mirror the configured failure threshold here.
        SetPrivateField(grain, "_catchUpMaxConsecutiveFailures", options.CatchUpMaxConsecutiveFailures);
        SetPrivateField(grain, "_catchUpBatchSize", 1);
        AttachDeactivationRuntime(grain);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(new SortableUniqueId(events[1].SortableUniqueIdValue),
            CatchUpStartPositionSource.InferredCheckpoint));
        var oldRead = InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync");
        try
        {
            await store.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsType<NativeProjectionActorHost>(host).SignalRebuildForTest(events[0]);
            Assert.True(Assert.IsAssignableFrom<IRebuildSignalingHost>(host).RebuildRequired);
            await grain.PersistStateAsync().AsResultBoxAsync();
            var replacement = GetPrivateField<IProjectionActorHost>(grain, "_host");
            Assert.NotSame(host, replacement);

            // Drive the real background initiation and callback through a manually ticked timer, so no
            // query/refresh recovery can conceal the replacement being stopped by the stale exception.
            using var timer = new ManuallyTickedCatchUpTimer(grain);
            SetPrivateField(grain, "_catchUpTimer", timer);
            await InvokePrivateTaskAsync(grain, "InitiateCatchUpIfNeeded", [true]);
            var progress = GetPrivateField<object>(grain, "_catchUpProgress");
            Assert.Equal(true, progress.GetType().GetProperty("IsActive")!.GetValue(progress));
            Assert.Null(GetCatchUpCurrentPosition(grain));
            store.ReleaseRead.TrySetException(new IOException("superseded background read failed"));
            await oldRead.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Same(progress, GetPrivateField<object>(grain, "_catchUpProgress"));
            Assert.Equal(true, progress.GetType().GetProperty("IsActive")!.GetValue(progress));
            Assert.Same(timer, GetPrivateFieldValue(grain, "_catchUpTimer"));
            Assert.False(timer.IsDisposed);
            Assert.Equal(0, GetPrivateField<int>(grain, "_catchUpConsecutiveFailureCount"));
            Assert.Null(GetPrivateFieldValue(grain, "_catchUpFailureWindowStartUtc"));
            Assert.Null(GetPrivateFieldValue(grain, "_lastBackgroundCatchUpError"));
            Assert.Null(GetPrivateFieldValue(grain, "_lastError"));
            Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsProcessed"));
            Assert.Equal(0, checkpoints.SnapshotSaveCalls);

            // One event per tick verifies the replacement traverses the full stream in order.
            for (var i = 0; i < events.Length; i++)
            {
                await timer.TickAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(events[i].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
                Assert.Equal(i + 1L, GetPrivateField<long>(grain, "_eventsProcessed"));
                Assert.Equal(i + 1, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(
                    (await replacement.GetStateAsync(false).AsResultBoxAsync()).GetValue().Payload).Count);
            }
            for (var i = 0; i < 10 && !timer.IsDisposed; i++)
                await timer.TickAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(false, progress.GetType().GetProperty("IsActive")!.GetValue(progress));
            Assert.True(timer.IsDisposed);
            Assert.Null(GetPrivateFieldValue(grain, "_catchUpTimer"));
            Assert.Equal(events.Length, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(
                (await replacement.GetStateAsync(false).AsResultBoxAsync()).GetValue().Payload).Count);
            Assert.Equal(0, GetPrivateField<int>(grain, "_catchUpConsecutiveFailureCount"));
            Assert.Null(GetPrivateFieldValue(grain, "_lastBackgroundCatchUpError"));
        }
        finally { store.ReleaseRead.TrySetResult(); }
    }

    private sealed class ManuallyTickedCatchUpTimer(MultiProjectionGrain grain) : IDisposable
    {
        public bool IsDisposed { get; private set; }
        public Task TickAsync()
        {
            Assert.False(IsDisposed);
            return InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync");
        }
        public void Dispose() => IsDisposed = true;
    }

    private class ParkedRebuildStore(IReadOnlyList<SerializableEvent> events)
        : ProductionCatchUpEventStore([], events: events)
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _parked;

        protected async Task<SerializableEvent[]> ReadAsync(SortableUniqueId? since, int? maxCount)
        {
            var batch = Events.Where(ev => since is null || string.CompareOrdinal(ev.SortableUniqueIdValue, since.Value) > 0)
                .Take(maxCount ?? int.MaxValue).ToArray();
            if (!_parked)
            {
                _parked = true;
                ReadStarted.TrySetResult();
                await ReleaseRead.Task;
            }
            return batch;
        }

        public override async Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount) =>
            await ReadAsync(since, maxCount);
    }

    private sealed class ParkedStreamingRebuildStore(IReadOnlyList<SerializableEvent> events)
        : ParkedRebuildStore(events), IStreamingSerializableEventStore
    {
        public async Task<SerializableEventStreamReadResult> StreamAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount, Func<SerializableEvent, ValueTask> onEvent,
            CancellationToken cancellationToken = default)
        {
            var batch = await ReadAsync(since, maxCount);
            foreach (var ev in batch) await onEvent(ev);
            return new SerializableEventStreamReadResult(batch.Length, batch.LastOrDefault()?.SortableUniqueIdValue);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task First_query_completion_pending_explicit_rebuild_starts_rebuild_before_query_can_settle(int waitMs)
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var host = factory.Create(name, options);
        var events = CreateNativeRebuildEvents();
        // Keep the compacted baseline. The queued receipt explicitly signals a rebuild.
        await host.AddSerializableEventsAsync([events[1]]);
        host.ForcePromoteAllBufferedEvents();
        host.CompactSafeHistory();
        var store = new CursorAwareProductionCatchUpEventStore(events);
        var checkpoints = new RecordingRebuildCheckpointStore();
        var log = new CatchUpCompletionLogger();
        var grain = CreateGrain(store, host, actorOptions: options, processedEvents: [events[1]],
            checkpointStore: checkpoints, logger: log, hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_eventsProcessed", 1L);
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", waitMs);
        AttachDeactivationRuntime(grain);
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        gate.Arm();
        var replacementRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, name,
            async (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.HostRecreated && waitMs > 0)
                {
                    var progress = GetPrivateField<object>(grain, "_catchUpProgress");
                    progress.GetType().GetProperty("IsActive")!.SetValue(progress, true);
                    SetPrivateField(grain, "_catchUpTimer", new NoOpDisposable());
                }
                if (point != CatchUpProductionHookPoint.InvocationBeforeRead) return;
                if (++invocations == 1)
                {
                    // The read starts at the existing head and returns no events. Only the pending-receipt
                    // drain in CompleteCatchUp can see this earlier, previously unapplied stream event.
                    CatchUpProductionTestHooks.RequestRebuildOnReceipt(events[0].Id);
                    GetPrivateField<Queue<SerializableEvent>>(grain, "_pendingStreamEvents").Enqueue(events[0]);
                }
                else if (invocations == 2)
                {
                    replacementRead.TrySetResult();
                    await release.Task;
                }
            });
        var query = InvokePrivateTaskAsync(grain, "AwaitFirstQueryCatchUpAsync", []);
        Task? background = null;
        try
        {
            if (waitMs > 0)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => query.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, error.Message);
                background = InvokePrivateTaskAsync(grain, "EnsureFirstQuerySyncCatchUpAsync", []);
            }
            await replacementRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(events[1].SortableUniqueIdValue, store.ReadSinceValues[0]);
            Assert.True(gate.IsPending);
            if (waitMs == 0) Assert.False(query.IsCompleted);
            Assert.Empty(GetPrivateField<Queue<SerializableEvent>>(grain, "_pendingStreamEvents"));
            Assert.True(store.PersistentState.State.RebuildRequired);
            Assert.Equal(events[0].Id.ToString(), store.PersistentState.State.RebuildOffendingEventId);
            Assert.Equal(events[0].SortableUniqueIdValue, store.PersistentState.State.RebuildOffendingPosition);
            var replacement = GetPrivateField<IProjectionActorHost>(grain, "_host");
            Assert.NotSame(host, replacement);
            Assert.Empty((await checkpoints.ListAllAsync()));
            Assert.Equal(0, checkpoints.SnapshotSaveCalls);
            Assert.Empty(log.Reasons);
            var warning = Assert.Single(log.Rebuilds);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Equal(1031, warning.EventId.Id);
            Assert.Equal("catch-up completion", warning.Fields["ObservingPath"]);
            Assert.Equal(events[0].Id.ToString(), warning.Fields["OffendingEventId"]);
            Assert.Equal(events[0].SortableUniqueIdValue, warning.Fields["OffendingPosition"]);

            release.TrySetResult();
            await (background ?? query).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(gate.IsPending);
            var result = (await replacement.GetStateAsync(false).AsResultBoxAsync()).GetValue();
            Assert.Equal(2, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(result.Payload).Count);
            Assert.Single(log.Rebuilds);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Deactivation_retries_failed_non_capable_fault_write_and_next_activation_stays_fail_closed()
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var host = factory.Create(name, options);
        var events = CreateNativeRebuildEvents();
        await host.AddSerializableEventsAsync([events[1]]);
        host.ForcePromoteAllBufferedEvents();
        host.CompactSafeHistory();
        var store = new CursorAwareProductionCatchUpEventStore(events);
        var checkpoints = new CheckpointNonCapableFailClosedTests.NonCapableStore();
        var log = new CatchUpCompletionLogger();
        var grain = CreateGrain(store, host, actorOptions: options, processedEvents: [events[1]],
            checkpointStore: checkpoints, logger: log, hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        AttachDeactivationRuntime(grain);
        store.PersistentState.FailNextFaultWrite = true;
        CatchUpProductionTestHooks.RequestRebuildOnReceipt(events[0].Id);
        await grain.ProcessEventBatch([events[0]]);
        Assert.True(Assert.IsAssignableFrom<IRebuildSignalingHost>(host).RebuildRequired);
        Assert.Equal(1, store.PersistentState.FailedFaultWrites);
        Assert.Null(store.PersistentState.State.FaultMessage);
        Assert.Contains("SEK-G20", GetPrivateField<ProjectionFaultDescriptor>(grain, "_projectionFault").Message);
        Assert.Empty((await checkpoints.ListAllAsync()));

        // The injected failure is one-shot; deactivation must retry the in-memory descriptor.
        await grain.OnDeactivateAsync(default, CancellationToken.None);
        var committed = store.PersistentState.State;
        Assert.Contains("SEK-G20", committed.FaultMessage);
        Assert.Equal(events[0].Id.ToString(), committed.FaultEventId);
        Assert.Equal(events[0].SortableUniqueIdValue, committed.FaultPosition);
        Assert.False(committed.RebuildRequired);
        Assert.Equal(1, store.PersistentState.FailedFaultWrites);
        Assert.Equal(2, store.PersistentState.WriteCalls);
        Assert.Empty((await checkpoints.ListAllAsync()));
        Assert.Single(log.Rebuilds);

        var nextHost = factory.Create(name, options);
        var next = CreateGrain(new CursorAwareProductionCatchUpEventStore(events), nextHost,
            actorOptions: options, persistentState: store.PersistentState, checkpointStore: checkpoints, hostFactory: factory);
        SetPrivateField(next, "_projectorName", name);
        SetPrivateField(next, "_grainKey", name);
        // Use the activation restore seam while suppressing unrelated background subscription/timer setup.
        SetPrivateField(next, "_restoreRetirementFailed", true);
        await next.OnActivateAsync(CancellationToken.None);
        SetPrivateField(next, "_restoreRetirementFailed", false);
        SetPrivateField(next, "_subscriptionResolver", new InProcessSubscriptionResolver());
        Assert.Equal(events[0].Id, GetPrivateField<ProjectionFaultDescriptor>(next, "_projectionFault").EventId);
        var answer = await next.GetStateAsync().AsResultBoxAsync();
        Assert.False(answer.IsSuccess);
        Assert.Contains("SEK-G20", answer.GetException().Message);
        Assert.Empty((await checkpoints.ListAllAsync()));
    }

    [Fact]
    public async Task Restored_safe_redeliveries_do_not_apply_dirty_the_host_or_write_a_marker()
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistIntervalSeconds = 0 };
        var source = factory.Create(name, options);
        var events = CreateNativeRebuildEvents();
        await source.AddSerializableEventsAsync(events);
        source.ForcePromoteAllBufferedEvents();
        using var snapshot = new MemoryStream();
        Assert.True(await source.WriteSnapshotForPersistenceToStreamAsync(snapshot, false, 1000000, default));
        snapshot.Position = 0;
        var restored = factory.Create(name, options);
        Assert.True(await restored.RestoreSnapshotFromStreamAsync(snapshot, default));
        var store = new CursorAwareProductionCatchUpEventStore(events);
        var log = new CatchUpCompletionLogger();
        var grain = CreateGrain(store, restored, processedEvents: [], actorOptions: options, hostFactory: factory, logger: log);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_eventsProcessed", 2L);
        SetPrivateField(grain, "_subscriptionResolver", new InProcessSubscriptionResolver());
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        SetPrivateField(grain, "_catchUpTimer", new NoOpDisposable());
        var before = await grain.GetStateAsync(false);
        await grain.AddEventsAsync(events);
        var after = await grain.GetStateAsync(false);
        Assert.Equal(2, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(after.Payload).Count);
        Assert.Equal(before.Payload, after.Payload);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal((1L, 1L), Assert.IsAssignableFrom<IRebuildSignalingHost>(restored).IncludedEvents);
        Assert.Equal([(LogLevel.Debug, 1L), (LogLevel.Warning, 1L)], log.IncludedEvents.ToArray());
        Assert.True(GetPrivateField<bool>(grain, "_hostIsPristine"));
        Assert.Equal(2L, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.Equal(0, store.PersistentState.WriteCalls);
        Assert.False(store.PersistentState.State.RebuildRequired);
    }

    private static ServiceProvider CreateNativeRebuildServices() => new ServiceCollection()
        .AddSingleton(ForceFullResumeClusterTests.Env.Domain).AddSekibanDcbNativeRuntime().BuildServiceProvider();

    private static SerializableEvent[] CreateNativeRebuildEvents() =>
        new[] { DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(-1) }
            .Select((time, i) => new SerializableEvent(
                System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new ForceFullResumeClusterTests.Counted($"e{i}"))),
                SortableUniqueId.Generate(time, Guid.NewGuid()), Guid.NewGuid(),
                new EventMetadata("aggregate", "command", "test"), [], "Counted")).ToArray();

    private sealed class RecordingRebuildCheckpointStore : InMemoryMultiProjectionStateStore, IGenerationAwareCheckpointStore
    {
        public int SnapshotSaveCalls { get; private set; }

        Task<CheckpointCasOutcome> IGenerationAwareCheckpointStore.ConditionalUpsertAsync(
            MultiProjectionStateWriteRequest payload, Stream stream, CheckpointExpectation expectation,
            int offloadThresholdBytes, CancellationToken cancellationToken)
        {
            SnapshotSaveCalls++;
            return ConditionalUpsertAsync(payload, stream, expectation, offloadThresholdBytes, cancellationToken);
        }

        Task<CheckpointCasOutcome> IGenerationAwareCheckpointStore.CommitRebuiltAsync(
            MultiProjectionStateWriteRequest payload, Stream stream, CheckpointExpectation expectation,
            int offloadThresholdBytes, CancellationToken cancellationToken)
        {
            SnapshotSaveCalls++;
            return CommitRebuiltAsync(payload, stream, expectation, offloadThresholdBytes, cancellationToken);
        }
    }

    [Theory]
    [InlineData("timer")]
    [InlineData("completion")]
    [InlineData("persist")]
    [InlineData("pending")]
    public async Task Promotion_signal_rebuilds_in_same_turn_without_snapshot_or_completion_pulse(string path)
    {
        var log = new CatchUpCompletionLogger();
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true, FailInitialStateRead = false,
            SignalOnPromotion = path is "timer" or "completion",
            SignalOnPromotionCall = path == "completion" ? 3 : 0,
            SignalOnForcePromotion = path == "persist",
            RebuildRequired = path == "pending"
        };
        var store = new ProductionCatchUpEventStore([0]);
        var grain = CreateGrain(store, host, checkpointStore: new InMemoryMultiProjectionStateStore(), logger: log);
        AttachDeactivationRuntime(grain);
        if (path == "timer") await InvokePrivateTaskAsync(grain, "FlushEventBufferAsync", [false, false]);
        else if (path == "completion") await grain.RefreshAsync();
        else await grain.PersistStateAsync().AsResultBoxAsync();

        Assert.Equal(0, host.SnapshotWriteCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
        var replacement = GetPrivateField<IProjectionActorHost>(grain, "_host");
        Assert.NotSame(host, replacement);
        Assert.Empty(Assert.IsType<ProductionCatchUpProjectionHost>(replacement).AddCalls);
        Assert.True(store.PersistentState.State.RebuildRequired);
        Assert.True(GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").IsPending);
        var entry = Assert.Single(log.Rebuilds);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(1031, entry.EventId.Id);
        Assert.Equal(host.RebuildOffendingEventId, entry.Fields["OffendingEventId"]);
        Assert.Equal(host.RebuildOffendingPosition, entry.Fields["OffendingPosition"]);
        Assert.Equal(host.RebuildReason, entry.Fields["Reason"]);
        Assert.Equal(host.RebuildSafeHeadPosition, entry.Fields["SafeHeadPosition"]);
        Assert.Equal(host.RebuildSafeHeadEventId, entry.Fields["SafeHeadEventId"]);
        Assert.Equal(host.RebuildSignaledAtUtc, entry.Fields["SignalTimeUtc"]);
        Assert.Equal(123L, entry.Fields["EventsProcessed"]);
        Assert.Equal(path == "timer" ? "timer/empty-flush" : path == "completion" ? "catch-up completion" : "persist force-promotion",
            entry.Fields["ObservingPath"]);
    }

    [Theory]
    [InlineData("capable")]
    [InlineData("none")]
    [InlineData("non-capable")]
    public async Task Deactivation_pending_signal_saves_marker_or_fault_without_snapshot(string capability)
    {
        var host = new ProductionCatchUpProjectionHost { RebuildRequired = true };
        var log = new CatchUpCompletionLogger();
        IMultiProjectionStateStore? checkpointStore = capability switch
        {
            "capable" => new InMemoryMultiProjectionStateStore(),
            "non-capable" => new CheckpointNonCapableFailClosedTests.NonCapableStore(),
            _ => null
        };
        var store = new ProductionCatchUpEventStore();
        var grain = CreateGrain(store, host, checkpointStore: checkpointStore, logger: log);
        AttachDeactivationRuntime(grain);
        await grain.OnDeactivateAsync(default, CancellationToken.None);
        Assert.Equal(0, host.SnapshotWriteCalls);
        Assert.Same(host, GetPrivateField<IProjectionActorHost>(grain, "_host"));
        if (capability == "non-capable")
        {
            Assert.False(store.PersistentState.State.RebuildRequired);
            Assert.Contains("SEK-G20", store.PersistentState.State.FaultMessage);
            Assert.Equal(host.RebuildOffendingEventId, store.PersistentState.State.FaultEventId);
        }
        else
        {
            Assert.True(store.PersistentState.State.RebuildRequired);
            Assert.Equal(host.RebuildOffendingEventId, store.PersistentState.State.RebuildOffendingEventId);
            Assert.Equal(host.RebuildOffendingPosition, store.PersistentState.State.RebuildOffendingPosition);
        }
        Assert.Single(log.Rebuilds);
    }

    [Fact]
    public async Task Deactivation_pending_signal_preserves_existing_fault()
    {
        var state = new MultiProjectionGrainState
        {
            FaultMessage = "existing fault", FaultEventId = Guid.NewGuid().ToString(),
            FaultPosition = "existing-position", FaultedAtUtcTicks = 12345
        };
        var host = new ProductionCatchUpProjectionHost { RebuildRequired = true };
        var store = new ProductionCatchUpEventStore();
        var grain = CreateGrain(store, host, state,
            checkpointStore: new CheckpointNonCapableFailClosedTests.NonCapableStore());
        SetPrivateField(grain, "_projectionFault", new ProjectionFaultDescriptor(
            Guid.NewGuid(), "different-event", "production-catch-up", "different-position", "different fault", 67890));
        AttachDeactivationRuntime(grain);
        await grain.OnDeactivateAsync(default, CancellationToken.None);
        Assert.Equal("existing fault", store.PersistentState.State.FaultMessage);
        Assert.Equal(state.FaultEventId, store.PersistentState.State.FaultEventId);
        Assert.Equal("existing-position", store.PersistentState.State.FaultPosition);
        Assert.Equal(12345, store.PersistentState.State.FaultedAtUtcTicks);
        Assert.Equal(0, store.PersistentState.WriteCalls);
        Assert.False(store.PersistentState.State.RebuildRequired);
        Assert.Equal(0, host.SnapshotWriteCalls);
    }

    // A provider read failure is an exception in the 11 storage contract; the grain records it as a failed read and the
    // batch keeps the already-applied chunk (there is no separate "thrown" vs "returned failure" path any more).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_streaming_read_records_applied_chunk_ids_and_counts_once_before_retry(bool restartInvocation)
    {
        var store = new ChunkFailureEventStore();
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true, FailInitialStateRead = false, SafeVersion = 4096,
            SafePosition = store.Events[^1].SortableUniqueIdValue
        };
        var log = new CatchUpCompletionLogger();
        var grain = CreateGrain(store, host, processedEvents: [], logger: log,
            actorOptions: new GeneralMultiProjectionActorOptions { SkipPersistWhenSafeCheckpointUnchanged = false });
        SetPrivateField(grain, "_eventsProcessed", 0L);
        var progress = GetPrivateField<object>(grain, "_catchUpProgress");
        progress.GetType().GetProperty("IsActive")!.SetValue(progress, true);
        progress.GetType().GetProperty("StartTime")!.SetValue(progress, DateTime.UtcNow);
        await InvokePrivateTaskAsync(grain, "ProcessSingleCatchUpBatch", []);
        Assert.Null(GetCatchUpCurrentPosition(grain));
        Assert.Equal(4096, GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds").Count);
        Assert.Equal(4096L, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.Equal(4096L, GetPrivateField<long>(grain, "_eventsProcessedSinceLastCatchUpPersist"));
        Assert.True((bool)progress.GetType().GetProperty("HadNewEvents")!.GetValue(progress)!);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        var snapshotsBeforeCompletion = host.SnapshotWriteCalls;
        if (restartInvocation)
        {
            // A bounded invocation may release active progress after a failed provider read.
            progress.GetType().GetProperty("IsActive")!.SetValue(progress, false);
            await grain.RefreshAsync();
        }
        else await InvokePrivateTaskAsync(grain, "ProcessSingleCatchUpBatch", []);
        Assert.Equal(4096, host.AppliedEventCount);
        Assert.Equal(4096, host.AppliedEventIds.Distinct().Count());
        Assert.Equal(4096L, GetPrivateField<long>(grain, "_eventsProcessed"));
        if (!restartInvocation) await InvokePrivateTaskAsync(grain, "CompleteCatchUp", []);
        Assert.True(host.SnapshotWriteCalls > snapshotsBeforeCompletion);
        Assert.Equal(new[] { "catch_up_complete" }, log.Reasons);
        Assert.Empty(log.Rebuilds);
    }

    [Fact]
    public async Task Stream_buffer_then_already_safe_catch_up_arrival_persists_without_runtime_rebuild()
    {
        ForceFullResumeClusterTests.Env.Reset();
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(ForceFullResumeClusterTests.Env.Domain).AddSekibanDcbNativeRuntime().BuildServiceProvider();
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 20_000 };
        var host = services.GetRequiredService<IProjectionActorHostFactory>().Create(
            ForceFullResumeClusterTests.CountProjector.MultiProjectorName, options);
        var now = DateTime.UtcNow;
        var events = new[] { now.AddMinutes(-1), now.AddSeconds(-2), now.AddSeconds(-1) }
            .Select((time, i) => new SerializableEvent(
                System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new ForceFullResumeClusterTests.Counted($"e{i}"))),
                SortableUniqueId.Generate(time, Guid.NewGuid()), Guid.NewGuid(),
                new EventMetadata("aggregate", "command", "test"), [], "Counted")).ToArray();
        var log = new CatchUpCompletionLogger();
        var store = new CursorAwareProductionCatchUpEventStore(events);
        var grain = CreateGrain(store, host, processedEvents: [], logger: log);
        SetPrivateField(grain, "_eventsProcessed", 0L);
        await grain.ProcessEventBatch([events[0]]);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        await grain.ProcessEventBatch([events[1]]);
        // Advance the safe threshold deterministically, as if catch-up ran after the window expired.
        options.SafeWindowMs = 0;
        await grain.RefreshAsync();
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        SetPrivateField(grain, "_subscriptionResolver", new InProcessSubscriptionResolver());
        // The completed replay is the subject; park the query's optional next background poll.
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        SetPrivateField(grain, "_catchUpTimer", new NoOpDisposable());
        var state = (await grain.GetStateAsync(canGetUnsafeState: false).AsResultBoxAsync()).GetValue();
        Assert.Equal(3, ((ForceFullResumeClusterTests.CountProjector)state.Payload).Count);
        Assert.Equal(3L, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.Empty(log.Rebuilds);
        Assert.False(store.PersistentState.State.RebuildRequired);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task First_query_completion_rebuild_never_answers_or_pulses_replacement_before_its_replay(int waitMs)
    {
        var ev = CreatePendingEvent(DateTime.UtcNow.AddMinutes(-1).Ticks);
        var store = new CursorAwareProductionCatchUpEventStore([ev]);
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true, FailInitialStateRead = false, SignalOnPromotion = true, SignalOnPromotionCall = 3
        };
        var grain = CreateGrain(store, host, processedEvents: []);
        AttachDeactivationRuntime(grain);
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", waitMs);
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        gate.Arm();
        var replacementRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, "production-catch-up",
            async (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.HostRecreated && waitMs > 0)
                {
                    // A parked replacement timer owns progress until the test resumes its replay below.
                    var progress = GetPrivateField<object>(grain, "_catchUpProgress");
                    progress.GetType().GetProperty("IsActive")!.SetValue(progress, true);
                    SetPrivateField(grain, "_catchUpTimer", new NoOpDisposable());
                }
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead && ++invocations == 2)
                {
                    replacementRead.TrySetResult();
                    await release.Task;
                }
            });
        var query = InvokePrivateTaskAsync(grain, "AwaitFirstQueryCatchUpAsync", []);
        Task? background = null;
        try
        {
            if (waitMs > 0)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => query);
                Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, error.Message);
                background = InvokePrivateTaskAsync(grain, "EnsureFirstQuerySyncCatchUpAsync", []);
            }
            await replacementRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(gate.IsPending);
            Assert.Equal(0, host.SnapshotWriteCalls);
            Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
            var replacement = Assert.IsType<ProductionCatchUpProjectionHost>(GetPrivateField<IProjectionActorHost>(grain, "_host"));
            Assert.Empty(replacement.AddCalls);
            Assert.NotSame(host, replacement);
            if (waitMs == 0) Assert.False(query.IsCompleted);
            release.TrySetResult();
            await (background ?? query).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(gate.IsPending);
            Assert.Equal(new[] { ev.Id }, replacement.AppliedEventIds);
            Assert.Contains(replacement.AddCalls, call => call is { EventCount: 0, FinishedCatchUp: true });
        }
        finally { release.TrySetResult(); }
    }

    private sealed class InProcessSubscriptionResolver : IEventSubscriptionResolver
    {
        public ISekibanStream Resolve(string projectorName) => new InMemorySekibanStream();
    }

    private static void AttachDeactivationRuntime(MultiProjectionGrain grain) =>
        typeof(Grain).GetField("<Runtime>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(grain, DispatchProxy.Create<IGrainRuntime, DeactivationOnlyRuntime>());

    [Fact]
    public async Task Streaming_callback_failure_propagates_instead_of_counting_as_a_read_failure()
    {
        // The store read itself succeeds; applying a full chunk inside the stream callback fails in the host.
        var store = new StreamingOnlyEventStore();
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true, ThrowOnApply = true, FailInitialStateRead = false
        };
        var grain = CreateGrain(store, host, processedEvents: []);
        SetPrivateField(grain, "_eventsProcessed", 0L);
        var progress = GetPrivateField<object>(grain, "_catchUpProgress");
        progress.GetType().GetProperty("IsActive")!.SetValue(progress, true);
        progress.GetType().GetProperty("StartTime")!.SetValue(progress, DateTime.UtcNow);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokePrivateTaskAsync(grain, "ProcessSingleCatchUpBatch", []));

        Assert.Equal("pending event application failed", error.Message);
        Assert.Null(GetPrivateFieldValue(grain, "_catchUpReadException"));
    }

    private sealed class StreamingOnlyEventStore() : ProductionCatchUpEventStore([4096]), IStreamingSerializableEventStore
    {
        public async Task<SerializableEventStreamReadResult> StreamAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount, Func<SerializableEvent, ValueTask> onEvent,
            CancellationToken cancellationToken = default)
        {
            foreach (var ev in Events) await onEvent(ev);
            return new SerializableEventStreamReadResult(Events.Count, Events[^1].SortableUniqueIdValue);
        }
    }

    private sealed class ChunkFailureEventStore() : ProductionCatchUpEventStore([4096]), IStreamingSerializableEventStore
    {
        private int _attempt;
        public async Task<SerializableEventStreamReadResult> StreamAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount, Func<SerializableEvent, ValueTask> onEvent,
            CancellationToken cancellationToken = default)
        {
            _attempt++;
            var events = Events.Where(ev => since is null || string.CompareOrdinal(ev.SortableUniqueIdValue, since.Value) > 0).ToArray();
            foreach (var ev in events) await onEvent(ev);
            if (_attempt == 1)
            {
                throw new IOException("read failed after applied chunk");
            }
            return new SerializableEventStreamReadResult(events.Length, events.LastOrDefault()?.SortableUniqueIdValue);
        }
    }
}

internal static class RebuildTestTrigger
{
    internal static Task DeliverAsync(IMultiProjectionGrain grain, SerializableEvent receipt)
    {
        // The event provides the offending context. Its position alone never signals a rebuild.
        CatchUpProductionTestHooks.RequestRebuildOnReceipt(receipt.Id);
        return grain.AddEventsAsync([receipt]);
    }
}
