using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Capabilities;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Storage;
using System.Collections.Concurrent;
using System.Linq;
namespace Sekiban.Dcb.InMemory;

/// <summary>
///     In-memory implementation of IActorObjectAccessor
///     Manages and provides access to actor instances
/// </summary>
[Obsolete(
    "Moved to Sekiban.Dcb.Core.Testing (namespace Sekiban.Dcb.Testing). This type is volatile/in-process and is for tests only; it lives in a production package for historical reasons, which is how it reached production once. Behaviour is unchanged and it will not be removed before the next major version.")]
public class InMemoryObjectAccessor : IActorObjectAccessor, IServiceProvider, IExecutorRuntimeDescriptorProvider, IDisposable, IAsyncDisposable
{
    /// <summary>
    ///     Actors are objects in a dictionary in this process. No cluster, no placement, no coordination with anything
    ///     else — which is exactly what a unit test wants, and exactly what production must not have.
    /// </summary>
    public ExecutorRuntimeDescriptor DescribeRuntime() =>
        new(ExecutorRuntimeKind.TestingInProcess, "InMemory (in-process actors)");

    private readonly ConcurrentDictionary<string, object> _actors = new();
    private readonly object _creationLock = new();
    private readonly DcbDomainTypes _domainTypes;
    private readonly IEventStore _eventStore;
    private readonly Dictionary<string, Creation> _creating = new(StringComparer.Ordinal);
    private readonly IExternalValueProviderRegistry? _registry;
    private Timer? _maintenance;
    private bool _disposed;
    /// <summary>Interval for idle external-value promotion and compaction; set before creating an actor.</summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>Options used by external-value actors; configure before requesting actors.</summary>
    public GeneralMultiProjectionActorOptions ExternalValueActorOptions { get; } = new();

