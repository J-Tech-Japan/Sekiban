using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Runtime.Native;
using Sekiban.Dcb.Storage.Checkpoints;

namespace Sekiban.Dcb.Orleans.Grains;

public partial class MultiProjectionGrain
{
    // Lock order: _catchUpExecutionGate before the apply gate, never the reverse.
    // Nested calls (flush, persist and completion) use the under-gate cores.
    private ExternalValueApplyGate? _externalApplyGate;
    private bool UsesExternalValues => _host is IRebuildSignalingHost { UsesExternalValues: true };
    // A rebuild clears the durable descriptor. Only operator reset may do that while faulted.
    private bool ExternalRecoveryBlockedByFault =>
        HasLiveProjectionFault || _stateStore.Committed.FaultEventId is not null;
    private bool ReloadBlocked => _reloadInProgress || _host is IRebuildSignalingHost { ExternalValueReloadRequired: true };
    private bool CanReadWhileReloading => ReloadBlocked && !_externalRebuild && !_needDurableRebuild &&
        !HasPendingDurableRebuildObligation();
    private CatchUpProgress? _readingRun;
    private bool _reloadInProgress;
    private bool _externalRebuild;
    private bool _retryExternalReplay;
    private bool _restoredCatchUpPending;
    private long _restoredEventsProcessed;
    // A safe delivery before replay starts must not become the fresh host's starting cursor.
    private bool BufferDuringRecovery => _restoredCatchUpPending && UsesExternalValues;
    private bool BufferDirectDeliveries => _catchUpProgress.IsActive || BufferDuringRecovery;
    private bool _needDurableRebuild;
    private string? _failedMinimum;
    private Guid _failedMinimumId;
    // Retry transient restore failures, but deliberately bound retries on the same
    // checkpoint so a corrupt snapshot cannot prevent recovery indefinitely.
    internal const int MaxConsecutiveRestoreFailures = 3;
    private int _restoreFailures;
    private string? _durableSnapshotPosition;
    private ExternalValueUnavailableException? _unavailable;
    private IDisposable? _reloadTimer;
    private const int InitialRetrySeconds = 1;
    private const int MaxRetrySeconds = 60;
    private int _retrySeconds = InitialRetrySeconds;
    internal Func<TimeSpan, IDisposable>? _testReloadTimer;
    internal Func<IDisposable>? _testCatchUpTimer;

    private ValueTask<ExternalValueApplyGate.Lease?> EnterApplyAsync() =>
        UsesExternalValues ? (_externalApplyGate ??= new()).EnterAsync() : default;

    private bool BehindSnapshot(string? position) =>
        !string.IsNullOrEmpty(position) && !string.IsNullOrEmpty(_durableSnapshotPosition) &&
        string.CompareOrdinal(position, _durableSnapshotPosition) <= 0;

    // Check under the gate even when a restore cleared the latch while this delivery waited.
    private async Task<bool> HandleExternalDeliveryAsync(IEnumerable<SerializableEvent> events, bool blockedOnArrival)
    {
        if (ExternalRecoveryBlockedByFault) return false;
        if (!blockedOnArrival && !ReloadBlocked && !BufferDuringRecovery && !_retryExternalReplay) return false;
        var unprocessed = events.Where(ev => !_processedEventIds.Contains(ev.Id)).ToList();
        if (unprocessed.Count == 0) return ReloadBlocked;
        if (!ReloadBlocked && !unprocessed.Any(e => BehindSnapshot(e.SortableUniqueIdValue))) return false;
        await ScheduleReloadAsync(unprocessed);
        return true;
    }

    private void PauseForExternalReload()
    {
        _reloadInProgress = true;
        _catchUpTimer?.Dispose();
        _catchUpTimer = null;
        _catchUpProgress.IsActive = false;
    }

    private void ClearExternalReload()
    {
        _reloadTimer?.Dispose();
        _reloadTimer = null;
        _reloadInProgress = false;
        _needDurableRebuild = false;
        _failedMinimum = null;
        _failedMinimumId = default;
        _unavailable = null;
        _restoreFailures = 0;
    }

    private async Task ObserveFailedDeliveryAsync(IEnumerable<SerializableEvent> events, bool forceRebuild = false)
    {
        if (ExternalRecoveryBlockedByFault) return;
        foreach (var ev in events)
            if (_failedMinimum is null || string.CompareOrdinal(ev.SortableUniqueIdValue, _failedMinimum) < 0)
            {
                _failedMinimum = ev.SortableUniqueIdValue;
                _failedMinimumId = ev.Id;
            }

        if (!_externalRebuild && (forceRebuild || BehindSnapshot(_failedMinimum)))
        {
            _needDurableRebuild = true;
            await StartExternalRebuildAsync();
        }
    }

    private async Task StartExternalRebuildAsync()
    {
        if (ExternalRecoveryBlockedByFault) return;
        var previous = _host;
        await TriggerDurableFullRebuildAsync("external value recovery");
        _needDurableRebuild = ReferenceEquals(previous, _host);
    }

    private IEnumerable<SerializableEvent> UnprocessedReceipts() =>
        _eventBuffer.Concat(_pendingStreamEvents).Where(ev => !_processedEventIds.Contains(ev.Id));

