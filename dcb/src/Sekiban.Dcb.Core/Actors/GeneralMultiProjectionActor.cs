using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Sekiban.Dcb.Snapshots;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
namespace Sekiban.Dcb.Actors;

/// <summary>
///     General actor implementation that manages a single multi-projector instance by name.
///     Maintains both safe and unsafe states with event buffering for handling out-of-order events.
///     Uses IDualStateAccessor for type-safe access without reflection.
/// </summary>
public class GeneralMultiProjectionActor
{

    // These are intentionally actor-local rather than grain log events: the actor owns the first observed exception
    // (and its original stack), while the grain may later persist or restore only the descriptor.
    private static readonly EventId ProjectionFaultFirstObserved = new(1401, "ProjectionFaultFirstObserved");
    private static readonly EventId ProjectionFaultReRaised = new(1402, "ProjectionFaultReRaised");

    private readonly DcbDomainTypes _domain;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly GeneralMultiProjectionActorOptions _options;
    private readonly string _projectorName;
    private readonly ICoreMultiProjectorTypes _types;
    private readonly ILogger _logger;

    // Catching up state
    private bool _isCatchedUp = true;

    // Single state accessor for all projections (wrapped if necessary)
    private IMultiProjectionPayload? _singleStateAccessor;
    private Guid _unsafeLastEventId;
    private string _unsafeLastSortableUniqueId = string.Empty;
    private int _unsafeVersion;

    // Snapshot restore has an asynchronous stream boundary. No read, apply, persistence, or promotion path may initialize
    // or expose the previous payload while that boundary is in flight.
    private bool _snapshotRestoreInProgress;

    // A terminal restore failure after a payload has been published quarantines that previous state. Atomic publication
    // keeps it intact for a later successful restore, but it is not trustworthy enough to serve, apply, promote,
    // compact, or persist until recovery succeeds. A failure before first publication has no stale payload to quarantine
    // and retains the legacy initial-state/rebuild behavior. This is transient actor state: a fresh/rebuilt activation
    // starts without a stale payload.
    private Exception? _snapshotRestoreFailure;

    // Production seam observation for the most recent capability-present restore. It is intentionally private: this is
    // not a public runtime metric, but a regression guard that proves the supported path did not reach ReadAllBytesAsync.
    private int _lastStreamingRestoreWholePayloadAggregationCount;

    // A restore selects this once and routes the exact value through its primary and clone deserializations. Keeping the
    // last value private makes that single-selection invariant inspectable without changing the public or serialized
    // actor contract.
    private string _lastSnapshotRestoreSafeWindowThreshold = string.Empty;

    // Set the instant a per-event fold throws, and never cleared by a later apply. A faulted projection has stopped
    // at a poison event; presenting its pre-crash state as a successful query is the silence issue #1075 was about.
    // While it is set, applies are rejected (so a catch-up retry cannot re-apply the events before the poison and
    // double-count them) and every read surface fails with the fault context. It clears only when the projection is
    // rebuilt from scratch — a fresh actor, or an explicit ClearFaultForRebuild — never on an unrelated success,
    // because while faulted there are no successes to be had.
    private ProjectionFaultDescriptor? _fault;

    // Dynamic SafeWindow tracking (observed stream lag)
    private double _observedLagMs; // EMA of observed lag in ms
    private DateTime _lastLagUpdateUtc = DateTime.MinValue;
    private double _maxLagMs; // Decayed running maximum of observed lag
    private DateTime _lastMaxUpdateUtc = DateTime.MinValue;

