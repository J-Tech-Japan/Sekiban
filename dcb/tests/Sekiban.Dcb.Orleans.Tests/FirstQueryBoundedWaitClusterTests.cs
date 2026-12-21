using Microsoft.Extensions.Configuration;
using Orleans.Streams;
using Sekiban.Dcb.Orleans.ServiceId;
using Sekiban.Dcb.ServiceId;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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

/// <summary>
///     SEK-G90 / #1253: deterministic parked timer tests on a non-reentrant Orleans grain.
/// </summary>
public class FirstQueryBoundedWaitClusterTests : IAsyncLifetime
{
    private TestCluster _cluster = null!;
    private IClusterClient _client => _cluster.Client;

    public async Task InitializeAsync()
    {
        Env.Reset();
        var builder = new TestClusterBuilder { PortAllocator = new MaterializedViewTestPorts() };
        builder.Options.InitialSilosCount = 1;
        var uniqueId = Guid.NewGuid().ToString("N")[..8];
        builder.Options.ClusterId = $"G90-bw-{uniqueId}";
        builder.Options.ServiceId = $"G90-bw-{uniqueId}";
        builder.AddSiloBuilderConfigurator<Configurator>();
        builder.AddClientBuilderConfigurator<StreamClient>();
        _cluster = builder.Build();
        await _cluster.DeployAsync();
    }

    public async Task DisposeAsync()
    {
        await _cluster.StopAllSilosAsync();
        _cluster.Dispose();
    }

    private sealed class StreamClient : IClientBuilderConfigurator
    {
        public void Configure(IConfiguration configuration, IClientBuilder clientBuilder) =>
            clientBuilder.AddMemoryStreams("EventStreamProvider");
    }

    [Fact]
    public async Task Fallback_recovers_unpublished_event_while_stream_keeps_delivering()
    {
        Env.FallbackSeconds = 1;
        Env.SafeWindowMs = 15000;
        Env.WaitMs = 0;
        var grain = _client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
        await grain.GetStateAsync();
        await PollUntilAsync(async () => (await grain.GetStatusAsync()) is { IsCatchUpActive: false, IsSubscriptionActive: true });
        var stream = _client.GetStreamProvider("EventStreamProvider").GetStream<SerializableEvent>(
            StreamId.Create(ServiceIdGrainKey.BuildStreamNamespace("AllEvents", DefaultServiceIdProvider.DefaultServiceId), Guid.Empty));
        var before = await grain.GetStatusAsync();
        var missed = ToSerializable(CreateEvent(new Counted("missed"), DateTime.UtcNow));
        var successor = ToSerializable(CreateEvent(new Counted("next"), DateTime.UtcNow.AddMilliseconds(1)));
        await grain.SeedEventsAsync([missed, successor]);
        await stream.OnNextAsync(successor);
        var sent = 1;
        await PollUntilAsync(async () =>
        {
            var status = await grain.GetStatusAsync();
            if (status.FallbackAppliedEvents > before.FallbackAppliedEvents) return true;
            await stream.OnNextAsync(ToSerializable(CreateEvent(new Counted("traffic"), DateTime.UtcNow)));
            sent++;
            return false;
        });
        await PollUntilAsync(async () => (await grain.GetStatusAsync()).EventsProcessed >= sent + 1);
        var after = await grain.GetStatusAsync();
        Assert.True(after.FallbackRefreshes > before.FallbackRefreshes);
        Assert.NotNull(after.LastEventTime);
        Assert.Equal(sent + 1, ((CountProjector)(await grain.GetStateAsync()).Payload).Count);
        Assert.Equal(0, ((CountProjector)(await grain.GetStateAsync(false)).Payload).Count);
    }

