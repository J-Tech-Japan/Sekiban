using System.Diagnostics;
using Sekiban.Dcb.Orleans.Grains;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public class BoundedWaitersTests
{
    [Fact]
    public async Task OnlyLiveWaitersEnableTheTriggerAndSemaphoreWait()
    {
        var episode = new MultiProjectionGrain.BoundedWaiters(1, 10_000);
        Assert.Equal(TimeSpan.Zero, episode.SemaphoreWait(1));
        Assert.False(episode.ReachedHead(1, "b"));
        var first = Stopwatch.StartNew();
        var reads = 0;
        Task<string> Capture()
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult("b");
        }
        episode.Register(first, Capture);
        await WaitForHeadAsync(episode, 1, "b");
        Assert.False(episode.ReachedHead(1, "a"));
        Assert.Equal(TimeSpan.FromMilliseconds(200), episode.SemaphoreWait(1));
        episode.Remove(first);
        Assert.Equal(TimeSpan.Zero, episode.SemaphoreWait(1));
        Assert.False(episode.ReachedHead(1, "c"));

        var retry = Stopwatch.StartNew();
        episode.Register(retry, Capture);
        Assert.True(episode.ReachedHead(1, "c"));
        Assert.Equal(1, Volatile.Read(ref reads));
        episode.Remove(retry);
    }

    [Fact]
    public async Task DeadlineDisablesWaitEvenBeforeFinallyRuns()
    {
        var episode = new MultiProjectionGrain.BoundedWaiters(1, 80);
        var waiter = Stopwatch.StartNew();
        episode.Register(waiter, () => Task.FromResult("a"));
        Assert.InRange(episode.SemaphoreWait(1), TimeSpan.Zero, TimeSpan.FromMilliseconds(80));
        await Task.Delay(100);
        Assert.Equal(TimeSpan.Zero, episode.SemaphoreWait(1));
        Assert.False(episode.ReachedHead(1, "b"));
    }

    [Fact]
    public async Task RearmIgnoresLateCaptureUntilNewHeadIsAvailable()
    {
        var gate = new FirstQueryCatchUpGate();
        gate.Arm();
        var old = new MultiProjectionGrain.BoundedWaiters(gate.ArmGeneration, 10_000);
        var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        old.Register(Stopwatch.StartNew(), () => late.Task);
        gate.Arm();
        late.SetResult("a");
        await WaitForHeadAsync(old, 1, "a");
        Assert.False(old.ReachedHead(gate.ArmGeneration, "a"));
        Assert.Equal(TimeSpan.Zero, old.SemaphoreWait(gate.ArmGeneration));
        var current = new MultiProjectionGrain.BoundedWaiters(gate.ArmGeneration, 10_000);
        var head = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        current.Register(Stopwatch.StartNew(), () => head.Task);
        Assert.False(current.ReachedHead(2, "a"));
        head.SetResult("b");
        await WaitForHeadAsync(current, 2, "b");
        Assert.False(current.ReachedHead(2, "a"));
    }

    private static async Task WaitForHeadAsync(MultiProjectionGrain.BoundedWaiters episode, int generation, string cursor)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!episode.ReachedHead(generation, cursor)) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task UnresolvedStore_RegistersWithoutCapture_AndTimerStartsCaptureForLiveWaiter()
    {
        var episode = new MultiProjectionGrain.BoundedWaiters(1, 5000);
        var waiter = Stopwatch.StartNew();
        episode.Register(waiter, null);
        Assert.False(episode.ReachedHead(1, "z"));
        var reads = 0;
        episode.EnsureCapture(2, () => { reads++; return Task.FromResult("a"); });
        Assert.Equal(0, reads);
        episode.EnsureCapture(1, () => { reads++; return Task.FromResult("a"); });
        episode.EnsureCapture(1, () => { reads++; return Task.FromResult("a"); });
        await WaitUntilAsync(() => episode.ReachedHead(1, "a"));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void EnsureCapture_WithoutLiveWaiter_DoesNothing()
    {
        var episode = new MultiProjectionGrain.BoundedWaiters(1, 5000);
        var reads = 0;
        episode.EnsureCapture(1, () => { reads++; return Task.FromResult("a"); });
        Assert.Equal(0, reads);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }
    }
}