    public GeneralMultiProjectionActor(
        DcbDomainTypes domainTypes,
        string projectorName,
        GeneralMultiProjectionActorOptions? options = null,
        ILogger? logger = null)
    {
        _types = domainTypes.MultiProjectorTypes;
        _domain = domainTypes;
        _jsonOptions = domainTypes.JsonSerializerOptions;
        _projectorName = projectorName;
        _options = options ?? new GeneralMultiProjectionActorOptions();
        _logger = logger ?? NullLogger.Instance;
        _usesExternalValues = _types is IExternalValueMultiProjectorTypes external && external.UsesExternalValues(projectorName);
        if (_usesExternalValues)
        {
            if (_options.ExternalValueProviders is null)
                throw new InvalidOperationException($"Projector '{projectorName}': set ExternalValueProviders on actor options.");
            var initial = _types.GenerateInitialPayload(projectorName);
            if (initial is IDualStateAccessor || initial.GetType().GetInterfaces().Any(i =>
                    i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ISafeAndUnsafeStateAccessor<>)))
                throw new NotSupportedException($"Projector '{projectorName}': external values do not support IDualStateAccessor or ISafeAndUnsafeStateAccessor payloads.");
            if (initial is IMutatesProjectionInput)
                throw new NotSupportedException($"Projector '{projectorName}': external values do not support IMutatesProjectionInput; return new payload instances.");
            _applyGate = new(1, 1);
            _stateGate = new(1, 1);
        }
    }

    public async Task AddEventsAsync(IReadOnlyList<Event> events, bool finishedCatchUp = true, EventSource source = EventSource.Unknown)
    {
        if (_usesExternalValues)
        {
            await ApplyExternalBatchAsync(events, null, finishedCatchUp, source).ConfigureAwait(false);
            return;
        }
        ThrowIfFaulted();
        ThrowIfSnapshotRestoreUnavailable();

        // Initialize projectors if needed
        InitializeProjectorsIfNeeded();

        // Update catching up state
        _isCatchedUp = finishedCatchUp;

        // Update dynamic lag from stream if enabled
        if (_options.EnableDynamicSafeWindow && source == EventSource.Stream && events.Count > 0)
        {
            UpdateObservedLag(events);
        }

        var safeWindowThreshold = GetSafeWindowThreshold();

        // Sort incoming events by SortableUniqueId to ensure deterministic processing order
        // and avoid order-dependent anomalies under concurrent delivery
        var orderedDistinct = events
            .GroupBy(e => e.Id)
            .Select(g => g.First())
            .OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal)
            .ToList();

        // Always use single state accessor pattern (wrapped if necessary)
        AddEventsWithSingleState(orderedDistinct, safeWindowThreshold);
    }

    public async Task AddSerializableEventsAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp = true)
    {
        if (_usesExternalValues)
        {
            await ApplyExternalBatchAsync(null, events, finishedCatchUp, EventSource.Unknown).ConfigureAwait(false);
            return;
        }
        ThrowIfFaulted();
        ThrowIfSnapshotRestoreUnavailable();
        InitializeProjectorsIfNeeded();
        _isCatchedUp = finishedCatchUp;

        var safeWindowThreshold = GetSafeWindowThreshold();
        foreach (var se in EnumerateOrderedDistinctSerializableEvents(events))
        {
            Event ev;
            try
            {
                var payload
                    = _domain.EventTypes.DeserializeEventPayload(
                        se.EventPayloadName,
                        Encoding.UTF8.GetString(se.Payload)) ??
                    throw new InvalidOperationException($"Unknown event type: {se.EventPayloadName}");
                ev = new Event(
                    payload,
                    se.SortableUniqueIdValue,
                    se.EventPayloadName,
                    se.Id,
                    se.EventMetadata,
                    se.Tags);
            }
            catch (Exception ex)
            {
                // The deserialize boundary is authoritative too: a payload that cannot be turned into an event
                // (the issue #1074 casing failure among them) faults the projection at the event it choked on, with
                // the same "point at the poison, rethrow the original" rule the fold uses.
                CaptureSerializableFaultAndRethrow(se, ex);
                throw; // unreachable: CaptureSerializableFaultAndRethrow always throws.
            }

            ApplyEventToSingleState(ev, safeWindowThreshold);
        }

        await Task.CompletedTask;
    }

    /// <summary>The fold fault this projection is stuck on, or null when it is healthy or merely catching up.</summary>
    public ProjectionFaultDescriptor? CurrentFault => _usesExternalValues ? WithState(() => _fault) : _fault;

    /// <summary>True when a per-event fold has failed and the projection has not been rebuilt since.</summary>
    public bool IsFaulted => _usesExternalValues ? WithState(() => _fault is not null) : _fault is not null;

    /// <summary>
    ///     Re-establishes a fault that was persisted across a restart, so a freshly-activated grain cannot answer a
    ///     query successfully before its known fault has been re-established.
    /// </summary>
    public void RestoreFault(ProjectionFaultDescriptor fault)
    {
        if (_usesExternalValues) RestoreFaultWithExternalValues(fault);
        else RestoreFaultCore(fault);
    }

    private void RestoreFaultWithExternalValues(ProjectionFaultDescriptor fault) =>
        WithState(() => { _externalStateGeneration++; RestoreFaultCore(fault); });

    private void RestoreFaultCore(ProjectionFaultDescriptor fault) => _fault = fault;

    /// <summary>
    ///     Clears the fault for a deliberate rebuild. The caller is responsible for replaying from a clean state; if
    ///     the same poison event is reached again the fault simply re-establishes. This is the ONLY way a fault clears
    ///     short of constructing a new actor — an ordinary successful apply never clears it, because a faulted
    ///     projection rejects applies.
    /// </summary>
    public void ClearFaultForRebuild()
    {
        if (_usesExternalValues) WithState(() => { _externalStateGeneration++; ClearFaultForRebuildCore(); });
        else ClearFaultForRebuildCore();
    }

    private void ClearFaultForRebuildCore() => _fault = null;

    /// <summary>
    ///     Gets the current state. A state that cannot be served (a restore in progress, a projection fault, a failed
    ///     safe-state promotion) faults the returned task; it is never returned as a value.
    /// </summary>
    public Task<MultiProjectionState> GetStateAsync(bool canGetUnsafeState = true) =>
        _usesExternalValues
            ? GetStateAsyncWithExternalValues(canGetUnsafeState)
            : GetStateAsyncCore(canGetUnsafeState);

    private Task<MultiProjectionState> GetStateAsyncWithExternalValues(bool canGetUnsafeState = true) =>
        WithStateAsync(() => GetStateAsyncCore(canGetUnsafeState), persist: false, read: true);

    private Task<MultiProjectionState> GetStateAsyncCore(bool canGetUnsafeState = true)
    {
        if (_usesExternalValues && RebuildRequiredCore) throw new InvalidOperationException("Projection rebuild required.");
        var restoreBlocker = GetSnapshotRestoreBlocker();
        if (restoreBlocker is not null)
        {
            return Task.FromException<MultiProjectionState>(restoreBlocker);
        }

        // A faulted projection has no trustworthy state to return. Every read surface — state, and through it the
        // scalar and list query surfaces that all fetch state here first — fails with the fault context instead of
        // handing back the last pre-crash payload as a success.
        if (_fault is not null)
        {
            return Task.FromException<MultiProjectionState>(CreateFaultException(_fault));
        }

        InitializeProjectorsIfNeeded();

        var result = GetStateFromSingleAccessorAsync(canGetUnsafeState);
        if (_usesExternalValues && RebuildRequiredCore) throw new InvalidOperationException("Projection rebuild required.");
        return result;
    }

    private SekibanProjectionFaultException CreateFaultException(ProjectionFaultDescriptor fault)
    {
        var exception = new SekibanProjectionFaultException(fault);
        _logger.LogWarning(
            ProjectionFaultReRaised,
            "Projection fault re-raised from its persisted descriptor: {ProjectorName}, EventId: {EventId}, Position: {Position}, IsReRaise: {IsReRaise}",
            fault.ProjectorName,
            fault.EventId,
            fault.Position,
            exception.IsReRaise);
        return exception;
    }

    /// <summary>Rejects an apply on a faulted projection, so a catch-up retry cannot re-run the pre-poison events.</summary>
    private void ThrowIfFaulted()
    {
        if (_fault is not null)
        {
            throw CreateFaultException(_fault);
        }
    }

    private void ThrowIfSnapshotRestoreInProgress()
    {
        if (_snapshotRestoreInProgress)
        {
            throw CreateRestoreInProgressException();
        }
    }

    /// <summary>
    ///     Rejects all consumption and persistence boundaries while restore is in flight or after its terminal failure.
    ///     A new restore is deliberately not gated here: it is the documented recovery operation and clears the latch
    ///     only after it has atomically published a complete replacement payload and tracking metadata.
    /// </summary>
    private void ThrowIfSnapshotRestoreUnavailable()
    {
        var restoreBlocker = GetSnapshotRestoreBlocker();
        if (restoreBlocker is not null)
        {
            ExceptionDispatchInfo.Capture(restoreBlocker).Throw();
        }
    }

    private Exception? GetSnapshotRestoreBlocker() =>
        _snapshotRestoreInProgress ? CreateRestoreInProgressException() : _snapshotRestoreFailure;

    private InvalidOperationException CreateRestoreInProgressException() =>
        new($"Snapshot restore is still in progress for projector '{_projectorName}'.");

    public Task<ProjectionHeadStatus> GetProjectionHeadStatusAsync() =>
        _usesExternalValues
            ? GetProjectionHeadStatusAsyncWithExternalValues()
            : GetProjectionHeadStatusAsyncCore();

    private Task<ProjectionHeadStatus> GetProjectionHeadStatusAsyncWithExternalValues() =>
        WithStateAsync(() => GetProjectionHeadStatusAsyncCore(), persist: false, read: true);

    private async Task<ProjectionHeadStatus> GetProjectionHeadStatusAsyncCore()
    {
        ThrowIfSnapshotRestoreUnavailable();
        InitializeProjectorsIfNeeded();

        var projectorVersion = _types.GetProjectorVersion(_projectorName);

        var safeWindowThreshold = GetSafeWindowThreshold();

        if (_singleStateAccessor is IDualStateAccessor dualAccessor)
        {
            // A deferred safe-history repair is a consumption boundary. Returning an old head after its repair failed
            // would falsely advertise a stale payload/position as current, so capture the actual replay-failing event
            // before propagating the original failure to the caller.
            try
            {
                if (!_usesExternalValues || _reloadRequired is null) dualAccessor.PromoteBufferedEvents(safeWindowThreshold, _domain);
            }
            catch (Exception exception)
            {
                CaptureDeferredRepairFaultAndRethrow(exception);
            }

            var current = new ProjectionPosition(
                dualAccessor.UnsafeVersion,
                ProjectionHeadStatusUtilities.NormalizeSortableUniqueId(dualAccessor.UnsafeLastSortableUniqueId));
            var consistent = new ProjectionPosition(
                dualAccessor.SafeVersion,
                ProjectionHeadStatusUtilities.NormalizeSortableUniqueId(dualAccessor.SafeLastSortableUniqueId));

            return CreateProjectionHeadStatus(projectorVersion, current, consistent);
        }

        var currentState = await GetStateAsyncCore(canGetUnsafeState: true);
        var consistentState = await GetStateAsyncCore(canGetUnsafeState: false);

        return CreateProjectionHeadStatus(
            projectorVersion,
            ToProjectionPosition(currentState),
            ToProjectionPosition(consistentState));
    }

    public Task SetCurrentState(SerializableMultiProjectionState state) =>
        _usesExternalValues
            ? SetCurrentStateWithExternalValues(state)
            : SetCurrentStateCore(state);

    private Task SetCurrentStateWithExternalValues(SerializableMultiProjectionState state) =>
        WithStateAsync(() => SetCurrentStateCore(state));

    private Task SetCurrentStateCore(SerializableMultiProjectionState state) =>
        SetCurrentStateCoreAsync(state, payloadStream: null, CancellationToken.None, validateProjectorVersion: true);

    // Compatibility restore: ignore projector version mismatch and restore snapshot payload as-is.
    public Task SetCurrentStateIgnoringVersion(SerializableMultiProjectionState state) =>
        _usesExternalValues
            ? SetCurrentStateIgnoringVersionWithExternalValues(state)
            : SetCurrentStateIgnoringVersionCore(state);

    private Task SetCurrentStateIgnoringVersionWithExternalValues(SerializableMultiProjectionState state) =>
        WithStateAsync(() => SetCurrentStateIgnoringVersionCore(state));

    private Task SetCurrentStateIgnoringVersionCore(SerializableMultiProjectionState state) =>
        SetCurrentStateCoreAsync(state, payloadStream: null, CancellationToken.None, validateProjectorVersion: false);

    /// <summary>
    ///     Applies a resolver-produced snapshot restore input. The caller retains ownership of an offloaded payload
    ///     stream; this actor and the projector registry never dispose it. Restore is awaited before any actor payload
    ///     or tracking metadata is published.
    /// </summary>
    public Task SetResolvedSnapshotAsync(
        ResolvedSnapshotRestore snapshot,
        CancellationToken cancellationToken = default) =>
        _usesExternalValues
            ? SetResolvedSnapshotAsyncWithExternalValues(snapshot, cancellationToken)
            : SetResolvedSnapshotAsyncCore(snapshot, cancellationToken);

    private Task SetResolvedSnapshotAsyncWithExternalValues(
        ResolvedSnapshotRestore snapshot,
        CancellationToken cancellationToken = default) =>
        WithStateAsync(() => SetResolvedSnapshotAsyncCore(snapshot, cancellationToken));

    private Task SetResolvedSnapshotAsyncCore(
        ResolvedSnapshotRestore snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return SetCurrentStateCoreAsync(
            snapshot.State,
            snapshot.PayloadStream,
            cancellationToken,
            validateProjectorVersion: true);
    }

    private async Task SetCurrentStateCoreAsync(
        SerializableMultiProjectionState state,
        Stream? payloadStream,
        CancellationToken cancellationToken,
        bool validateProjectorVersion)
    {
        ThrowIfSnapshotRestoreInProgress();
        if (_usesExternalValues) _externalStateGeneration++;
        // A fresh actor has no published payload or tracking metadata that could be served stale. Keep its long-standing
        // version-mismatch behavior: the failed initial restore leaves it available for a normal empty-state rebuild.
        // Once an accessor exists, however, every failed replacement restore must quarantine the prior checkpoint.
        var hadPublishedState = _singleStateAccessor is not null;
        _snapshotRestoreInProgress = true;
        try
        {
            if (validateProjectorVersion)
            {
                var currentVersion = _types.GetProjectorVersion(_projectorName);
                if (!string.Equals(currentVersion, state.ProjectorVersion, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Snapshot projector version mismatch. Current='{currentVersion}', Snapshot='{state.ProjectorVersion}' for projector '{_projectorName}'.");
                }
            }

            await RestorePayloadAsync(state, payloadStream, cancellationToken).ConfigureAwait(false);
            _snapshotRestoreFailure = null;
        }
        catch (Exception exception)
        {
            // Keep the original exception instance and stack. Callers receive it unchanged, and later consumption
            // boundaries fail closed with that same failure until a full replacement restore succeeds. There is no
            // such boundary for a failed first restore because no prior payload or metadata exists to expose.
            if (hadPublishedState)
            {
                _snapshotRestoreFailure = exception;
            }
            throw;
        }
        finally
        {
            _snapshotRestoreInProgress = false;
        }
    }

    private async Task RestorePayloadAsync(
        SerializableMultiProjectionState state,
        Stream? payloadStream,
        CancellationToken cancellationToken)
    {
        _lastStreamingRestoreWholePayloadAggregationCount = 0;
        var safeThreshold = SelectSnapshotRestoreSafeWindowThreshold();
        IMultiProjectionPayload loadedPayload;
        IMultiProjectionPayload? streamedClonePayload = null;

        if (payloadStream is not null)
        {
            if (_types is IStreamingMultiProjectorTypes streamingTypes &&
                streamingTypes.SupportsStreamDeserialization(state.ProjectorName))
            {
                // A present capability owns the restore attempt. Its failures are never retried through the buffered
                // compatibility route because doing so both doubles memory and hides stream/data corruption.
                (loadedPayload, streamedClonePayload) = await DeserializeStreamingPayloadPairAsync(
                        streamingTypes,
                        state.ProjectorName,
                        safeThreshold,
                        payloadStream,
                        cancellationToken)
                    .ConfigureAwait(false);

                _logger.LogDebug(
                    "[{ProjectorName}] Deserialize: via IStreamingMultiProjectorTypes",
                    _projectorName);
            }
            else
            {
                // Old external registries and projector-specific custom serializers that have not opted into the
                // additive capability remain supported. This is the sole buffered fallback and it occurs exactly once
                // per restore attempt; the message intentionally carries no payload material.
                _logger.LogInformation(
                    "Snapshot restore buffered fallback. Projector={ProjectorName}, Registry={Registry}, Format={Format}, Reason={Reason}",
                    _projectorName,
                    _types.GetType().FullName ?? _types.GetType().Name,
                    "offloaded",
                    "capability-absent");
                var payloadBytes = await StreamReadHelper.ReadAllBytesAsync(payloadStream, cancellationToken)
                    .ConfigureAwait(false);
                loadedPayload = _types.Deserialize(state.ProjectorName, _domain, safeThreshold, payloadBytes);

                _logger.LogDebug("[{ProjectorName}] Deserialize: buffered compatibility fallback", _projectorName);
            }
        }
        else
        {
            var payloadBytes = state.GetPayloadBytes();
            loadedPayload = _types.Deserialize(state.ProjectorName, _domain, safeThreshold, payloadBytes);

            _logger.LogDebug("[{ProjectorName}] Deserialize: via ICoreMultiProjectorTypes", _projectorName);
        }

        IMultiProjectionPayload loadedAccessor;
        if (loadedPayload is IDualStateAccessor)
        {
            loadedAccessor = loadedPayload;
        }
        else
        {
            loadedAccessor = (streamedClonePayload is not null
                ? DualStateProjectionWrapperFactory.CreateFromRestoredSnapshot(
                    loadedPayload,
                    streamedClonePayload,
                    _projectorName,
                    _types,
                    _domain,
                    safeThreshold,
                    initialVersion: state.Version,
                    initialLastEventId: state.LastEventId,
                    initialLastSortableUniqueId: state.LastSortableUniqueId,
                    verifySafeStateIsolation: _options.VerifySafeStateIsolation)
                : DualStateProjectionWrapperFactory.CreateFromRestoredSnapshot(
                    loadedPayload,
                    _projectorName,
                    _types,
                    _domain,
                    safeThreshold,
                    initialVersion: state.Version,
                    initialLastEventId: state.LastEventId,
                    initialLastSortableUniqueId: state.LastSortableUniqueId,
                    verifySafeStateIsolation: _options.VerifySafeStateIsolation))
                ?? throw new InvalidOperationException($"Failed to create wrapper for projector {_projectorName}");
        }

        // Publish the payload and all tracking metadata together only after the entire deserialize/wrapper construction
        // succeeded. A stream failure therefore leaves the previous state intact and the activation cannot serve a
        // partially restored checkpoint.
        _singleStateAccessor = loadedAccessor;
        _unsafeLastEventId = state.LastEventId;
        _unsafeLastSortableUniqueId = state.LastSortableUniqueId;
        _unsafeVersion = state.Version;
        _isCatchedUp = state.IsCatchedUp;
    }

    private string SelectSnapshotRestoreSafeWindowThreshold()
    {
        _lastSnapshotRestoreSafeWindowThreshold = GetSafeWindowThreshold().Value;
        return _lastSnapshotRestoreSafeWindowThreshold;
    }

    private async Task<(IMultiProjectionPayload Primary, IMultiProjectionPayload? Clone)>
        DeserializeStreamingPayloadPairAsync(
            IStreamingMultiProjectorTypes streamingTypes,
            string projectorName,
            string safeWindowThreshold,
            Stream source,
            CancellationToken cancellationToken)
    {
        // The dual-state wrapper needs independent safe/unsafe graphs. Tee the already-opened payload to an explicit
        // temporary file while deserializing the first graph, then deserialize that file for the second graph. This is
        // deliberately not a MemoryStream or byte[] clone: the offloaded restore guarantee removes the whole-payload
        // overlap while retaining the two object graphs that the dual-state semantics require.
        var temporaryPath = Path.Combine(Path.GetTempPath(), $"sekiban-stream-restore-{Guid.NewGuid():N}.payload");
        using var aggregationScope = SnapshotRestoreAggregationDiagnostics.BeginStreamingRestoreScope();
        try
        {
            IMultiProjectionPayload primary;
            await using (var copy = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 81920,
                             options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await using var tee = new SnapshotRestoreTeeReadStream(source, copy);
                primary = await streamingTypes.DeserializeFromStreamAsync(
                        projectorName,
                        _domain,
                        safeWindowThreshold,
                        tee,
                        cancellationToken)
                    .ConfigureAwait(false);

                // JsonSerializer normally drains the input, but the capability contract permits a custom projector to
                // finish after it has consumed its own representation. The independent second graph must still see the
                // complete original payload, so forward any remaining bytes straight to the temporary file instead of
                // relying on a seek or aggregating them in memory.
                await tee.CopyToAsync(Stream.Null, bufferSize: 81920, cancellationToken).ConfigureAwait(false);
                await copy.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (primary is IDualStateAccessor)
            {
                // A projector that already owns dual-state semantics does not need a framework clone.
                return (primary, null);
            }

            await using var cloneSource = new FileStream(
                temporaryPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            var clone = await streamingTypes.DeserializeFromStreamAsync(
                    projectorName,
                    _domain,
                    safeWindowThreshold,
                    cloneSource,
                    cancellationToken)
                .ConfigureAwait(false);

            return (primary, clone);
        }
        finally
        {
            _lastStreamingRestoreWholePayloadAggregationCount = aggregationScope.WholePayloadAggregationCount;
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
                // A failed cleanup must not mask a deserialize failure; the unique file has no durable role.
            }
        }
    }

    public Task<SerializedMultiProjectionStatePayload> BuildSerializedStatePayloadAsync(bool canGetUnsafeState) =>
        _usesExternalValues
            ? BuildSerializedStatePayloadAsyncWithExternalValues(canGetUnsafeState)
            : BuildSerializedStatePayloadAsyncCore(canGetUnsafeState);

    private Task<SerializedMultiProjectionStatePayload> BuildSerializedStatePayloadAsyncWithExternalValues(bool canGetUnsafeState) =>
        WithStateAsync(() => BuildSerializedStatePayloadAsyncCore(canGetUnsafeState), persist: true, read: true);

    private async Task<SerializedMultiProjectionStatePayload> BuildSerializedStatePayloadAsyncCore(bool canGetUnsafeState)
    {
        var restoreBlocker = GetSnapshotRestoreBlocker();
        if (restoreBlocker is not null)
        {
            throw restoreBlocker;
        }

        InitializeProjectorsIfNeeded();
        var multiProjectionState = await GetStateAsyncCore(canGetUnsafeState);
        var payload = multiProjectionState.Payload;
        var projectorVersion = _types.GetProjectorVersion(_projectorName);

        var safeThreshold = GetSafeWindowThreshold();
        var result = _types.Serialize(_projectorName, _domain, safeThreshold.Value, payload);
        _logger.LogDebug(
            "[{ProjectorName}] Serialize(binary): via ICoreMultiProjectorTypes len={CompressedBytes} (original={OriginalBytes}, ratio={CompressionRatio:P1})",
            _projectorName,
            result.CompressedSizeBytes,
            result.OriginalSizeBytes,
            result.CompressionRatio);
        var payloadType = payload.GetType();
        return new SerializedMultiProjectionStatePayload(
            result.Data,
            payloadType.FullName ?? payloadType.Name,
            _projectorName,
            projectorVersion,
            multiProjectionState.LastSortableUniqueId,
            multiProjectionState.LastEventId,
            multiProjectionState.Version,
            _isCatchedUp,
            multiProjectionState.IsSafeState,
            result.OriginalSizeBytes,
            result.CompressedSizeBytes);
    }

    /// <summary>
    ///     Returns a snapshot envelope, optionally offloading the payload when an accessor and threshold are provided.
    /// </summary>
    public Task<SerializableMultiProjectionStateEnvelope> BuildSnapshotEnvelopeAsync(
        bool canGetUnsafeState = true,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        _usesExternalValues
            ? BuildSnapshotEnvelopeAsyncWithExternalValues(canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken)
            : BuildSnapshotEnvelopeAsyncCore(canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken);

    private Task<SerializableMultiProjectionStateEnvelope> BuildSnapshotEnvelopeAsyncWithExternalValues(
        bool canGetUnsafeState = true,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        WithStateAsync(() => BuildSnapshotEnvelopeAsyncCore(canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken), persist: true, read: true);

    private async Task<SerializableMultiProjectionStateEnvelope> BuildSnapshotEnvelopeAsyncCore(
        bool canGetUnsafeState = true,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default)
    {
        var payload = await BuildSerializedStatePayloadAsyncCore(canGetUnsafeState);
        if (blobAccessor is not null &&
            offloadThresholdBytes > 0 &&
            payload.PayloadBytes.LongLength > offloadThresholdBytes)
        {
            await using var uploadStream = new MemoryStream(payload.PayloadBytes, writable: false);
            var offloadKey = await blobAccessor.WriteAsync(uploadStream, payload.ProjectorName, cancellationToken)
                .ConfigureAwait(false);
            return new SerializableMultiProjectionStateEnvelope(
                IsOffloaded: true,
                InlineState: null,
                OffloadedState: payload.ToOffloadedState(offloadKey, blobAccessor.ProviderName));
        }

        return new SerializableMultiProjectionStateEnvelope(
            IsOffloaded: false,
            InlineState: payload.ToInlineState(),
            OffloadedState: null);
    }

    /// <summary>
    ///     Stream-first variant of <see cref="BuildSnapshotEnvelopeAsync" />.
    ///     Serializes the snapshot payload directly into a spillable buffer (supplied by
    ///     <paramref name="payloadBufferProvider" />) so that a very large multi-projection
    ///     snapshot never has to materialize a full compressed <see cref="byte" />[] in managed
    ///     memory before the offload decision is made.
    ///     When the buffered payload exceeds <paramref name="offloadThresholdBytes" /> and a
    ///     <paramref name="blobAccessor" /> is provided, the buffer stream is uploaded directly
    ///     to blob storage and an offloaded envelope (metadata only) is returned. Otherwise,
    ///     the buffered bytes are materialized for the inline envelope — which is safe because
    ///     inline payloads are, by definition, below the offload threshold.
    ///     If no buffer provider is supplied the method falls back to <see cref="BuildSnapshotEnvelopeAsync" />.
    /// </summary>
    public Task<SerializableMultiProjectionStateEnvelope> BuildSnapshotEnvelopeStreamFirstAsync(
        ISnapshotPayloadBufferProvider? payloadBufferProvider,
        bool canGetUnsafeState = true,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        _usesExternalValues
            ? BuildSnapshotEnvelopeStreamFirstAsyncWithExternalValues(payloadBufferProvider, canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken)
            : BuildSnapshotEnvelopeStreamFirstAsyncCore(payloadBufferProvider, canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken);

    private Task<SerializableMultiProjectionStateEnvelope> BuildSnapshotEnvelopeStreamFirstAsyncWithExternalValues(
        ISnapshotPayloadBufferProvider? payloadBufferProvider,
        bool canGetUnsafeState = true,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        WithStateAsync(() => BuildSnapshotEnvelopeStreamFirstAsyncCore(payloadBufferProvider, canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken), persist: true, read: true);

    private async Task<SerializableMultiProjectionStateEnvelope> BuildSnapshotEnvelopeStreamFirstAsyncCore(
        ISnapshotPayloadBufferProvider? payloadBufferProvider,
        bool canGetUnsafeState = true,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default)
    {
        var restoreBlocker = GetSnapshotRestoreBlocker();
        if (restoreBlocker is not null)
        {
            throw restoreBlocker;
        }

        // Without a spill buffer we cannot stream-first; fall back to the legacy path.
        if (payloadBufferProvider is null)
        {
            return await BuildSnapshotEnvelopeAsyncCore(
                canGetUnsafeState,
                blobAccessor,
                offloadThresholdBytes,
                cancellationToken).ConfigureAwait(false);
        }

        InitializeProjectorsIfNeeded();

        var multiProjectionState = await GetStateAsyncCore(canGetUnsafeState);
        var payload = multiProjectionState.Payload;
        var payloadType = payload.GetType();
        var payloadTypeName = payloadType.FullName ?? payloadType.Name;

        var projectorVersion = _types.GetProjectorVersion(_projectorName);

        var safeThreshold = GetSafeWindowThreshold();

        await using var buffer = await payloadBufferProvider
            .CreateBufferAsync(_projectorName, cancellationToken)
            .ConfigureAwait(false);

        var bufferStream = buffer.Stream;
        if (!bufferStream.CanRead || !bufferStream.CanWrite || !bufferStream.CanSeek)
        {
            throw new InvalidOperationException(
                "ISnapshotPayloadBufferProvider must return a readable, writable, seekable stream.");
        }

        // Reset in case the provider reused a stream.
        if (bufferStream.Length > 0)
        {
            bufferStream.SetLength(0);
        }
        bufferStream.Position = 0;

        var sizeInfo = _types.SerializeToStream(
            _projectorName,
            _domain,
            safeThreshold.Value,
            payload,
            bufferStream);

        await bufferStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        var compressedLength = bufferStream.Length;
        // Reconcile compressed size reported by the serializer with the actual stream length
        // (SerializeToStream may return originalSize when the destination is not seekable).
        var originalSize = sizeInfo.OriginalSizeBytes;
        var compressedSize = Math.Max(sizeInfo.CompressedSizeBytes, compressedLength);

        _logger.LogDebug(
            "[{ProjectorName}] StreamFirstSerialize: location={Location} original={OriginalBytes} compressed={CompressedBytes}",
            _projectorName,
            buffer.Location,
            originalSize,
            compressedSize);

        var shouldOffload = blobAccessor is not null
            && offloadThresholdBytes > 0
            && compressedLength > offloadThresholdBytes;

        if (shouldOffload)
        {
            bufferStream.Position = 0;
            var offloadKey = await blobAccessor!
                .WriteAsync(bufferStream, _projectorName, cancellationToken)
                .ConfigureAwait(false);

            var offloadedState = new SerializableMultiProjectionStateOffloaded(
                OffloadKey: offloadKey,
                StorageProvider: blobAccessor.ProviderName,
                MultiProjectionPayloadType: payloadTypeName,
                ProjectorName: _projectorName,
                ProjectorVersion: projectorVersion,
                LastSortableUniqueId: multiProjectionState.LastSortableUniqueId,
                LastEventId: multiProjectionState.LastEventId,
                Version: multiProjectionState.Version,
                IsCatchedUp: _isCatchedUp,
                IsSafeState: multiProjectionState.IsSafeState,
                PayloadLength: compressedLength,
                OriginalSizeBytes: originalSize,
                CompressedSizeBytes: compressedSize);

            return new SerializableMultiProjectionStateEnvelope(
                IsOffloaded: true,
                InlineState: null,
                OffloadedState: offloadedState);
        }

        // Inline path: rewind and rematerialize the (sub-threshold) payload bytes for the
        // Base64 field in the envelope. Since inline payloads are below the offload threshold
        // by construction, this does not cause the large-memory spike the stream-first path
        // is designed to avoid.
        if (compressedLength > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"Inline snapshot payload size {compressedLength} exceeds int.MaxValue; the payload must be offloaded via IBlobStorageSnapshotAccessor.");
        }

        bufferStream.Position = 0;
        var payloadBytes = new byte[(int)compressedLength];
        try
        {
            await bufferStream.ReadExactlyAsync(payloadBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidOperationException(
                $"Snapshot payload buffer returned fewer bytes than the declared length {compressedLength} for projector {_projectorName}.",
                ex);
        }

        var inlineState = SerializableMultiProjectionState.FromBytes(
            payloadBytes,
            payloadTypeName,
            _projectorName,
            projectorVersion,
            multiProjectionState.LastSortableUniqueId,
            multiProjectionState.LastEventId,
            multiProjectionState.Version,
            _isCatchedUp,
            multiProjectionState.IsSafeState,
            originalSize,
            compressedSize);

        return new SerializableMultiProjectionStateEnvelope(
            IsOffloaded: false,
            InlineState: inlineState,
            OffloadedState: null);
    }

    /// <summary>
    ///     Returns a snapshot envelope containing an inline payload.
    /// </summary>
    public Task<SerializableMultiProjectionStateEnvelope> GetSnapshotAsync(
        bool canGetUnsafeState = true,
        CancellationToken cancellationToken = default) =>
        _usesExternalValues
            ? GetSnapshotAsyncWithExternalValues(canGetUnsafeState, cancellationToken)
            : GetSnapshotAsyncCore(canGetUnsafeState, cancellationToken);

    private Task<SerializableMultiProjectionStateEnvelope> GetSnapshotAsyncWithExternalValues(
        bool canGetUnsafeState = true,
        CancellationToken cancellationToken = default) =>
        WithStateAsync(() => GetSnapshotAsyncCore(canGetUnsafeState, cancellationToken), persist: true, read: true);

    private Task<SerializableMultiProjectionStateEnvelope> GetSnapshotAsyncCore(
        bool canGetUnsafeState = true,
        CancellationToken cancellationToken = default) =>
        BuildSnapshotEnvelopeAsyncCore(canGetUnsafeState, null, int.MaxValue, cancellationToken);

    private async Task<SerializableMultiProjectionState> BuildSerializableStateAsync(bool canGetUnsafeState) =>
        (await BuildSerializedStatePayloadAsyncCore(canGetUnsafeState)).ToInlineState();

    /// <summary>
    ///     Restores this actor from a snapshot envelope containing an inline payload.
    /// </summary>
    public Task SetSnapshotAsync(
        SerializableMultiProjectionStateEnvelope envelope,
        CancellationToken cancellationToken = default) =>
        _usesExternalValues
            ? SetSnapshotAsyncWithExternalValues(envelope, cancellationToken)
            : SetSnapshotAsyncCore(envelope, cancellationToken);

    private Task SetSnapshotAsyncWithExternalValues(
        SerializableMultiProjectionStateEnvelope envelope,
        CancellationToken cancellationToken = default) =>
        WithStateAsync(() => SetSnapshotAsyncCore(envelope, cancellationToken));

    private async Task SetSnapshotAsyncCore(SerializableMultiProjectionStateEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (envelope.IsOffloaded)
        {
            throw new InvalidOperationException(
                "Offloaded snapshots are not supported by the actor. Restore from the state store before applying.");
        }

        if (envelope.InlineState == null)
            throw new InvalidOperationException("Inline snapshot missing InlineState");
        await SetCurrentStateCoreAsync(
                envelope.InlineState,
                payloadStream: null,
                cancellationToken,
                validateProjectorVersion: true)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Builds a snapshot envelope (with offload if configured), serializes it to JSON, evaluates size limit,
    ///     and returns the data needed for persistence (JSON and safe position).
    ///     Size limit is controlled by GeneralMultiProjectionActorOptions.MaxSnapshotSerializedSizeBytes (<=0 to disable).
    /// </summary>
    public Task<SnapshotPersistenceData> BuildSnapshotForPersistenceAsync(
        bool canGetUnsafeState = false,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        _usesExternalValues
            ? BuildSnapshotForPersistenceAsyncWithExternalValues(canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken)
            : BuildSnapshotForPersistenceAsyncCore(canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken);

    private Task<SnapshotPersistenceData> BuildSnapshotForPersistenceAsyncWithExternalValues(
        bool canGetUnsafeState = false,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default) =>
        WithStateAsync(() => BuildSnapshotForPersistenceAsyncCore(canGetUnsafeState, blobAccessor, offloadThresholdBytes, cancellationToken), persist: true, read: true);

    private async Task<SnapshotPersistenceData> BuildSnapshotForPersistenceAsyncCore(
        bool canGetUnsafeState = false,
        IBlobStorageSnapshotAccessor? blobAccessor = null,
        int offloadThresholdBytes = int.MaxValue,
        CancellationToken cancellationToken = default)
    {
        var restoreBlocker = GetSnapshotRestoreBlocker();
        if (restoreBlocker is not null)
        {
            throw restoreBlocker;
        }

        // Promote buffered events before building a safe snapshot. A deferred-repair failure must fail closed: emitting a
        // snapshot from the old payload would allow persistence and later compaction to discard the retained repair input.
        // ForcePromoteBufferedEvents has already recorded deferred replay provenance through the actor's normal
        // first-observed-fault path; its exception propagates as the same instance, neither wrapped nor captured again.
        ForcePromoteBufferedEventsCore();
        var envelope = await BuildSnapshotEnvelopeAsyncCore(
            canGetUnsafeState,
            blobAccessor,
            offloadThresholdBytes,
            cancellationToken);
        await using var jsonStream = new MemoryStream();
        await JsonSerializer.SerializeAsync(jsonStream, envelope, _jsonOptions, cancellationToken)
            .ConfigureAwait(false);
        var size = jsonStream.Length;

        if (size > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"Snapshot size {size} exceeds supported string conversion limit {int.MaxValue}.");
        }

        if (_options.MaxSnapshotSerializedSizeBytes > 0 && size > _options.MaxSnapshotSerializedSizeBytes)
        {
            throw new InvalidOperationException(
                $"Snapshot size {size} exceeds limit {_options.MaxSnapshotSerializedSizeBytes}");
        }

        // Safe position for hosts to persist
        var safePosition = await GetSafeLastSortableUniqueIdAsyncCore();
        var json = Encoding.UTF8.GetString(jsonStream.GetBuffer(), 0, (int)size);
        return new SnapshotPersistenceData(json, (int)size, safePosition);
    }

    public Task<bool> IsSortableUniqueIdReceived(string sortableUniqueId) =>
        _usesExternalValues
            ? IsSortableUniqueIdReceivedWithExternalValues(sortableUniqueId)
            : IsSortableUniqueIdReceivedCore(sortableUniqueId);

    private Task<bool> IsSortableUniqueIdReceivedWithExternalValues(string sortableUniqueId) =>
        WithStateAsync(() => IsSortableUniqueIdReceivedCore(sortableUniqueId), persist: false, read: true);

    private async Task<bool> IsSortableUniqueIdReceivedCore(string sortableUniqueId)
    {
        if (string.IsNullOrEmpty(sortableUniqueId))
        {
            return false;
        }

        // Use UNSAFE progress for responsiveness: we only need to know whether
        // the actor has ingested the event, not whether it is outside the safe window.
        // This keeps waitForSortableUniqueId from blocking ~SafeWindowMs unnecessarily.
        var state = await TryGetStateAsync(canGetUnsafeState: true);
        if (state is null)
        {
            return false;
        }
        var last = state.LastSortableUniqueId ?? string.Empty;
        if (string.IsNullOrEmpty(last)) return false;
        return string.Compare(sortableUniqueId, last, StringComparison.Ordinal) <= 0;
    }

    /// <summary>
    ///     Gets the last safe (persisted) sortable unique id. Used by hosts to persist SafeLastPosition.
    /// </summary>
    public Task<string> GetSafeLastSortableUniqueIdAsync() =>
        _usesExternalValues
            ? GetSafeLastSortableUniqueIdAsyncWithExternalValues()
            : GetSafeLastSortableUniqueIdAsyncCore();

    private Task<string> GetSafeLastSortableUniqueIdAsyncWithExternalValues() =>
        WithStateAsync(() => GetSafeLastSortableUniqueIdAsyncCore(), persist: false, read: true);

    private async Task<string> GetSafeLastSortableUniqueIdAsyncCore()
    {
        ThrowIfSnapshotRestoreUnavailable();
        InitializeProjectorsIfNeeded();

        // Get safe state to retrieve its last sortable unique ID
        var state = await TryGetStateAsync(canGetUnsafeState: false);
        if (state is not null)
        {
            return state.LastSortableUniqueId;
        }

        return string.Empty;
    }

    // A state GetStateAsync reports as unavailable (a faulted task) is a value here: null. A synchronous throw from
    // GetStateAsync still propagates.
    private async Task<MultiProjectionState?> TryGetStateAsync(bool canGetUnsafeState)
    {
        var stateRead = GetStateAsyncCore(canGetUnsafeState);
        try
        {
            return await stateRead;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void AddEventsWithSingleState(IReadOnlyList<Event> events, SortableUniqueId safeWindowThreshold)
    {
        foreach (var ev in events)
        {
            ApplyEventToSingleState(ev, safeWindowThreshold);
        }
    }

    private void ApplyEventToSingleState(Event ev, SortableUniqueId safeWindowThreshold, IReadOnlyDictionary<ExternalValueRef, ExternalValue>? values = null)
    {
        if (_singleStateAccessor is IDualStateAccessor dualAccessor)
        {
            // Use IDualStateAccessor for type-safe event processing without reflection
            try
            {
                if (values is not null)
                    ((IExternalValueEventProcessor)dualAccessor).ProcessEventWithValues(ev, safeWindowThreshold, _domain, values);
                else
                    dualAccessor = dualAccessor.ProcessEventAs(ev, safeWindowThreshold, _domain);

                // Update tracking
                _unsafeLastEventId = ev.Id;
                if (string.IsNullOrEmpty(_unsafeLastSortableUniqueId) ||
                    string.Compare(ev.SortableUniqueIdValue, _unsafeLastSortableUniqueId, StringComparison.Ordinal) > 0)
                {
                    _unsafeLastSortableUniqueId = ev.SortableUniqueIdValue;
                }
                _unsafeVersion++;
            }
            catch (Exception ex)
            {
                CaptureFaultAndRethrow(ev, ex);
            }

            // The accessor may return 'this' (same instance) or a new instance
            if (dualAccessor is IMultiProjectionPayload updatedPayload)
            {
                _singleStateAccessor = updatedPayload;
            }
        }
        else
        {
            // Fallback for projectors that implement ISafeAndUnsafeStateAccessor<T> directly
            // (not wrapped in DualStateProjectionWrapper)
            var accessorType = _singleStateAccessor!.GetType();
            var method = accessorType.GetMethod("ProcessEvent");
            if (method == null)
            {
                throw new InvalidOperationException($"ProcessEvent method not found on {accessorType.Name} for projector {_projectorName}");
            }

            try
            {
                var result = method.Invoke(
                    _singleStateAccessor,
                    System.Reflection.BindingFlags.DoNotWrapExceptions,
                    null,
                    new object[] { ev, safeWindowThreshold, _domain },
                    null);

                if (result is IMultiProjectionPayload payload)
                {
                    _singleStateAccessor = payload;
                }
                else if (result == null)
                {
                    throw new InvalidOperationException($"ProcessEvent returned null for projector {_projectorName}");
                }
                else
                {
                    throw new InvalidOperationException($"ProcessEvent returned incompatible type for projector {_projectorName}: {result.GetType().FullName}");
                }

                _unsafeLastEventId = ev.Id;
                if (string.IsNullOrEmpty(_unsafeLastSortableUniqueId) ||
                    string.Compare(ev.SortableUniqueIdValue, _unsafeLastSortableUniqueId, StringComparison.Ordinal) > 0)
                {
                    _unsafeLastSortableUniqueId = ev.SortableUniqueIdValue;
                }
                _unsafeVersion++;
            }
            catch (Exception ex)
            {
                CaptureFaultAndRethrow(ev, ex);
            }
        }
    }

    /// <summary>
    ///     The one place a projection fault is born: the per-event fold boundary, where the poison event can be named.
    ///     The event's identity and position come from an annotated promotion failure, or <paramref name="ev" />
    ///     for a direct fold — BEFORE any tracking field
    ///     advanced, because the fold threw — so the descriptor points at the event that could not be folded, not at
    ///     wherever execution went next. The ORIGINAL exception instance is rethrown, never re-wrapped, carrying the
    ///     fault's identifiers on its Data (SEK-G9's boundaries then read them like any other annotated failure).
    /// </summary>
    private void CaptureFaultAndRethrow(Event ev, Exception ex)
    {
        var original = DeferredSafeRepairFaultAttribution.TryGetReplayEvent(
            ex, out var eventId, out var eventType, out var position)
            ? CaptureFault(eventId, eventType, position, ex)
            : CaptureFault(ev.Id, ev.EventType, ev.SortableUniqueIdValue, ex);
        ExceptionDispatchInfo.Capture(original).Throw();
    }

    /// <summary>
    ///     Captures a deferred safe-history replay failure at a consumption boundary. The wrapper records the exact
    ///     event whose fold failed on the original exception before it leaves <c>RebuildSafeState</c>; it is deliberately
    ///     not the earlier arrival that happened to mark history dirty. This feeds the same descriptor/log discipline as
    ///     the normal per-event path without adding a public or serialized contract.
    /// </summary>
    private void CaptureDeferredRepairFaultAndRethrow(Exception exception)
    {
        var original = CaptureDeferredRepairFault(exception);
        ExceptionDispatchInfo.Capture(original).Throw();
    }

    private Exception CaptureDeferredRepairFault(Exception exception)
    {
        if (!DeferredSafeRepairFaultAttribution.TryGetReplayEvent(
                exception,
                out var eventId,
                out var eventType,
                out var position))
        {
            return exception;
        }

        return CaptureFault(eventId, eventType, position, exception);
    }

    private Exception CaptureFault(Guid eventId, string eventType, string position, Exception ex)
    {
        var original = ex.InnerException ?? ex;

        if (_fault is null)
        {
            _fault = new ProjectionFaultDescriptor(
                eventId,
                eventType,
                _projectorName,
                position,
                original.Message,
                DateTime.UtcNow.Ticks);
            // The original exception is available only at this boundary. Emit it exactly once, with its real stack;
            // later calls have only the descriptor and use the distinct re-raise event id.
            _logger.LogError(
                ProjectionFaultFirstObserved,
                original,
                "Projection fault first observed: {ProjectorName}, EventId: {EventId}, Position: {Position}",
                _fault.ProjectorName,
                _fault.EventId,
                _fault.Position);
        }

        _fault.Annotate(original);
        return original;
    }

    /// <summary>The deserialize-boundary counterpart of <see cref="CaptureFaultAndRethrow" />, before an Event exists.</summary>
    private void CaptureSerializableFaultAndRethrow(SerializableEvent se, Exception ex)
    {
        var original = CaptureFault(se.Id, se.EventPayloadName, se.SortableUniqueIdValue, ex);
        ExceptionDispatchInfo.Capture(original).Throw();
    }

    private static IEnumerable<SerializableEvent> EnumerateOrderedDistinctSerializableEvents(
        IReadOnlyList<SerializableEvent> events)
    {
        if (events.Count <= 1)
        {
            return events;
        }

        var seenIds = new HashSet<Guid>();
        var previousSortableUniqueId = events[0].SortableUniqueIdValue;
        var alreadyOrderedDistinct = true;

        foreach (var ev in events)
        {
            if (!seenIds.Add(ev.Id) ||
                string.Compare(ev.SortableUniqueIdValue, previousSortableUniqueId, StringComparison.Ordinal) < 0)
            {
                alreadyOrderedDistinct = false;
                break;
            }

            previousSortableUniqueId = ev.SortableUniqueIdValue;
        }

        return alreadyOrderedDistinct
            ? events
            : events
                .GroupBy(e => e.Id)
                .Select(g => g.First())
                .OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal);
    }

    public void ForcePromoteBufferedEvents()
    {
        if (_usesExternalValues) WithState(() => { ThrowIfReloadRequired(); ForcePromoteBufferedEventsCore(); });
        else ForcePromoteBufferedEventsCore();
    }

    private void ForcePromoteBufferedEventsCore()
    {
        ThrowIfSnapshotRestoreUnavailable();
        if (_singleStateAccessor is IDualStateAccessor dualAccessor)
        {
            try
            {
                var threshold = GetSafeWindowThreshold();
                dualAccessor.PromoteBufferedEvents(threshold, _domain);
            }
            catch (Exception exception)
            {
                // Snapshot and grain persistence call this entry point before capturing a checkpoint. A deferred replay
                // fault therefore has to establish the actor descriptor here, before those callers fail closed.
                CaptureDeferredRepairFaultAndRethrow(exception);
            }
            return;
        }

        // Fallback for non-IDualStateAccessor implementations
        if (_singleStateAccessor == null) return;
        try
        {
            var accessorType = _singleStateAccessor.GetType();
            var getSafeMethod = accessorType.GetMethod("GetSafeProjection");
            if (getSafeMethod != null)
            {
                var threshold = GetSafeWindowThreshold();
                _ = getSafeMethod.Invoke(_singleStateAccessor, new object[] { threshold, _domain });
            }
        }
        catch
        {
            // Swallow - best effort only
        }
    }

    public void CompactSafeHistory()
    {
        if (_usesExternalValues) WithState(() => { ThrowIfReloadRequired(); CompactSafeHistoryCore(); });
        else CompactSafeHistoryCore();
    }

    private void CompactSafeHistoryCore()
    {
        ThrowIfSnapshotRestoreUnavailable();
        if (_singleStateAccessor is IDualStateAccessor dualAccessor)
        {
            try
            {
                dualAccessor.CompactSafeHistory();
            }
            catch (Exception exception)
            {
                CaptureDeferredRepairFaultAndRethrow(exception);
            }
        }
    }

    /// <summary>
    ///     SEK-G18 INTERNAL seam (no public API change): true when the dual-state accessor detected an out-of-global-order
    ///     safe promotion / arrival that the incremental (compacted-baseline) path cannot reorder. The grain/host responds
    ///     with a full ordered rebuild from the authoritative event store — NOT the G14 fault path. Visible to the Orleans
    ///     host via InternalsVisibleTo; not part of the public surface.
    /// </summary>
    internal bool RebuildRequired => _usesExternalValues
        ? WithState(() => RebuildRequiredCore)
        : RebuildRequiredCore;
    private bool RebuildRequiredCore => _singleStateAccessor is IDualStateRebuildSignals signals && signals.RebuildRequired;

    /// <summary>SEK-G20: the offending event id behind <see cref="RebuildRequired" /> (null if none). Internal seam.</summary>
    internal string? RebuildOffendingEventId =>
        _singleStateAccessor is IDualStateRebuildSignals signals ? signals.RebuildOffendingEventId : null;

    /// <summary>SEK-G20: the offending event position behind <see cref="RebuildRequired" /> (null if none). Internal seam.</summary>
    internal string? RebuildOffendingPosition =>
        _singleStateAccessor is IDualStateRebuildSignals signals ? signals.RebuildOffendingPosition : null;

    internal (long Head, long Earlier) IncludedEvents => _usesExternalValues
        ? WithState(() => IncludedEventsCore)
        : IncludedEventsCore;
    private (long Head, long Earlier) IncludedEventsCore =>
        (_singleStateAccessor as IDualStateRebuildSignals)?.IncludedEvents ?? default;

    internal string? RebuildReason =>
        _singleStateAccessor is IDualStateRebuildSignals signals ? signals.RebuildReason : null;
    internal string? RebuildSafeHeadPosition =>
        _singleStateAccessor is IDualStateRebuildSignals signals ? signals.RebuildSafeHeadPosition : null;
    internal string? RebuildSafeHeadEventId =>
        _singleStateAccessor is IDualStateRebuildSignals signals ? signals.RebuildSafeHeadEventId : null;
    internal DateTime? RebuildSignaledAtUtc =>
        _singleStateAccessor is IDualStateRebuildSignals signals ? signals.RebuildSignaledAtUtc : null;

    public void ForcePromoteAllBufferedEvents()
    {
        if (_usesExternalValues) WithState(() => { ThrowIfReloadRequired(); ForcePromoteAllBufferedEventsCore(); });
        else ForcePromoteAllBufferedEventsCore();
    }

    private void ForcePromoteAllBufferedEventsCore()
    {
        ThrowIfSnapshotRestoreUnavailable();
        if (_singleStateAccessor is IDualStateAccessor dualAccessor)
        {
            try
            {
                var maxThreshold = SortableUniqueId.MaxValue;
                dualAccessor.PromoteBufferedEvents(maxThreshold, _domain);
                _logger.LogDebug(
                    "[SafePromotion] projector={ProjectorName} force-promote-all invoked threshold={Threshold}",
                    _projectorName,
                    maxThreshold.Value);
            }
            catch (Exception exception)
            {
                CaptureDeferredRepairFaultAndRethrow(exception);
            }
            return;
        }

        // Fallback for non-IDualStateAccessor implementations
        if (_singleStateAccessor == null) return;
        try
        {
            var accessorType = _singleStateAccessor.GetType();
            var getSafeMethod = accessorType.GetMethod("GetSafeProjection");
            if (getSafeMethod != null)
            {
                var maxThreshold = SortableUniqueId.MaxValue;
                _ = getSafeMethod.Invoke(_singleStateAccessor, new object[] { maxThreshold, _domain });
                _logger.LogDebug(
                    "[SafePromotion] projector={ProjectorName} force-promote-all invoked threshold={Threshold}",
                    _projectorName,
                    maxThreshold.Value);
            }
        }
        catch { }
    }


    private Task<MultiProjectionState> GetStateFromSingleAccessorAsync(bool canGetUnsafeState)
    {
        // Get version from the type. A failure faults the returned task, as do the promotion failures below.
        string version;
        try
        {
            version = _types.GetProjectorVersion(_projectorName);
        }
        catch (Exception ex)
        {
            return Task.FromException<MultiProjectionState>(ex);
        }

        var safeWindowThreshold = GetSafeWindowThreshold();

        IMultiProjectionPayload statePayload;
        bool isSafeState;
        string lastSortableId;
        Guid lastEventId;
        int stateVersion;

        if (_singleStateAccessor is IDualStateAccessor dualAccessor)
        {
            // Use IDualStateAccessor for type-safe access without reflection
            if (canGetUnsafeState)
            {
                // Promote buffered events before reading unsafe state
                try
                {
                    if (!_usesExternalValues || _reloadRequired is null) dualAccessor.PromoteBufferedEvents(safeWindowThreshold, _domain);
                }
                catch (Exception exception)
                {
                    return Task.FromException<MultiProjectionState>(CaptureDeferredRepairFault(exception));
                }

                statePayload = (IMultiProjectionPayload)dualAccessor.GetUnsafeProjectorPayload();
                lastSortableId = dualAccessor.UnsafeLastSortableUniqueId;
                lastEventId = dualAccessor.UnsafeLastEventId;
                stateVersion = dualAccessor.UnsafeVersion;

                // SEK-G18: IsSafeState reflects the RECONCILE FACT — served is logically identical to safe (no buffered
                // events remain, no rebuild pending), even though a mutating projector is exposed as an independent
                // snapshot clone — never a timestamp or reference comparison that can misreport an unreconciled,
                // arrival-ordered payload (#1092). Read via the internal signal seam; fall back to the legacy timestamp
                // comparison only for external accessors that do not implement the seam.
                if (dualAccessor is IDualStateRebuildSignals signals)
                {
                    isSafeState = signals.IsServedIdenticalToSafe;
                }
                else if (!string.IsNullOrEmpty(lastSortableId))
                {
                    isSafeState = new SortableUniqueId(lastSortableId).GetDateTime() <= safeWindowThreshold.GetDateTime();
                }
                else
                {
                    isSafeState = true;
                }
            }
            else
            {
                // Promote buffered events and get safe state
                try
                {
                    if (!_usesExternalValues || _reloadRequired is null) dualAccessor.PromoteBufferedEvents(safeWindowThreshold, _domain);
                }
                catch (Exception exception)
                {
                    return Task.FromException<MultiProjectionState>(CaptureDeferredRepairFault(exception));
                }

                statePayload = (IMultiProjectionPayload)dualAccessor.GetSafeProjectorPayload();
                var safeSortableId = dualAccessor.SafeLastSortableUniqueId;
                lastSortableId = safeSortableId ?? string.Empty;
                lastEventId = Guid.Empty;
                stateVersion = dualAccessor.SafeVersion;
                isSafeState = true;
            }
        }
        else
        {
            // Fallback: use reflection for projectors that implement ISafeAndUnsafeStateAccessor<T> directly
            var accessorType = _singleStateAccessor!.GetType();

            if (canGetUnsafeState)
            {
                try
                {
                    var autoSafeMethod = accessorType.GetMethod("GetSafeProjection");
                    if (autoSafeMethod != null)
                    {
                        _ = autoSafeMethod.Invoke(_singleStateAccessor, new object[] { safeWindowThreshold, _domain });
                    }
                }
                catch { }
                var getUnsafeMethod = accessorType.GetMethod("GetUnsafeProjection");
                var projection = getUnsafeMethod?.Invoke(_singleStateAccessor, System.Reflection.BindingFlags.DoNotWrapExceptions, null, new object[] { _domain }, null);
                statePayload = (IMultiProjectionPayload)(projection?.GetType().GetProperty("State")?.GetValue(projection) ?? _singleStateAccessor);
                lastSortableId = (string)(projection?.GetType().GetProperty("LastSortableUniqueId")?.GetValue(projection) ?? _unsafeLastSortableUniqueId);
                lastEventId = (Guid)(projection?.GetType().GetProperty("LastEventId")?.GetValue(projection) ?? _unsafeLastEventId);
                stateVersion = (int)(projection?.GetType().GetProperty("Version")?.GetValue(projection) ?? _unsafeVersion);

                if (!string.IsNullOrEmpty(lastSortableId))
                {
                    var lastEventTime = new SortableUniqueId(lastSortableId).GetDateTime();
                    var safeThresholdTime = safeWindowThreshold.GetDateTime();
                    isSafeState = lastEventTime <= safeThresholdTime;
                }
                else
                {
                    isSafeState = true;
                }
            }
            else
            {
                var getSafeMethod = accessorType.GetMethod("GetSafeProjection");
                var projection = getSafeMethod?.Invoke(_singleStateAccessor, new object[] { safeWindowThreshold, _domain });
                statePayload = (IMultiProjectionPayload)(projection?.GetType().GetProperty("State")?.GetValue(projection) ?? _singleStateAccessor);
                var safeSortableId = projection?.GetType().GetProperty("SafeLastSortableUniqueId")?.GetValue(projection) as string;
                lastSortableId = safeSortableId ?? string.Empty;
                lastEventId = Guid.Empty;
                stateVersion = (int)(projection?.GetType().GetProperty("Version")?.GetValue(projection) ?? _unsafeVersion);
                isSafeState = true;
            }
        }

        var state = new MultiProjectionState(
            statePayload,
            _projectorName,
            version,
            lastSortableId,
            lastEventId,
            stateVersion,
            _isCatchedUp,
            isSafeState
        );

        return Task.FromResult(state);
    }


    /// <summary>
    ///     Get the unsafe state which includes all events including those within SafeWindow
    /// </summary>
    public Task<MultiProjectionState> GetUnsafeStateAsync() =>
        _usesExternalValues
            ? GetUnsafeStateAsyncWithExternalValues()
            : GetUnsafeStateAsyncCore();

    private Task<MultiProjectionState> GetUnsafeStateAsyncWithExternalValues() =>
        WithStateAsync(() => GetUnsafeStateAsyncCore(), persist: false, read: true);

    private Task<MultiProjectionState> GetUnsafeStateAsyncCore()
    {
        var restoreBlocker = GetSnapshotRestoreBlocker();
        if (restoreBlocker is not null)
        {
            return Task.FromException<MultiProjectionState>(restoreBlocker);
        }

        InitializeProjectorsIfNeeded();

        // Always get unsafe state
        return GetStateAsyncCore(canGetUnsafeState: true);
    }

    private void InitializeProjectorsIfNeeded()
    {
        ThrowIfSnapshotRestoreUnavailable();
        if (_singleStateAccessor == null)
        {
            var initialPayload = _types.GenerateInitialPayload(_projectorName);

            if (initialPayload is IDualStateAccessor)
            {
                // The payload already implements IDualStateAccessor, use it directly
                _singleStateAccessor = initialPayload;
            }
            else
            {
                // Wrap traditional projections in DualStateProjectionWrapper via factory
                _singleStateAccessor = DualStateProjectionWrapperFactory.CreateWithDomainTypesAndVerification(
                    initialPayload,
                    _projectorName,
                    _types,
                    _jsonOptions,
                    _domain,
                    _options.VerifySafeStateIsolation);

                if (_singleStateAccessor == null)
                {
                    throw new InvalidOperationException($"Failed to create wrapper for projector {_projectorName}");
                }
            }
        }
    }




    private SortableUniqueId GetSafeWindowThreshold()
    {
        var effectiveWindow = _options.SafeWindowMs;
        if (_options.EnableDynamicSafeWindow)
        {
            var extraEma = GetDecayedObservedLagMs();
            var extraMax = GetDecayedMaxLagMs();
            var extra = Math.Min(Math.Max(extraEma, extraMax), _options.MaxExtraSafeWindowMs);
            effectiveWindow = (int)Math.Max(0, Math.Min(int.MaxValue, (long)_options.SafeWindowMs + (long)extra));
        }
        var threshold = DateTime.UtcNow.AddMilliseconds(-effectiveWindow);
        _logger.LogDebug(
            "[SafeWindow] projector={ProjectorName} baseMs={BaseMs} effectiveMs={EffectiveMs} emaLagMs={EmaLagMs:F1} maxLagMs={MaxLagMs:F1} now={Now:O} threshold={Threshold:O}",
            _projectorName,
            _options.SafeWindowMs,
            effectiveWindow,
            _observedLagMs,
            _maxLagMs,
            DateTime.UtcNow,
            threshold);
        return new SortableUniqueId(SortableUniqueId.Generate(threshold, Guid.Empty));
    }

    /// <summary>
    ///     Public helper to obtain current safe window threshold without triggering state mutation.
    ///     (Primarily used to supply query context metadata.)
    /// </summary>
    public SortableUniqueId PeekCurrentSafeWindowThreshold() =>
        _usesExternalValues
            ? WithState(() => PeekCurrentSafeWindowThresholdCore())
            : PeekCurrentSafeWindowThresholdCore();

    private SortableUniqueId PeekCurrentSafeWindowThresholdCore()
    {
        ThrowIfSnapshotRestoreUnavailable();
        return GetSafeWindowThreshold();
    }

    private void UpdateObservedLag(IReadOnlyList<Event> events)
    {
        var now = DateTime.UtcNow;
        // Representative lag: capped max of the batch
        double batchMax = 0;
        foreach (var ev in events)
        {
            var ts = new SortableUniqueId(ev.SortableUniqueIdValue).GetDateTime();
            var lagMs = (now - ts).TotalMilliseconds;
            if (lagMs > batchMax) batchMax = lagMs;
        }
        // Clamp to [0, MaxExtra]
        batchMax = Math.Max(0, Math.Min(batchMax, _options.MaxExtraSafeWindowMs));

        // Apply decay and update EMA
        var decayedEma = GetDecayedObservedLagMs();
        var alpha = Math.Clamp(_options.LagEmaAlpha, 0.01, 1.0);
        _observedLagMs = alpha * batchMax + (1 - alpha) * decayedEma;
        _lastLagUpdateUtc = now;

        // Update decayed running max: max(current decayed max, batchMax)
        var decayedMax = GetDecayedMaxLagMs();
        _maxLagMs = Math.Max(decayedMax, batchMax);
        _lastMaxUpdateUtc = now;
    }

    private double GetDecayedObservedLagMs()
    {
        if (_lastLagUpdateUtc == DateTime.MinValue || _observedLagMs <= 0)
        {
            return Math.Max(0, _observedLagMs);
        }
        var now = DateTime.UtcNow;
        var seconds = Math.Max(0, (now - _lastLagUpdateUtc).TotalSeconds);
        var decay = Math.Clamp(_options.LagDecayPerSecond, 0.5, 1.0);
        var factor = Math.Pow(decay, seconds);
        return Math.Max(0, _observedLagMs * factor);
    }

    private double GetDecayedMaxLagMs()
    {
        if (_lastMaxUpdateUtc == DateTime.MinValue || _maxLagMs <= 0)
        {
            return Math.Max(0, _maxLagMs);
        }
        var now = DateTime.UtcNow;
        var seconds = Math.Max(0, (now - _lastMaxUpdateUtc).TotalSeconds);
        var decay = Math.Clamp(_options.LagDecayPerSecond, 0.5, 1.0);
        var factor = Math.Pow(decay, seconds);
        return Math.Max(0, _maxLagMs * factor);
    }

    private ProjectionHeadStatus CreateProjectionHeadStatus(
        string projectorVersion,
        ProjectionPosition current,
        ProjectionPosition consistent)
    {
        var pendingUnsafeEventCount = Math.Max(0, current.EventVersion - consistent.EventVersion);
        var isCatchUpInProgress = !_isCatchedUp;

        return new ProjectionHeadStatus(
            _projectorName,
            projectorVersion,
            current,
            consistent,
            new ProjectionCatchUpStatus(
                isCatchUpInProgress,
                isCatchUpInProgress ? consistent.LastSortableUniqueId : null,
                isCatchUpInProgress ? current.LastSortableUniqueId : null,
                pendingUnsafeEventCount));
    }

    private static ProjectionPosition ToProjectionPosition(MultiProjectionState state) =>
        new(
            state.Version,
            ProjectionHeadStatusUtilities.NormalizeSortableUniqueId(state.LastSortableUniqueId));


    // Public state entries branch before constructing external-only delegates, preserving the ordinary path's allocations.
    private readonly bool _usesExternalValues;
    // SemaphoreSlim never allocates a wait handle here; gates live for the lifetime of this actor.
    private readonly SemaphoreSlim? _applyGate;
    private readonly SemaphoreSlim? _stateGate;
    private ExternalValueUnavailableException? _reloadRequired;
    private long _externalStateGeneration;
    internal bool UsesExternalValues => _usesExternalValues;
    internal bool ExternalValueReloadRequired => _usesExternalValues && WithState(() => _reloadRequired is not null);

    private TState WithState<TState>(Func<TState> action)
    {
        _stateGate!.Wait();
        try { return action(); }
        finally { _stateGate.Release(); }
    }
    private void WithState(Action action)
    {
        _stateGate!.Wait();
        try { action(); }
        finally { _stateGate.Release(); }
    }
    // Snapshot/restore cores can await. Take the gate asynchronously and hold it across those awaits;
    // every internal call uses an unlocked core, so synchronous Wait entries never re-enter this gate.
    // Force an uncaptured continuation even for an immediately available gate. Async snapshot cores (and
    // blob/stream implementations they invoke) then cannot capture a caller's synchronization context while
    // a synchronous entry on that context is waiting for this gate.
    private async Task<TState> WithStateAsync<TState>(Func<Task<TState>> action, bool persist, bool read)
    {
        await _stateGate!.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (persist) ThrowIfReloadRequired();
            if (read && RebuildRequiredCore) throw new InvalidOperationException("Projection rebuild required.");
            var result = await action().ConfigureAwait(false);
            if (read && RebuildRequiredCore) throw new InvalidOperationException("Projection rebuild required.");
            return result;
        }
        finally { _stateGate.Release(); }
    }
    private async Task WithStateAsync(Func<Task> action)
    {
        await _stateGate!.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try { await action().ConfigureAwait(false); }
        finally { _stateGate.Release(); }
    }
    private void ThrowIfReloadRequired()
    {
        if (_reloadRequired is not null) throw _reloadRequired;
    }

    private async Task ApplyExternalBatchAsync(IReadOnlyList<Event>? events,
        IReadOnlyList<SerializableEvent>? serializableEvents, bool finishedCatchUp, EventSource source)
    {
        await _applyGate!.WaitAsync().ConfigureAwait(false);
        try
        {
            List<Event> ordered;
            SerializableEvent? poison = null;
            Exception? poisonError = null;
            IMultiProjectionPayload? wrapper;
            long stateGeneration;
            await _stateGate!.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfReloadRequired();
                ThrowIfFaulted();
                ThrowIfSnapshotRestoreUnavailable();
                InitializeProjectorsIfNeeded();
                wrapper = _singleStateAccessor;
                stateGeneration = _externalStateGeneration;
                if (events is not null)
                    ordered = events.GroupBy(e => e.Id).Select(g => g.First())
                        .OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal).ToList();
                else
                {
                    ordered = new();
                    foreach (var se in EnumerateOrderedDistinctSerializableEvents(serializableEvents!))
                    {
                        try
                        {
                            var payload = _domain.EventTypes.DeserializeEventPayload(se.EventPayloadName,
                                Encoding.UTF8.GetString(se.Payload)) ?? throw new InvalidOperationException($"Unknown event type: {se.EventPayloadName}");
                            ordered.Add(new Event(payload, se.SortableUniqueIdValue, se.EventPayloadName,
                                se.Id, se.EventMetadata, se.Tags));
                        }
                        catch (Exception ex) { poison = se; poisonError = ex; break; }
                    }
                }
            }
            finally { _stateGate.Release(); }

            ExternalValueUnavailableException Latch(ExternalValueRef reference, Exception error)
            {
                var failure = new ExternalValueUnavailableException(reference, error);
                WithState(() => _reloadRequired ??= failure);
                return failure;
            }

            Dictionary<Guid, ExternalValueRef[]> refsByEvent;
            try
            {
                refsByEvent = ordered.ToDictionary(e => e.Id, e => e.Payload is IReferencesExternalValues refs
                    ? refs.GetExternalValueRefs().Distinct().ToArray() : Array.Empty<ExternalValueRef>());
            }
            catch (Exception ex)
            {
                throw Latch(new ExternalValueRef(_projectorName, "state"), ex);
            }
            var groups = refsByEvent.Values.SelectMany(r => r).Distinct().GroupBy(r => r.ProviderName).ToArray();
            var resolved = new Dictionary<ExternalValueRef, ExternalValue>();
            // Resolve configurations before any I/O. Unknown providers are terminal configuration faults.
            var providers = new Dictionary<string, IExternalValueProvider>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                IExternalValueProvider provider;
                bool found;
                try { found = _options.ExternalValueProviders!.TryGet(group.Key, out provider); }
                catch (Exception ex) { throw Latch(group.First(), ex); }
                if (!found)
                {
                    var error = new InvalidOperationException($"External value provider '{group.Key}' is not registered.");
                    WithState(() => CaptureFaultAndRethrow(ordered.First(e => refsByEvent[e.Id].Any(r => r.ProviderName == group.Key)), error));
                    throw error;
                }
                providers.Add(group.Key, provider);
            }
            foreach (var group in groups)
            {
                var reference = group.First();
                try
                {
                    var values = await providers[group.Key].GetManyAsync(group.Select(r => r.Id).ToArray(), CancellationToken.None)
                        .ConfigureAwait(false);
                    foreach (var r in group)
                    {
                        if (!values.TryGetValue(r.Id, out var value))
                            throw new ExternalValueUnavailableException(r, new KeyNotFoundException($"Provider '{r.ProviderName}' omitted id '{r.Id}'."));
                        resolved.Add(r, value);
                    }
                }
                catch (Exception ex)
                {
                    var unavailable = ex as ExternalValueUnavailableException ?? new ExternalValueUnavailableException(reference, ex);
                    WithState(() => _reloadRequired ??= unavailable);
                    throw unavailable;
                }
            }

            await _stateGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfReloadRequired();
                if (_fault is not null || GetSnapshotRestoreBlocker() is not null ||
                    stateGeneration != _externalStateGeneration || !ReferenceEquals(wrapper, _singleStateAccessor))
                {
                    // No-ref batches can still race with a restore. Use a projector-local diagnostic reference.
                    var reference = groups.SelectMany(g => g).FirstOrDefault();
                    if (string.IsNullOrEmpty(reference.ProviderName)) reference = new ExternalValueRef(_projectorName, "state");
                    _reloadRequired = new ExternalValueUnavailableException(reference,
                        new InvalidOperationException("Projection state changed during external value preparation."));
                    throw _reloadRequired;
                }
                _isCatchedUp = finishedCatchUp;
                if (_options.EnableDynamicSafeWindow && source == EventSource.Stream && ordered.Count > 0)
                    UpdateObservedLag(ordered);
                var threshold = GetSafeWindowThreshold();
                foreach (var ev in ordered)
                {
                    var values = refsByEvent[ev.Id].ToDictionary(r => r, r => resolved[r]);
                    ApplyEventToSingleState(ev, threshold, values);
                }
                if (poison is not null) CaptureSerializableFaultAndRethrow(poison, poisonError!);
            }
            finally { _stateGate.Release(); }
        }
        finally { _applyGate.Release(); }
    }

    internal void MaintainExternalValues() => WithState(() =>
    {
        ThrowIfReloadRequired();
        ThrowIfFaulted();
        ForcePromoteBufferedEventsCore();
        CompactSafeHistoryCore();
    });
}