    private IDisposable ParkBackground(TaskCompletionSource release, Action<CatchUpProductionObservation>? entered = null) =>
        CatchUpProductionTestHooks.Register(Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId,
            CountProjector.MultiProjectorName, async (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundEnteredGate)
                {
                    entered?.Invoke(observation);
                    await release.Task;
                }
            });

    private async Task<IMultiProjectionGrain> FreshAsync(DateTime? timestamp = null)
    {
        var t0 = timestamp ?? DateTime.UtcNow;
        await Env.EventStore.WriteSerializableEventsAsync(Enumerable.Range(0, 3)
            .Select(i => ToSerializable(CreateEvent(new Counted($"e{i}"), t0.AddSeconds(-60 + i)))).ToArray()).AsResultBoxAsync();
        return _client.GetGrain<IMultiProjectionGrain>(CountProjector.MultiProjectorName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutLiveWaiter_TimerStillNeedsFiveEmptyBatches(bool timeOut)
    {
        var grain = await FreshAsync();
        var ticks = 0;
        var verified = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            async (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundEnteredGate)
                {
                    Interlocked.Increment(ref ticks);
                    await release.Task;
                }
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead)
                    verified.TrySetResult(Volatile.Read(ref ticks));
            });
        try
        {
            if (timeOut)
            {
                var result = await grain.GetStateAsync().AsResultBoxAsync();
                Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, result.GetException().Message);
            }
            Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(6, await verified.Task.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [InlineData("state")]
    [InlineData("snapshot")]
    [InlineData("scalar")]
    [InlineData("list")]
    public async Task ParkedBackground_AllSurfacesFailWithinBudget_WithoutInvocationReplay(string surface)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        var leases = new HashSet<CatchUpStartPositionLease>(ReferenceEqualityComparer.Instance);
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            async (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.InvocationEnteredGate) Interlocked.Increment(ref invocations);
                if (point == CatchUpProductionHookPoint.BackgroundEnteredGate)
                {
                    lock (leases) leases.Add(observation.Start!);
                    await release.Task;
                }
            });
        try
        {
            var grain = await FreshAsync();
            var executor = new OrleansDcbExecutor(_client, Env.EventStore, Env.Domain);
            var sw = Stopwatch.StartNew();
            Exception error;
            if (surface == "state") error = (await grain.GetStateAsync().AsResultBoxAsync()).GetException();
            else if (surface == "snapshot") error = (await grain.GetSnapshotJsonAsync().AsResultBoxAsync()).GetException();
            else
            {
                try
                {
                    error = surface == "scalar"
                        ? (await executor.QueryAsync(new CountQuery())).GetException()
                        : (await executor.QueryAsync(new CountListQuery())).GetException();
                }
                catch (InvalidOperationException ex) { error = ex; }
            }
            Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, error.Message, StringComparison.Ordinal);
            Assert.Contains("current position", error.Message);
            Assert.Contains("target position", error.Message);
            Assert.Contains("events processed", error.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), sw.Elapsed.ToString());
            Assert.Equal(0, invocations);
            var status = await grain.GetStatusAsync();
            Assert.True(status.FirstQueryCatchUpPending);
            Assert.Null(status.LastError);
            var polls = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => grain.GetStateAsync().AsResultBoxAsync()));
            Assert.All(polls, result => Assert.False(result.IsSuccess));
            lock (leases) Assert.Single(leases);
            release.TrySetResult();
            await PollUntilAsync(async () => !(await grain.GetStatusAsync()).FirstQueryCatchUpPending);
            Assert.Equal(3, ((CountProjector)(await grain.GetStateAsync().AsResultBoxAsync()).GetValue().Payload).Count);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ParkedIdleSettlement_PollsDoNotRestartCatchUp_AndLaterQuerySucceeds()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var settlements = 0;
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            async (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundStarted) Interlocked.Increment(ref starts);
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead)
                {
                    Interlocked.Increment(ref settlements);
                    parked.TrySetResult();
                    await release.Task;
                }
            });
        try
        {
            var grain = await FreshAsync();
            _ = await grain.GetStateAsync().AsResultBoxAsync();
            // The timer has completed; Ensure now owns the execution gate and active progress, with no timer.
            await parked.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, Volatile.Read(ref starts));
            var polls = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => grain.GetStateAsync().AsResultBoxAsync()));
            Assert.All(polls, result =>
            {
                Assert.False(result.IsSuccess);
                Assert.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix,
                    result.GetException().Message, StringComparison.Ordinal);
            });
            Assert.Equal(1, Volatile.Read(ref starts));
            Assert.Equal(1, Volatile.Read(ref settlements));
            Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
            release.TrySetResult();
            await PollUntilAsync(async () =>
            {
                var pending = (await grain.GetStatusAsync()).FirstQueryCatchUpPending;
                if (pending) Assert.Equal(1, Volatile.Read(ref starts));
                return !pending;
            });
            var result = await grain.GetStateAsync().AsResultBoxAsync();
            Assert.True(result.IsSuccess);
            Assert.Equal(3, ((CountProjector)result.GetValue().Payload).Count);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task AlreadyRefreshedToHead_GetStateSettlesWithinBudget_WithoutBackgroundRestart()
    {
        Env.WaitMs = 2000;
        IMultiProjectionGrain grain;
        // Stop the activation timer deterministically, leaving the first-query gate pending for RefreshAsync.
        using (CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            (point, _) => point == CatchUpProductionHookPoint.BackgroundEnteredGate
                ? Task.FromException(new InvalidOperationException("stop activation catch-up before manual refresh"))
                : Task.CompletedTask))
        {
            grain = await FreshAsync();
            await PollUntilAsync(async () => !(await grain.GetStatusAsync()).IsCatchUpActive);
        }
        await grain.RefreshAsync();
        Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
        var startsBeforeSettlement = 0;
        var settlementCompleted = false;
        var observationGate = new object();
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            (point, _) =>
            {
                lock (observationGate)
                {
                    if (point == CatchUpProductionHookPoint.InvocationCompleted) settlementCompleted = true;
                    // GetStateAsync may start its standard background catch-up after Ensure settles.
                    if (point == CatchUpProductionHookPoint.BackgroundStarted && !settlementCompleted)
                        startsBeforeSettlement++;
                }
                return Task.CompletedTask;
            });
        var sw = Stopwatch.StartNew();
        var result = await grain.GetStateAsync().AsResultBoxAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.GetException().ToString());
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(Env.WaitMs), sw.Elapsed.ToString());
        Assert.Equal(3, ((CountProjector)result.GetValue().Payload).Count);
        Assert.False((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
        lock (observationGate)
        {
            Assert.True(settlementCompleted);
            Assert.Equal(0, startsBeforeSettlement);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdQueries_VerifyAfterFirstEmptyTick(bool concurrent)
    {
        Env.WaitMs = 5000;
        var grain = await FreshAsync();
        var ticks = 0;
        var ticksAtVerification = 0;
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundEnteredGate) Interlocked.Increment(ref ticks);
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead)
                    Interlocked.CompareExchange(ref ticksAtVerification, Volatile.Read(ref ticks), 0);
                return Task.CompletedTask;
            });
        var first = grain.GetStateAsync().AsResultBoxAsync();
        if (concurrent)
        {
            var second = _client.GetGrain<IMultiProjectionGrain>(SecondProjector.MultiProjectorName);
            var other = await second.GetStateAsync().AsResultBoxAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(3, ((SecondProjector)other.GetValue().Payload).Count);
        }
        var result = await first.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(3, ((CountProjector)result.GetValue().Payload).Count);
        Assert.Equal(2, Volatile.Read(ref ticksAtVerification));
    }

    [Fact]
    public async Task FastBackground_SucceedsWithinLargeBudget()
    {
        Env.WaitMs = 20_000;
        var grain = await FreshAsync();
        var result = await grain.GetStateAsync().AsResultBoxAsync();
        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.GetException().ToString());
        Assert.Equal(3, ((CountProjector)result.GetValue().Payload).Count);
        Assert.False((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task DefaultPath_RunsInvocationDespiteParkedBackground(int waitMs)
    {
        Env.WaitMs = waitMs;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            async (point, _) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundBeforeGate) await release.Task;
                if (point == CatchUpProductionHookPoint.InvocationEnteredGate) entered.TrySetResult();
            });
        try
        {
            var grain = await FreshAsync();
            var result = await grain.GetStateAsync().AsResultBoxAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(result.IsSuccess);
            Assert.True(entered.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task TailPoison_FaultPrecedesCatchUpError_AndDoesNotStartNewRun()
    {
        var t0 = DateTime.UtcNow;
        var leases = new HashSet<CatchUpStartPositionLease>(ReferenceEqualityComparer.Instance);
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundEnteredGate)
                    lock (leases) leases.Add(observation.Start!);
                return Task.CompletedTask;
            });
        var grain = await FreshAsync(t0);
        await Env.EventStore.WriteSerializableEventsAsync([
            ToSerializable(CreateEvent(new Counted("poison"), t0.AddSeconds(-50)))]).AsResultBoxAsync();
        await PollUntilAsync(async () =>
        {
            var result = await grain.GetStateAsync().AsResultBoxAsync();
            return !result.IsSuccess && !result.GetException().Message.Contains(
                MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, StringComparison.Ordinal);
        });
        int runs;
        lock (leases) runs = leases.Count;
        for (var i = 0; i < 3; i++)
        {
            var result = await grain.GetStateAsync().AsResultBoxAsync();
            Assert.False(result.IsSuccess);
            Assert.DoesNotContain(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, result.GetException().Message);
            Assert.Contains("tail poison", result.GetException().Message);
        }
        lock (leases) Assert.Equal(runs, leases.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedAttempt_RestartsIncrementally_WithoutDoubleApplying(bool restoredSnapshot, bool restoreFailure)
    {
        var t0 = DateTime.UtcNow;
        Env.WaitMs = 20_000;
        var grain = await FreshAsync(t0);
        if (restoredSnapshot)
        {
            Assert.True((await grain.GetStateAsync().AsResultBoxAsync()).IsSuccess);
            Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
            await grain.RequestDeactivationAsync();
            await Task.Delay(1000);
            await Env.EventStore.WriteSerializableEventsAsync([
                ToSerializable(CreateEvent(new Counted("tail"), t0.AddSeconds(-40)))]).AsResultBoxAsync();
        }
        Env.WaitMs = 100;
        Env.GatingStore.FailRestore = restoreFailure;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var starts = new List<CatchUpStartPositionLease>();
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            async (point, observation) =>
            {
                // An inactive bounded poll now retries through background Ensure instead of a timer restart.
                if (point == CatchUpProductionHookPoint.InvocationBeforeRead && failed.Task.IsCompleted)
                {
                    lock (starts) starts.Add(observation.Start!);
                    await release.Task;
                    return;
                }
                if (point != CatchUpProductionHookPoint.BackgroundEnteredGate) return;
                lock (starts) starts.Add(observation.Start!);
                if (Interlocked.Increment(ref calls) == 2)
                {
                    failed.TrySetResult();
                    throw new InvalidOperationException("one failed background attempt");
                }
                if (calls > 2) await release.Task;
            });
        try
        {
            _ = await grain.GetStateAsync().AsResultBoxAsync();
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await PollUntilAsync(async () => !(await grain.GetStatusAsync()).IsCatchUpActive);
            Assert.NotNull((await grain.GetStatusAsync()).CatchUpTargetPosition);
            var result = await grain.GetStateAsync().AsResultBoxAsync();
            Assert.False(result.IsSuccess);
            Assert.Contains("one failed background attempt", result.GetException().Message);
            var status = await grain.GetStatusAsync();
            Assert.Contains("one failed background attempt", status.LastBackgroundCatchUpError!);
            lock (starts)
            {
                Assert.Equal(CatchUpStartPositionSource.InferredCheckpoint, starts[^1].Source);
                Assert.NotNull(starts[^1].StartPosition);
            }
            release.TrySetResult();
            await PollUntilAsync(async () => !(await grain.GetStatusAsync()).FirstQueryCatchUpPending);
            Assert.Equal(restoredSnapshot ? 4 : 3,
                ((CountProjector)(await grain.GetStateAsync().AsResultBoxAsync()).GetValue().Payload).Count);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task RestoredSnapshot_BackgroundEnsureFailure_PollRetriesWithoutDoubleApplying()
    {
        var t0 = DateTime.UtcNow;
        Env.WaitMs = 20_000;
        var grain = await FreshAsync(t0);
        Assert.Equal(3, ((CountProjector)(await grain.GetStateAsync().AsResultBoxAsync()).GetValue().Payload).Count);
        Assert.True((await grain.PersistStateAsync().AsResultBoxAsync()).IsSuccess);
        await grain.RequestDeactivationAsync();
        await Task.Delay(1000);
        await Env.EventStore.WriteSerializableEventsAsync([
            ToSerializable(CreateEvent(new Counted("tail"), t0.AddSeconds(-40)))]).AsResultBoxAsync();

        Env.WaitMs = 100;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var starts = 0;
        using var hook = CatchUpProductionTestHooks.Register(
            Sekiban.Dcb.ServiceId.DefaultServiceIdProvider.DefaultServiceId, CountProjector.MultiProjectorName,
            async (point, observation) =>
            {
                if (point == CatchUpProductionHookPoint.BackgroundStarted) Interlocked.Increment(ref starts);
                if (point != CatchUpProductionHookPoint.InvocationBeforeRead) return;
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new InvalidOperationException("transient background Ensure failure");
                Assert.Equal(CatchUpStartPositionSource.InferredCheckpoint, observation.Start!.Source);
                Assert.NotNull(observation.Start.StartPosition);
                retryEntered.TrySetResult();
                await release.Task;
            });
        try
        {
            _ = await grain.GetStateAsync().AsResultBoxAsync();
            await PollUntilAsync(async () =>
                (await grain.GetStatusAsync()).LastBackgroundCatchUpError?.Contains(
                    "transient background Ensure failure", StringComparison.Ordinal) == true);
            var result = await grain.GetStateAsync().AsResultBoxAsync();
            Assert.False(result.IsSuccess);
            Assert.Contains("transient background Ensure failure", result.GetException().Message);
            await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, Volatile.Read(ref attempts));
            Assert.Equal(1, Volatile.Read(ref starts));
            Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
            release.TrySetResult();
            await PollUntilAsync(async () =>
            {
                var pending = (await grain.GetStatusAsync()).FirstQueryCatchUpPending;
                if (pending) Assert.Equal(1, Volatile.Read(ref starts));
                return !pending;
            });
            result = await grain.GetStateAsync().AsResultBoxAsync();
            Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.GetException().ToString());
            Assert.Equal(4, ((CountProjector)result.GetValue().Payload).Count);
        }
        finally { release.TrySetResult(); }
    }

    internal static async Task PollUntilAsync(Func<Task<bool>> predicate)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (await predicate()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Timed out waiting for background settlement/fault");
    }

    private static Event CreateEvent(IEventPayload payload, DateTime timestamp) => new(
        payload, SortableUniqueId.Generate(timestamp, Guid.NewGuid()), payload.GetType().Name,
        Guid.NewGuid(), new EventMetadata(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "test"), new List<string>());

    private static SerializableEvent ToSerializable(Event ev) => new(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ev.Payload, ev.Payload.GetType())),
        ev.SortableUniqueIdValue, ev.Id, ev.EventMetadata, ev.Tags.ToList(), ev.EventType);

    public record Counted(string Tag) : IEventPayload;
    public record CountResult(int Count);
    public record CountRow(int Index);

    public record CountQuery : IMultiProjectionQuery<CountProjector, CountQuery, CountResult>
    {
        public static ResultBox<CountResult> HandleQuery(CountProjector p, CountQuery q, IQueryContext c) =>
            ResultBox.FromValue(new CountResult(p.Count));
    }

    public record CountListQuery : IMultiProjectionListQuery<CountProjector, CountListQuery, CountRow>, IQueryPagingParameter
    {
        public int? PageNumber { get; init; }
        public int? PageSize { get; init; }
        public static ResultBox<IEnumerable<CountRow>> HandleFilter(CountProjector p, CountListQuery q, IQueryContext c) =>
            ResultBox.FromValue(Enumerable.Range(0, p.Count).Select(i => new CountRow(i)));
        public static ResultBox<IEnumerable<CountRow>> HandleSort(IEnumerable<CountRow> f, CountListQuery q, IQueryContext c) =>
            ResultBox.FromValue(f);
    }

    [global::Orleans.GenerateSerializer]
    public record CountProjector : IMultiProjector<CountProjector>
    {
        [global::Orleans.Id(0)]
        public int Count { get; init; }
        public static string MultiProjectorName => "g90-bw-count";
        public static string MultiProjectorVersion => "1.0.0";
        public static CountProjector GenerateInitialPayload() => new();
        public static ResultBox<CountProjector> Project(
            CountProjector payload, Event ev, List<ITag> tags, DcbDomainTypes domainTypes, SortableUniqueId safeWindowThreshold) =>
            ev.Payload is Counted { Tag: "poison" }
                ? ResultBox.Error<CountProjector>(new InvalidOperationException("tail poison"))
                : ResultBox.FromValue(payload with { Count = payload.Count + 1 });
    }

    [global::Orleans.GenerateSerializer]
    public record SecondProjector : IMultiProjector<SecondProjector>
    {
        [global::Orleans.Id(0)]
        public int Count { get; init; }
        public static string MultiProjectorName => "g182-second";
        public static string MultiProjectorVersion => "1.0.0";
        public static SecondProjector GenerateInitialPayload() => new();
        public static ResultBox<SecondProjector> Project(
            SecondProjector payload, Event ev, List<ITag> tags, DcbDomainTypes domainTypes, SortableUniqueId safeWindowThreshold) =>
            ResultBox.FromValue(payload with { Count = payload.Count + 1 });
    }

    internal static class Env
    {
        public static int SafeWindowMs { get; set; }
        public static int FallbackSeconds { get; set; }
        public static int WaitMs { get; set; } = 100;
        public static DcbDomainTypes Domain { get; private set; } = BuildDomain();
        public static InMemoryEventStore EventStore { get; private set; } = new(Domain.EventTypes);
        public static RestoreFailingStore GatingStore { get; private set; } = new(new InMemoryMultiProjectionStateStore());

        public static void Reset()
        {
            SafeWindowMs = 3000;
            FallbackSeconds = 60;
            WaitMs = 100;
            Domain = BuildDomain();
            EventStore = new InMemoryEventStore(Domain.EventTypes);
            GatingStore = new RestoreFailingStore(new InMemoryMultiProjectionStateStore());
        }

        private static DcbDomainTypes BuildDomain()
        {
            var eventTypes = new SimpleEventTypes();
            eventTypes.RegisterEventType<Counted>("Counted");
            var mp = new SimpleMultiProjectorTypes();
            mp.RegisterProjector<CountProjector>();
            mp.RegisterProjector<SecondProjector>();
            var q = new SimpleQueryTypes();
            q.RegisterQuery<CountQuery>();
            q.RegisterListQuery<CountListQuery>();
            return new DcbDomainTypes(eventTypes, new SimpleTagTypes(), new SimpleTagProjectorTypes(),
                new SimpleTagStatePayloadTypes(), mp, q, new JsonSerializerOptions());
        }
    }

    internal sealed class RestoreFailingStore(IGenerationAwareCheckpointStore inner) : DelegatingCheckpointStore(inner), IMultiProjectionStateStore
    {
        public bool FailRestore { get; set; }
        public new Task<Stream> OpenStateDataReadStreamAsync(MultiProjectionStateRecord record, CancellationToken ct = default) =>
            FailRestore ? Task.FromException<Stream>(new InvalidOperationException("snapshot restore unavailable"))
                : base.OpenStateDataReadStreamAsync(record, ct);
    }

    private class Configurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder
                .ConfigureServices(services =>
                {
                    services.AddSingleton<DcbDomainTypes>(Env.Domain);
                    services.AddSingleton<IEventStore>(Env.EventStore);
                    services.AddSingleton<IMultiProjectionStateStore>(Env.GatingStore);
                    services.AddSingleton<IEventSubscriptionResolver>(
                        new DefaultOrleansEventSubscriptionResolver("EventStreamProvider", "AllEvents", Guid.Empty));
                    services.AddSingleton<IBlobStorageSnapshotAccessor, MockBlobStorageSnapshotAccessor>();
                    services.AddTransient<IMultiProjectionEventStatistics, NoOpMultiProjectionEventStatistics>();
                    services.AddTransient(_ => new GeneralMultiProjectionActorOptions
                    {
                        SafeWindowMs = Env.SafeWindowMs,
                        FallbackCheckIntervalSeconds = Env.FallbackSeconds,
                        FirstQueryCatchUpMaxWaitMs = Env.WaitMs,
                        CatchUpMaxConsecutiveFailures = 1
                    });
                    services.AddSekibanDcbNativeRuntime();
                })
                .AddMemoryGrainStorageAsDefault()
                .AddMemoryGrainStorage("OrleansStorage")
                .AddMemoryGrainStorage("PubSubStore")
                .AddMemoryStreams("EventStreamProvider")
                .AddMemoryGrainStorage("EventStreamProvider");
        }
    }
}
