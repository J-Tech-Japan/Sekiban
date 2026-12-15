using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Snapshots;

namespace Sekiban.Dcb.Runtime.Native;

/// <summary>
///     Native C# implementation for serialized MultiProjection projection primitive.
///     Wraps GeneralMultiProjectionActor behind the primitive/accumulator abstraction.
/// </summary>
public sealed class NativeMultiProjectionProjectionPrimitive : IMultiProjectionProjectionPrimitive
{
    private readonly DcbDomainTypes _domainTypes;

    public NativeMultiProjectionProjectionPrimitive(DcbDomainTypes domainTypes)
    {
        _domainTypes = domainTypes;
    }

    public IMultiProjectionProjectionAccumulator CreateAccumulator(
        string projectorName,
        string projectorVersion,
        GeneralMultiProjectionActorOptions? options = null,
        ILogger? logger = null)
    {
        if (_domainTypes.MultiProjectorTypes is Sekiban.Dcb.Domains.IExternalValueMultiProjectorTypes external && external.UsesExternalValues(projectorName))
            throw new NotSupportedException($"Projector '{projectorName}': this synchronous API does not support external values. Use MultiProjectionGrain or GeneralMultiProjectionActor.");
        return CreateNativeAccumulator(projectorName, projectorVersion, options, logger);
    }

    internal NativeMultiProjectionProjectionAccumulator CreateNativeAccumulator(
        string projectorName,
        string projectorVersion,
        GeneralMultiProjectionActorOptions? options = null,
        ILogger? logger = null)
    {
        var actor = new GeneralMultiProjectionActor(_domainTypes, projectorName, options, logger);
        return new NativeMultiProjectionProjectionAccumulator(
            actor,
            projectorName,
            projectorVersion,
            logger ?? NullLogger.Instance);
    }

    internal sealed class NativeMultiProjectionProjectionAccumulator : IMultiProjectionProjectionAccumulator
    {
        private readonly GeneralMultiProjectionActor _actor;
        private readonly string _projectorName;
        private readonly string _projectorVersion;
        private readonly ILogger _logger;

        public NativeMultiProjectionProjectionAccumulator(
            GeneralMultiProjectionActor actor,
            string projectorName,
            string projectorVersion,
            ILogger logger)
        {
            _actor = actor;
            _projectorName = projectorName;
            _projectorVersion = projectorVersion;
            _logger = logger;
        }

        /// <summary>
        ///     Provides native-only access to the underlying actor for query execution
        ///     and operations that require the full actor API (e.g., promote, state access).
        /// </summary>
        internal GeneralMultiProjectionActor GetActor() => _actor;

        public bool ApplySnapshot(SerializableMultiProjectionStateEnvelope? snapshot)
        {
            if (snapshot == null)
            {
                return true;
            }

            if (snapshot.IsOffloaded)
            {
                return false;
            }

            var inline = snapshot.InlineState;
            if (inline is null)
            {
                return false;
            }

            if (!string.Equals(inline.ProjectorName, _projectorName, StringComparison.Ordinal))
            {
                return false;
            }

            if (!string.Equals(inline.ProjectorVersion, _projectorVersion, StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                _actor.SetSnapshotAsync(snapshot).GetAwaiter().GetResult();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[{ProjectorName}] Failed to apply snapshot",
                    _projectorName);
                return false;
            }
        }

        public bool ApplyEvents(
            IReadOnlyList<SerializableEvent> events,
            string? latestSortableUniqueId,
            CancellationToken cancellationToken = default)
        {
            if (events.Count == 0)
            {
                return true;
            }

            try
            {
                var filtered = events
                    .OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal)
                    .Where(e =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(latestSortableUniqueId))
                        {
                            return true;
                        }

                        return string.Compare(
                                   e.SortableUniqueIdValue,
                                   latestSortableUniqueId,
                                   StringComparison.Ordinal) <= 0;
                    })
                    .ToList();

                if (filtered.Count == 0)
                {
                    return true;
                }

                _actor.AddSerializableEventsAsync(filtered, finishedCatchUp: true)
                    .GetAwaiter().GetResult();
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[{ProjectorName}] Failed to apply {EventCount} events",
                    _projectorName,
                    events.Count);
                return false;
            }
        }

        public SerializableMultiProjectionStateEnvelope GetSnapshot()
        {
            return _actor.GetSnapshotAsync(canGetUnsafeState: true)
                .GetAwaiter().GetResult();
        }

        public MultiProjectionStateMetadata GetMetadata()
        {
            // An unavailable unsafe state only leaves the unsafe fields empty; an unavailable safe state is the failure.
            var unsafeRead = _actor.GetStateAsync(canGetUnsafeState: true);
            MultiProjectionState? unsafeState;
            try
            {
                unsafeState = unsafeRead.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                unsafeState = null;
            }

            var safeState = _actor.GetStateAsync(canGetUnsafeState: false)
                .GetAwaiter().GetResult();

            int unsafeVersion = 0;
            string? unsafeLastSortableUniqueId = null;
            Guid? unsafeLastEventId = null;

            if (unsafeState is not null)
            {
                unsafeVersion = unsafeState.Version;
                unsafeLastSortableUniqueId = unsafeState.LastSortableUniqueId;
                unsafeLastEventId = unsafeState.LastEventId;
            }

            return new MultiProjectionStateMetadata(
                ProjectorName: _projectorName,
                ProjectorVersion: _projectorVersion,
                IsCatchedUp: safeState.IsCatchedUp,
                SafeVersion: safeState.Version,
                SafeLastSortableUniqueId: safeState.LastSortableUniqueId,
                UnsafeVersion: unsafeVersion,
                UnsafeLastSortableUniqueId: unsafeLastSortableUniqueId,
                UnsafeLastEventId: unsafeLastEventId,
                IsSafeState: safeState.IsSafeState);
        }
    }
}
