using System.Diagnostics;

namespace Sekiban.Dcb.Orleans.Grains;

public partial class MultiProjectionGrain
{
    private BoundedWaiters? _boundedWaiters;

    // Grain turns serialize registration and timer observations. Each stopwatch defines
    // its own deadline, even if the poll's continuation runs late.
    internal sealed class BoundedWaiters(int generation, int budgetMs)
    {
        private readonly HashSet<Stopwatch> _active = new();
        private Task<string?>? _head;
        internal int Generation => generation;

        // A later waiter starts the capture if the store was not resolved for earlier ones.
        internal void Register(Stopwatch waiter, Func<Task<string>>? readHead)
        {
            _active.Add(waiter);
            if (readHead is not null) _head ??= CaptureAsync(readHead);
        }

        internal void Remove(Stopwatch waiter) => _active.Remove(waiter);

        // Starts the capture from a timer turn when a live waiter exists but none was started.
        internal void EnsureCapture(int currentGeneration, Func<Task<string>> readHead)
        {
            if (generation != currentGeneration || _head is not null) return;
            if (_active.Any(waiter => waiter.ElapsedMilliseconds < budgetMs)) _head = CaptureAsync(readHead);
        }

        // Never await this hint in a poll. A replacement generation owns a separate
        // task, so a late result cannot overwrite its head. The provider call runs on the
        // thread pool so a provider that blocks before returning its task cannot occupy
        // the grain turn and push a bounded poll past its deadline. It touches no grain state.
        private static async Task<string?> CaptureAsync(Func<Task<string>> readHead)
        {
            try { return await Task.Run(readHead); }
            catch (Exception) { return null; }
        }

        internal TimeSpan SemaphoreWait(int currentGeneration)
        {
            if (generation != currentGeneration) return TimeSpan.Zero;
            var remaining = TimeSpan.Zero;
            foreach (var waiter in _active)
            {
                var left = TimeSpan.FromMilliseconds(budgetMs) - waiter.Elapsed;
                if (left > remaining) remaining = left;
            }
            return TimeSpan.FromMilliseconds(Math.Min(200, Math.Floor(remaining.TotalMilliseconds)));
        }

        internal bool ReachedHead(int currentGeneration, string? cursor) =>
            generation == currentGeneration && _head is { IsCompletedSuccessfully: true, Result: { Length: > 0 } head } &&
            string.CompareOrdinal(cursor, head) >= 0 && _active.Any(waiter => waiter.ElapsedMilliseconds < budgetMs);
    }
}
