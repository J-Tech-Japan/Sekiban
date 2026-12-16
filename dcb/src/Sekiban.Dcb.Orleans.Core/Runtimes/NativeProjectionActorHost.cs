using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans.Serialization;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Common;

namespace Sekiban.Dcb.Runtime.Native;

/// <summary>
///     SEK-G18 INTERNAL seam: surfaces the actor's out-of-global-order rebuild signal to the grain without adding a member
///     to the public <see cref="IProjectionActorHost" /> surface.
/// </summary>
internal interface IRebuildSignalingHost
{
    bool UsesExternalValues => false;
    bool ExternalValueReloadRequired => false;
    (long Head, long Earlier) IncludedEvents => default;
    bool RebuildRequired { get; }

    /// <summary>SEK-G20: the offending event id + position behind <see cref="RebuildRequired" /> (null if none).</summary>
    string? RebuildOffendingEventId { get; }
    string? RebuildOffendingPosition { get; }
    string? RebuildReason => null;
    string? RebuildSafeHeadPosition => null;
    string? RebuildSafeHeadEventId => null;
    DateTime? RebuildSignaledAtUtc => null;
}

/// <summary>
///     Native C# implementation of IProjectionActorHost.
///     Uses NativeMultiProjectionProjectionPrimitive to create the underlying actor via the
///     primitive/accumulator abstraction.
///     Query execution and snapshot handling are delegated to focused helper classes.
/// </summary>
public class NativeProjectionActorHost : IProjectionActorHost, IRebuildSignalingHost
{
    private readonly DcbDomainTypes _domainTypes;
    private readonly GeneralMultiProjectionActor _actor;
    private readonly string _projectorName;
    private readonly NativeProjectionQueryExecutor _queryExecutor;
    private readonly NativeProjectionSnapshotHandler _snapshotHandler;

    public NativeProjectionActorHost(
        DcbDomainTypes domainTypes,
        IServiceProvider serviceProvider,
        NativeMultiProjectionProjectionPrimitive primitive,
        string projectorName,
        GeneralMultiProjectionActorOptions? options,
        ILogger? logger)
    {
        _domainTypes = domainTypes;
        _projectorName = projectorName;
        var resolvedLogger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var jsonOptions = domainTypes.JsonSerializerOptions;

        var version = ResolveProjectorVersion(domainTypes, projectorName);

        var accumulator = primitive.CreateNativeAccumulator(projectorName, version, options, logger);
        _actor = accumulator.GetActor();

        _queryExecutor = new NativeProjectionQueryExecutor(domainTypes, jsonOptions, serviceProvider, _actor);
        _snapshotHandler = new NativeProjectionSnapshotHandler(
            jsonOptions,
            _actor,
            serviceProvider.GetService<IBlobStorageSnapshotAccessor>(),
            resolvedLogger,
            serviceProvider.GetService<ISnapshotPayloadBufferProvider>());
    }

    public Sekiban.Dcb.Actors.ProjectionFaultDescriptor? CurrentFault => _actor.CurrentFault;

    public void RestoreFault(Sekiban.Dcb.Actors.ProjectionFaultDescriptor fault) => _actor.RestoreFault(fault);

    public void ClearFaultForRebuild() => _actor.ClearFaultForRebuild();

    public Task AddSerializableEventsAsync(
        IReadOnlyList<SerializableEvent> events,
        bool finishedCatchUp = true)
    {
        return _actor.AddSerializableEventsAsync(events, finishedCatchUp);
    }

    public async Task<ProjectionStateMetadata> GetStateMetadataAsync(bool includeUnsafe = true)
    {
        // An unavailable unsafe state only leaves the unsafe fields empty; an unavailable safe state fails the read.
        var (unsafeState, unsafeFailure) = await TaskFailureCapture.CaptureAsync(_actor.GetStateAsync(canGetUnsafeState: true));
        var safeState = await _actor.GetStateAsync(canGetUnsafeState: false);
        var projectorVersion = ResolveProjectorVersion(_domainTypes, _projectorName);

        int unsafeVersion = 0;
        string? unsafeLastSortableUniqueId = null;
        Guid? unsafeLastEventId = null;

        if (includeUnsafe && unsafeFailure is null && unsafeState is not null)
        {
            unsafeVersion = unsafeState.Version;
            unsafeLastSortableUniqueId = unsafeState.LastSortableUniqueId;
            unsafeLastEventId = unsafeState.LastEventId;
        }

        return new ProjectionStateMetadata(
            ProjectorName: _projectorName,
            ProjectorVersion: projectorVersion,
            IsCatchedUp: safeState.IsCatchedUp,
            UnsafeVersion: unsafeVersion,
            UnsafeLastSortableUniqueId: unsafeLastSortableUniqueId,
            UnsafeLastEventId: unsafeLastEventId,
            SafeVersion: safeState.Version,
            SafeLastSortableUniqueId: safeState.LastSortableUniqueId);
    }

    public Task<MultiProjectionState> GetStateAsync(bool canGetUnsafeState = true)
    {
        return _actor.GetStateAsync(canGetUnsafeState);
    }

    public Task<ProjectionHeadStatus> GetProjectionHeadStatusAsync()
    {
        return _actor.GetProjectionHeadStatusAsync();
    }

