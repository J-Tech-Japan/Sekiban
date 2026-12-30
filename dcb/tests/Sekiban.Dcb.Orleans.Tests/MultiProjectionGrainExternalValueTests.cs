using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Orleans;
using Sekiban.Dcb.Orleans.Serialization;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Storage.Checkpoints;
using Sekiban.Dcb.Testing;
using Xunit;

using Sekiban.Dcb.ExternalValues;
using Values = Sekiban.Dcb.Tests.ExternalRuntime.ExternalValueRuntimeTests;

namespace Sekiban.Dcb.Orleans.Tests;

public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    private sealed class CorruptSnapshotStore : InMemoryMultiProjectionStateStore, IMultiProjectionStateStore
    {
        Task<Stream> IMultiProjectionStateStore.OpenStateDataReadStreamAsync(
            MultiProjectionStateRecord record, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream("invalid snapshot"u8.ToArray()));
    }

    private sealed class DualReadStore(IReadOnlyList<SerializableEvent> events)
        : ProductionCatchUpEventStore([], events: events), IStreamingSerializableEventStore
    {
        public Func<Task<string>>? ReadHead { get; set; }
        public override Task<string> GetLatestSortableUniqueIdAsync() =>
            ReadHead?.Invoke() ?? base.GetLatestSortableUniqueIdAsync();

        public bool FailEnumeration { get; set; }

        public override Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since, int? maxCount) =>
            Task.FromResult(Events.Where(e => FailEnumeration ? throw new IOException("Enumeration failed") : string.CompareOrdinal(e.SortableUniqueIdValue, since?.Value) > 0));

        public Task<SerializableEventStreamReadResult> StreamAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount, Func<SerializableEvent, ValueTask> onEvent,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("External catch-up must materialize the enumerable.");
    }

    [Fact]
    public async Task External_refresh_at_batch_limit_resumes_on_timer_and_drains_buffered_delivery()
    {
        var store = new ProductionCatchUpEventStore(Enumerable.Repeat(1, 20_001).ToArray());
        var host = new ProductionCatchUpProjectionHost
        {
            UsesExternalValues = true, AllowApply = true, FailInitialStateRead = false
        };
        var grain = CreateGrain(store, host, processedEvents: []);
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 0);
        SetPrivateField(grain, "_catchUpBatchSize", 1);
        SetPrivateField(grain, "_testCatchUpTimer", (Func<IDisposable>)(() => new ManuallyTickedCatchUpTimer(grain)));
        AttachDeactivationRuntime(grain);

        await grain.RefreshAsync();

        Assert.Equal(20_000, host.AppliedEventIds.Count);
        Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);
        var timer = GetPrivateField<ManuallyTickedCatchUpTimer>(grain, "_catchUpTimer");
        var delivery = CreatePendingEvent(40_000);
        await grain.AddEventsAsync([delivery]);
        var pending = GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents");
        Assert.Equal(delivery.Id, Assert.Single(pending).Id);
        for (var i = 0; i < 8 && !timer.IsDisposed; i++) await timer.TickAsync();

        Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
        Assert.Empty(pending);
        Assert.Equal(store.Events.Select(e => e.Id).Append(delivery.Id), host.AppliedEventIds);
    }

    [Fact]
    public async Task External_parked_read_is_discarded_after_query_replaces_host()
    {
        var store = new ParkedRebuildStore([CreatePendingEvent(100)]);
        var original = new ProductionCatchUpProjectionHost { UsesExternalValues = true, AllowApply = true };
        var replacement = new ProductionCatchUpProjectionHost { UsesExternalValues = true, AllowApply = true };
        var grain = CreateGrain(store, original, processedEvents: [],
            hostFactory: new ProductionCatchUpProjectionHostFactory(replacement));
        AttachDeactivationRuntime(grain);
        SetPrivateField(grain, "_testCatchUpTimer", (Func<IDisposable>)(() => new NoOpDisposable()));
        await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
        var tick = InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync");
        try
        {
            await store.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            original.RebuildRequired = true;
            await InvokePrivateTaskAsync(grain, "ResolveRebuildBeforeQueryAsync").WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(replacement, GetPrivateField<IProjectionActorHost>(grain, "_host"));
        }
        finally { store.ReleaseRead.TrySetResult(); }
        await tick.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(original.AddCalls);
        Assert.Empty(replacement.AddCalls);
        Assert.Empty(GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds"));
        Assert.Null(GetCatchUpCurrentPosition(grain));
    }

    [Fact]
    public async Task External_promotion_observes_latch_before_grain_flag_and_query_keeps_one_host()
    {
        var parked = new TaskCompletionSource<MultiProjectionState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new ProductionCatchUpProjectionHost
        {
            UsesExternalValues = true, ExternalValueReloadRequired = true, ParkedState = parked
        };
        var replacement = new ProductionCatchUpProjectionHost
        {
            UsesExternalValues = true, AllowApply = true, FailInitialStateRead = false
        };
        var backing = new ProductionCatchUpEventStore();
        var grain = CreateGrain(backing, host,
            hostFactory: new ProductionCatchUpProjectionHostFactory(replacement));
        SetPrivateField(grain, "_subscriptionResolver", new InProcessSubscriptionResolver());
        await InvokePrivateTaskAsync(grain, "FlushEventBufferAsync", [false, false]).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, host.StateCalls);
        var query = grain.ExecuteQueryAsync(new SerializableQueryParameter());
        Assert.Equal(1, host.StateCalls);
        host.ExternalValueReloadRequired = false;
        host.RebuildRequired = true;
        var store = backing.PersistentState;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.NextWrite = () => release.Task;
        var rebuild = InvokePrivateTaskAsync(grain, "ResolveRebuildBeforeQueryAsync");
        Assert.False(rebuild.IsCompleted);
        var add = grain.AddEventsAsync([CreatePendingEvent(123)]);
        Assert.False(add.IsCompleted);
        release.SetResult();
        await Task.WhenAll(rebuild, add).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, replacement.AppliedEventCount);
        Assert.Single(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents"));
        await InvokePrivateTaskAsync(grain, "CompleteCatchUp").WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, replacement.AppliedEventCount);
        parked.SetResult(new MultiProjectionState(new TestProjectionPayload(), "production-catch-up", "v1", "", Guid.Empty, 1));
        await query.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, host.StateCalls);
        Assert.Equal(1, host.QueryCalls);
        Assert.Equal(0, replacement.QueryCalls);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("flush")]
    [InlineData("batch")]
    [InlineData("pending")]
    [InlineData("timer")]
    [InlineData("refresh")]
    public async Task External_failure_blocks_queued_writes_and_replays_from_empty_store(string path)
    {
        var memory = new InMemoryExternalValueProvider("values");
        memory.SetUnavailable(true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var domain = DcbDomainTypesExtensions.Simple(b =>
        {
            b.EventTypes.RegisterEventType<Values.Referenced>();
            b.MultiProjectorTypes.RegisterProjectorWithExternalValues<Values.Projection>();
        });
        using var services = new ServiceCollection().AddSingleton(domain).AddSekibanDcbNativeRuntime()
            .AddSekibanDcbExternalValueProvider("values", async (id, ct) =>
            {
                entered.TrySetResult();
                await resume.Task;
                return await memory.GetAsync(id, ct);
            }).BuildServiceProvider();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 0, PersistBatchSize = 1 };
        var name = Values.Projection.MultiProjectorName;
        var host = factory.Create(name, options);
        Assert.Null(options.ExternalValueProviders);
        var events = CreateNativeRebuildEvents().Select(e => new SerializableEvent(
            "{}"u8.ToArray(), e.SortableUniqueIdValue, e.Id, e.EventMetadata, [], "Referenced")).ToArray();
        var store = new DualReadStore(events);
        var grain = CreateGrain(store, host, actorOptions: options, processedEvents: [],
            checkpointStore: path == "refresh" ? null : new InMemoryMultiProjectionStateStore(), hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_mergedActorOptions", options);
        SetPrivateField(grain, "_eventsProcessed", 0L);
        AttachDeactivationRuntime(grain);
        var delays = new List<double>();
        SetPrivateField(grain, "_testReloadTimer", (Func<TimeSpan, IDisposable>)(delay =>
        {
            delays.Add(delay.TotalSeconds);
            return new NoOpDisposable();
        }));
        SetPrivateField(grain, "_testCatchUpTimer", (Func<IDisposable>)(() => new ManuallyTickedCatchUpTimer(grain)));
        if (path == "timer") SetPrivateField(grain, "_lastTraversedSortableUniqueId", "0");
        if (path == "timer") await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
        if (path == "pending")
        {
            await InvokePrivateTaskAsync(grain, "EnqueuePendingStreamEventsAsync", [new[] { events[0] }, null]);
            await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
            var progress = GetPrivateField<object>(grain, "_catchUpProgress");
            progress.GetType().GetProperty("CurrentPosition")!.SetValue(progress, new SortableUniqueId(events[^1].SortableUniqueIdValue));
            progress.GetType().GetProperty("ConsecutiveEmptyBatches")!.SetValue(progress, 4);
        }
        if (path == "flush") GetPrivateField<List<SerializableEvent>>(grain, "_eventBuffer").Add(events[0]);
        var applying = path switch
        {
            "batch" => grain.ProcessEventBatch([events[0]]),
            "timer" or "pending" => InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync"),
            "refresh" => grain.RefreshAsync(),
            "flush" => InvokePrivateTaskAsync(grain, "FlushEventBufferAsync", [false, false]),
            _ => grain.AddEventsAsync([events[0]])
        };
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (path == "timer")
        {
            var otherHost = new ProductionCatchUpProjectionHost { AllowApply = true };
            var other = CreateGrain(new CursorAwareProductionCatchUpEventStore(events), otherHost, processedEvents: []);
            AttachDeactivationRuntime(other);
            SetPrivateField(other, "_testCatchUpTimer", (Func<IDisposable>)(() => new NoOpDisposable()));
            await InvokePrivateTaskAsync(other, "CatchUpFromEventStoreAsync", [false]);
            await InvokePrivateTaskAsync(other, "ProcessCatchUpBatchAsync").WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(events.Length, otherHost.AppliedEventCount);
        }
        var persist = grain.PersistStateAsync();
        Assert.False(persist.IsCompleted);
        resume.SetResult();
        if (path is "add" or "refresh")
            await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => applying);
        else await applying;
        if (path == "timer") Assert.Equal("0", GetPrivateField<string>(grain, "_lastTraversedSortableUniqueId"));
        await persist.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => grain.AddEventsAsync([events[1]]));
        Assert.Empty(GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds"));
        Assert.Equal(0, store.PersistentState.WriteCalls);
        Assert.Equal(new double[] { 1 }, delays);
        async Task Tick() => await InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync").WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < (path == "timer" ? 121 : 1); i++)
        {
            await InvokePrivateTaskAsync(grain, "ReloadExternalValuesAsync");
            await Tick();
            Assert.Equal(Math.Min(60, Math.Pow(2, i + 1)), delays[^1]);
            Assert.Equal(0, store.PersistentState.WriteCalls);
        }
        memory.SetUnavailable(false);
        memory.Set("one", ExternalValue.Present("V"));
        await InvokePrivateTaskAsync(grain, "ReloadExternalValuesAsync");
        var replacement = GetPrivateField<IProjectionActorHost>(grain, "_host");
        Assert.NotSame(host, replacement);
        await Tick();
        if (path == "timer")
            Assert.Equal(events[^1].SortableUniqueIdValue, GetPrivateField<string>(grain, "_lastTraversedSortableUniqueId"));
        var state = await replacement.GetStateAsync(true);
        var fresh = factory.Create(name, options);
        await fresh.AddSerializableEventsAsync(events);
        Assert.Equal((await fresh.GetStateAsync(true)).Payload, state.Payload);
        Assert.Equal("VV", Assert.IsType<Values.Projection>(state.Payload).Text);
        await grain.PersistStateAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, store.PersistentState.WriteCalls);
        for (var i = 0; i < 6 && (await grain.GetCatchUpStatusAsync()).IsActive; i++) await Tick();
        Assert.False(GetPrivateField<bool>(grain, "_restoredCatchUpPending"));
        await grain.PersistStateAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(store.PersistentState.WriteCalls > 0);
    }

    [Theory]
    [InlineData("reload-mismatch")]
    [InlineData("reload-missing")]
    [InlineData("reload-no-record")]
    [InlineData("read-overflow")]
    [InlineData("read-failures")]
    [InlineData("processed-pending")]
    [InlineData("overflow")]
    [InlineData("ahead-overflow")]
    [InlineData("replay-overflow")]
    [InlineData("restored-add")]
    [InlineData("restored-batch")]
    [InlineData("latched-duplicate")]
    [InlineData("background-add")]
    [InlineData("background-stream")]
    [InlineData("background-batch")]
    [InlineData("steady-overflow")]
    [InlineData("final-empty-overflow")]
    [InlineData("contained-overflow")]
    [InlineData("refresh-enumeration-failure")]
    [InlineData("refresh-read-failure")]
    [InlineData("stale-active-reload")]
    [InlineData("healthy-duplicate")]
    [InlineData("restored-deactivate")]
    [InlineData("restored-persist")]
    [InlineData("retry-with-older-receipt")]
    [InlineData("late-commit")]
    [InlineData("queued-stream")]
    [InlineData("queued-add")]
    [InlineData("corrupt")]
    [InlineData("activation-duplicate")]
    [InlineData("activation-duplicate-non-cas")]
    [InlineData("head-reload")]
    [InlineData("head-rebuild")]
    [InlineData("snapshot")]
    [InlineData("cache-eviction")]
    [InlineData("early")]
    [InlineData("late-stream")]
    [InlineData("late-add")]
    [InlineData("activation-add")]
    [InlineData("rebuild-add")]
    [InlineData("rebuild-stream")]
    [InlineData("rebuild-batch")]
    [InlineData("tombstone")]
    [InlineData("marker")]
    [InlineData("poison")]
    [InlineData("deactivate")]
    public async Task External_restore_uses_durable_head_and_serializes_persist(string scenario)
    {
        var memory = new InMemoryExternalValueProvider("values");
        memory.Set("one", ExternalValue.Present("V"));
        var domain = DcbDomainTypesExtensions.Simple(b =>
        {
            b.EventTypes.RegisterEventType<Values.Referenced>();
            b.MultiProjectorTypes.RegisterProjectorWithExternalValues<Values.Projection>();
        });
        using var services = new ServiceCollection().AddSingleton(domain).AddSekibanDcbNativeRuntime()
            .AddSekibanDcbExternalValueProvider("values", memory.GetAsync).BuildServiceProvider();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var lateCommit = scenario == "late-commit";
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = lateCommit ? 60000 : 0, PersistIntervalSeconds = 0 };
        var name = Values.Projection.MultiProjectorName;
        var events = Enumerable.Range(0, 3).Select(i => new SerializableEvent(
            scenario == "poison" && i == 2 ? "{\"fail\":true}"u8.ToArray() : "{}"u8.ToArray(),
            SortableUniqueId.Generate(lateCommit && i == 2 ? DateTime.UtcNow : DateTime.UtcNow.AddMinutes(i - 5), Guid.NewGuid()), Guid.NewGuid(),
            new EventMetadata("aggregate", "command", "test"), [], "Referenced")).ToArray();
        var queued = scenario is "queued-stream" or "queued-add";
        var activationDuplicate = scenario is "activation-duplicate" or "activation-duplicate-non-cas";
        var committed = (activationDuplicate ? events[..2] : events[1..]).ToList();
        var nonCas = new CheckpointNonCapableFailClosedTests.NonCapableStore();
        var store = new CursorAwareProductionCatchUpEventStore(committed);
        var parkHead = scenario is "head-reload" or "head-rebuild";
        var lazyStore = parkHead || scenario == "refresh-enumeration-failure" ? new DualReadStore(committed) : null;
        var snapshots = new ParkedCheckpointReadStore();
        var fence = new FenceStore(snapshots);
        var persistent = new RecordingPersistentState<MultiProjectionGrainState>();
        var retries = 0;
        MultiProjectionGrain Create()
        {
            var instance = CreateGrain(lazyStore is null ? store : lazyStore, factory.Create(name, options), actorOptions: options, processedEvents: [],
                checkpointStore: scenario switch
                {
                    "activation-duplicate-non-cas" => nonCas,
                    "reload-mismatch" or "reload-missing" or "reload-no-record" => fence,
                    "corrupt" => new CorruptSnapshotStore(),
                    _ => snapshots
                }, hostFactory: factory, persistentState: persistent);
            SetPrivateField(instance, "_projectorName", name);
            SetPrivateField(instance, "_grainKey", name);
            SetPrivateField(instance, "_mergedActorOptions", options);
            SetPrivateField(instance, "_eventsProcessed", 0L);
            SetPrivateField(instance, "_subscriptionResolver", new InProcessSubscriptionResolver());
            SetPrivateField(instance, "_testReloadTimer", (Func<TimeSpan, IDisposable>)(_ =>
            {
                retries++;
                return new NoOpDisposable();
            }));
            SetPrivateField(instance, "_testCatchUpTimer", (Func<IDisposable>)(() => new ManuallyTickedCatchUpTimer(instance)));
            AttachDeactivationRuntime(instance);
            return instance;
        }
        var grain = Create();
        async Task<string> Query() => Assert.IsType<Values.Projection>((await grain.GetStateAsync()).Payload).Text;
        Task Tick() => InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync").WaitAsync(TimeSpan.FromSeconds(5));
        Task Reload() => InvokePrivateTaskAsync(grain, "ReloadExternalValuesAsync").WaitAsync(TimeSpan.FromSeconds(5));
        if (scenario == "stale-active-reload")
        {
            await grain.AddEventsAsync([events[0]]);
            Assert.True(await grain.PersistStateAsync());
            var active = await snapshots.ReadCheckpointSlotAsync(name, "1");
            var record = active.Record!;
            await using var stream = await snapshots.OpenStateDataReadStreamAsync(record);
            // A peer completes a rebuild at the same cursor while this host advances.
            await grain.AddEventsAsync([events[1]]);
            var tombstone = (await snapshots.InvalidateWithTombstoneAsync(name, "1",
                CheckpointExpectation.FromSlot(active))).ResultingSlot!;
            var request = new MultiProjectionStateWriteRequest(
                name, "1", record.PayloadType, record.LastSortableUniqueId, record.EventsProcessed,
                record.IsOffloaded, record.OffloadKey, record.OffloadProvider, record.OriginalSizeBytes,
                record.CompressedSizeBytes, record.SafeWindowThreshold, record.CreatedAt, record.UpdatedAt,
                record.BuildSource, record.BuildHost);
            var peer = (await snapshots.CommitRebuiltAsync(request, stream, CheckpointExpectation.FromSlot(tombstone), int.MaxValue)).ResultingSlot!;
            Assert.True(peer.IsActive && peer.Generation > active.Generation);
            await grain.PersistStateAsync();
            var coordinator = GetPrivateField<object>(grain, "_checkpointMutation");
            Assert.Equal(peer, coordinator.GetType().GetProperty("AdoptedSlot")!.GetValue(coordinator));
            Assert.Equal(false, coordinator.GetType().GetProperty("PendingRebuiltCommit")!.GetValue(coordinator));
            var stale = GetPrivateField<IProjectionActorHost>(grain, "_host");
            Assert.Same(stale, GetPrivateField<IProjectionActorHost>(grain, "_staleCheckpointHost"));

            memory.SetUnavailable(true);
            await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => grain.AddEventsAsync([events[2]]));
            Assert.True(GetPrivateField<bool>(grain, "_reloadInProgress"));
            Assert.False(persistent.State.RebuildRequired);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(Query);
            Assert.StartsWith(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, error.Message);

            memory.SetUnavailable(false);
            memory.Set("one", ExternalValue.Present("X"));
            await Reload();
            Assert.NotSame(stale, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            for (var i = 0; i < 6 && (await grain.GetCatchUpStatusAsync()).IsActive; i++) await Tick();
            Assert.Equal("VXX", await Query());
            return;
        }
        if (scenario is "reload-mismatch" or "reload-missing" or "reload-no-record")
        {
            await grain.AddEventsAsync([events[1]]);
            Assert.True(await grain.PersistStateAsync());
            var active = await snapshots.ReadCheckpointSlotAsync(name, "1");
            Assert.True(active.IsActive);
            fence.Attempts.Clear();
            CheckpointCasStatus? firstStatus = null;
            fence.Refetch = outcome =>
            {
                firstStatus ??= outcome.Status;
                return Task.FromResult(outcome);
            };
            fence.OmitSlotRecord = scenario == "reload-no-record";
            var payloadReads = 0;
            snapshots.TransformRead = record =>
            {
                payloadReads++;
                return scenario != "reload-mismatch"
                    ? null : record! with { EventsProcessed = record!.EventsProcessed + 1 };
            };
            var previous = GetPrivateField<IProjectionActorHost>(grain, "_host");
            SetPrivateField(grain, "_reloadInProgress", true);
            await Reload();
            Assert.NotSame(previous, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            Assert.Equal(1, payloadReads);
            Assert.False(GetPrivateField<bool>(grain, "_reloadInProgress"));
            var coordinator = GetPrivateField<object>(grain, "_checkpointMutation");
            var adopted = coordinator.GetType().GetProperty("AdoptedSlot")!.GetValue(coordinator);
            if (scenario == "reload-no-record")
            {
                Assert.False(GetPrivateField<bool>(grain, "_externalRebuild"));
                Assert.Equal(active with { Record = null }, adopted);
                return;
            }
            Assert.True(GetPrivateField<bool>(grain, "_externalRebuild"));
            Assert.Null(adopted);
            for (var i = 0; i < 6 && (await grain.GetCatchUpStatusAsync()).IsActive; i++) await Tick();
            Assert.Equal("VV", await Query());
            if (fence.Attempts.Count == 0) await grain.PersistStateAsync();
            Assert.Equal(CheckpointExpectation.Absent, fence.Attempts.First());
            Assert.Equal(CheckpointCasStatus.ConditionRejected, firstStatus);
            Assert.Equal(0, retries);
            return;
        }
        if (activationDuplicate)
        {
            await grain.AddEventsAsync(events[..2]);
            Assert.True(await grain.PersistStateAsync());
            await grain.OnDeactivateAsync(default, CancellationToken.None);
            grain = Create();
            SetPrivateField(grain, "_host", null);
            await grain.OnActivateAsync(CancellationToken.None);
            Assert.Equal(events[1].SortableUniqueIdValue, GetPrivateField<string>(grain, "_durableSnapshotPosition"));
            Assert.Empty(GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds"));
            var duplicates = new[] { events[1], events[0] };
            await grain.AddEventsAsync(duplicates);
            await grain.EnqueueStreamEventsAsync(duplicates);
            Assert.Empty(GetPrivateField<List<SerializableEvent>>(grain, "_eventBuffer"));
            Assert.Empty(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents"));
            Assert.Empty(GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds"));
            Assert.Equal(2L, GetPrivateField<long>(grain, "_eventsProcessed"));
            Assert.False(persistent.State.RebuildRequired);
            Assert.Null(persistent.State.FaultEventId);
            Assert.Equal(0, retries);
            if (scenario == "activation-duplicate")
                Assert.True((await snapshots.ReadCheckpointSlotAsync(name, "1")).IsActive);
            else
                Assert.NotNull(await nonCas.GetLatestForVersionAsync(name, "1"));
            for (var i = 0; i < 6; i++) await Tick();
            Assert.Equal("VV", await Query());
            return;
        }
        if (scenario == "cache-eviction")
        {
            committed.Insert(0, events[0]);
            SetPrivateField(grain, "_processedEventIdCacheSize", 1);
            SetPrivateField(grain, "_catchUpBatchSize", 1);
            await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
            await grain.ProcessEventBatch([events[0]]);
            var pending = GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents");
            Assert.Equal(events[0].Id, Assert.Single(pending).Id);
            await Tick();
            Assert.Empty(pending);
            await Tick();
            await Tick();
            Assert.DoesNotContain(events[0].Id, GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds"));
            // A fresh duplicate after eviction reaches the drain and is rejected by the native wrapper.
            await InvokePrivateTaskAsync(grain, "EnqueuePendingStreamEventsAsync", [new[] { events[0] }, null]);
            Assert.Equal(events[0].Id, Assert.Single(pending).Id);
            SetPrivateField(grain, "_liveLastPosition", events[2].SortableUniqueIdValue);
            for (var i = 0; i < 5; i++) await Tick();
            Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
            Assert.Empty(pending);
            Assert.Equal(3L, GetPrivateField<long>(grain, "_eventsProcessed"));
            Assert.Equal(events[2].SortableUniqueIdValue, GetPrivateField<string>(grain, "_liveLastPosition"));
            Assert.True(await grain.PersistStateAsync());
            Assert.Equal(3L, persistent.State.EventsProcessed);
            Assert.Equal("VVV", await Query());
            return;
        }
        if (scenario == "final-empty-overflow")
        {
            committed.Clear();
            committed.Add(events[0]);
            SetPrivateField(grain, "_maxPendingStreamEvents", 1);
            SetPrivateField(grain, "_catchUpBatchSize", 1);
            SetPrivateField(grain, "_hotCatchUpPersistMaxFetchedEvents", 1);
            await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
            await Tick();
            for (var i = 0; i < 4; i++) await Tick();
            Assert.Equal(4, (await grain.GetCatchUpStatusAsync()).ConsecutiveEmptyBatches);
            store.AfterRead = async () =>
            {
                committed.AddRange(events[1..]);
                await grain.ProcessEventBatch(events[1..]);
            };
            await Tick();
            store.AfterRead = null;
            var status = await grain.GetCatchUpStatusAsync();
            Assert.True(status.IsActive);
            Assert.Equal(0, status.ConsecutiveEmptyBatches);
            Assert.Equal(events[2].Id, Assert.Single(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents")).Id);
            Assert.Equal(events[0].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            await Tick();
            Assert.Equal(events[1].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
            Assert.Contains(events[1].Id, GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds"));
            Assert.Equal(events[0].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            for (var i = 0; i < 6; i++) await Tick();
            Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
            Assert.True(await grain.PersistStateAsync());
            Assert.Equal(events[2].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            Assert.Equal("VVV", await Query());
            return;
        }
        if (scenario is "rebuild-add" or "rebuild-stream" or "rebuild-batch")
        {
            await InvokePrivateTaskAsync(grain, "TriggerDurableFullRebuildAsync", ["test"]);
            Assert.True(persistent.State.RebuildRequired);
            if (scenario == "rebuild-add") await grain.AddEventsAsync([events[2]]);
            else if (scenario == "rebuild-batch") await grain.ProcessEventBatch([events[2]]);
            else
            {
                await grain.EnqueueStreamEventsAsync([events[2]]);
                await InvokePrivateTaskAsync(grain, "FlushEventBufferAsync", [false, false]);
            }

            var pending = GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents");
            Assert.Equal(events[2].Id, Assert.Single(pending).Id);
            Assert.Equal("VV", await Query());
            Assert.Null(store.ReadSinceValues.First());
            Assert.Empty(pending);
            Assert.False(GetPrivateField<bool>(grain, "_externalRebuild"));
            return;
        }
        if (scenario is "steady-overflow" or "contained-overflow")
        {
            SetPrivateField(grain, "_catchUpBatchSize", 1);
            SetPrivateField(grain, "_maxPendingStreamEvents", 1);
            for (var i = 0; i < 6; i++)
                committed.Add(events[2] with
                {
                    Id = Guid.NewGuid(),
                    SortableUniqueIdValue = SortableUniqueId.Generate(DateTime.UtcNow.AddSeconds(i - 60), Guid.NewGuid())
                });
            await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
            var reads = 0;
            store.AfterRead = async () =>
            {
                var index = reads++;
                if (index >= committed.Count - 2) return;
                var receipt = committed[index + (scenario == "steady-overflow" ? 2 : 0)];
                await grain.ProcessEventBatch([receipt, receipt]);
            };
            for (var i = 0; i < 15; i++) await Tick();
            Assert.True(reads >= committed.Count);
            Assert.Equal(0, retries);
            Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
            Assert.True(await grain.PersistStateAsync());
            Assert.Equal(committed[^1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            Assert.Equal(new string('V', committed.Count), await Query());
            return;
        }
        var overflow = scenario is "overflow" or "replay-overflow";
        if (overflow || scenario is "processed-pending" or "ahead-overflow" or "retry-with-older-receipt")
        {
            SetPrivateField(grain, "_catchUpBatchSize", 1);
            if (!overflow) SetPrivateField(grain, "_hotCatchUpPersistMaxFetchedEvents", 1);
            await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
            if (scenario == "processed-pending")
            {
                await InvokePrivateTaskAsync(grain, "DeliverStreamAsync", [events[1..2]]);
                Assert.Equal(events[1].Id, Assert.Single(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents")).Id);
            }
            await Tick();
            if (!overflow) Assert.Equal(events[1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            if (scenario == "retry-with-older-receipt")
            {
                SetPrivateField(grain, "_maxPendingStreamEvents", 1);
                var missed = events[2] with
                {
                    Id = Guid.NewGuid(),
                    SortableUniqueIdValue = SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-3.5), Guid.NewGuid())
                };
                var observedRetry = false;
                store.AfterRead = async () =>
                {
                    committed.Insert(0, events[0]);
                    committed.Insert(2, missed);
                    await grain.ProcessEventBatch([missed, events[2], events[0]]);
                    Assert.Contains(missed.Id, GetPrivateField<Dictionary<Guid, string>>(grain, "_evictedDuringRead").Keys);
                    Assert.Equal(events[2].Id, Assert.Single(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents")).Id);
                    observedRetry = true;
                };
                await Tick();
                store.AfterRead = null;
                Assert.True(observedRetry); // A callback assertion can be caught as a store read failure.
                Assert.Equal(1, retries);
                Assert.False(persistent.State.RebuildRequired);
                await Reload();
                for (var i = 0; i < 8; i++) await Tick();
                Assert.Equal("VVV", await Query());
                Assert.False(persistent.State.RebuildRequired);
                return;
            }
            if (scenario == "ahead-overflow")
            {
                SetPrivateField(grain, "_maxPendingStreamEvents", 1);
                await grain.ProcessEventBatch([events[2], events[2]]);
                Assert.False(persistent.State.RebuildRequired);
                Assert.True((await snapshots.ReadCheckpointSlotAsync(name, "1")).IsActive);
                Assert.Equal(0, retries);
                for (var i = 0; i < 5; i++) await Tick();
                Assert.Equal("VV", await Query());
                return;
            }
            if (overflow)
            {
                SetPrivateField(grain, "_maxPendingStreamEvents", 1);
                committed.Insert(0, events[0]);
                await InvokePrivateTaskAsync(grain, "DeliverStreamAsync", [new[] { events[0], events[2] }]);
                Assert.True(persistent.State.RebuildRequired);
            }
            else
            {
                Assert.Empty(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents"));
                Assert.Empty(GetPrivateField<Dictionary<Guid, LinkedListNode<SerializableEvent>>>(grain, "_pendingExternalById"));
                memory.SetUnavailable(true);
                await Tick();
                Assert.Equal(1, retries);
                Assert.False(persistent.State.RebuildRequired);
                Assert.True((await snapshots.ReadCheckpointSlotAsync(name, "1")).IsActive);
                memory.SetUnavailable(false);
            }
            await Reload();
            Assert.Equal(overflow, persistent.State.RebuildRequired);
            if (scenario == "replay-overflow")
            {
                committed.RemoveAt(0);
                await Tick();
                Assert.Equal(events[1].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
                committed.Insert(0, events[0]);
                for (var i = 0; i < 3; i++)
                    await grain.ProcessEventBatch([events[0], events[2]]);
                Assert.Equal(1, retries);
                await Tick();
                Assert.Equal(events[2].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
                for (var i = 0; i < 5; i++) await Tick();
                Assert.True(persistent.State.RebuildRequired);
                Assert.Equal(2, retries);
                await Reload();
            }
            for (var i = 0; i < 8; i++) await Tick();
            Assert.Equal(overflow ? "VVV" : "VV", await Query());
            Assert.False(persistent.State.RebuildRequired);
            return;
        }
        await grain.AddEventsAsync([events[1]]);
        if (parkHead)
        {
            SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 0);
            await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
            var readingHead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var head = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lazyStore!.ReadHead = () => { readingHead.TrySetResult(); return head.Task; };
            GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").Arm();
            var query = Query();
            await readingHead.Task.WaitAsync(TimeSpan.FromSeconds(5));
            memory.SetUnavailable(true);
            await Tick();
            Assert.True(GetPrivateField<bool>(grain, "_reloadInProgress"));
            if (scenario == "head-rebuild")
            {
                persistent.State.RebuildRequired = true;
                GetPrivateField<CoordinatedGrainStateStore>(grain, "_stateStore").AdoptProviderStateAsCommitted();
            }
            head.SetResult(events[2].SortableUniqueIdValue);
            if (scenario == "head-rebuild")
                await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => query.WaitAsync(TimeSpan.FromSeconds(5)));
            else
                Assert.Equal("V", await query.WaitAsync(TimeSpan.FromSeconds(5)));
            return;
        }
        if (scenario is "refresh-read-failure" or "refresh-enumeration-failure")
        {
            committed.RemoveAt(1);
            if (lazyStore != null) lazyStore.FailEnumeration = true;
            else store.AfterRead = () => Task.FromException(new IOException("Store unavailable"));
            await Assert.ThrowsAsync<IOException>(() => grain.RefreshAsync());
            Assert.Equal(0, (await grain.GetCatchUpStatusAsync()).ConsecutiveEmptyBatches);
            if (lazyStore != null) lazyStore.FailEnumeration = false;
            var timer = GetPrivateField<ManuallyTickedCatchUpTimer>(grain, "_catchUpTimer");
            Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);
            await grain.AddEventsAsync([events[2]]);
            var pending = GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents");
            Assert.Equal(events[2].Id, Assert.Single(pending).Id);
            store.AfterRead = null;
            for (var i = 0; i < 8 && !timer.IsDisposed; i++) await timer.TickAsync();
            Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
            Assert.Empty(pending);
            Assert.Equal("VV", await Query());
            return;
        }
        if (scenario is "background-add" or "background-stream" or "background-batch")
        {
            await grain.PersistStateAsync();
            Assert.Equal(events[1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [false]);
            Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);
            Assert.False(GetPrivateField<bool>(grain, "_restoredCatchUpPending"));
            committed.Insert(0, events[0]);
            if (scenario == "background-add")
                await grain.AddEventsAsync([events[0]]);
            else if (scenario == "background-stream") await grain.EnqueueStreamEventsAsync([events[0]]);
            else await grain.ProcessEventBatch([events[0]]);
            Assert.False(persistent.State.RebuildRequired);
            Assert.Empty(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents"));
            await grain.OnDeactivateAsync(default, CancellationToken.None);
            grain = Create();
            SetPrivateField(grain, "_host", null);
            await grain.OnActivateAsync(CancellationToken.None);
            for (var i = 0; i < 6; i++) await Tick();
            Assert.Equal("VV", await Query());
            return;
        }
        if (scenario == "healthy-duplicate")
        {
            await grain.PersistStateAsync();
            Assert.Equal(events[1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            await grain.AddEventsAsync([events[1]]);
            Assert.False(persistent.State.RebuildRequired);
            Assert.Equal(0, retries);
            Assert.Equal("V", await Query());
            return;
        }
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        persistent.NextWrite = () => { writing.SetResult(); return release.Task; };
        var saving = grain.PersistStateAsync();
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        memory.SetUnavailable(true);
        var failed = grain.AddEventsAsync([events[scenario == "early" ? 0 : 2]]);
        var retryFault = InvokePrivateTaskAsync(grain, "RetryFaultPersistAsync");
        Assert.False(failed.IsCompleted);
        Assert.False(retryFault.IsCompleted);
        release.SetResult();
        await saving;
        await retryFault.WaitAsync(TimeSpan.FromSeconds(5));
        if (scenario == "early")
        {
            await failed;
            Assert.Equal(0, retries);
            Assert.False(persistent.State.RebuildRequired);
            Assert.Equal("V", await Query());
            return;
        }
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => failed);
        Assert.Equal(1, retries);
        if (scenario == "latched-duplicate")
        {
            await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => grain.AddEventsAsync([events[1]]));
            Assert.False(persistent.State.RebuildRequired);
        }
        Assert.Equal("V", await Query());
        if (scenario == "snapshot")
        {
            Assert.NotEmpty(await grain.GetSnapshotJsonAsync());
            GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").Arm();
        }

        if (scenario == "late-stream")
            await InvokePrivateTaskAsync(grain, "DeliverStreamAsync", [events[..1]]);
        if (scenario == "late-add")
            await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => grain.AddEventsAsync([events[0]]));
        if (scenario is "late-stream" or "late-add") Assert.False(persistent.State.RebuildRequired);
        if (scenario == "marker")
        {
            persistent.State.RebuildRequired = true;
            GetPrivateField<CoordinatedGrainStateStore>(grain, "_stateStore").AdoptProviderStateAsCommitted();
        }
        if (scenario == "tombstone")
        {
            var slot = await snapshots.ReadCheckpointSlotAsync(name, "1");
            await snapshots.InvalidateWithTombstoneAsync(name, "1", CheckpointExpectation.FromSlot(slot));
        }

        if (scenario is "deactivate" or "late-stream" or "activation-add")
        {
            var writes = persistent.WriteCalls;
            await grain.OnDeactivateAsync(default, CancellationToken.None);
            Assert.Equal(writes, persistent.WriteCalls);
            grain = Create();
            SetPrivateField(grain, "_host", null);
            await grain.OnActivateAsync(CancellationToken.None);
        }
        else if (scenario == "corrupt")
        {
            for (var i = 0; i < MultiProjectionGrain.MaxConsecutiveRestoreFailures; i++)
            {
                Assert.False(persistent.State.RebuildRequired);
                await Reload();
            }
            Assert.True(persistent.State.RebuildRequired);
        }
        else if (scenario == "snapshot" || queued)
        {
            snapshots.ParkNextRead = true;
            var reload = Reload();
            await snapshots.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var apply = scenario switch
            {
                "queued-stream" => InvokePrivateTaskAsync(grain, "DeliverStreamAsync", [events[..1]]),
                "queued-add" => Assert.ThrowsAsync<ExternalValueUnavailableException>(() => grain.AddEventsAsync(events[..1])),
                _ => Assert.ThrowsAsync<ExternalValueUnavailableException>(() => grain.AddEventsAsync([]))
            };
            Assert.False(apply.IsCompleted);
            Assert.Equal("V", await Query());
            snapshots.ReleaseRead.SetResult();
            await Task.WhenAll(reload, apply);
            Assert.False(persistent.State.RebuildRequired);
            Assert.Equal(1, retries);
        }
        else await Reload();

        if (scenario is "marker" or "tombstone")
        {
            Assert.True(persistent.State.RebuildRequired);
            var writes = persistent.WriteCalls;
            await Tick();
            Assert.Equal(2, retries);
            await Assert.ThrowsAsync<InvalidOperationException>(() => grain.GetStateAsync());
            await Reload();
            Assert.Equal(writes, persistent.WriteCalls);
        }
        else if (scenario == "snapshot") Assert.Equal("V", await Query());

        memory.SetUnavailable(false);
        if (scenario == "activation-add")
        {
            // A is durable. Suspend the read of B before delivering the already safe C.
            var c = new SerializableEvent("{}"u8.ToArray(),
                SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-1), Guid.NewGuid()), Guid.NewGuid(),
                new EventMetadata("aggregate", "command", "test"), [], "Referenced");
            committed.Add(c);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.AfterRead = () => { entered.SetResult(); return resume.Task; };
            var suspended = Tick();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(events[1].SortableUniqueIdValue, store.ReadSinceValues.Last());
            await grain.AddEventsAsync([c]);
            await grain.PersistStateAsync();
            Assert.Equal(events[1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            Assert.Equal(c.Id, Assert.Single(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents")).Id);

            // Restart from the durable checkpoint before the old read can apply anything.
            store.AfterRead = null;
            await grain.OnDeactivateAsync(default, CancellationToken.None);
            resume.SetResult();
            await suspended;
            grain = Create();
            SetPrivateField(grain, "_host", null);
            await grain.OnActivateAsync(CancellationToken.None);
            for (var i = 0; i < 6; i++) await Tick();
            Assert.Equal("VVV", await Query());
            Assert.Equal(c.SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            return;
        }
        if (scenario is "restored-add" or "restored-batch")
        {
            var later = new SerializableEvent("{}"u8.ToArray(),
                SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-1), Guid.NewGuid()), Guid.NewGuid(),
                new EventMetadata("aggregate", "command", "test"), [], "Referenced");
            committed.Add(later);
            if (scenario == "restored-add") await grain.AddEventsAsync([later]);
            else await grain.ProcessEventBatch([later]);
            await grain.PersistStateAsync();
            Assert.Equal(events[1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            Assert.Equal("V", await Query());
            for (var i = 0; i < 6; i++) await Tick();
            Assert.Equal("VVV", await Query());
            Assert.Equal(later.SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            return;
        }
        SetPrivateField(grain, "_hotCatchUpPersistMaxFetchedEvents", 1);
        if (scenario == "restored-deactivate")
        {
            committed.Insert(0, events[0]);
            await InvokePrivateTaskAsync(grain, "DeliverStreamAsync", [events[..1]]);
            Assert.False(persistent.State.RebuildRequired);
            await grain.OnDeactivateAsync(default, CancellationToken.None);
            grain = Create();
            SetPrivateField(grain, "_host", null);
            await grain.OnActivateAsync(CancellationToken.None);
            for (var i = 0; i < 6; i++) await Tick();
            Assert.Equal("VV", await Query());
            return;
        }
        if (scenario == "read-failures")
        {
            store.AfterRead = () => Task.FromException(new IOException("Store unavailable"));
            for (var i = 0; i < 7; i++) await Tick();
            Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);
            Assert.True(GetPrivateField<bool>(grain, "_restoredCatchUpPending"));
            store.AfterRead = null;
        }
        if (scenario is "read-overflow" or "restored-persist")
        {
            SetPrivateField(grain, "_maxPendingStreamEvents", 1);
            var middle = new SerializableEvent("{}"u8.ToArray(),
                SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-3.5), Guid.NewGuid()), Guid.NewGuid(),
                new EventMetadata("aggregate", "command", "test"), [], "Referenced");
            store.AfterRead = async () =>
            {
                committed.Insert(1, middle);
                if (scenario == "restored-persist")
                {
                    // Preserve this persist/replay interleaving independently of the redelivery policy.
                    CatchUpProductionTestHooks.RequestRebuildOnReceipt(middle.Id);
                    await grain.ProcessEventBatch([middle]);
                }
                else await grain.ProcessEventBatch([middle, events[2]]);
            };
            await Tick();
            store.AfterRead = null;
            Assert.Equal(events[1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            if (scenario == "restored-persist")
            {
                Assert.Equal(events[2].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
                await grain.PersistStateAsync();
                Assert.Equal(events[1].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
            }
            else
            {
                Assert.True(GetPrivateField<bool>(grain, "_retryExternalReplay"));
                Assert.Equal(2, retries);
                await Reload();
            }
            for (var i = 0; i < 6; i++) await Tick();
            Assert.Equal("VVV", await Query());
            return;
        }
        await Tick();
        if (lateCommit)
        {
            Assert.Equal(events[2].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
            var late = new SerializableEvent("{}"u8.ToArray(),
                SortableUniqueId.Generate(DateTime.UtcNow.AddSeconds(-15), Guid.NewGuid()), Guid.NewGuid(),
                new EventMetadata("aggregate", "command", "test"), [], "Referenced");
            committed.Insert(1, late);
            await InvokePrivateTaskAsync(grain, "DeliverStreamAsync", [new[] { late }]);
            Assert.Equal(late.Id, Assert.Single(GetPrivateField<LinkedList<SerializableEvent>>(grain, "_pendingExternalEvents")).Id);
        }
        if (scenario == "poison")
        {
            Assert.NotNull(persistent.State.FaultMessage);
            Assert.Equal(1, retries);
            var faultedHost = GetPrivateField<IProjectionActorHost>(grain, "_host");
            var poison = events[2];
            Assert.Equal(poison.Id.ToString(), persistent.State.FaultEventId);
            Assert.True(GetPrivateField<bool>(grain, "_restoredCatchUpPending"));

            committed.Insert(0, events[0]);
            await InvokePrivateTaskAsync(grain, "DeliverStreamAsync", [events[..1]]);
            Assert.Equal(poison.Id.ToString(), persistent.State.FaultEventId);
            Assert.Equal(poison.SortableUniqueIdValue, persistent.State.FaultPosition);
            Assert.False(persistent.State.RebuildRequired);
            Assert.True((await snapshots.ReadCheckpointSlotAsync(name, "1")).IsActive);
            Assert.Same(faultedHost, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            Assert.Equal(1, retries);
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => grain.GetStateAsync());
            Assert.Contains(poison.SortableUniqueIdValue, failure.Message);

            committed[^1] = poison with { Payload = "{}"u8.ToArray() };
            await InvokePrivateTaskAsync(grain, "ResetProjectionFaultCoreAsync",
                [new ResetProjectionFaultRequest(name, poison.Id.ToString(), poison.SortableUniqueIdValue)]);
            Assert.Null(persistent.State.FaultEventId);
            Assert.Equal("VVV", await Query());
            return;
        }
        for (var i = 0; i < 5; i++) await Tick();
        Assert.False(persistent.State.RebuildRequired);
        Assert.Equal(lateCommit ? "VVV" : "VV", await Query());
        if (lateCommit) return;
        Assert.Equal(events[2].SortableUniqueIdValue, persistent.State.LastSortableUniqueId);
    }
}
