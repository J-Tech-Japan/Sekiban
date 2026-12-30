using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Orleans;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Storage.Checkpoints;
using Microsoft.Extensions.Options;
using ResultBoxes;
using Sekiban.Dcb;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.ColdEvents;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Orleans.Serialization;
using Sekiban.Dcb.Runtime.Native;
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Tags;
using Xunit;
using Sekiban.Dcb.TestSupport;

namespace Sekiban.Dcb.Orleans.Tests;

/// <summary>
///     Production-path killing tests for the catch-up completion/persist seam. These tests drive public RefreshAsync,
///     which reaches the real enumerable or streaming reader and the real common post-fetch seam. They deliberately do
///     not call the private persist-decision function in isolation.
/// </summary>
public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleHost_BlockedPersists_LogDebugOnly_KeepLastGoodAndMarker(bool streaming)
    {
        var checkpoints = new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore();
        var logger = new DurableRebuildMarkerPersistTests.ObligationLogger();
        var host = new ProductionCatchUpProjectionHost { FailInitialStateRead = false, SafeVersion = 1 };
        var state = new RecordingPersistentState<MultiProjectionGrainState>();
        var directory = Path.Combine(Path.GetTempPath(), "sekiban-g156-" + Guid.NewGuid().ToString("N"));
        var manager = streaming ? new TempFileSnapshotManager(new SnapshotTempFileOptions { TempDirectory = directory },
            NullLogger<TempFileSnapshotManager>.Instance) : null;
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), host, checkpointStore: checkpoints,
            persistentState: state, logger: logger, tempFileSnapshotManager: manager,
            actorOptions: new GeneralMultiProjectionActorOptions { SkipPersistWhenSafeCheckpointUnchanged = false, UseStreamingSnapshotIO = streaming });
        SetPrivateField(grain, "_hostIsPristine", false);
        try
        {
            _ = await grain.PersistStateAsync().AsResultBoxAsync();
            var active = (await checkpoints.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync()).GetValue();
            var invalidation = await checkpoints.InvalidateWithTombstoneAsync("production-catch-up", "v1", CheckpointExpectation.FromSlot(active));
            Assert.Equal(CheckpointCasStatus.Committed, invalidation.Status);
            _ = await grain.PersistStateAsync().AsResultBoxAsync();
            Assert.Single(logger.Entries, e => e == (LogLevel.Warning, MultiProjectionLogEvents.StaleCheckpointHost.Id));
            Assert.Single(logger.Entries, e => e.Item1 >= LogLevel.Warning);
            var lastGood = state.State.LastGoodSafeVersion;
            var lastGoodEvents = state.State.LastGoodEventsProcessed;
            var writes = state.WriteCalls;
            for (var i = 0; i < 3; i++)
            {
                _ = await grain.PersistStateAsync().AsResultBoxAsync();
                Assert.Equal(invalidation.ResultingSlot, (await checkpoints.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync()).GetValue());
                Assert.Equal(lastGood, state.State.LastGoodSafeVersion);
                Assert.Equal(lastGoodEvents, state.State.LastGoodEventsProcessed);
                Assert.False(state.State.RebuildRequired);
                Assert.Null(state.State.FaultEventId);
            }
            Assert.Equal(writes, state.WriteCalls);
            Assert.Single(logger.Entries, e => e.Item1 >= LogLevel.Warning);
            Assert.Contains(logger.Entries, e => e.Item1 == LogLevel.Debug);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task StaleHost_ParkedStoreRead_SupersededHostCannotSaveAfterStaleMarkMoves()
    {
        var timeout = TimeSpan.FromMinutes(2);
        var checkpoints = new ParkedCheckpointReadStore();
        var h1 = new ProductionCatchUpProjectionHost { FailInitialStateRead = false, SafeVersion = 10 };
        var h2 = new ProductionCatchUpProjectionHost { FailInitialStateRead = false, SafeVersion = 2 };
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), h1, checkpointStore: checkpoints,
            actorOptions: new GeneralMultiProjectionActorOptions { SkipPersistWhenSafeCheckpointUnchanged = false },
            hostFactory: new ProductionCatchUpProjectionHostFactory(h2));
        SetPrivateField(grain, "_hostIsPristine", false);

        async Task PersistAsync()
        {
            var result = await grain.PersistStateAsync().AsResultBoxAsync().WaitAsync(timeout);
            Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.GetException().ToString());
        }
        async Task<CheckpointSlot> ReadAsync() =>
            (await checkpoints.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync().WaitAsync(timeout)).GetValue();
        async Task InvalidateAsync(CheckpointSlot slot)
        {
            var result = await checkpoints.InvalidateWithTombstoneAsync("production-catch-up", "v1",
                CheckpointExpectation.FromSlot(slot)).WaitAsync(timeout);
            Assert.Equal(CheckpointCasStatus.Committed, result.Status);
        }
        async Task<byte[]> PayloadAsync(MultiProjectionStateRecord record)
        {
            await using var stream = (await checkpoints.OpenStateDataReadStreamAsync(record).AsResultBoxAsync().WaitAsync(timeout)).GetValue();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes).WaitAsync(timeout);
            return bytes.ToArray();
        }

        await PersistAsync();
        checkpoints.ParkNextRead = true;
        var delayedH1 = grain.PersistStateAsync().AsResultBoxAsync();
        try
        {
            // Capture H1, then stop in CanSaveToExternalStoreAsync before it can serialize or enter the CAS gate.
            await checkpoints.ReadEntered.Task.WaitAsync(timeout);
            await InvalidateAsync(await ReadAsync());
            await PersistAsync(); // A second H1 persist rejects gen0, adopts gen1, and marks H1 stale.
            Assert.Same(h1, GetPrivateField<IProjectionActorHost>(grain, "_staleCheckpointHost"));

            var queryEntry = (Task<Exception?>)InvokePrivate(grain, "ResolveRebuildBeforeQueryAsync", [])!;
            Assert.Null(await queryEntry.WaitAsync(timeout));
            Assert.Same(h2, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            // The recreated host represents the rebuilt checkpoint; allow its real persist to commit gen1.
            SetPrivateField(grain, "_hostIsPristine", false);
            await PersistAsync();
            var rebuilt = await ReadAsync();
            Assert.True(rebuilt.IsActive);
            Assert.Equal(1, rebuilt.Generation);
            Assert.Equal(2, rebuilt.Record!.EventsProcessed);

            await InvalidateAsync(rebuilt);
            await PersistAsync(); // H2's next commit rejects gen1 and moves the stale mark to H2.
            Assert.Same(h2, GetPrivateField<IProjectionActorHost>(grain, "_staleCheckpointHost"));
            var before = await ReadAsync();
            Assert.True(before.IsTombstoned);
            Assert.Equal(2, before.Generation);
            Assert.True(h1.SafeVersion >= before.Record!.EventsProcessed); // The count guard cannot save us.
            var payload = await PayloadAsync(before.Record);
            var h1SnapshotWrites = h1.SnapshotWriteCalls;

            checkpoints.ReleaseRead.TrySetResult();
            var resumed = await delayedH1.WaitAsync(timeout);
            Assert.True(resumed.IsSuccess, resumed.IsSuccess ? "" : resumed.GetException().ToString());
            var after = await ReadAsync();
            Assert.Equal(before.Generation, after.Generation);
            Assert.Equal(before.Revision, after.Revision);
            Assert.Equal(before.Lifecycle, after.Lifecycle);
            Assert.Equal(before.Record.EventsProcessed, after.Record!.EventsProcessed);
            Assert.Equal(before.Record, after.Record);
            Assert.Equal(payload, await PayloadAsync(after.Record));
            Assert.Equal(h1SnapshotWrites, h1.SnapshotWriteCalls);
        }
        finally
        {
            checkpoints.ReleaseRead.TrySetResult();
            await delayedH1.WaitAsync(timeout);
        }
    }

    // Rebind only the read interface method; all payload and generation-aware CAS operations delegate to the
    // existing in-memory store. Consume the gate before awaiting so interleaving persists remain unblocked.
    private sealed class ParkedCheckpointReadStore : Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore,
        IMultiProjectionStateStore
    {
        public Func<MultiProjectionStateRecord?, MultiProjectionStateRecord?>? TransformRead { get; set; }
        public bool ParkNextRead { get; set; }
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<MultiProjectionStateRecord?> IMultiProjectionStateStore.GetLatestForVersionAsync(
            string projectorName, string projectorVersion, CancellationToken cancellationToken)
        {
            if (ParkNextRead)
            {
                ParkNextRead = false;
                ReadEntered.TrySetResult();
                await ReleaseRead.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
            }
            var record = await base.GetLatestForVersionAsync(projectorName, projectorVersion, cancellationToken)
                .WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
            return TransformRead is null ? record : TransformRead(record);
        }
    }

    [Fact]
    public async Task StaleHost_ParkedOperatorReset_InterleavedPoisonPreservesFaultAndHost()
    {
        var timeout = TimeSpan.FromMinutes(2);
        using var services = new ServiceCollection().AddSingleton(ProjectionFaultOrleansTests.CreateDomain())
            .AddSekibanDcbNativeRuntime().BuildServiceProvider();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var name = ProjectionFaultOrleansTests.FaultTestProjector.MultiProjectorName;
        var version = ProjectionFaultOrleansTests.FaultTestProjector.MultiProjectorVersion;
        var stale = factory.Create(name);
        var checkpoints = new CountingCheckpointWriteStore();
        var state = new RecordingPersistentState<MultiProjectionGrainState>();
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), stale, processedEvents: [],
            persistentState: state, checkpointStore: checkpoints,
            actorOptions: new GeneralMultiProjectionActorOptions { SkipPersistWhenSafeCheckpointUnchanged = false },
            hostFactory: factory);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        await grain.AddEventsAsync([ProjectionFaultOrleansTests.Event(false, 1_000)]).WaitAsync(timeout);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync().WaitAsync(timeout)).IsSuccess);
        var active = (await checkpoints.ReadCheckpointSlotAsync(name, version).AsResultBoxAsync().WaitAsync(timeout)).GetValue();
        Assert.True(active.IsActive);
        var invalidated = await checkpoints.InvalidateWithTombstoneAsync(name, version,
            CheckpointExpectation.FromSlot(active)).WaitAsync(timeout);
        Assert.Equal(CheckpointCasStatus.Committed, invalidated.Status);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync().WaitAsync(timeout)).IsSuccess);
        Assert.Same(stale, GetPrivateField<IProjectionActorHost>(grain, "_staleCheckpointHost"));
        Assert.Null(stale.CurrentFault);
        var writes = checkpoints.WriteCalls;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.NextWrite = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(timeout);
        };
        // No other write is in flight: this parks the OperatorReset candidate before it is committed.
        var reset = (Task<Exception?>)InvokePrivate(grain, "ResolveRebuildBeforeQueryAsync", [])!;
        try
        {
            await entered.Task.WaitAsync(timeout);
            Assert.False(reset.IsCompleted);
            var poison = ProjectionFaultOrleansTests.Event(true, 2_000);
            // The public apply path, like the Interleave=true flush timer, does not acquire the catch-up gate.
            // Use the real native projector's throwing fold; never inject a fault descriptor into the host.
            await Assert.ThrowsAnyAsync<Exception>(() => grain.AddEventsAsync([poison]).WaitAsync(timeout));
            var fault = Assert.IsType<ProjectionFaultDescriptor>(stale.CurrentFault);
            Assert.Equal(poison.Id, fault.EventId);
            Assert.Equal(poison.SortableUniqueIdValue, fault.Position);
            Assert.Contains("poison event", fault.Message);
            Assert.False(reset.IsCompleted);
            release.TrySetResult();
            Assert.Null(await reset.WaitAsync(timeout));
            Assert.Same(stale, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            Assert.Same(fault, stale.CurrentFault);

            var query = await grain.GetSnapshotJsonAsync().AsResultBoxAsync().WaitAsync(timeout);
            Assert.False(query.IsSuccess);
            var error = Assert.IsType<SekibanProjectionFaultException>(query.GetException());
            Assert.Equal(poison.Id, error.Fault.EventId);
            _ = await grain.PersistStateAsync().AsResultBoxAsync().WaitAsync(timeout);
            Assert.Equal(poison.Id.ToString(), state.State.FaultEventId);
            Assert.Equal(poison.SortableUniqueIdValue, state.State.FaultPosition);
            Assert.Contains("poison event", state.State.FaultMessage);
            var committed = await grain.TryGetProjectionFaultAsync().AsResultBoxAsync().WaitAsync(timeout);
            Assert.True(committed.IsSuccess);
            Assert.True(committed.GetValue().HasFault);
            Assert.Equal(poison.Id, committed.GetValue().Fault!.FaultEventId);
            Assert.Equal(writes, checkpoints.WriteCalls);
            Assert.Equal(invalidated.ResultingSlot,
                (await checkpoints.ReadCheckpointSlotAsync(name, version).AsResultBoxAsync().WaitAsync(timeout)).GetValue());
        }
        finally
        {
            release.TrySetResult();
            await reset.WaitAsync(timeout);
        }
    }

    private sealed class CountingCheckpointWriteStore : Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore,
        IGenerationAwareCheckpointStore
    {
        public int WriteCalls { get; private set; }

        Task<CheckpointCasOutcome> IGenerationAwareCheckpointStore.ConditionalUpsertAsync(
            MultiProjectionStateWriteRequest payload, Stream stream, CheckpointExpectation expectation,
            int offloadThresholdBytes, CancellationToken cancellationToken)
        {
            WriteCalls++;
            return base.ConditionalUpsertAsync(payload, stream, expectation, offloadThresholdBytes, cancellationToken);
        }

        Task<CheckpointCasOutcome> IGenerationAwareCheckpointStore.CommitRebuiltAsync(
            MultiProjectionStateWriteRequest payload, Stream stream, CheckpointExpectation expectation,
            int offloadThresholdBytes, CancellationToken cancellationToken)
        {
            WriteCalls++;
            return base.CommitRebuiltAsync(payload, stream, expectation, offloadThresholdBytes, cancellationToken);
        }
    }

    [Fact]
    public async Task StaleHost_ParkedCatchUp_BlocksQueryReset_CompletionCannotSaveReplacement()
    {
        var checkpoints = new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore();
        var log = new CatchUpCompletionLogger();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ProductionCatchUpEventStore([1, 0], entered, release);
        var stale = new ProductionCatchUpProjectionHost { AllowApply = true, FailInitialStateRead = false, SafeVersion = 1 };
        var fresh = new ProductionCatchUpProjectionHost { AllowApply = true, FailInitialStateRead = false };
        var grain = CreateGrain(store, stale, processedEvents: [], checkpointStore: checkpoints, logger: log,
            actorOptions: new GeneralMultiProjectionActorOptions { SkipPersistWhenSafeCheckpointUnchanged = false },
            hostFactory: new ProductionCatchUpProjectionHostFactory(fresh));
        SetPrivateField(grain, "_hostIsPristine", false);
        _ = await grain.PersistStateAsync().AsResultBoxAsync();
        var active = (await checkpoints.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync()).GetValue();
        var invalidated = await checkpoints.InvalidateWithTombstoneAsync("production-catch-up", "v1", CheckpointExpectation.FromSlot(active));
        Assert.Equal(CheckpointCasStatus.Committed, invalidated.Status);
        _ = await grain.PersistStateAsync().AsResultBoxAsync(); // real rejection adopts the peer's generation
        var tomb = (await checkpoints.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync()).GetValue();
        var catchUp = grain.RefreshAsync();
        Task<Exception?>? queryEntry = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            queryEntry = (Task<Exception?>)InvokePrivate(grain, "ResolveRebuildBeforeQueryAsync", [])!;
            await Task.WhenAny(queryEntry, Task.Delay(100));
            Assert.False(queryEntry.IsCompleted, "query must wait for the read holding the catch-up gate");
            Assert.Same(stale, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            release.TrySetResult();
            await catchUp.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Null(await queryEntry.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal(store.Events.Select(e => e.Id), stale.AppliedEventIds);
            Assert.Empty(fresh.AppliedEventIds);
            Assert.Same(fresh, GetPrivateField<IProjectionActorHost>(grain, "_host"));
            Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsProcessed"));
            Assert.Null(GetCatchUpCurrentPosition(grain));
            // CompleteCatchUp attempted its pending-tombstone persist before releasing the gate. No commit escaped.
            Assert.Equal(tomb, (await checkpoints.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync()).GetValue());
            Assert.Equal(new[] { "catch_up_complete" }, log.Reasons);
            Assert.Equal(2, stale.SnapshotWriteCalls); // initial save + rejected save, no serialization on completion
            Assert.Equal(0, fresh.SnapshotWriteCalls);
        }
        finally
        {
            release.TrySetResult();
            await catchUp.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_completion_commits_pending_tombstone_once_then_skips_final_persist(bool fallback)
    {
        var store = new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore();
        var log = new CatchUpCompletionLogger();
        var host = new ProductionCatchUpProjectionHost { FailInitialStateRead = false, SafeVersion = 50 };
        var grain = CreateGrain(new CursorAwareProductionCatchUpEventStore([]), host,
            checkpointStore: store, logger: log,
            actorOptions: new GeneralMultiProjectionActorOptions { SkipPersistWhenSafeCheckpointUnchanged = false });
        SetPrivateField(grain, "_hostIsPristine", false);
        var persisted = await grain.PersistStateAsync().AsResultBoxAsync();
        Assert.True(persisted.IsSuccess, persisted.IsSuccess ? "" : persisted.GetException().ToString());
        Assert.True(persisted.GetValue());
        var active = (await store.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync()).GetValue();
        Assert.True(active.IsActive);
        var invalidated = await store.InvalidateWithTombstoneAsync("production-catch-up", "v1",
            CheckpointExpectation.FromSlot(active));
        Assert.Equal(CheckpointCasStatus.Committed, invalidated.Status);
        var coordinator = GetPrivateFieldValue(grain, "_checkpointMutation")!;
        coordinator.GetType().GetMethod("AdoptTombstone")!.Invoke(coordinator, [invalidated.ResultingSlot!]);

        if (fallback) await TickAsync(grain);
        else await grain.RefreshAsync();

        Assert.Equal(new[] { "catch_up_complete" }, log.Reasons);
        Assert.True((await store.ReadCheckpointSlotAsync("production-catch-up", "v1").AsResultBoxAsync()).GetValue().IsActive);
        Assert.False((bool)coordinator.GetType().GetProperty("PendingRebuiltCommit")!.GetValue(coordinator)!);

        await grain.RefreshAsync();
        Assert.Equal(new[] { "catch_up_complete", "none" }, log.Reasons);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_completion_does_not_attempt_persist_without_a_pending_tombstone(bool pendingWithActiveSlot)
    {
        var log = new CatchUpCompletionLogger();
        var host = new ProductionCatchUpProjectionHost { FailInitialStateRead = false };
        var grain = CreateGrain(new ProductionCatchUpEventStore([0]), host,
            checkpointStore: new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore(), logger: log);
        SetPrivateField(grain, "_hostIsPristine", false);
        var coordinator = GetPrivateFieldValue(grain, "_checkpointMutation")!;
        if (pendingWithActiveSlot)
        {
            // Manufacture the inconsistent pending flag after a peer's Active slot was adopted. Testing the
            // decision directly here also proves the tombstone predicate, even when persistence could skip writes.
            coordinator.GetType().GetMethod("AdoptTombstone")!.Invoke(coordinator, [new CheckpointSlot(
                true, 2, "peer-revision", CheckpointLifecycle.Active, null)]);
            Assert.True((bool)coordinator.GetType().GetProperty("PendingRebuiltCommit")!.GetValue(coordinator)!);
        }

        await grain.RefreshAsync();

        Assert.Equal(new[] { "none" }, log.Reasons);
    }

    [Fact]
    public async Task Native_unsafe_only_restart_null_inferred_lease_reacquires_safe_checkpoint_before_Ensure()
    {
        ForceFullResumeClusterTests.Env.Reset();
        using var services = new ServiceCollection().AddSingleton(ForceFullResumeClusterTests.Env.Domain)
            .AddSekibanDcbNativeRuntime().BuildServiceProvider();
        var options = new GeneralMultiProjectionActorOptions { SafeWindowMs = 300_000 };
        var host = services.GetRequiredService<IProjectionActorHostFactory>().Create(
            ForceFullResumeClusterTests.CountProjector.MultiProjectorName, options);
        var events = Enumerable.Range(0, 20).Select(i => new SerializableEvent(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ForceFullResumeClusterTests.Counted($"e{i}"))),
            SortableUniqueId.Generate(DateTime.UtcNow.AddSeconds(-10).AddMilliseconds(i), Guid.NewGuid()),
            Guid.NewGuid(), new EventMetadata("aggregate", "command", "test"), [], "Counted")).ToArray();
        var store = new CursorAwareProductionCatchUpEventStore(events);
        var grain = CreateGrain(store, host, processedEvents: []);
        SetPrivateField(grain, "_eventsProcessed", 0L);
        await grain.RefreshAsync();
        Assert.False(GetPrivateField<bool>(grain, "_hostIsPristine"));
        Assert.Null(await (Task<SortableUniqueId?>)InvokePrivate(grain, "GetCurrentPositionAsync", [])!);

        CatchUpProductionObservation? restart = null;
        CatchUpProductionObservation? ensure = null;
        var rebuilds = 0;
        var recreates = 0;
        using var hook = CatchUpProductionTestHooks.Register(DefaultServiceIdProvider.DefaultServiceId,
            "production-catch-up", (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundStarted) restart = observation;
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead) ensure = observation;
                if (point == CatchUpProductionHookPoint.RebuildRequiredDetected) rebuilds++;
                if (point == CatchUpProductionHookPoint.HostRecreated) recreates++;
                return Task.CompletedTask;
            });
        // Leave timer scheduling inert while driving the real restart acquisition and first-query invocation.
        typeof(Grain).GetField("<Runtime>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(grain, DispatchProxy.Create<IGrainRuntime, DeactivationOnlyRuntime>());
        SetPrivateField(grain, "_catchUpTimer", new NoOpDisposable());
        await InvokePrivateTaskAsync(grain, "CatchUpFromEventStoreAsync", [true]);
        Assert.NotNull(restart);
        Assert.Null(restart!.Start!.StartPosition);
        Assert.Equal(CatchUpStartPositionSource.InferredCheckpoint, restart.Start.Source);

        // Promote the unsafe range deterministically, then discard both layers of historical id deduplication.
        options.SafeWindowMs = 0;
        var safe = (await host.GetStateAsync(canGetUnsafeState: false).AsResultBoxAsync()).GetValue();
        Assert.Equal(events[^1].SortableUniqueIdValue, safe.LastSortableUniqueId);
        GetPrivateField<GeneralMultiProjectionActor>(host, "_actor").CompactSafeHistory();
        InvokePrivate(grain, "ClearProcessedEventCache", []);
        var readsBeforeEnsure = store.ReadSinceValues.Count;
        await InvokePrivateTaskAsync(grain, "RefreshWithAuthoritativeCursorAsync", [true]);

        Assert.NotNull(ensure);
        Assert.Equal(CatchUpStartPositionSource.InferredCheckpoint, ensure!.Start!.Source);
        Assert.Equal(safe.LastSortableUniqueId, ensure.Start.StartPosition?.Value);
        Assert.All(store.ReadSinceValues.Skip(readsBeforeEnsure), since => Assert.Equal(safe.LastSortableUniqueId, since));
        Assert.Equal(20L, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.Equal(20, ((ForceFullResumeClusterTests.CountProjector)(await host.GetStateAsync().AsResultBoxAsync()).GetValue().Payload).Count);
        Assert.Equal(0, rebuilds);
        Assert.Equal(0, recreates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_host_dedup_with_no_safe_checkpoint_counts_only_distinct_applies(bool inferred)
    {
        ForceFullResumeClusterTests.Env.Reset();
        var domain = ForceFullResumeClusterTests.Env.Domain;
        using var services = new ServiceCollection().AddSingleton(domain).AddSekibanDcbNativeRuntime().BuildServiceProvider();
        var host = services.GetRequiredService<IProjectionActorHostFactory>().Create(
            ForceFullResumeClusterTests.CountProjector.MultiProjectorName,
            new GeneralMultiProjectionActorOptions { SafeWindowMs = 300_000 });
        var events = Enumerable.Range(0, 20).Select(i => new SerializableEvent(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ForceFullResumeClusterTests.Counted($"e{i}"))),
            SortableUniqueId.Generate(DateTime.UtcNow.AddSeconds(-10).AddMilliseconds(i), Guid.NewGuid()),
            Guid.NewGuid(), new EventMetadata("aggregate", "command", "test"), [], "Counted")).ToArray();
        var store = new ProductionCatchUpEventStore([20], events: events);
        var grain = CreateGrain(store, host, processedEvents: []);
        SetPrivateField(grain, "_eventsProcessed", 0L);
        await grain.RefreshAsync();
        Assert.False(GetPrivateField<bool>(grain, "_hostIsPristine"));
        Assert.Null(await (Task<SortableUniqueId?>)InvokePrivate(grain, "GetCurrentPositionAsync", [])!);
        Assert.Equal(20L, GetPrivateField<long>(grain, "_eventsProcessed"));

        // Model a retry beyond the grain id cache: native unsafe ids still dedup the submitted range.
        GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds").Clear();
        SetPrivateField(store, "_readCalls", 0);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null,
            inferred ? CatchUpStartPositionSource.InferredCheckpoint : CatchUpStartPositionSource.FullReplay));
        CatchUpProductionObservation? read = null;
        using var hook = CatchUpProductionTestHooks.Register(DefaultServiceIdProvider.DefaultServiceId,
            "production-catch-up", (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead) read = observation;
                return Task.CompletedTask;
            });
        await InvokePrivateTaskAsync(grain, "RefreshWithAuthoritativeCursorAsync", [true]);
        Assert.NotNull(read);
        Assert.Null(read!.Start!.StartPosition);
        Assert.Equal(CatchUpStartPositionSource.InferredCheckpoint, read.Start.Source);
        Assert.Equal(20L, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.Equal(20, ((ForceFullResumeClusterTests.CountProjector)(await host.GetStateAsync().AsResultBoxAsync()).GetValue().Payload).Count);
    }

    [Fact]
    public async Task Native_partial_application_failure_still_clears_pristine()
    {
        ForceFullResumeClusterTests.Env.Reset();
        using var services = new ServiceCollection().AddSingleton(ForceFullResumeClusterTests.Env.Domain)
            .AddSekibanDcbNativeRuntime().BuildServiceProvider();
        var host = services.GetRequiredService<IProjectionActorHostFactory>().Create(
            ForceFullResumeClusterTests.CountProjector.MultiProjectorName);
        var events = new[] { "ok", "poison" }.Select((tag, i) => new SerializableEvent(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ForceFullResumeClusterTests.Counted(tag))),
            SortableUniqueId.Generate(DateTime.UtcNow.AddHours(-1).AddMilliseconds(i), Guid.NewGuid()),
            Guid.NewGuid(), new EventMetadata("aggregate", "command", "test"), [], "Counted")).ToArray();
        var grain = CreateGrain(new ProductionCatchUpEventStore([2], events: events), host, processedEvents: []);
        await Assert.ThrowsAnyAsync<Exception>(() => InvokePrivateTaskAsync(grain, "ApplyHostEventsAsync", [events, false]));
        Assert.False(GetPrivateField<bool>(grain, "_hostIsPristine"));
    }

    [Theory]
    [InlineData(false, nameof(CatchUpStartPositionSource.FullReplay))]
    [InlineData(true, nameof(CatchUpStartPositionSource.FullReplay))]
    [InlineData(false, nameof(CatchUpStartPositionSource.InferredCheckpoint))]
    [InlineData(true, nameof(CatchUpStartPositionSource.InferredCheckpoint))]
    [InlineData(false, nameof(CatchUpStartPositionSource.RestoredCheckpoint))]
    [InlineData(true, nameof(CatchUpStartPositionSource.RestoredCheckpoint))]
    public async Task Applied_host_rearm_does_not_restore_pristine_and_null_inheritance_preserves_persist_window(bool rearm, string source)
    {
        var safe = CreatePendingEvent(DateTime.UtcNow.AddHours(-1).Ticks).SortableUniqueIdValue;
        var host = new ProductionCatchUpProjectionHost { AllowApply = true, SafePosition = safe, FailInitialStateRead = false };
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ProductionCatchUpEventStore([], readStarted, release);
        var grain = CreateGrain(store, host, processedEvents: []);
        await InvokePrivateTaskAsync(grain, "ApplyHostEventsAsync", [new[] { CreatePendingEvent(20_000) }, false]);
        if (rearm) GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").Arm();
        Assert.False(GetPrivateField<bool>(grain, "_hostIsPristine"));
        var leaseSource = Enum.Parse<CatchUpStartPositionSource>(source);
        var inherited = new CatchUpStartPositionLease(null, leaseSource);
        SetActiveCatchUp(grain, inherited);
        CatchUpProductionObservation? read = null;
        using var hook = CatchUpProductionTestHooks.Register(DefaultServiceIdProvider.DefaultServiceId,
            "production-catch-up", (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead) read = observation;
                return Task.CompletedTask;
            });
        var time = DateTime.UtcNow.AddMinutes(-2);
        SeedWindow(grain, time, true);
        var run = InvokePrivateTaskAsync(grain, "RefreshWithAuthoritativeCursorAsync", [true]);
        try
        {
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(read);
            if (leaseSource == CatchUpStartPositionSource.RestoredCheckpoint)
            {
                Assert.Same(inherited, read!.Start);
                Assert.Null(store.ReadSinceValues[0]);
            }
            else
            {
                Assert.Equal(CatchUpStartPositionSource.InferredCheckpoint, read!.Start!.Source);
                Assert.Equal(safe, store.ReadSinceValues[0]);
            }
            AssertWindowPreserved(grain, time, true);
        }
        finally { release.TrySetResult(); }
        await run;
    }

    [Theory]
    [InlineData(100, false, true)]
    [InlineData(100, true, true)]
    [InlineData(0, false, false)]
    [InlineData(-1, false, false)]
    public void BoundedWait_ActivationArmEligibility(int waitMs, bool durableMarker, bool expected)
    {
        var grain = CreateGrain(new ProductionCatchUpEventStore([1]),
            state: new MultiProjectionGrainState { RebuildRequired = durableMarker });
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", waitMs);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        Assert.Equal(expected, IsBounded(grain));
        Assert.True(GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").IsPending);
    }

    [Theory]
    [InlineData("recreate")]
    [InlineData("rearm")]
    public void BoundedWait_ExcludedRearmsEndEpisode_AndCannotReportOldError(string site)
    {
        var grain = CreateGrain(new ProductionCatchUpEventStore([1]));
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 100);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        InvokePrivate(grain, "RecordBackgroundCatchUpFailure", [new Exception("old episode"), gate.ArmGeneration]);
        Assert.True(IsBounded(grain));
        if (site == "recreate") InvokePrivate(grain, "RecreateHostForFullRebuild", []);
        else gate.Arm();
        Assert.False(IsBounded(grain));
        Assert.Null(grain.GetType().GetProperty("LastBackgroundCatchUpError", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(grain));
        // Restore-failure recreation precedes the activation generic arm: that NEW arm is eligible.
        if (site == "recreate")
        {
            InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
            Assert.True(IsBounded(grain));
        }
    }

    [Fact]
    public async Task BoundedWait_RearmDuringWait_UsesNewBlockingGate()
    {
        var grain = CreateGrain(new ProductionCatchUpEventStore([1]));
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 100);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        var query = (Task)InvokePrivate(grain, "AwaitFirstQueryCatchUpAsync", [])!;
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        gate.Arm();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ensure = gate.EnsureAsync(() => release.Task);
        await Task.Delay(150);
        Assert.False(query.IsCompleted);
        release.SetResult();
        await Task.WhenAll(query, ensure).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(IsBounded(grain));
    }

    [Fact]
    public void BoundedWait_CheckpointCoordinatorRearm_IsExcluded()
    {
        var grain = CreateGrain(new ProductionCatchUpEventStore([1]),
            checkpointStore: new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore());
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 100);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        var coordinator = GetPrivateFieldValue(grain, "_checkpointMutation")!;
        InvokePrivate(coordinator, "AdoptAfterRejection", [new Sekiban.Dcb.Storage.Checkpoints.CheckpointSlot(
            true, 2, "revision", Sekiban.Dcb.Storage.Checkpoints.CheckpointLifecycle.Tombstoned, null)]);
        Assert.False(IsBounded(grain));
        Assert.True(GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").IsPending);
    }

    [Fact]
    public async Task BoundedWait_OperatorResetRearm_IsExcluded()
    {
        var id = Guid.NewGuid().ToString();
        var grain = CreateGrain(new ProductionCatchUpEventStore([1]), state: new MultiProjectionGrainState
        {
            ProjectorName = "production-catch-up", FaultEventId = id, FaultPosition = "position"
        });
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 100);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        var result = await grain.ResetProjectionFaultAsync(new ResetProjectionFaultRequest("production-catch-up", id, "position")).AsResultBoxAsync();
        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.GetException().ToString());
        Assert.False(IsBounded(grain));
        Assert.True(GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").IsPending);
    }

    [Fact]
    public async Task BoundedWait_ObservesParkedInitiation_WithNoTimer_WithoutStartingAnotherRun()
    {
        var grain = CreateGrain(new ProductionCatchUpEventStore([1]));
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 50);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InvokePrivate(grain, "ObserveCatchUpRestart", [release.Task]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)InvokePrivate(grain, "AwaitFirstQueryCatchUpAsync", [])!);
        Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, error.Message, StringComparison.Ordinal);
        Assert.Null(GetPrivateFieldValue(grain, "_lastBackgroundCatchUpError"));
        Assert.Null(GetPrivateFieldValue(grain, "_catchUpTimer"));
        release.SetResult();
    }

    private static bool IsBounded(MultiProjectionGrain grain) =>
        (bool)grain.GetType().GetProperty("BoundedWaitPending", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(grain)!;

    [Theory]
    [InlineData("timer")]
    [InlineData("ensure")]
    [InlineData("settlement")]
    [InlineData("initiation")]
    public async Task BoundedWait_OwnerlessActiveProgress_ResumesAfterOwnerLeaves_WithoutDuplicateCatchUp(string owner)
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new HeadAwareProductionCatchUpEventStore(readStarted, releaseRead);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true, FailInitialStateRead = false };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 50);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        var progress = GetPrivateFieldValue(grain, "_catchUpProgress");
        var releaseOwner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? ensure = null;
        if (owner != "timer") SetPrivateField(grain, "_catchUpTimer", null);
        if (owner == "ensure")
            ensure = gate.EnsureAsync(async () => { await releaseOwner.Task; throw new InvalidOperationException("owner failed"); });
        else if (owner == "settlement") SetPrivateField(grain, "_boundedGateSettlement", releaseOwner.Task);
        else if (owner == "initiation") InvokePrivate(grain, "ObserveCatchUpRestart", [releaseOwner.Task]);

        // This harness skips activation, so the catch-up store is still unresolved here: the bounded head capture
        // must still start (off the grain turn) without resolving or caching the store.
        var pending = await grain.GetSnapshotJsonAsync().AsResultBoxAsync();
        Assert.False(pending.IsSuccess);
        Assert.StartsWith(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, pending.GetException().Message);
        Assert.Same(progress, GetPrivateFieldValue(grain, "_catchUpProgress"));
        Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);
        Assert.Equal(1, store.HeadReadCalls); // One bounded head capture, no invocation replay.
        Assert.Null(GetPrivateFieldValue(grain, "_resolvedCatchUpEventStore"));
        Assert.Equal(0, store.ReadCalls);

        SetPrivateField(grain, "_catchUpTimer", null);
        releaseOwner.SetResult();
        if (ensure is not null) await Assert.ThrowsAsync<InvalidOperationException>(() => ensure);
        Assert.True(IsBounded(grain));
        Assert.True((await grain.GetCatchUpStatusAsync()).IsActive); // recent but now ownerless
        Assert.False(gate.IsInFlight);
        Assert.False(GetPrivateFieldValue(grain, "_boundedGateSettlement") is Task { IsCompleted: false });
        Assert.False(GetPrivateFieldValue(grain, "_boundedCatchUpInitiation") is Task { IsCompleted: false });
        InvokePrivate(grain, "RecordBackgroundCatchUpFailure", [new Exception("previous attempt"), gate.ArmGeneration]);

        var poll = grain.GetSnapshotJsonAsync().AsResultBoxAsync();
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gate.IsInFlight);
        Assert.NotSame(progress, GetPrivateFieldValue(grain, "_catchUpProgress"));
        var resumedProgress = GetPrivateFieldValue(grain, "_catchUpProgress");
        Assert.False((await poll).IsSuccess);
        // The resumed Ensure has removed the timer and is parked inside its authoritative read. Repeated polls
        // must retain that owner rather than release progress and start another catch-up.
        Assert.False((await grain.GetSnapshotJsonAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Same(resumedProgress, GetPrivateFieldValue(grain, "_catchUpProgress"));
        Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);
        Assert.Equal(2, store.HeadReadCalls); // Shared capture plus the resumed Ensure’s own head.
        Assert.Empty(host.AppliedEventIds);

        releaseRead.SetResult();
        await GetPrivateField<Task>(grain, "_boundedGateSettlement").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(gate.IsPending);
        Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
        Assert.Single(host.AppliedEventIds);
        Assert.True((await grain.GetSnapshotJsonAsync().AsResultBoxAsync()).IsSuccess);
        Assert.Equal(2, store.HeadReadCalls);
        Assert.Contains("previous attempt", (await grain.GetStatusAsync()).LastBackgroundCatchUpError);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);
        Assert.Null((await grain.GetStatusAsync()).LastBackgroundCatchUpError);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    [InlineData(50, false)]
    public async Task Public_refresh_ExceptionReleasesActiveProgress_OnlyDuringBoundedEpisode(int waitMs, bool remainsActive)
    {
        var store = new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true, ThrowOnApply = true };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", waitMs);
        InvokePrivate(grain, "ArmActivationFirstQueryGate", []);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => grain.RefreshAsync());
        Assert.Equal("pending event application failed", error.Message);
        Assert.Equal(remainsActive, (await grain.GetCatchUpStatusAsync()).IsActive);
        Assert.Null(GetPrivateFieldValue(grain, "_catchUpTimer"));
        Assert.True(GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate").IsPending);
    }

    [Fact]
    public async Task BoundedWait_ParkedExecutionGate_DoesNotAcquireItOrReplay_AndReportsEpisodeError()
    {
        var store = new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true };
        var grain = CreateGrain(store, host);
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        gate.Arm();
        SetPrivateField(grain, "_boundedWaitArmGeneration", gate.ArmGeneration);
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 50);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        InvokePrivate(grain, "RecordBackgroundCatchUpFailure", [new Exception("store down"), gate.ArmGeneration]);
        Assert.Contains("store down", GetPrivateField<string>(grain, "_lastBackgroundCatchUpError"));
        var execution = GetPrivateField<CatchUpRunExecutionGate>(grain, "_catchUpExecutionGate");
        await using var parked = await execution.EnterAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            (Task)InvokePrivate(grain, "AwaitFirstQueryCatchUpAsync", [])!);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, error.Message, StringComparison.Ordinal);
        Assert.True(error.Message.Contains("store down"), error.Message);
        Assert.Empty(host.AppliedEventIds);
        Assert.Null(GetPrivateFieldValue(grain, "_lastError"));
        gate.Arm();
        Assert.Null(grain.GetType().GetProperty("LastBackgroundCatchUpError", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(grain));
    }

    [Fact]
    public async Task BoundedWait_BackgroundSettlementBeforeDeadline_SucceedsWithoutReplay()
    {
        var store = new ProductionCatchUpEventStore([1]);
        var grain = CreateGrain(store);
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        gate.Arm();
        SetPrivateField(grain, "_boundedWaitArmGeneration", gate.ArmGeneration);
        SetPrivateField(grain, "_firstQueryCatchUpMaxWaitMs", 5000);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        var query = (Task)InvokePrivate(grain, "AwaitFirstQueryCatchUpAsync", [])!;
        Assert.False(query.IsCompleted);
        await gate.EnsureAsync(() => Task.CompletedTask);
        await query.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(gate.IsPending);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Disabled_hot_checkpoints_still_persist_completion_with_new_events(int disabled)
    {
        var store = new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true };
        var grain = CreateGrain(store, host,
            actorOptions: new GeneralMultiProjectionActorOptions
            {
                PersistIntervalSeconds = 0,
                HotCatchUpPersistMaxFetchedEvents = disabled,
                HotCatchUpPersistMaxIntervalSeconds = disabled
            }, processedEvents: Array.Empty<SerializableEvent>());
        InvokePrivate(grain, "ApplyPersistPolicySettings", ["production-catch-up"]);
        SetPrivateField(grain, "_lastCatchUpPersistUtc", DateTime.UtcNow - TimeSpan.FromDays(1));

        await grain.RefreshAsync();

        Assert.Single(host.AppliedEventIds);
        Assert.Equal(2, host.StateMetadataCalls); // safe promotion and the single final persist
        Assert.Equal(1, host.SnapshotWriteCalls);
        Assert.Equal(1, store.PersistentState.WriteCalls);
        Assert.False((await grain.GetProjectionHeadStatusAsync()).IsCatchUpInProgress);
    }

    [Fact]
    public async Task Activation_host_creation_retains_hot_override_for_persist_decisions()
    {
        var store = new ProductionCatchUpEventStore([1]);
        var grain = CreateGrain(store, actorOptions: new GeneralMultiProjectionActorOptions
        {
            PersistIntervalSeconds = 0,
            HotCatchUpPersistMaxFetchedEvents = 5000,
            HotCatchUpPersistMaxIntervalSeconds = 300,
            ProjectorPersistenceOverrides = new(StringComparer.Ordinal)
            {
                ["production-catch-up"] = new()
                {
                    HotCatchUpPersistMaxFetchedEvents = 17,
                    HotCatchUpPersistMaxIntervalSeconds = 0
                }
            }
        });
        SetPrivateField(grain, "_host", null);
        // Suppress background replay/subscription; exercise the actual activation host creation seam.
        SetPrivateField(grain, "_restoreRetirementFailed", true);
        await grain.OnActivateAsync(CancellationToken.None);

        var merged = GetPrivateField<GeneralMultiProjectionActorOptions>(grain, "_mergedActorOptions");
        Assert.Equal(5000, merged.HotCatchUpPersistMaxFetchedEvents);
        SetPrivateField(grain, "_eventsProcessed", 17L);
        var decision = InvokePrivate(grain, "GetCatchUpPersistDecision", [null, null])!;
        Assert.Equal("event_count_checkpoint", decision.GetType().GetProperty("Reason")!.GetValue(decision));
        SetPrivateField(grain, "_eventsProcessed", 18L);
        SetPrivateField(grain, "_eventsFetchedSinceLastCatchUpPersist", 17L);
        decision = InvokePrivate(grain, "GetCatchUpPersistDecision", [null, null])!;
        Assert.Equal("fetched_count_checkpoint", decision.GetType().GetProperty("Reason")!.GetValue(decision));
    }

    [Fact]
    public async Task Enumerable_zero_applied_batches_stay_active_and_trigger_once_on_fetched_batch_ten()
    {
        var store = new ProductionCatchUpEventStore();
        var host = new ProductionCatchUpProjectionHost();
        var grain = CreateGrain(store, host);

        await grain.RefreshAsync();

        Assert.Equal(15, store.ReadCalls); // 10 non-empty batches, then the five empty completion reads.
        Assert.Equal(store.Events[499].SortableUniqueIdValue, store.ReadSinceValues[1]);
        Assert.Equal(2, host.StateMetadataCalls); // fetched-triggered attempt plus the final catch-up persist check
        Assert.Equal(1, host.SnapshotWriteCalls); // exactly one fetched-triggered durable snapshot write
        Assert.Equal(1, store.PersistentState.WriteCalls);
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.Equal(
            store.Events[^1].SortableUniqueIdValue,
            GetCatchUpCurrentPosition(grain));
    }

    [Fact]
    public async Task Streaming_zero_applied_batches_stay_active_and_trigger_once_on_fetched_batch_ten()
    {
        var store = new ProductionStreamingCatchUpEventStore();
        var host = new ProductionCatchUpProjectionHost();
        var grain = CreateGrain(store, host);

        await grain.RefreshAsync();

        Assert.Equal(15, store.ReadCalls);
        Assert.Equal(store.Events[499].SortableUniqueIdValue, store.ReadSinceValues[1]);
        Assert.Equal(2, host.StateMetadataCalls);
        Assert.Equal(1, host.SnapshotWriteCalls); // exactly one fetched-triggered durable snapshot write
        Assert.Equal(1, store.PersistentState.WriteCalls);
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.Equal(
            store.Events[^1].SortableUniqueIdValue,
            GetCatchUpCurrentPosition(grain));
    }

    [Fact]
    public async Task Synthetic_id_tracking_only_does_not_advance_c0_and_fresh_activation_reapplies_the_range()
    {
        var c0 = SortableUniqueId.GetTickString(9_000) + SortableUniqueId.GetIdString(Guid.Empty);
        var c0State = new MultiProjectionGrainState
        {
            ProjectorName = "production-catch-up",
            ProjectorVersion = "v1",
            LastSortableUniqueId = c0,
            EventsProcessed = 123,
            LastGoodSafeVersion = 1,
            LastGoodEventsProcessed = 123
        };

        // Synthetic case: the activation-local ID cache says the range was seen, but the host safe checkpoint stays at
        // C0 and no durable snapshot contains those effects.
        var unchangedC0Record = new RecordingPersistentState<MultiProjectionGrainState> { State = c0State };
        var syntheticStore = new ProductionCatchUpEventStore(persistentState: unchangedC0Record);
        var syntheticHost = new ProductionCatchUpProjectionHost
        {
            ProjectionStartPosition = c0,
            SafeVersion = 1,
            SafePosition = c0
        };
        var syntheticGrain = CreateGrain(syntheticStore, syntheticHost, persistentState: unchangedC0Record);
        var authoritativeEventIds = syntheticStore.Events.Select(ev => ev.Id).ToArray();
        var expectedFreshProjection = DeterministicMaterializedProjection.From(c0, authoritativeEventIds);

        Assert.Equal(authoritativeEventIds.Length, GetPrivateField<HashSet<Guid>>(syntheticGrain, "_processedEventIds").Count);
        Assert.Equal(authoritativeEventIds.Length, authoritativeEventIds.Distinct().Count());
        await syntheticGrain.RefreshAsync();

        Assert.Equal(c0, syntheticStore.ReadSinceValues[0]);
        Assert.Equal(2, syntheticHost.StateMetadataCalls); // one start-position inference plus the fetched checkpoint attempt
        Assert.Equal(1, syntheticHost.SafeCheckpointCalls); // the persist checkpoint was captured exactly once
        Assert.Equal(0, syntheticHost.SnapshotWriteCalls);
        Assert.Equal(0, syntheticStore.PersistentState.WriteCalls);
        Assert.Equal("no_durable_write", GetPrivateField<string>(syntheticGrain, "_lastPersistOutcome"));
        Assert.Equal(c0, syntheticStore.PersistentState.State.LastSortableUniqueId);
        Assert.Equal(c0, c0State.LastSortableUniqueId); // traversal never became the committed restart cursor
        Assert.Empty(syntheticHost.AppliedEventIds);
        Assert.Equal(
            DeterministicMaterializedProjection.From(c0, Array.Empty<Guid>()),
            syntheticHost.MaterializedProjection);

        // Fresh activation: it must reuse the same unchanged durable C0 record and authoritative event sequence. The
        // ephemeral ID cache is gone, so the authoritative read from C0 must apply every event exactly once.
        var freshStore = new ProductionCatchUpEventStore(
            events: syntheticStore.Events,
            persistentState: unchangedC0Record);
        var freshHost = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            ProjectionStartPosition = c0,
            SafeVersion = 1,
            SafePosition = c0
        };
        var freshGrain = CreateGrain(
            freshStore,
            freshHost,
            processedEvents: Array.Empty<SerializableEvent>(),
            persistentState: unchangedC0Record);
        Assert.Empty(GetPrivateField<HashSet<Guid>>(freshGrain, "_processedEventIds"));
        Assert.Same(syntheticStore.Events, freshStore.Events);
        Assert.Same(syntheticStore.PersistentState, freshStore.PersistentState);
        Assert.Same(c0State, freshStore.PersistentState.State);

        await freshGrain.RefreshAsync();

        Assert.Equal(authoritativeEventIds, freshHost.AppliedEventIds.ToArray());
        Assert.Equal(authoritativeEventIds.Length, freshHost.AppliedEventCount);
        Assert.Equal(syntheticStore.Events[^1].SortableUniqueIdValue, freshHost.LastAppliedPosition);
        Assert.Equal(expectedFreshProjection, freshHost.MaterializedProjection);
        Assert.NotEqual(
            DeterministicMaterializedProjection.From(c0, Array.Empty<Guid>()),
            freshHost.MaterializedProjection);
        Assert.Equal(c0, freshStore.ReadSinceValues[0]);
        Assert.Equal(0, freshStore.PersistentState.WriteCalls);
        Assert.Equal(c0, freshStore.PersistentState.State.LastSortableUniqueId);
    }

    [Fact]
    public async Task Enumerable_partial_filter_uses_last_fetched_for_the_next_read()
    {
        var store = new ProductionCatchUpEventStore([3]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true };
        var grain = CreateGrain(store, host, processedEvents: store.Events.Skip(2));

        await grain.RefreshAsync();

        Assert.Equal(2, host.AppliedEventCount);
        Assert.Equal(store.Events[1].SortableUniqueIdValue, host.LastAppliedPosition);
        Assert.Equal(store.Events[2].SortableUniqueIdValue, store.ReadSinceValues[1]);
        Assert.Equal(store.Events[2].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
    }

    [Fact]
    public async Task Streaming_partial_filter_uses_last_fetched_for_the_next_read()
    {
        var store = new ProductionStreamingCatchUpEventStore([3]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true };
        var grain = CreateGrain(store, host, processedEvents: store.Events.Skip(2));

        await grain.RefreshAsync();

        Assert.Equal(2, host.AppliedEventCount);
        Assert.Equal(store.Events[1].SortableUniqueIdValue, host.LastAppliedPosition);
        Assert.Equal(store.Events[2].SortableUniqueIdValue, store.ReadSinceValues[1]);
        Assert.Equal(store.Events[2].SortableUniqueIdValue, GetCatchUpCurrentPosition(grain));
    }

    [Fact]
    public async Task Hot_fetched_counter_resets_between_crossings_and_counts_exactly_two_attempts()
    {
        var batchSizes = Enumerable.Repeat(500, 10)
            .Concat([1])
            .Concat(Enumerable.Repeat(500, 10))
            .ToArray();
        var store = new ProductionCatchUpEventStore(batchSizes);
        var host = new ProductionCatchUpProjectionHost();
        var grain = CreateGrain(store, host);

        await grain.RefreshAsync();

        Assert.Equal(26, store.ReadCalls); // 21 non-empty batches, then five empty completion reads.
        Assert.Equal(3, host.StateMetadataCalls);
        Assert.Equal(2, host.SnapshotWriteCalls);
        Assert.Equal(2, store.PersistentState.WriteCalls);
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsProcessedSinceLastCatchUpPersist"));
    }

    [Fact]
    public async Task Hot_time_counter_resets_with_a_non_fire_between_exactly_two_attempts()
    {
        var store = new ProductionCatchUpEventStore();
        var host = new ProductionCatchUpProjectionHost();
        var grain = CreateGrain(store, host);
        var updateMethod = grain.GetType().GetMethod("UpdateCatchUpProgressAfterBatch", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(updateMethod);

        SetPrivateField(grain, "_eventsProcessed", 123L);
        SetPrivateField(grain, "_lastCatchUpPersistUtc", DateTime.UtcNow - TimeSpan.FromMinutes(6));
        await InvokePrivateTaskAsync(
            updateMethod!,
            grain,
            [
                GetPrivateFieldValue(grain, "_catchUpProgress"),
                GetPrivateFieldValue(grain, "_host"),
                1,
                "beginning",
                Array.Empty<Guid>(),
                SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-3), Guid.Empty),
                null,
                500,
                1,
                1,
                0,
                0L,
                0L,
                0,
                null,
                null,
                "empty",
                false
            ]);

        Assert.Equal(1, store.PersistentState.WriteCalls);
        Assert.Equal(1, host.StateMetadataCalls);
        await InvokePrivateTaskAsync(
            updateMethod!,
            grain,
            [
                GetPrivateFieldValue(grain, "_catchUpProgress"),
                GetPrivateFieldValue(grain, "_host"),
                2,
                "beginning",
                Array.Empty<Guid>(),
                SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-2), Guid.Empty),
                null,
                500,
                1,
                1,
                0,
                0L,
                0L,
                0,
                null,
                null,
                "empty",
                false
            ]);

        Assert.Equal(1, store.PersistentState.WriteCalls);
        Assert.Equal(1, host.StateMetadataCalls);
        SetPrivateField(grain, "_lastCatchUpPersistUtc", DateTime.UtcNow - TimeSpan.FromMinutes(6));
        await InvokePrivateTaskAsync(
            updateMethod!,
            grain,
            [
                GetPrivateFieldValue(grain, "_catchUpProgress"),
                GetPrivateFieldValue(grain, "_host"),
                3,
                "beginning",
                Array.Empty<Guid>(),
                SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-1), Guid.Empty),
                null,
                500,
                1,
                1,
                0,
                0L,
                0L,
                0,
                null,
                null,
                "empty",
                false
            ]);

        Assert.Equal(2, store.PersistentState.WriteCalls);
        Assert.Equal(2, host.StateMetadataCalls);
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsProcessedSinceLastCatchUpPersist"));
    }

    [Fact]
    public async Task Persist_attempt_resets_all_window_fields_and_reports_no_durable_write_for_failed_or_short_circuited_result()
    {
        var failedHost = new ProductionCatchUpProjectionHost { FailSnapshotWrite = true };
        var failedStore = new ProductionCatchUpEventStore();
        var failedGrain = CreateGrain(failedStore, failedHost);
        SetPrivateField(failedGrain, "_eventsProcessed", 123L);
        var failedWindowTime = DateTime.UtcNow - TimeSpan.FromMinutes(1);
        SetPrivateField(failedGrain, "_lastCatchUpPersistUtc", failedWindowTime);
        await InvokeProgressUpdateAsync(failedGrain, 1, "failed-checkpoint");

        Assert.Equal(0L, GetPrivateField<long>(failedGrain, "_eventsProcessedSinceLastCatchUpPersist"));
        Assert.Equal(0L, GetPrivateField<long>(failedGrain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.True(GetPrivateField<DateTime>(failedGrain, "_lastCatchUpPersistUtc") > failedWindowTime);
        Assert.Equal("no_durable_write", GetPrivateField<string>(failedGrain, "_lastPersistOutcome"));

        var shortCircuitState = new MultiProjectionGrainState
        {
            ProjectorVersion = "v1",
            LastSortableUniqueId = null,
            LastGoodSafeVersion = 1
        };
        var shortCircuitHost = new ProductionCatchUpProjectionHost { SafeVersion = 1 };
        var shortCircuitStore = new ProductionCatchUpEventStore();
        var shortCircuitGrain = CreateGrain(shortCircuitStore, shortCircuitHost, shortCircuitState);
        SetPrivateField(shortCircuitGrain, "_eventsProcessed", 123L);
        var shortCircuitWindowTime = DateTime.UtcNow - TimeSpan.FromMinutes(1);
        SetPrivateField(shortCircuitGrain, "_lastCatchUpPersistUtc", shortCircuitWindowTime);
        await InvokeProgressUpdateAsync(shortCircuitGrain, 1, "short-circuit-checkpoint");

        Assert.Equal(0, shortCircuitStore.PersistentState.WriteCalls);
        Assert.Equal(0L, GetPrivateField<long>(shortCircuitGrain, "_eventsProcessedSinceLastCatchUpPersist"));
        Assert.Equal(0L, GetPrivateField<long>(shortCircuitGrain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.True(GetPrivateField<DateTime>(shortCircuitGrain, "_lastCatchUpPersistUtc") > shortCircuitWindowTime);
        Assert.Equal("no_durable_write", GetPrivateField<string>(shortCircuitGrain, "_lastPersistOutcome"));
    }

    [Fact]
    public async Task Unchanged_checkpoint_guard_separates_one_attempt_from_durable_writes_when_enabled_or_disabled()
    {
        var unchangedState = new MultiProjectionGrainState
        {
            ProjectorVersion = "v1",
            LastSortableUniqueId = null,
            LastGoodSafeVersion = 1
        };

        var guardedHost = new ProductionCatchUpProjectionHost { SafeVersion = 1 };
        var guardedStore = new ProductionCatchUpEventStore();
        var guardedGrain = CreateGrain(guardedStore, guardedHost, unchangedState);
        await InvokeProgressUpdateAsync(guardedGrain, 1, "guarded-checkpoint");

        Assert.Equal(1, guardedHost.StateMetadataCalls); // exactly one persist attempt
        Assert.Equal(0, guardedHost.SnapshotWriteCalls);
        Assert.Equal(0, guardedStore.PersistentState.WriteCalls);
        Assert.Equal("no_durable_write", GetPrivateField<string>(guardedGrain, "_lastPersistOutcome"));

        var unguardedHost = new ProductionCatchUpProjectionHost { SafeVersion = 1 };
        var unguardedStore = new ProductionCatchUpEventStore();
        var unguardedGrain = CreateGrain(
            unguardedStore,
            unguardedHost,
            unchangedState,
            new GeneralMultiProjectionActorOptions
            {
                PersistIntervalSeconds = 0,
                SkipPersistWhenSafeCheckpointUnchanged = false
            });
        await InvokeProgressUpdateAsync(unguardedGrain, 1, "unguarded-checkpoint");

        Assert.Equal(1, unguardedHost.StateMetadataCalls); // one attempt, independently counted from writes
        Assert.Equal(1, unguardedHost.SnapshotWriteCalls);
        Assert.Equal(1, unguardedStore.PersistentState.WriteCalls);
        Assert.Equal("durable_write", GetPrivateField<string>(unguardedGrain, "_lastPersistOutcome"));
    }

    [Fact]
    public async Task Cold_fetched_counter_resets_between_crossings_and_counts_exactly_two_attempts()
    {
        var store = new ProductionCatchUpEventStore();
        var host = new ProductionCatchUpProjectionHost();
        var grain = CreateGrain(store, host);
        var hybrid = CreateHybrid(maxEvents: 100);
        var coldMetadata = new HybridReadBatchMetadata("cold", UsedCold: true, UsedHot: false, false, 100, 0, 1);

        await InvokeProgressUpdateAsync(
            grain,
            1,
            SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-3), Guid.Empty),
            fetchedCount: 100,
            hybrid,
            coldMetadata);
        await InvokeProgressUpdateAsync(
            grain,
            2,
            SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-2), Guid.Empty),
            fetchedCount: 99,
            hybrid,
            coldMetadata);
        Assert.Equal(1, store.PersistentState.WriteCalls);
        Assert.Equal(1, host.StateMetadataCalls);

        await InvokeProgressUpdateAsync(
            grain,
            3,
            SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-1), Guid.Empty),
            fetchedCount: 1,
            hybrid,
            coldMetadata);

        Assert.Equal(2, store.PersistentState.WriteCalls);
        Assert.Equal(2, host.StateMetadataCalls);
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsFetchedSinceLastCatchUpPersist"));
    }

    [Fact]
    public async Task Window_transitions_reset_preserve_or_leave_unchanged_as_defined()
    {
        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRunStore = new ProductionCatchUpEventStore(
            firstReadStarted: firstReadStarted,
            releaseFirstRead: releaseFirstRead);
        var newRunGrain = CreateGrain(newRunStore);
        var staleWindowTime = DateTime.UtcNow - TimeSpan.FromMinutes(1);
        SeedWindow(newRunGrain, staleWindowTime, usedCold: true);

        var newRunTask = InvokePrivateTaskAsync(
            newRunGrain,
            "RefreshWithAuthoritativeCursorAsync",
            [false]);
        await firstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        AssertWindowReset(newRunGrain, staleWindowTime);
        releaseFirstRead.TrySetResult();
        await newRunTask;

        var inheritedReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInheritedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inheritedStore = new ProductionCatchUpEventStore(
            firstReadStarted: inheritedReadStarted,
            releaseFirstRead: releaseInheritedRead);
        var inheritedGrain = CreateGrain(
            inheritedStore,
            new ProductionCatchUpProjectionHost { FailInitialStateRead = false });
        var inheritedTime = DateTime.UtcNow - TimeSpan.FromMinutes(2);
        var inheritedPosition = new SortableUniqueId(SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-3), Guid.Empty));
        SetActiveCatchUp(
            inheritedGrain,
            new CatchUpStartPositionLease(inheritedPosition, CatchUpStartPositionSource.RestoredCheckpoint));
        SeedWindow(inheritedGrain, inheritedTime, usedCold: true);

        var inheritedTask = InvokePrivateTaskAsync(
            inheritedGrain,
            "RefreshWithAuthoritativeCursorAsync",
            [true]);
        await inheritedReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        AssertWindowPreserved(inheritedGrain, inheritedTime, usedCold: true);
        releaseInheritedRead.TrySetResult();
        await inheritedTask;

        var earlyReturnGrain = CreateGrain(new ProductionCatchUpEventStore());
        var earlyReturnTime = DateTime.UtcNow - TimeSpan.FromMinutes(3);
        SetActiveCatchUp(
            earlyReturnGrain,
            new CatchUpStartPositionLease(inheritedPosition, CatchUpStartPositionSource.RestoredCheckpoint));
        SeedWindow(earlyReturnGrain, earlyReturnTime, usedCold: true);

        await InvokePrivateTaskAsync(
            earlyReturnGrain,
            "RefreshWithAuthoritativeCursorAsync",
            [false]);

        AssertWindowPreserved(earlyReturnGrain, earlyReturnTime, usedCold: true);

        var completedGrain = CreateGrain(
            new ProductionCatchUpEventStore(),
            new ProductionCatchUpProjectionHost { FailInitialStateRead = false });
        var completedTime = DateTime.UtcNow - TimeSpan.FromMinutes(4);
        SetActiveCatchUp(
            completedGrain,
            new CatchUpStartPositionLease(inheritedPosition, CatchUpStartPositionSource.RestoredCheckpoint));
        SeedWindow(completedGrain, completedTime, usedCold: true);

        await InvokePrivateTaskAsync(completedGrain, "CompleteCatchUp");

        AssertWindowReset(completedGrain, completedTime);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Empty_or_duplicate_only_completion_sends_one_empty_finished_pulse_without_mutation(
        bool streaming,
        bool duplicateOnly)
    {
        var batchSizes = duplicateOnly ? new[] { 3 } : Array.Empty<int>();
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore(batchSizes)
            : new ProductionCatchUpEventStore(batchSizes);
        var host = new ProductionCatchUpProjectionHost();
        var grain = CreateGrain(store, host);

        await grain.RefreshAsync();

        Assert.Equal(new[] { (EventCount: 0, FinishedCatchUp: true) }, host.AddCalls);
        Assert.Empty(host.AppliedEventIds);
        Assert.Equal(0, store.PersistentState.WriteCalls);
        Assert.Equal(0, host.SnapshotWriteCalls);
        Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);

        var head = await grain.GetProjectionHeadStatusAsync();
        Assert.False(head.IsCatchUpInProgress);
        Assert.Equal(0, head.CurrentEventVersion);
        if (duplicateOnly)
        {
            Assert.Equal(store.Events[^1].SortableUniqueIdValue, head.CurrentLastSortableUniqueId);
        }
        else
        {
            Assert.Null(head.CurrentLastSortableUniqueId);
        }
        Assert.Equal(0, head.PendingStreamEventCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_events_are_applied_before_one_separate_empty_completion_pulse(bool streaming)
    {
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore([1])
            : new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());

        await grain.RefreshAsync();

        Assert.Equal(
            new[] { (EventCount: 1, FinishedCatchUp: false), (EventCount: 0, FinishedCatchUp: true) },
            host.AddCalls);
        Assert.Equal(new[] { store.Events[0].Id }, host.AppliedEventIds);
        Assert.False((await grain.GetProjectionHeadStatusAsync()).IsCatchUpInProgress);
    }

    [Fact]
    public async Task Pending_events_are_sorted_and_duplicate_receipts_are_not_reapplied_before_one_completion_pulse()
    {
        var store = new ProductionCatchUpEventStore([3]);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true, FailInitialStateRead = false };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        var processedIds = GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds");
        processedIds.Add(store.Events[1].Id);
        var pending = GetPrivateField<Queue<SerializableEvent>>(grain, "_pendingStreamEvents");
        pending.Enqueue(store.Events[2]);
        pending.Enqueue(store.Events[1]); // already applied: duplicate receipt must be ignored.
        pending.Enqueue(store.Events[0]);
        await InvokePrivateTaskAsync(grain, "CompleteCatchUp");

        Assert.Equal(
            new[] { (EventCount: 2, FinishedCatchUp: false), (EventCount: 0, FinishedCatchUp: true) },
            host.AddCalls);
        Assert.Equal(new[] { store.Events[0].Id, store.Events[2].Id }, host.AppliedEventIds);
        Assert.Equal(store.Events[2].SortableUniqueIdValue, host.LastAppliedPosition);
        Assert.False((await grain.GetProjectionHeadStatusAsync()).IsCatchUpInProgress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_apply_failure_from_each_reader_never_emits_completion_pulse(bool streaming)
    {
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore([1])
            : new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost { FailInitialStateRead = false };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => grain.RefreshAsync());

        Assert.Equal("pending event application failed", exception.Message);
        Assert.Equal(new[] { (EventCount: 1, FinishedCatchUp: false) }, host.AddCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
        Assert.True((await grain.GetProjectionHeadStatusAsync()).IsCatchUpInProgress);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Safe_promotion_failure_never_emits_completion_pulse(
        bool resultFailure,
        bool throwFailure)
    {
        var store = new ProductionCatchUpEventStore([1]);
        var safePromotionSentinel = resultFailure
            ? new InvalidOperationException("sentinel safe promotion failure")
            : null;
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            FailInitialStateRead = false,
            FailSafePromotionWithResult = resultFailure,
            ThrowSafePromotion = throwFailure,
            SafePromotionException = safePromotionSentinel
        };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(
            new SortableUniqueId(store.Events[0].SortableUniqueIdValue),
            CatchUpStartPositionSource.RestoredCheckpoint),
            hadNewEvents: true);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokePrivateTaskAsync(grain, "CompleteCatchUp"));

        if (throwFailure)
        {
            Assert.Equal("safe promotion failed by throw", exception.Message);
        }
        else
        {
            Assert.Contains("Catch-up safe promotion failed", exception.Message);
            Assert.Same(safePromotionSentinel, exception.InnerException);
        }
        if (throwFailure)
        {
            Assert.Null(exception.InnerException);
        }
        Assert.Empty(host.AddCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
        var head = await grain.GetProjectionHeadStatusAsync();
        Assert.True(head.IsCatchUpInProgress);
        Assert.Equal(0, head.PendingStreamEventCount);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Empty_and_duplicate_public_refreshes_require_safe_promotion_before_the_completion_pulse(
        bool streaming,
        bool throwFailure,
        bool duplicateOnly)
    {
        var batchSizes = duplicateOnly ? new[] { 3 } : Array.Empty<int>();
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore(batchSizes)
            : new ProductionCatchUpEventStore(batchSizes);
        var safePromotionSentinel = throwFailure
            ? null
            : new InvalidOperationException("sentinel public safe promotion failure");
        var host = new ProductionCatchUpProjectionHost
        {
            FailSafePromotionWithResult = !throwFailure,
            ThrowSafePromotion = throwFailure,
            SafePromotionException = safePromotionSentinel
        };
        var grain = CreateGrain(
            store,
            host,
            processedEvents: duplicateOnly ? store.Events : Array.Empty<SerializableEvent>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => grain.RefreshAsync());

        if (throwFailure)
        {
            Assert.Equal("safe promotion failed by throw", exception.Message);
        }
        else
        {
            Assert.Contains("Catch-up safe promotion failed", exception.Message);
            Assert.Same(safePromotionSentinel, exception.InnerException);
        }
        if (throwFailure)
        {
            Assert.Null(exception.InnerException);
        }

        Assert.Empty(host.AddCalls);
        Assert.Equal(0, host.SnapshotWriteCalls);
        Assert.Equal(0, store.PersistentState.WriteCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
        Assert.True(host.StateCalls >= 2); // initial cursor probe plus the completion-only promotion attempt
        var head = await grain.GetProjectionHeadStatusAsync();
        Assert.True(head.IsCatchUpInProgress);
        Assert.Equal(0, head.PendingStreamEventCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Final_persistence_failure_never_emits_completion_pulse(
        bool throwFailure,
        bool returnFalse)
    {
        var store = new ProductionCatchUpEventStore([1]);
        var snapshotThrownSentinel = throwFailure
            ? new InvalidOperationException("sentinel snapshot writer failure")
            : null;
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            FailInitialStateRead = false,
            ThrowSnapshotWrite = throwFailure,
            SnapshotWriteThrownException = snapshotThrownSentinel,
            FailSnapshotWrite = !throwFailure && !returnFalse,
            ReturnFalseSnapshotWrite = returnFalse,
            SafeVersion = 1,
            SafePosition = store.Events[0].SortableUniqueIdValue
        };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(
            new SortableUniqueId(store.Events[0].SortableUniqueIdValue),
            CatchUpStartPositionSource.RestoredCheckpoint),
            hadNewEvents: true);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokePrivateTaskAsync(grain, "CompleteCatchUp"));

        Assert.Contains("Catch-up final persistence failed", exception.Message);
        if (throwFailure)
        {
            Assert.Same(snapshotThrownSentinel, exception.InnerException);
        }
        else if (returnFalse)
        {
            Assert.Null(exception.InnerException);
        }
        Assert.Empty(host.AddCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
        Assert.True((await grain.GetProjectionHeadStatusAsync()).IsCatchUpInProgress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_persistence_resultbox_error_preserves_inner_exception_for_both_snapshot_paths(bool streaming)
    {
        var sentinel = new InvalidOperationException("sentinel final persistence failure");
        var store = new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            FailInitialStateRead = false,
            SnapshotWriteException = sentinel,
            SafeVersion = 1,
            SafePosition = store.Events[0].SortableUniqueIdValue
        };
        var tempDirectory = Path.Combine(Path.GetTempPath(), "sekiban-g78-final-persist-" + Guid.NewGuid().ToString("N"));
        var tempManager = streaming
            ? new TempFileSnapshotManager(
                new SnapshotTempFileOptions { TempDirectory = tempDirectory },
                NullLogger<TempFileSnapshotManager>.Instance)
            : null;
        var grain = CreateGrain(
            store,
            host,
            actorOptions: new GeneralMultiProjectionActorOptions
            {
                PersistIntervalSeconds = 0,
                SkipPersistWhenSafeCheckpointUnchanged = false,
                UseStreamingSnapshotIO = streaming
            },
            tempFileSnapshotManager: tempManager,
            processedEvents: Array.Empty<SerializableEvent>());
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(
            new SortableUniqueId(store.Events[0].SortableUniqueIdValue),
            CatchUpStartPositionSource.RestoredCheckpoint),
            hadNewEvents: true);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokePrivateTaskAsync(grain, "CompleteCatchUp"));

        Assert.Contains("Catch-up final persistence failed", exception.Message);
        Assert.Same(sentinel, exception.InnerException);
        Assert.Empty(host.AddCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
    }

    [Fact]
    public async Task Pending_application_failure_never_emits_completion_pulse()
    {
        var store = new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            ThrowOnApply = true,
            FailInitialStateRead = false
        };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        GetPrivateField<Queue<SerializableEvent>>(grain, "_pendingStreamEvents").Enqueue(store.Events[0]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokePrivateTaskAsync(grain, "CompleteCatchUp"));

        Assert.Equal("pending event application failed", exception.Message);
        Assert.Equal(new[] { (EventCount: 1, FinishedCatchUp: false) }, host.AddCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
        Assert.True((await grain.GetProjectionHeadStatusAsync()).IsCatchUpInProgress);
    }

    [Fact]
    public async Task Buffered_application_failure_never_emits_completion_pulse()
    {
        var store = new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            ThrowOnApply = true,
            FailInitialStateRead = false
        };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        GetPrivateField<List<SerializableEvent>>(grain, "_eventBuffer").Add(store.Events[0]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokePrivateTaskAsync(grain, "CompleteCatchUp"));

        Assert.Equal("pending event application failed", exception.Message);
        Assert.Equal(new[] { (EventCount: 1, FinishedCatchUp: false) }, host.AddCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
        Assert.True((await grain.GetProjectionHeadStatusAsync()).IsCatchUpInProgress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_buffered_application_failure_never_reaches_promotion_or_completion_for_each_reader(bool streaming)
    {
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore([1])
            : new ProductionCatchUpEventStore([1]);
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            ThrowOnApply = true,
            FailInitialStateRead = false
        };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(
            new SortableUniqueId(store.Events[0].SortableUniqueIdValue),
            CatchUpStartPositionSource.RestoredCheckpoint));
        GetPrivateField<List<SerializableEvent>>(grain, "_eventBuffer").Add(store.Events[0]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokePrivateTaskAsync(grain, "CompleteCatchUp"));

        Assert.Equal("pending event application failed", exception.Message);
        Assert.Equal(new[] { (EventCount: 1, FinishedCatchUp: false) }, host.AddCalls);
        Assert.Equal(0, host.StateCalls);
        Assert.DoesNotContain(host.AddCalls, call => call.FinishedCatchUp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Public_refresh_drops_already_processed_pending_duplicates_without_mutating_live_state(bool streaming)
    {
        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore(
                [0],
                firstReadStarted,
                releaseFirstRead)
            : new ProductionCatchUpEventStore(
                [0],
                firstReadStarted,
                releaseFirstRead);
        var pendingEvent = CreatePendingEvent(20_000);
        var unchangedPosition = SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(-2), Guid.Empty);
        var host = new ProductionCatchUpProjectionHost
        {
            AllowApply = true,
            FailInitialStateRead = false,
            SafePosition = unchangedPosition
        };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        var processedIds = GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds");
        processedIds.Add(pendingEvent.Id);
        var oldTime = DateTime.UtcNow.AddMinutes(-1);
        SetPrivateField(grain, "_lastEventTime", oldTime);
        SetPrivateField(grain, "_liveLastPosition", "before-duplicate");

        var refresh = grain.RefreshAsync();
        await firstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await grain.ProcessEventBatch([pendingEvent, pendingEvent]);

        Assert.Equal(oldTime, GetPrivateFieldValue(grain, "_lastEventTime"));
        releaseFirstRead.TrySetResult();
        await refresh;

        Assert.Equal(new[] { (EventCount: 0, FinishedCatchUp: true) }, host.AddCalls);
        Assert.Equal(0, host.SnapshotWriteCalls);
        Assert.Equal(0, store.PersistentState.WriteCalls);
        Assert.Empty(host.AppliedEventIds);
        Assert.Equal(123L, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.Equal(oldTime, GetPrivateFieldValue(grain, "_lastEventTime"));
        Assert.Equal("before-duplicate", GetPrivateField<string?>(grain, "_liveLastPosition"));
        Assert.Empty(GetPrivateField<Queue<Guid>>(grain, "_processedEventIdOrder"));

        var catchUp = await grain.GetCatchUpStatusAsync();
        Assert.False(catchUp.IsActive);
        Assert.Equal(0, catchUp.PendingStreamEvents);
        Assert.Equal(unchangedPosition, catchUp.CurrentPosition);

        var head = await grain.GetProjectionHeadStatusAsync();
        Assert.False(head.IsCatchUpInProgress);
        Assert.Equal(0, head.CurrentEventVersion);
        Assert.Equal(0, head.ConsistentEventVersion);
        Assert.Equal(unchangedPosition, head.CurrentLastSortableUniqueId);
        Assert.Equal(unchangedPosition, head.ConsistentLastSortableUniqueId);
        Assert.Equal(0, head.PendingStreamEventCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Public_refresh_deduplicates_new_pending_receipts_before_one_apply_for_each_reader(bool streaming)
    {
        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore(
                [0],
                firstReadStarted,
                releaseFirstRead)
            : new ProductionCatchUpEventStore(
                [0],
                firstReadStarted,
                releaseFirstRead);
        var pendingEvent = CreatePendingEvent(20_000);
        var host = new ProductionCatchUpProjectionHost { AllowApply = true, FailInitialStateRead = false };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        var oldTime = DateTime.UtcNow.AddMinutes(-1);
        SetPrivateField(grain, "_lastEventTime", oldTime);
        SetPrivateField(grain, "_liveLastPosition", "before-new");

        var refresh = grain.RefreshAsync();
        await firstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await grain.ProcessEventBatch([pendingEvent, pendingEvent]);

        Assert.Equal(oldTime, GetPrivateFieldValue(grain, "_lastEventTime"));
        releaseFirstRead.TrySetResult();
        await refresh;

        Assert.Equal(
            new[] { (EventCount: 1, FinishedCatchUp: false), (EventCount: 0, FinishedCatchUp: true) },
            host.AddCalls);
        Assert.Equal(new[] { pendingEvent.Id }, host.AppliedEventIds);
        Assert.Equal(124L, GetPrivateField<long>(grain, "_eventsProcessed"));
        Assert.True((DateTime)GetPrivateFieldValue(grain, "_lastEventTime")! > oldTime);
        Assert.Equal(pendingEvent.SortableUniqueIdValue, GetPrivateField<string?>(grain, "_liveLastPosition"));
        Assert.Equal(new[] { pendingEvent.Id }, GetPrivateField<Queue<Guid>>(grain, "_processedEventIdOrder"));
    }

    private static async Task InvokeProgressUpdateAsync(
        MultiProjectionGrain grain,
        int batchNumber,
        string position,
        int fetchedCount = 5_000,
        HybridEventStore? hybridCatchUpStore = null,
        HybridReadBatchMetadata? hybridReadBatchMetadata = null)
    {
        var updateMethod = grain.GetType().GetMethod("UpdateCatchUpProgressAfterBatch", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(updateMethod);
        await InvokePrivateTaskAsync(
            updateMethod!,
            grain,
            [
                GetPrivateFieldValue(grain, "_catchUpProgress"),
                GetPrivateFieldValue(grain, "_host"),
                batchNumber,
                "beginning",
                Array.Empty<Guid>(),
                position,
                null,
                500,
                fetchedCount,
                fetchedCount,
                0,
                0L,
                0L,
                0,
                hybridCatchUpStore,
                hybridReadBatchMetadata,
                "empty",
                false
            ]);
    }

    private static HybridEventStore CreateHybrid(int maxEvents) =>
        new(
            new ProductionCatchUpEventStore(),
            new EmptyColdObjectStorage(),
            new JsonlColdSegmentFormatHandler(),
            new DefaultServiceIdProvider(),
            Options.Create(new ColdEventStoreOptions
            {
                Enabled = true,
                CatchUpPersistMaxEventsWithoutSnapshot = maxEvents,
                CatchUpPersistMaxInterval = TimeSpan.FromHours(1)
            }),
            NullLogger<HybridEventStore>.Instance);

    private static object? InvokePrivate(object target, string methodName, object?[] args) =>
        target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static MultiProjectionGrain CreateGrain(
        ProductionCatchUpEventStore store,
        IProjectionActorHost? host = null,
        MultiProjectionGrainState? state = null,
        GeneralMultiProjectionActorOptions? actorOptions = null,
        IEnumerable<SerializableEvent>? processedEvents = null,
        RecordingPersistentState<MultiProjectionGrainState>? persistentState = null,
        TempFileSnapshotManager? tempFileSnapshotManager = null,
        IMultiProjectionStateStore? checkpointStore = null,
        ILogger<MultiProjectionGrain>? logger = null,
        IProjectionActorHostFactory? hostFactory = null)
    {
        host ??= new ProductionCatchUpProjectionHost();
        persistentState ??= new RecordingPersistentState<MultiProjectionGrainState>
        {
            State = state ?? new MultiProjectionGrainState()
        };
        store.PersistentState = persistentState;
        var grain = new MultiProjectionGrain(
            persistentState,
            hostFactory ?? new ProductionCatchUpProjectionHostFactory(host),
            store,
            new DefaultOrleansEventSubscriptionResolver(),
            multiProjectionStateStore: checkpointStore,
            eventStats: null,
            actorOptions: actorOptions ?? new GeneralMultiProjectionActorOptions
            {
                PersistIntervalSeconds = 0,
                SkipPersistWhenSafeCheckpointUnchanged = true
            },
            tempFileSnapshotManager: tempFileSnapshotManager,
            logger: logger ?? NullLogger<MultiProjectionGrain>.Instance,
            eventStoreFactory: null,
            serviceIdProvider: new DefaultServiceIdProvider());

        SetPrivateField(grain, "_isInitialized", true);
        SetPrivateField(grain, "_host", host);
        SetPrivateField(grain, "_grainKey", "production-catch-up");
        SetPrivateField(grain, "_projectorName", "production-catch-up");
        SetPrivateField(grain, "_serviceId", DefaultServiceIdProvider.DefaultServiceId);
        SetPrivateField(grain, "_eventsProcessed", 123L); // Irregular residue: old modulo must not fire at batch ten.

        var processedIds = GetPrivateField<HashSet<Guid>>(grain, "_processedEventIds");
        foreach (var ev in processedEvents ?? store.Events)
        {
            processedIds.Add(ev.Id);
        }

        return grain;
    }

    private static SerializableEvent CreatePendingEvent(long tick)
    {
        return new SerializableEvent(
            [1],
            SortableUniqueId.GetTickString(tick) + SortableUniqueId.GetIdString(Guid.Empty),
            Guid.CreateVersion7(),
            new EventMetadata("aggregate", "command", "pending"),
            [],
            "ProductionCatchUpEvent");
    }

    private static string? GetCatchUpCurrentPosition(MultiProjectionGrain grain)
    {
        var progress = GetPrivateField<object>(grain, "_catchUpProgress");
        var current = progress.GetType().GetProperty("CurrentPosition", BindingFlags.Instance | BindingFlags.Public)!.GetValue(progress);
        return current?.GetType().GetProperty("Value", BindingFlags.Instance | BindingFlags.Public)!.GetValue(current) as string;
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field!.GetValue(target));
    }

    private static void SetPrivateField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }

    private static async Task InvokePrivateTaskAsync(MethodInfo method, object target, object?[] args)
    {
        var task = Assert.IsAssignableFrom<Task>(method.Invoke(target, args));
        await task;
    }

    private static Task InvokePrivateTaskAsync(
        MultiProjectionGrain target,
        string methodName,
        object?[]? args = null)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task>(method!.Invoke(target, args));
    }

    private static void SeedWindow(MultiProjectionGrain grain, DateTime lastPersistUtc, bool usedCold)
    {
        SetPrivateField(grain, "_eventsProcessedSinceLastCatchUpPersist", 7L);
        SetPrivateField(grain, "_eventsFetchedSinceLastCatchUpPersist", 8L);
        SetPrivateField(grain, "_lastCatchUpPersistUtc", lastPersistUtc);
        SetPrivateField(grain, "_lastCatchUpUsedCold", usedCold);
    }

    private static void SetActiveCatchUp(
        MultiProjectionGrain grain,
        CatchUpStartPositionLease? startLease,
        bool hadNewEvents = false)
    {
        var progressType = grain.GetType().GetNestedType("CatchUpProgress", BindingFlags.NonPublic);
        Assert.NotNull(progressType);
        var progress = Activator.CreateInstance(progressType!);
        Assert.NotNull(progress);
        SetPrivateProperty(progress!, "StartLease", startLease);
        SetPrivateProperty(progress!, "IsActive", startLease is not null);
        SetPrivateProperty(progress!, "HadNewEvents", hadNewEvents);
        SetPrivateProperty(progress!, "StartTime", DateTime.UtcNow);
        SetPrivateProperty(progress!, "LastAttempt", DateTime.UtcNow);
        SetPrivateField(grain, "_catchUpProgress", progress);
        if (startLease is not null)
        {
            SetPrivateField(grain, "_catchUpTimer", new NoOpDisposable());
        }
    }

    private static void SetPrivateProperty(object target, string name, object? value)
    {
        var property = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(property);
        property!.SetValue(target, value);
    }

    private static void AssertWindowReset(MultiProjectionGrain grain, DateTime before)
    {
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsProcessedSinceLastCatchUpPersist"));
        Assert.Equal(0L, GetPrivateField<long>(grain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.True(GetPrivateField<DateTime>(grain, "_lastCatchUpPersistUtc") > before);
        Assert.Null(GetPrivateFieldValue(grain, "_lastCatchUpUsedCold"));
    }

    private static void AssertWindowPreserved(MultiProjectionGrain grain, DateTime expectedTime, bool usedCold)
    {
        Assert.Equal(7L, GetPrivateField<long>(grain, "_eventsProcessedSinceLastCatchUpPersist"));
        Assert.Equal(8L, GetPrivateField<long>(grain, "_eventsFetchedSinceLastCatchUpPersist"));
        Assert.Equal(expectedTime, GetPrivateField<DateTime>(grain, "_lastCatchUpPersistUtc"));
        Assert.Equal(usedCold, GetPrivateField<bool>(grain, "_lastCatchUpUsedCold"));
    }

    private static object? GetPrivateFieldValue(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field!.GetValue(target);
    }

    private sealed class RecordingPersistentState<T> : IPersistentState<T> where T : new()
    {
        public T State { get; set; } = new();
        public string Etag => "test-etag";
        public bool RecordExists => true;
        public int WriteCalls { get; private set; }
        public bool FailNextFaultWrite { get; set; }
        public int FailedFaultWrites { get; private set; }
        public Func<Task>? NextWrite { get; set; }

        public Task ClearStateAsync()
        {
            State = new T();
            return Task.CompletedTask;
        }

        public Func<Task>? ReadProvider { get; set; }
        public Task ReadStateAsync() => ReadProvider?.Invoke() ?? Task.CompletedTask;

        public Task WriteStateAsync()
        {
            WriteCalls++;
            if (FailNextFaultWrite && State is MultiProjectionGrainState { FaultMessage: not null })
            {
                FailNextFaultWrite = false;
                FailedFaultWrites++;
                throw new IOException("injected fault-descriptor write failure");
            }
            var nextWrite = NextWrite;
            NextWrite = null;
            return nextWrite?.Invoke() ?? Task.CompletedTask;
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class ProductionCatchUpProjectionHostFactory(IProjectionActorHost host) : IProjectionActorHostFactory
    {
        public bool FailNextCreate { get; set; }

        public IProjectionActorHost Create(
            string projectorName,
            GeneralMultiProjectionActorOptions? options = null,
            Microsoft.Extensions.Logging.ILogger? logger = null)
        {
            if (FailNextCreate)
            {
                FailNextCreate = false;
                throw new InvalidOperationException("Injected host creation failure");
            }
            return host is ProductionCatchUpProjectionHost { RebuildRequired: true }
                ? new ProductionCatchUpProjectionHost { AllowApply = true, FailInitialStateRead = false }
                : host;
        }
    }

    private sealed record DeterministicMaterializedProjection(
        string StartPosition,
        int EventCount,
        string OrderedEventIdDigest)
    {
        public static DeterministicMaterializedProjection From(string startPosition, IEnumerable<Guid> eventIds)
        {
            var ids = eventIds.ToArray();
            var digestInput = string.Join(
                "|",
                new[] { startPosition }.Concat(ids.Select(id => id.ToString("D"))));
            var digest = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(digestInput)));
            return new DeterministicMaterializedProjection(startPosition, ids.Length, digest);
        }
    }

    private sealed class TestProjectionPayload : IMultiProjectionPayload
    {
    }

    private sealed class ProductionCatchUpProjectionHost : IProjectionActorHost, IRebuildSignalingHost
    {
        public bool UsesExternalValues { get; init; }
        public bool ExternalValueReloadRequired { get; set; }
        public TaskCompletionSource<MultiProjectionState>? ParkedState { get; set; }
        public int QueryCalls { get; private set; }
        public bool RebuildRequired { get; set; }
        public bool SignalOnPromotion { get; init; }
        public int SignalOnPromotionCall { get; init; }
        public bool SignalOnForcePromotion { get; init; }
        public string? RebuildOffendingEventId => "00000000-0000-0000-0000-000000000002";
        public string? RebuildOffendingPosition => "late-position";
        public string? RebuildReason => "explicit promotion rebuild";
        public string? RebuildSafeHeadPosition => "head-position";
        public string? RebuildSafeHeadEventId => "00000000-0000-0000-0000-000000000003";
        public DateTime? RebuildSignaledAtUtc => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public bool FailSnapshotWrite { get; set; }
        public ProjectionFaultDescriptor? CurrentFault { get; private set; }
        public ProjectionFaultDescriptor? HeadFault { get; init; }
        public bool FailHeadWithoutFault { get; init; }
        public void RestoreFault(ProjectionFaultDescriptor fault) => CurrentFault = fault;
        public bool ThrowSnapshotWrite { get; init; }
        public Exception? SnapshotWriteThrownException { get; init; }
        public bool ReturnFalseSnapshotWrite { get; init; }
        public Exception? SnapshotWriteException { get; init; }
        public bool AllowApply { get; init; }
        public bool FailSafePromotionWithResult { get; init; }
        public bool ThrowSafePromotion { get; init; }
        public Exception? SafePromotionException { get; init; }
        public bool ThrowOnApply { get; init; }
        public bool FailInitialStateRead { get; init; } = true;
        public string? ProjectionStartPosition { get; init; }
        public int SafeVersion { get; init; }
        public string? SafePosition { get; init; }
        public int StateMetadataCalls { get; private set; }
        public int StateCalls { get; private set; }
        public int SafeCheckpointCalls { get; private set; }
        public int SnapshotWriteCalls { get; private set; }
        public List<(int EventCount, bool FinishedCatchUp)> AddCalls { get; } = [];
        public IReadOnlyList<Guid> AppliedEventIds => _appliedEventIds;
        public int AppliedEventCount => _appliedEventIds.Count;
        public string? LastAppliedPosition { get; private set; }
        public DeterministicMaterializedProjection MaterializedProjection =>
            DeterministicMaterializedProjection.From(ProjectionStartPosition ?? string.Empty, _appliedEventIds);

        private readonly List<Guid> _appliedEventIds = [];

        public Task? ApplyPause { get; set; }
        public Task AddSerializableEventsAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp = true)
        {
            AddCalls.Add((events.Count, finishedCatchUp));
            if (events.Count > 0 && (!AllowApply || ThrowOnApply))
            {
                throw new InvalidOperationException("pending event application failed");
            }

            if (events.Count > 0)
            {
                _appliedEventIds.AddRange(events.Select(ev => ev.Id));
                LastAppliedPosition = events[^1].SortableUniqueIdValue;
            }

            return ApplyPause ?? Task.CompletedTask;
        }

        public Task<ProjectionStateMetadata> GetStateMetadataAsync(bool includeUnsafe = true)
        {
            StateMetadataCalls++;
            return Task.FromResult(new ProjectionStateMetadata(
                    "production-catch-up",
                    "v1",
                    IsCatchedUp: true,
                    UnsafeVersion: 0,
                    UnsafeLastSortableUniqueId: null,
                    UnsafeLastEventId: null,
                    SafeVersion: SafeVersion,
                    SafeLastSortableUniqueId: SafePosition));
        }

        public Task<MultiProjectionState> GetStateAsync(bool canGetUnsafeState = true)
        {
            StateCalls++;
            if (ParkedState is { } parked) return parked.Task;
            if (SignalOnPromotion && (SignalOnPromotionCall == 0 || StateCalls == SignalOnPromotionCall)) RebuildRequired = true;
            if (StateCalls == 1 && FailInitialStateRead)
            {
                return Task.FromException<MultiProjectionState>(new InvalidOperationException("no state payload"));
            }

            if (ThrowSafePromotion)
            {
                CurrentFault = HeadFault;
                throw new InvalidOperationException("safe promotion failed by throw");
            }

            if (FailSafePromotionWithResult)
            {
                return Task.FromException<MultiProjectionState>(
                    SafePromotionException ?? new InvalidOperationException("safe promotion failed by result"));
            }

            return Task.FromResult<MultiProjectionState>(new MultiProjectionState(
                new TestProjectionPayload(),
                "production-catch-up",
                "v1",
                SafePosition ?? string.Empty,
                Guid.Empty,
                SafeVersion));
        }

        public Task<ProjectionHeadStatus> GetProjectionHeadStatusAsync()
        {
            if (FailHeadWithoutFault) throw new InvalidOperationException("head unavailable");
            if (HeadFault != null)
            {
                CurrentFault = HeadFault;
                throw new InvalidOperationException(HeadFault.Message);
            }
            var completed = AddCalls.Any(call => call is { EventCount: 0, FinishedCatchUp: true });
            var position = LastAppliedPosition ?? SafePosition;
            var current = new ProjectionPosition(_appliedEventIds.Count, position);
            var consistent = new ProjectionPosition(_appliedEventIds.Count, position);
            var catchUp = new ProjectionCatchUpStatus(
                IsInProgress: !completed,
                CurrentSortableUniqueId: position,
                TargetSortableUniqueId: position,
                PendingStreamEventCount: 0);
            return Task.FromResult(new ProjectionHeadStatus(
                "production-catch-up",
                "v1",
                current,
                consistent,
                catchUp));
        }

        public Task<bool> WriteSnapshotToStreamAsync(
            Stream target,
            bool canGetUnsafeState,
            CancellationToken cancellationToken) => WriteSnapshotAsync(target);

        public Task<bool> WriteSnapshotForPersistenceToStreamAsync(
            Stream target,
            bool canGetUnsafeState,
            int offloadThresholdBytes,
            CancellationToken cancellationToken) => WriteSnapshotAsync(target);

        private async Task<bool> WriteSnapshotAsync(Stream target)
        {
            SnapshotWriteCalls++;
            if (ThrowSnapshotWrite)
            {
                throw SnapshotWriteThrownException ?? new InvalidOperationException("snapshot write threw");
            }

            if (SnapshotWriteException is { } snapshotWriteException)
            {
                throw snapshotWriteException;
            }

            if (FailSnapshotWrite)
            {
                throw new InvalidOperationException("snapshot write failed");
            }

            if (ReturnFalseSnapshotWrite)
            {
                return false;
            }

            await target.WriteAsync(new byte[] { 1 });
            return true;
        }

        public Task<bool> RestoreSnapshotFromStreamAsync(Stream source, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<SerializableQueryResult> ExecuteQueryAsync(
            SerializableQueryParameter query,
            int? safeVersion,
            string? safeThreshold,
            DateTime? safeThresholdTime,
            int? unsafeVersion)
        {
            QueryCalls++;
            return Task.FromResult(new SerializableQueryResult());
        }

        public Task<SerializableListQueryResult> ExecuteListQueryAsync(
            SerializableQueryParameter query,
            int? safeVersion,
            string? safeThreshold,
            DateTime? safeThresholdTime,
            int? unsafeVersion) => throw new NotSupportedException();

        public void ForcePromoteBufferedEvents()
        {
            if (SignalOnForcePromotion) RebuildRequired = true;
        }
        public void CompactSafeHistory() { }
        public void ForcePromoteAllBufferedEvents() { }
        public Task<string> GetSafeLastSortableUniqueIdAsync()
        {
            SafeCheckpointCalls++;
            return Task.FromResult(SafePosition ?? string.Empty);
        }
        public Task<bool> IsSortableUniqueIdReceivedAsync(string sortableUniqueId) => Task.FromResult(false);
        public long EstimateStateSizeBytes(bool includeUnsafeDetails) => 1;
        public string PeekCurrentSafeWindowThreshold() => SortableUniqueId.Generate(DateTime.UtcNow, Guid.Empty);
        public string GetProjectorVersion() => "v1";

        public int RewriteCalls { get; private set; }

        public async Task<bool> RewriteSnapshotVersionAsync(
            Stream source,
            Stream target,
            string newVersion,
            CancellationToken cancellationToken)
        {
            RewriteCalls++;
            await source.CopyToAsync(target, cancellationToken);
            return true;
        }
    }

    private class ProductionCatchUpEventStore : IEventStore
    {
        private int _readCalls;
        protected readonly List<string?> ReadSinceValuesStorage = new();

        private readonly IReadOnlyList<int> _batchSizes;
        private readonly TaskCompletionSource? _firstReadStarted;
        private readonly TaskCompletionSource? _releaseFirstRead;
        private int _firstReadBlocked;

        public ProductionCatchUpEventStore(
            IReadOnlyList<int>? batchSizes = null,
            TaskCompletionSource? firstReadStarted = null,
            TaskCompletionSource? releaseFirstRead = null,
            IReadOnlyList<SerializableEvent>? events = null,
            RecordingPersistentState<MultiProjectionGrainState>? persistentState = null)
        {
            _batchSizes = batchSizes ?? Enumerable.Repeat(500, 10).ToArray();
            _firstReadStarted = firstReadStarted;
            _releaseFirstRead = releaseFirstRead;
            var totalEventCount = _batchSizes.Sum();
            Events = events ?? Enumerable.Range(0, totalEventCount)
                .Select(index => new SerializableEvent(
                    new byte[] { 1 },
                    SortableUniqueId.GetTickString(10_000 + index) + SortableUniqueId.GetIdString(Guid.Empty),
                    Guid.CreateVersion7(),
                    new EventMetadata("aggregate", "command", "test"),
                    new List<string>(),
                    "ProductionCatchUpEvent"))
                .ToArray();
            PersistentState = persistentState ?? new RecordingPersistentState<MultiProjectionGrainState>();
        }

        public IReadOnlyList<SerializableEvent> Events { get; }
        public int ReadCalls => Volatile.Read(ref _readCalls);
        public IReadOnlyList<string?> ReadSinceValues => ReadSinceValuesStorage;
        public RecordingPersistentState<MultiProjectionGrainState> PersistentState { get; set; }

        public int FailNextReads { get; set; }
        public int FailedReads { get; private set; }

        protected IReadOnlyList<SerializableEvent> NextBatch()
        {
            if (FailNextReads > 0)
            {
                FailNextReads--;
                FailedReads++;
                throw new TimeoutException("store read failed");
            }
            var call = Interlocked.Increment(ref _readCalls);
            var batchIndex = call - 1;
            if (batchIndex >= _batchSizes.Count)
            {
                return Array.Empty<SerializableEvent>();
            }

            var offset = _batchSizes.Take(batchIndex).Sum();
            return Events.Skip(offset).Take(_batchSizes[batchIndex]).ToArray();
        }

        public virtual async Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since = null) =>
            await ReadNextBatchAsync(since);

        public virtual async Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(
            SortableUniqueId? since,
            int? maxCount) =>
            await ReadNextBatchAsync(since);

        private async Task<IReadOnlyList<SerializableEvent>> ReadNextBatchAsync(SortableUniqueId? since)
        {
            ReadSinceValuesStorage.Add(since?.Value);
            if (_firstReadStarted is not null && Interlocked.Exchange(ref _firstReadBlocked, 1) == 0)
            {
                _firstReadStarted.TrySetResult();
                if (_releaseFirstRead is not null)
                {
                    await _releaseFirstRead.Task;
                }
            }
            return NextBatch();
        }

        public Task<IEnumerable<TagStream>> ReadTagsAsync(ITag tag) => throw new NotSupportedException();
        public Task<TagState> GetLatestTagAsync(ITag tag) => throw new NotSupportedException();
        public Task<bool> TagExistsAsync(ITag tag) => throw new NotSupportedException();
        public Task<long> GetEventCountAsync(SortableUniqueId? since = null) => throw new NotSupportedException();
        public Task<IEnumerable<TagInfo>> GetAllTagsAsync(string? tagGroup = null) => throw new NotSupportedException();
        public Task<SerializableEvent?> ReadSerializableEventAsync(Guid eventId) => throw new NotSupportedException();
        public Task<IEnumerable<SerializableEvent>> ReadSerializableEventsByTagAsync(ITag tag, SortableUniqueId? since = null) => throw new NotSupportedException();

        public virtual Task<(IReadOnlyList<SerializableEvent> Events, IReadOnlyList<TagWriteResult> TagWrites)> WriteSerializableEventsAsync(
            IEnumerable<SerializableEvent> events) => throw new NotSupportedException();

        public virtual Task<string> GetLatestSortableUniqueIdAsync() => throw new NotSupportedException();
    }

    public class DeactivationOnlyRuntime : DispatchProxy
    {
        public List<string> Calls { get; } = [];
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IGrainRuntime.DelayDeactivation))
            {
                Calls.Add(args!.OfType<TimeSpan>().Single() == TimeSpan.Zero ? "release" : "pin");
                return null;
            }
            if (targetMethod?.Name == "DeactivateOnIdle")
            {
                Calls.Add("deactivate");
                return null;
            }
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private sealed class CursorAwareProductionCatchUpEventStore(IReadOnlyList<SerializableEvent> events)
        : ProductionCatchUpEventStore([], events: events)
    {
        public Func<Task>? AfterRead { get; set; }

        public override Task<string> GetLatestSortableUniqueIdAsync() =>
            Task.FromResult(Events.LastOrDefault()?.SortableUniqueIdValue ?? string.Empty);

        public override Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since = null) =>
            ReadAllSerializableEventsAsync(since, null);

        public override async Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since, int? maxCount)
        {
            ReadSinceValuesStorage.Add(since?.Value);
            var remaining = Events.Where(ev => since is null || new SortableUniqueId(ev.SortableUniqueIdValue).IsLaterThan(since));
            var batch = remaining.Take(maxCount ?? int.MaxValue).ToArray();
            if (AfterRead != null) await AfterRead();
            return batch;
        }
    }

    private sealed class HeadAwareProductionCatchUpEventStore(
        TaskCompletionSource readStarted,
        TaskCompletionSource releaseRead) : ProductionCatchUpEventStore([1], readStarted, releaseRead)
    {
        public int HeadReadCalls { get; private set; }

        public override Task<string> GetLatestSortableUniqueIdAsync()
        {
            HeadReadCalls++;
            return Task.FromResult(Events[^1].SortableUniqueIdValue);
        }
    }

    private sealed class ProductionStreamingCatchUpEventStore : ProductionCatchUpEventStore, IStreamingSerializableEventStore
    {
        private readonly TaskCompletionSource? _firstReadStarted;
        private readonly TaskCompletionSource? _releaseFirstRead;
        private int _firstReadBlocked;

        public ProductionStreamingCatchUpEventStore(
            IReadOnlyList<int>? batchSizes = null,
            TaskCompletionSource? firstReadStarted = null,
            TaskCompletionSource? releaseFirstRead = null)
            : base(batchSizes, firstReadStarted, releaseFirstRead)
        {
            _firstReadStarted = firstReadStarted;
            _releaseFirstRead = releaseFirstRead;
        }

        public async Task<SerializableEventStreamReadResult> StreamAllSerializableEventsAsync(
            SortableUniqueId? since,
            int? maxCount,
            Func<SerializableEvent, ValueTask> onEvent,
            CancellationToken cancellationToken = default)
        {
            ReadSinceValuesInternal(since);
            if (_firstReadStarted is not null && Interlocked.Exchange(ref _firstReadBlocked, 1) == 0)
            {
                _firstReadStarted.TrySetResult();
                if (_releaseFirstRead is not null)
                {
                    await _releaseFirstRead.Task;
                }
            }
            var batch = NextBatch();
            foreach (var ev in batch)
            {
                await onEvent(ev);
            }

            return new SerializableEventStreamReadResult(
                batch.Count,
                batch.Count == 0 ? null : batch[^1].SortableUniqueIdValue);
        }

        public override Task<string> GetLatestSortableUniqueIdAsync() =>
            Task.FromResult(Events.LastOrDefault()?.SortableUniqueIdValue ?? string.Empty);

        private void ReadSinceValuesInternal(SortableUniqueId? since) => ReadSinceValuesStorage.Add(since?.Value);

    }

    private sealed class EmptyColdObjectStorage : IColdObjectStorage
    {
        public Task<ColdStorageObject?> GetAsync(string path, CancellationToken ct) =>
            Task.FromResult<ColdStorageObject?>(null);

        public Task<bool> PutAsync(string path, Stream data, string? expectedETag, CancellationToken ct) =>
            Task.FromResult(true);

        public Task<bool> PutAsync(string path, byte[] data, string? expectedETag, CancellationToken ct) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        public Task<bool> DeleteAsync(string path, CancellationToken ct) =>
            Task.FromResult(true);
    }
}