    private async Task ScheduleReloadAsync(IEnumerable<SerializableEvent>? failed = null, bool forceRebuild = false)
    {
        if (ExternalRecoveryBlockedByFault) return;
        PauseForExternalReload();
        // Restoring clears both collections. Preserve their minimum even on timer retries.
        var queued = UnprocessedReceipts();
        await ObserveFailedDeliveryAsync(failed is null ? queued : failed.Concat(queued), forceRebuild);
        if (_reloadTimer != null || _isDeactivating || ExternalRecoveryBlockedByFault) return;
        var delay = TimeSpan.FromSeconds(_retrySeconds);
        _retrySeconds = Math.Min(MaxRetrySeconds, _retrySeconds * 2);
        _reloadTimer = _testReloadTimer?.Invoke(delay) ?? this.RegisterGrainTimer(
            ReloadExternalValuesAsync, new GrainTimerCreationOptions
            {
                DueTime = delay, Period = Timeout.InfiniteTimeSpan, Interleave = true, KeepAlive = true
            });
    }

    private async Task ReloadExternalValuesAsync()
    {
        using (await EnterApplyAsync())
        {
            _reloadTimer?.Dispose();
            _reloadTimer = null;
            if (!_reloadInProgress || _isDeactivating || ExternalRecoveryBlockedByFault) return;
            try
            {
                if (_externalRebuild)
                {
                    RecreateHostForFullRebuild();
                    ArmBoundedFullReplayEpisode();
                }
                else if (_needDurableRebuild || HasPendingDurableRebuildObligation())
                    await StartExternalRebuildAsync();
                else
                {
                    await ObserveFailedDeliveryAsync(UnprocessedReceipts());
                    if (!_externalRebuild && !_needDurableRebuild)
                        await RestoreExternalHostAsync();
                }

                if (ExternalRecoveryBlockedByFault) return;
                if (_needDurableRebuild || _host is IRebuildSignalingHost { ExternalValueReloadRequired: true })
                {
                    await ScheduleReloadAsync();
                    return;
                }
                ClearExternalReload();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Retrying external value restore for {ProjectorName}", GetProjectorName());
                await ScheduleReloadAsync();
                return;
            }
        }
        try
        {
            await CatchUpFromEventStoreAsync(_externalRebuild);
        }
        catch (Exception ex)
        {
            using var lease = await EnterApplyAsync();
            if (_isDeactivating || ExternalRecoveryBlockedByFault || _catchUpProgress.IsActive) return;
            _logger.LogWarning(ex, "Retrying catch-up after external value restore for {ProjectorName}", GetProjectorName());
            await ScheduleReloadAsync();
        }
    }

    private async Task RestoreExternalHostAsync()
    {
        if (ExternalRecoveryBlockedByFault) return;
        var name = GetProjectorName();
        var candidate = CreateProjectionHost(name, _mergedActorOptions ?? DefaultActorOptions);
        var version = candidate.GetProjectorVersion();
        CheckpointSlot? slot = null;
        if (_checkpointMutation is { IsCapable: true })
        {
            slot = await _checkpointMutation.ReadSlotAsync(name, version, CancellationToken.None);
            if (slot is { IsTombstoned: true })
            {
                _needDurableRebuild = true;
                await StartExternalRebuildAsync();
                return;
            }
        }
        var record = _multiProjectionStateStore is null ? null :
            await _multiProjectionStateStore.GetLatestForVersionAsync(name, version, CancellationToken.None);
        if (record != null)
        {
            if (_durableSnapshotPosition != record.LastSortableUniqueId) _restoreFailures = 0;
            _durableSnapshotPosition = record.LastSortableUniqueId;
            if (BehindSnapshot(_failedMinimum))
            {
                _needDurableRebuild = true;
                await StartExternalRebuildAsync();
                return;
            }
            try
            {
                await using var stream = await _multiProjectionStateStore!.OpenStateDataReadStreamAsync(record, CancellationToken.None);
                if (stream.CanSeek) stream.Position = 0;
                if (!await candidate.RestoreSnapshotFromStreamAsync(stream, CancellationToken.None))
                    throw new InvalidOperationException("External checkpoint restore was declined.");
            }
            catch (Exception ex)
            {
                if (++_restoreFailures < MaxConsecutiveRestoreFailures) throw;
                _logger.LogWarning(ex, "Retiring unrestorable checkpoint for {ProjectorName}", name);
                _needDurableRebuild = true;
                await StartExternalRebuildAsync();
                return;
            }
        }

        if (slot is { IsActive: true }) _checkpointMutation!.AdoptActive(slot);
        ResetHostProgress();
        _host = candidate;
        _firstQueryGate.AllowSnapshotReads();
        _hostIsPristine = record is null;
        _eventsProcessed = record?.EventsProcessed ?? 0;
        _restoredEventsProcessed = _eventsProcessed;
        _lastPersistedSafeWindowThreshold = record?.SafeWindowThreshold;
        _durableSnapshotPosition = record?.LastSortableUniqueId;
        _catchUpStartPositions.Restore(string.IsNullOrEmpty(_durableSnapshotPosition)
            ? null : new SortableUniqueId(_durableSnapshotPosition));
        MarkProjectionStatusDirty(_durableSnapshotPosition, _durableSnapshotPosition);
        VerifyPinnedProjectionStatusWriterIdentityAfterHostRecreation();
    }

    // This stream turn can wait on the apply gate while catch-up awaits a slow provider.
    // Queries without AlwaysInterleave then wait behind the stream turn.
    private async Task DeliverStreamAsync(IEnumerable<SerializableEvent> events)
    {
        var blockedOnArrival = ReloadBlocked;
        using var lease = await EnterApplyAsync();
        if (!await HandleExternalDeliveryAsync(events, blockedOnArrival)) await BufferStreamEventsAsync(events);
    }
}
