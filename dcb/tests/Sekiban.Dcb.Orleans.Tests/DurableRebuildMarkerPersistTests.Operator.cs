using Sekiban.Dcb.Orleans.Grains;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public partial class DurableRebuildMarkerPersistTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    internal sealed partial class CountingStateStore
    {
        public string? Invalidation;
        public SaveGate? Capture;
        public SaveGate? Metadata;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static async Task ParkAsync(SaveGate? gate)
        {
            if (gate == null) return;
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(Limit);
        }

        public Task CapturingAsync() => ParkAsync(Interlocked.Exchange(ref Capture, null));
        public Task BeforeMetadataAsync() => ParkAsync(Interlocked.Exchange(ref Metadata, null));
        public void TimerAttemptFinished() => Completion?.TrySetResult();
        public TaskCompletionSource? Completion;
    }

    private async Task<IMultiProjectionGrain> PromotedGapAsync()
    {
        var now = DateTime.UtcNow;
        var grain = await SeedAsync(now);
        var gap = ToSerializable(CreateEvent(new Counted("gap"), now.AddSeconds(-31)));
        Assert.True(string.CompareOrdinal(gap.SortableUniqueIdValue, MarkerGrainStorage.Read().LastSortableUniqueId) < 0);
        await grain.SeedEventsAsync([gap]);
        await AssertCountAndIdleAsync(grain, 1);
        return grain;
    }

    [Theory]
    [InlineData("cas")]
    [InlineData("legacy")]
    [InlineData("absent")]
    public async Task Operator_replays_promoted_gap_without_query_and_commits_checkpoint(string store)
    {
        await StartAsync(false, store: store, fallback: int.MaxValue, waitMs: 500);
        var grain = await PromotedGapAsync();
        if (store == "absent")
            await Env.StateStore.DeleteAsync(CountProjector.MultiProjectorName, "1.0.0");
        var pause = Env.Counting.FullPause = new CountingStateStore.SaveGate();
        try
        {
            await grain.RebuildFromEventsAsync().WaitAsync(Limit);
            await pause.Entered.Task.WaitAsync(Limit);
            Assert.True(MarkerGrainStorage.Read().RebuildRequired);
            Assert.True((await grain.GetStatusAsync()).IsCatchUpActive);
            Assert.True((await grain.GetStatusAsync()).FirstQueryCatchUpPending);
            if (store == "cas")
            {
                var reads = Env.Counting.FullReads;
                await grain.RebuildFromEventsAsync().WaitAsync(Limit);
                pause.Release.TrySetResult();
                await FirstQueryBoundedWaitClusterTests.PollUntilAsync(() => Task.FromResult(Env.Counting.FullReads > reads));
            }
        }
        finally { pause.Release.TrySetResult(); }
        await WaitForIdleAsync(grain);
        AssertMarkerCleared();
        Assert.Equal(2, MarkerGrainStorage.Read().EventsProcessed);
        Assert.Equal(2, (await Env.StateStore.GetLatestForVersionAsync(CountProjector.MultiProjectorName, "1.0.0"))!.EventsProcessed);
        await AssertCountAndIdleAsync(grain, 2);
    }

    [Fact]
    public async Task Operator_legacy_replay_still_faults_on_host_signal()
    {
        await StartAsync(false, store: "legacy");
        var grain = await PromotedGapAsync();
        var late = ToSerializable(CreateEvent(new Counted("signal"), DateTime.UtcNow.AddMinutes(-5)));
        await grain.SeedEventsAsync([late]);
        CatchUpProductionTestHooks.RequestRebuildOnReceipt(late.Id);
        await grain.RebuildFromEventsAsync();
        await FirstQueryBoundedWaitClusterTests.PollUntilAsync(() => Task.FromResult(MarkerGrainStorage.Read().FaultMessage != null));
        Assert.Contains("SEK-G20", MarkerGrainStorage.Read().FaultMessage);
        var writes = MarkerGrainStorage.WriteCount;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(grain.RebuildFromEventsAsync);
        Assert.Contains(nameof(grain.ResetProjectionFaultAsync), error.Message);
        Assert.Equal(writes, MarkerGrainStorage.WriteCount);
    }

    [Fact]
    public async Task Operator_legacy_delete_fences_until_query_and_reactivation_restores_repaired_count()
    {
        await StartAsync(false, store: "legacy", skipUnchanged: false);
        var grain = await PromotedGapAsync();
        Assert.True(await grain.DeleteExternalStateAsync());
        var writes = MarkerGrainStorage.WriteCount;
        Assert.True(await grain.PersistStateAsync());
        Assert.Equal(writes, MarkerGrainStorage.WriteCount);
        Assert.Null(await Env.StateStore.GetLatestForVersionAsync(CountProjector.MultiProjectorName, "1.0.0"));
        await AssertCountAndIdleAsync(grain, 2);
        await AssertReactivationWithoutFullReplayAsync(grain, 2);
    }

    private static (string?, long, DateTime, long) Checkpoint()
    {
        var state = MarkerGrainStorage.Read();
        return (state.LastSortableUniqueId, state.EventsProcessed, state.LastPersistTime, state.CheckpointRevision);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("active")]
    [InlineData("doubt")]
    [InlineData("clear")]
    public async Task Operator_failed_transition_preserves_marker_until_same_activation_query(string failure)
    {
        await StartAsync(false, skipUnchanged: false);
        var grain = await PromotedGapAsync();
        var original = Checkpoint();
        Env.StateStore.Invalidation = failure;
        MarkerGrainStorage.FailResetWrites = failure == "clear";
        if (failure == "clear")
        {
            await Assert.ThrowsAsync<global::Orleans.Runtime.OrleansException>(grain.RebuildFromEventsAsync);
            Assert.True(MarkerGrainStorage.ResetFailures > 0);
        }
        else await Assert.ThrowsAsync<InvalidOperationException>(grain.RebuildFromEventsAsync);
        MarkerGrainStorage.FailResetWrites = false;
        var writes = Env.StateStore.WriteCount;
        Assert.True(await grain.PersistStateAsync());
        Assert.Equal(writes, Env.StateStore.WriteCount);
        Assert.Equal(original, Checkpoint());
        Assert.True(MarkerGrainStorage.Read().RebuildRequired);
        var reads = Env.Counting.FullReads;
        await AssertCountAndIdleAsync(grain, 2);
        Assert.True(Env.Counting.FullReads > reads);
        AssertMarkerCleared();
    }

    [Theory]
    [InlineData("capture", false)]
    [InlineData("metadata", false)]
    [InlineData("metadata", true)]
    [InlineData("replace", false)]
    public async Task Operator_interleaved_persist_timer_cannot_publish_old_checkpoint(string point, bool streaming)
    {
        await StartAsync(streaming, persistIntervalSeconds: 2, skipUnchanged: false);
        var grain = await PromotedGapAsync();
        var store = Env.StateStore;
        var park = new CountingStateStore.SaveGate();
        if (point == "metadata") store.Metadata = park;
        else store.Capture = park;
        var replay = Env.Counting.FullPause = new CountingStateStore.SaveGate();
        try
        {
            await park.Entered.Task.WaitAsync(Limit);
            var original = Checkpoint();
            var writes = store.WriteCount;
            store.Completion = store.Finished;
            if (point == "replace")
            {
                await grain.RebuildFromEventsAsync().WaitAsync(Limit);
                await replay.Entered.Task.WaitAsync(Limit);
                original = Checkpoint();
            }
            else
            {
                store.Invalidation = "throw";
                await Assert.ThrowsAsync<InvalidOperationException>(grain.RebuildFromEventsAsync);
            }
            park.Release.TrySetResult();
            await store.Finished.Task.WaitAsync(Limit);
            Assert.True(MarkerGrainStorage.Read().RebuildRequired);
            Assert.Equal(original, Checkpoint());
            Assert.Equal(writes, store.WriteCount);
            if (point != "replace")
            {
                store.Invalidation = null;
                var activations = MarkerGrainStorage.ReadCount;
                await grain.RequestDeactivationAsync();
                await grain.GetStatusAsync();
                await replay.Entered.Task.WaitAsync(Limit);
                Assert.True(MarkerGrainStorage.ReadCount > activations);
            }
        }
        finally
        {
            park.Release.TrySetResult();
            replay.Release.TrySetResult();
        }
        await AssertCountAndIdleAsync(grain, 2);
        AssertMarkerCleared();
    }
}