    public InMemoryObjectAccessor(IExternalValueProviderRegistry registry, IEventStore eventStore, DcbDomainTypes domainTypes)
        : this(eventStore, domainTypes)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        ExternalValueActorOptions.ExternalValueProviders = registry;
    }

    internal bool HasExternalValueRegistry => _registry is not null;

    private bool IsExternalActor<T>(string id) =>
        (typeof(T) == typeof(GeneralMultiProjectionActor) || typeof(GeneralMultiProjectionActor).IsAssignableFrom(typeof(T))) &&
        _domainTypes.MultiProjectorTypes is IExternalValueMultiProjectorTypes types && types.UsesExternalValues(id);

    private sealed class Creation
    {
        internal readonly TaskCompletionSource<GeneralMultiProjectionActor> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Queue<IReadOnlyList<Event>> Queue = new();
    }

    private async Task<T> GetExternalActorAsync<T>(string id) where T : class
    {
        while (true)
        {
            GeneralMultiProjectionActor? cached = null;
            Creation? entry = null;
            var start = false;
            lock (_creationLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_actors.TryGetValue(id, out var value)) cached = (GeneralMultiProjectionActor)value;
                else if (!_creating.TryGetValue(id, out entry))
                {
                    entry = new Creation();
                    _creating.Add(id, entry);
                    start = true;
                }
            }
            if (cached is not null)
            {
                if (cached.RebuildRequired || cached.ExternalValueReloadRequired || cached.IsFaulted)
                {
                    RemoveActor(id, cached);
                    continue;
                }
                return (T)(object)cached;
            }
            if (start) _ = CompleteCreationAsync(id, entry!);
            return (T)(object)await entry!.Completion.Task.ConfigureAwait(false);
        }
    }

    private async Task CompleteCreationAsync(string id, Creation entry)
    {
        try
        {
            ExternalValueActorOptions.ExternalValueProviders = _registry;
            var actor = new GeneralMultiProjectionActor(_domainTypes, id, ExternalValueActorOptions);
            lock (_creationLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                StartMaintenance();
            }
            var events = (await _eventStore.ReadAllSerializableEventsAsync().ConfigureAwait(false)).ToList();
            if (events.Count > 0) await actor.AddSerializableEventsAsync(events, true).ConfigureAwait(false);
            if (actor.RebuildRequired) throw new InvalidOperationException("Projection rebuild required during catch-up.");
            while (true)
            {
                IReadOnlyList<Event>? batch;
                lock (_creationLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    // Empty-check and publication are atomic with the publisher's snapshot/enqueue operation.
                    if (entry.Queue.Count == 0)
                    {
                        _actors[id] = actor;
                        _creating.Remove(id);
                        entry.Completion.SetResult(actor);
                        return;
                    }
                    batch = entry.Queue.Dequeue();
                }
                await actor.AddEventsAsync(batch, true, EventSource.Stream).ConfigureAwait(false);
                if (actor.RebuildRequired) throw new InvalidOperationException("Projection rebuild required during catch-up.");
            }
        }
        catch (Exception ex)
        {
            lock (_creationLock)
            {
                if (_creating.TryGetValue(id, out var current) && ReferenceEquals(current, entry)) _creating.Remove(id);
            }
            entry.Completion.TrySetException(ex);
        }
    }

    internal IReadOnlyList<KeyValuePair<string, GeneralMultiProjectionActor>> SnapshotAndQueue(IReadOnlyList<Event> batch)
    {
        lock (_creationLock)
        {
            foreach (var entry in _creating.Values) entry.Queue.Enqueue(batch);
            return GetKeyedMultiProjectionActorsSnapshot();
        }
    }

    internal IReadOnlyList<KeyValuePair<string, GeneralMultiProjectionActor>> GetKeyedMultiProjectionActorsSnapshot() =>
        _actors.Where(pair => pair.Value is GeneralMultiProjectionActor)
            .Select(pair => new KeyValuePair<string, GeneralMultiProjectionActor>(pair.Key, (GeneralMultiProjectionActor)pair.Value)).ToList();

    internal bool RemoveActor(string key, GeneralMultiProjectionActor actor) =>
        ((ICollection<KeyValuePair<string, object>>)_actors).Remove(new(key, actor));

    private sealed class MaintenanceState(InMemoryObjectAccessor owner)
    {
        internal readonly WeakReference<InMemoryObjectAccessor> Owner = new(owner);
        internal Timer? Timer;
        internal int Running;
    }

    // Called only under _creationLock. The timer state keeps no strong reference to this accessor.
    private void StartMaintenance()
    {
        if (_maintenance is not null) return;
        var state = new MaintenanceState(this);
        var timer = new Timer(static value =>
        {
            var state = (MaintenanceState)value!;
            if (!state.Owner.TryGetTarget(out var owner)) { state.Timer?.Dispose(); return; }
            if (Interlocked.Exchange(ref state.Running, 1) != 0) return;
            try { owner.MaintainActors(); }
            finally { Volatile.Write(ref state.Running, 0); }
        }, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        state.Timer = timer;
        _maintenance = timer;
        timer.Change(MaintenanceInterval, MaintenanceInterval);
    }

    private void MaintainActors()
    {
        foreach (var pair in GetKeyedMultiProjectionActorsSnapshot())
        {
            if (!pair.Value.UsesExternalValues) continue;
            try
            {
                pair.Value.MaintainExternalValues();
                if (pair.Value.RebuildRequired) RemoveActor(pair.Key, pair.Value);
            }
            catch { RemoveActor(pair.Key, pair.Value); }
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_creationLock) { _disposed = true; timer = _maintenance; }
        // Drain callbacks outside the creation lock so no maintenance can run after Dispose returns.
        if (timer is not null) timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        Timer? timer;
        lock (_creationLock) { _disposed = true; timer = _maintenance; }
        if (timer is not null) await timer.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Gets the count of currently cached actors
    /// </summary>
    public int ActorCount => _actors.Count;

    public InMemoryObjectAccessor(IEventStore eventStore, DcbDomainTypes domainTypes)
    {
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _domainTypes = domainTypes ?? throw new ArgumentNullException(nameof(domainTypes));
    }

    public DcbDomainTypes DomainTypes => _domainTypes;

    /// <summary>
    /// Simple IServiceProvider implementation. For now we don't resolve external services,
    /// but query execution path requires a non-null provider; return null for any service type.
    /// </summary>
    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(DcbDomainTypes))
        {
            return _domainTypes;
        }

        if (serviceType == typeof(IEventTypes))
        {
            return _domainTypes.EventTypes;
        }

        if (serviceType == typeof(ITagProjectorTypes))
        {
            return _domainTypes.TagProjectorTypes;
        }

        if (serviceType == typeof(ITagTypes))
        {
            return _domainTypes.TagTypes;
        }

        if (serviceType == typeof(ITagStatePayloadTypes))
        {
            return _domainTypes.TagStatePayloadTypes;
        }

        return null;
    }

    public Task<T> GetActorAsync<T>(string actorId) where T : class
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return Task.FromException<T>(new ArgumentException("Actor ID cannot be null or empty", nameof(actorId)));
        }

        if (IsExternalActor<T>(actorId)) return GetExternalActorAsync<T>(actorId);
        try
        {
            // Check if actor already exists
            if (_actors.TryGetValue(actorId, out var existingActor))
            {
                if (existingActor is T typedActor)
                {
                    return Task.FromResult(typedActor);
                }

                return Task.FromException<T>(
                    new InvalidCastException($"Actor {actorId} exists but is not of type {typeof(T).Name}"));
            }

            // Create new actor based on the requested type
            lock (_creationLock)
            {
                // Double-check in case another thread created it
                if (_actors.TryGetValue(actorId, out existingActor))
                {
                    if (existingActor is T typedActor)
                    {
                        return Task.FromResult(typedActor);
                    }

                    return Task.FromException<T>(
                        new InvalidCastException($"Actor {actorId} exists but is not of type {typeof(T).Name}"));
                }

                // Create the appropriate actor
                var newActor = CreateActor<T>(actorId);
                if (newActor == null)
                {
                    return Task.FromException<T>(
                        new NotSupportedException($"Actor type {typeof(T).Name} is not supported"));
                }

                _actors[actorId] = newActor;
                return Task.FromResult(newActor);
            }
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    public Task<bool> ActorExistsAsync(string actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(_actors.ContainsKey(actorId));
    }

    private T? CreateActor<T>(string actorId) where T : class
    {
        // Parse the actor ID to determine the type
        var parts = actorId.Split(':');

        // Create TagConsistentActor
        if (typeof(T) == typeof(ITagConsistentActorCommon) && parts.Length >= 2)
        {
            // Format: "TagGroup:TagContent"
            var tagName = actorId;
            return new GeneralTagConsistentActor(
                tagName,
                _eventStore,
                new TagConsistentActorOptions(),
                _domainTypes.TagTypes) as T;
        }

        // Create TagStateActor
        if (typeof(T) == typeof(ITagStateActorCommon) && parts.Length >= 3)
        {
            // Format: "TagGroup:TagContent:TagProjectorName"
            return new GeneralTagStateActor(
                actorId,
                _eventStore,
                _domainTypes.EventTypes,
                _domainTypes.TagProjectorTypes,
                _domainTypes.TagTypes,
                _domainTypes.TagStatePayloadTypes,
                this) as T;
        }

        // Create MultiProjectionActor (projectorName passed as actorId)
        // Create MultiProjectionActor (projectorName passed as actorId)
        // Use IsAssignableFrom plus name match fallback to avoid edge cases with type identity (e.g. test shadow copies)
        if (typeof(T) == typeof(GeneralMultiProjectionActor) ||
            typeof(GeneralMultiProjectionActor).IsAssignableFrom(typeof(T)) ||
            typeof(T).Name == nameof(GeneralMultiProjectionActor))
        {
            var projectorName = actorId; // actorId is the projector name
            var actor = new GeneralMultiProjectionActor(_domainTypes, projectorName);

            // Initial catch-up: feed all existing events. Failures used to be swallowed here, which made a projection
            // that could NOT be built present as an empty, successful one — the exact silence issue #1075 was about.
            // Now a failed read and a failed fold both propagate: GetActorAsync's outer catch faults the returned task
            // with whatever is thrown, so the original exception reaches that boundary and the query fails instead of
            // returning empty. GetAwaiter().GetResult() is used over Wait() so the fold's own exception surfaces, not
            // the AggregateException Wait() would wrap it in.
            var events = _eventStore.ReadAllSerializableEventsAsync().GetAwaiter().GetResult().ToList();
            if (events.Count > 0)
            {
                actor.AddSerializableEventsAsync(events, finishedCatchUp: true).GetAwaiter().GetResult();
            }

            return actor as T;
        }

        return null;
    }

    /// <summary>
    ///     Clears all cached actors
    ///     Useful for testing and cleanup
    /// </summary>
    public void ClearAllActors()
    {
        _actors.Clear();
    }

    /// <summary>
    ///     Removes a specific actor from the cache
    /// </summary>
    public bool RemoveActor(string actorId) => _actors.TryRemove(actorId, out _);

    internal IReadOnlyList<GeneralMultiProjectionActor> GetMultiProjectionActorsSnapshot() =>
        _actors.Values.OfType<GeneralMultiProjectionActor>().ToList();
}
