using Sekiban.Dcb.Events;
using Sekiban.Dcb.Orleans.Grains;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_background_reads_do_not_complete_the_catch_up(bool streaming)
    {
        var (store, host, grain) = CreateWithUnreadTail(streaming, failNextReads: 20);
        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));

        for (var i = 0; i < 20; i++) await InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync");

        Assert.Equal(20, store.FailedReads);
        Assert.Empty(host.AppliedEventIds);
        Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);

        for (var i = 0; i < 6; i++) await InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync");

        Assert.Equal(store.Events.Select(e => e.Id), host.AppliedEventIds);
        Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_reports_a_failed_read_and_leaves_the_catch_up_to_the_timer(bool streaming)
    {
        var (store, host, grain) = CreateWithUnreadTail(streaming, failNextReads: 5);

        await Assert.ThrowsAsync<TimeoutException>(() => grain.RefreshAsync());

        Assert.Empty(host.AppliedEventIds);
        Assert.True((await grain.GetCatchUpStatusAsync()).IsActive);
        Assert.NotNull(GetPrivateFieldValue(grain, "_catchUpTimer"));

        for (var i = 0; i < 6; i++) await InvokePrivateTaskAsync(grain, "ProcessCatchUpBatchAsync");

        Assert.Equal(store.Events.Select(e => e.Id), host.AppliedEventIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_still_survives_a_short_read_failure(bool streaming)
    {
        var (store, host, grain) = CreateWithUnreadTail(streaming, failNextReads: 4);

        await grain.RefreshAsync();

        Assert.Equal(store.Events.Select(e => e.Id), host.AppliedEventIds);
        Assert.False((await grain.GetCatchUpStatusAsync()).IsActive);
    }

    // Two events are in the store. The newer one also arrived from the stream while the catch-up was running.
    private static (ProductionCatchUpEventStore, ProductionCatchUpProjectionHost, MultiProjectionGrain) CreateWithUnreadTail(
        bool streaming, int failNextReads)
    {
        ProductionCatchUpEventStore store = streaming
            ? new ProductionStreamingCatchUpEventStore([2])
            : new ProductionCatchUpEventStore([2]);
        store.FailNextReads = failNextReads;
        var host = new ProductionCatchUpProjectionHost { AllowApply = true };
        var grain = CreateGrain(store, host, processedEvents: Array.Empty<SerializableEvent>());
        AttachDeactivationRuntime(grain);
        SetPrivateField(grain, "_testCatchUpTimer", () => (IDisposable)new NoOpDisposable());
        GetPrivateField<Queue<SerializableEvent>>(grain, "_pendingStreamEvents").Enqueue(store.Events[1]);
        return (store, host, grain);
    }
}
