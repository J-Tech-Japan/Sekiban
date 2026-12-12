using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
namespace Sekiban.Dcb.InMemory;

/// <summary>
///     Minimal in-memory bridge that forwards newly persisted events to cached multi-projection actors.
///     Only actors that were previously requested are updated; new actors still rely on catch-up replay.
/// </summary>
[Obsolete(
    "Moved to Sekiban.Dcb.Core.Testing (namespace Sekiban.Dcb.Testing). This type is volatile/in-process and is for tests only; it lives in a production package for historical reasons, which is how it reached production once. Behaviour is unchanged and it will not be removed before the next major version.")]
public class InMemoryMultiProjectionEventPublisher : IEventPublisher
{
    private readonly InMemoryObjectAccessor _objectAccessor;

    public InMemoryMultiProjectionEventPublisher(InMemoryObjectAccessor objectAccessor)
    {
        _objectAccessor = objectAccessor ?? throw new ArgumentNullException(nameof(objectAccessor));
    }

    public Task PublishAsync(
        IReadOnlyCollection<(Event Event, IReadOnlyCollection<ITag> Tags)> events,
        CancellationToken cancellationToken = default)
    {
        if (_objectAccessor.HasExternalValueRegistry)
            return PublishWithExternalValuesAsync(events, cancellationToken);
        if (events == null || events.Count == 0) return Task.CompletedTask;
        var actors = _objectAccessor.GetMultiProjectionActorsSnapshot();
        if (actors.Count == 0) return Task.CompletedTask;
        var batch = events.Select(tuple => tuple.Event).ToList();
        foreach (var actor in actors)
        {
            try { actor.AddEventsAsync(batch, true, EventSource.Stream).GetAwaiter().GetResult(); }
            catch { /* Historical best-effort behavior for ordinary projectors. */ }
        }
        return Task.CompletedTask;
    }

    private async Task PublishWithExternalValuesAsync(
        IReadOnlyCollection<(Event Event, IReadOnlyCollection<ITag> Tags)> events,
        CancellationToken cancellationToken = default)
    {
        if (events == null || events.Count == 0)
        {
            return;
        }

        var eventBatch = events.Select(tuple => tuple.Event).ToList();
        var actors = _objectAccessor.SnapshotAndQueue(eventBatch);
        if (actors.Count == 0)
        {
            return;
        }

        // Process synchronously to keep tests deterministic and avoid fire-and-forget failures.
        foreach (var pair in actors)
        {
            var actor = pair.Value;
            try
            {
                if (actor.UsesExternalValues)
                {
                    await actor.AddEventsAsync(eventBatch, finishedCatchUp: true, EventSource.Stream).ConfigureAwait(false);
                    if (actor.RebuildRequired) _objectAccessor.RemoveActor(pair.Key, actor);
                    continue;
                }
                actor.AddEventsAsync(eventBatch, finishedCatchUp: true, EventSource.Stream)
                    .GetAwaiter()
                    .GetResult();
            }
            catch
            {
                if (actor.UsesExternalValues) _objectAccessor.RemoveActor(pair.Key, actor);
                // Ordinary projectors retain their historical best-effort behavior.
            }
        }

        return;
    }
}
