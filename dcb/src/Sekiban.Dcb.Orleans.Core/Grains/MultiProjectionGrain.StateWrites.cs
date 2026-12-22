using Sekiban.Dcb.Runtime;
using Microsoft.Extensions.Logging;
using Orleans.Storage;
using Sekiban.Dcb.Actors;

namespace Sekiban.Dcb.Orleans.Grains;

public partial class MultiProjectionGrain
{
    private bool _stateSuperseded;
    private bool _markerPinned;

    private void ReleaseStatePin()
    {
        try { DelayDeactivation(TimeSpan.Zero); }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not release projection activation pin"); }
        _markerPinned = false;
    }

    private void RejectStaleWriter(GrainStateWriteKind kind)
    {
        _stateSuperseded = true;
        _logger.LogWarning("[{ProjectorName}] Stored projection changed during {Kind}, requesting deactivation",
            GetProjectorName(), kind);
        ReleaseStatePin();
        if (!_isDeactivating) DeactivateOnIdle();
    }

    private void AdoptStoredFault(MultiProjectionGrainStateSnapshot state)
    {
        if (_stateStore.Tracked.SameCheckpoint(state)) _stateStore.AdoptFaultUnderGate();
        if (!Guid.TryParse(state.FaultEventId, out var id)) return;
        _projectionFault = new ProjectionFaultDescriptor(id, state.FaultEventType ?? string.Empty,
            GetProjectorName(), state.FaultPosition ?? string.Empty, state.FaultMessage ?? string.Empty,
            state.FaultedAtUtcTicks);
        _host?.RestoreFault(_projectionFault);
    }

    // One retry budget per logical write. Read the activation baseline under the gate on each attempt.
    private async Task<GrainStateWriteOutcome> WriteWithRetryAsync(
        GrainStateWriteKind kind,
        Action<MultiProjectionGrainState> mutate,
        Func<IReadOnlyMultiProjectionGrainState, bool>? guard = null,
        Func<Task>? beforeWrite = null)
    {
        var invalidated = false;
        async Task RunOnceAsync()
        {
            if (invalidated) return;
            await beforeWrite!();
            invalidated = true;
        }

        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            if (_stateSuperseded || (kind == GrainStateWriteKind.Checkpoint && ReloadBlocked))
                return GrainStateWriteOutcome.RejectedGuard;

            var adopted = false;
            var stale = false;
            bool Matches(IReadOnlyMultiProjectionGrainState value)
            {
                var current = (MultiProjectionGrainStateSnapshot)value;
                var expected = _stateStore.Tracked;
                // A peer's first fault can also advance the checkpoint revision and projector version.
                if (kind == GrainStateWriteKind.RebuildMarker && !string.IsNullOrEmpty(current.FaultEventId))
                {
                    AdoptStoredFault(current);
                    if (_markerPinned) ReleaseStatePin();
                    return false;
                }

                stale = !expected.SameCheckpoint(current);
                if (kind == GrainStateWriteKind.FaultDescriptor && !string.IsNullOrEmpty(current.FaultEventId))
                {
                    AdoptStoredFault(current);
                    // Deactivation still flushes an already known fault. Preserve its exact persisted
                    // fields, and never re-submit it after a conflict or over a different marker.
                    if (_isDeactivating && attempt == 1 && !stale &&
                        expected.SameFault(current) && expected.SameMarker(current))
                        return true;
                    adopted = !stale;
                    return false;
                }
                if (stale) return false;
                if (kind == GrainStateWriteKind.RebuildMarker)
                {
                    if (current.RebuildRequired)
                    {
                        _stateStore.AdoptMarkerUnderGate();
                        adopted = true;
                        return false;
                    }
                }

                stale = !expected.SameFault(current) || !expected.SameMarker(current) ||
                    (kind == GrainStateWriteKind.OperatorReset && expected != current);
                return !stale && (guard == null || guard(value));
            }

            void Apply(MultiProjectionGrainState candidate)
            {
                if (kind == GrainStateWriteKind.FaultDescriptor && !string.IsNullOrEmpty(candidate.FaultEventId))
                    return;
                var expected = _stateStore.Tracked;
                mutate(candidate);
                if (kind is GrainStateWriteKind.Checkpoint or GrainStateWriteKind.OperatorReset
                    or GrainStateWriteKind.ProjectorVersion ||
                    candidate.ProjectorVersion != expected.ProjectorVersion ||
                    (kind == GrainStateWriteKind.MetadataMaintenance &&
                     !expected.SameCheckpoint(MultiProjectionGrainStateSnapshot.From(candidate))))
                    candidate.CheckpointRevision++;
            }

            try
            {
                var outcome = await _stateStore.ExecuteGuardedWriteAsync(kind, Matches, Apply,
                    beforeWrite == null ? null : RunOnceAsync);
                if (stale) RejectStaleWriter(kind);
                return adopted ? GrainStateWriteOutcome.Committed : outcome;
            }
            catch (InconsistentStateException)
            {
                _logger.LogWarning("[{ProjectorName}] ETag conflict on {Kind} (attempt {Attempt}/{Attempts})",
                    GetProjectorName(), kind, attempt, attempts);
                if (attempt == attempts) throw;
                await Task.Delay(50 * attempt);
            }
        }
    }

    // Check the captured host under the writer gate on every attempt, including skipped-save metadata.
    private async Task<bool> WriteOrleansStateWithRetryAsync(
        IProjectionActorHost? snapshotHost, Action<MultiProjectionGrainState> applyFields)
    {
        var observer = _multiProjectionStateStore as IPersistTestObserver;
        if (observer != null) await observer.BeforeMetadataAsync();
        var outcome = await WriteWithRetryAsync(GrainStateWriteKind.Checkpoint, applyFields,
            guard: _ => !IsStaleCheckpointHost(snapshotHost));
        if (outcome != GrainStateWriteOutcome.Committed && IsStaleCheckpointHost(snapshotHost))
            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
        return outcome == GrainStateWriteOutcome.Committed;
    }
}