    // GetSnapshotJsonAsync is a query. The actor deliberately refuses its persistence
    // envelope builder while latched, so encode only the readable state, always inline.
    internal async Task<string> ReadLatchedStateJsonAsync(bool canGetUnsafeState)
    {
        var state = await _actor.GetStateAsync(canGetUnsafeState);
        var encoded = _domainTypes.MultiProjectorTypes.Serialize(
            _projectorName, _domainTypes, PeekCurrentSafeWindowThreshold(), state.Payload);
        var type = state.Payload.GetType();
        var inline = SerializableMultiProjectionState.FromBytes(
            encoded.Data, type.FullName ?? type.Name, _projectorName, GetProjectorVersion(),
            state.LastSortableUniqueId, state.LastEventId, state.Version, state.IsCatchedUp, state.IsSafeState,
            encoded.OriginalSizeBytes, encoded.CompressedSizeBytes);
        return System.Text.Json.JsonSerializer.Serialize(
            new SerializableMultiProjectionStateEnvelope(false, inline, null), _domainTypes.JsonSerializerOptions);
    }

    public Task<bool> WriteSnapshotToStreamAsync(
        Stream target,
        bool canGetUnsafeState,
        CancellationToken cancellationToken)
    {
        return _snapshotHandler.WriteSnapshotToStreamAsync(target, canGetUnsafeState, cancellationToken);
    }

    public Task<bool> WriteSnapshotForPersistenceToStreamAsync(
        Stream target,
        bool canGetUnsafeState,
        int offloadThresholdBytes,
        CancellationToken cancellationToken)
    {
        return _snapshotHandler.WriteSnapshotForPersistenceToStreamAsync(
            target,
            canGetUnsafeState,
            offloadThresholdBytes,
            cancellationToken);
    }

    public Task<bool> RestoreSnapshotFromStreamAsync(Stream source, CancellationToken cancellationToken)
    {
        return _snapshotHandler.RestoreSnapshotFromStreamAsync(source, cancellationToken);
    }

    public Task<SerializableQueryResult> ExecuteQueryAsync(
        SerializableQueryParameter query,
        int? safeVersion,
        string? safeThreshold,
        DateTime? safeThresholdTime,
        int? unsafeVersion)
    {
        return _queryExecutor.ExecuteQueryAsync(query, safeVersion, safeThreshold, safeThresholdTime, unsafeVersion);
    }

    public Task<SerializableListQueryResult> ExecuteListQueryAsync(
        SerializableQueryParameter query,
        int? safeVersion,
        string? safeThreshold,
        DateTime? safeThresholdTime,
        int? unsafeVersion)
    {
        return _queryExecutor.ExecuteListQueryAsync(query, safeVersion, safeThreshold, safeThresholdTime, unsafeVersion);
    }

    public void ForcePromoteBufferedEvents()
    {
        _actor.ForcePromoteBufferedEvents();
    }

    public void CompactSafeHistory()
    {
        _actor.CompactSafeHistory();
    }

    // SEK-G18 internal seam — not on the public IProjectionActorHost surface.
    bool IRebuildSignalingHost.UsesExternalValues => _actor.UsesExternalValues;
    bool IRebuildSignalingHost.ExternalValueReloadRequired => _actor.ExternalValueReloadRequired;
    (long Head, long Earlier) IRebuildSignalingHost.IncludedEvents => _actor.IncludedEvents;

    private (long Head, long Earlier) _loggedIncludedEvents;

    internal (long Head, long Earlier) TakeIncludedEventCounts()
    {
        var current = ((IRebuildSignalingHost)this).IncludedEvents;
        var previous = _loggedIncludedEvents;
        _loggedIncludedEvents = current;
        return (current.Head - previous.Head, current.Earlier - previous.Earlier);
    }

    private SerializableEvent? _testRebuild;
    internal void SignalRebuildForTest(SerializableEvent offending) => _testRebuild = offending;

    bool IRebuildSignalingHost.RebuildRequired => _testRebuild != null || _actor.RebuildRequired;
    string? IRebuildSignalingHost.RebuildOffendingEventId => _testRebuild?.Id.ToString() ?? _actor.RebuildOffendingEventId;
    string? IRebuildSignalingHost.RebuildOffendingPosition => _testRebuild?.SortableUniqueIdValue ?? _actor.RebuildOffendingPosition;
    string? IRebuildSignalingHost.RebuildReason => _testRebuild != null ? "explicit test rebuild" : _actor.RebuildReason;
    string? IRebuildSignalingHost.RebuildSafeHeadPosition => _actor.RebuildSafeHeadPosition;
    string? IRebuildSignalingHost.RebuildSafeHeadEventId => _actor.RebuildSafeHeadEventId;
    DateTime? IRebuildSignalingHost.RebuildSignaledAtUtc => _actor.RebuildSignaledAtUtc;

    public void ForcePromoteAllBufferedEvents()
    {
        _actor.ForcePromoteAllBufferedEvents();
    }

    public Task<string> GetSafeLastSortableUniqueIdAsync()
    {
        return _actor.GetSafeLastSortableUniqueIdAsync();
    }

    public Task<bool> IsSortableUniqueIdReceivedAsync(string sortableUniqueId)
    {
        return _actor.IsSortableUniqueIdReceived(sortableUniqueId);
    }

    public long EstimateStateSizeBytes(bool includeUnsafeDetails)
    {
        return _snapshotHandler.EstimateStateSizeBytes(includeUnsafeDetails);
    }

    public string PeekCurrentSafeWindowThreshold()
    {
        return _actor.PeekCurrentSafeWindowThreshold().Value;
    }

    public string GetProjectorVersion() => ResolveProjectorVersion(_domainTypes, _projectorName);

    // A projector whose version cannot be read reports "unknown".
    private static string ResolveProjectorVersion(DcbDomainTypes domainTypes, string projectorName)
    {
        try
        {
            return domainTypes.MultiProjectorTypes.GetProjectorVersion(projectorName) ?? "unknown";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    public Task<bool> RewriteSnapshotVersionAsync(
        Stream source,
        Stream target,
        string newVersion,
        CancellationToken cancellationToken)
    {
        return _snapshotHandler.RewriteSnapshotVersionAsync(source, target, newVersion, cancellationToken);
    }
}
