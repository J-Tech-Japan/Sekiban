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
    private bool ReloadBlocked => _reloadInProgress || _host is IRebuildSignalingHost { ExternalValueReloadRequired: true };
    private bool CanReadWhileReloading => ReloadBlocked && !_externalRebuild && !_needDurableRebuild &&
        !HasPendingDurableRebuildObligation();
    private CatchUpProgress? _readingRun;
    private bool _reloadInProgress;
    private bool _externalRebuild;
    private bool _needDurableRebuild;
    private string? _failedMinimum;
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

    private async Task ObserveFailedDeliveryAsync(IEnumerable<SerializableEvent> events)
    {
        foreach (var ev in events)
            if (_failedMinimum is null || string.CompareOrdinal(ev.SortableUniqueIdValue, _failedMinimum) < 0)
                _failedMinimum = ev.SortableUniqueIdValue;

        if (!_externalRebuild && BehindSnapshot(_failedMinimum))
        {
            _needDurableRebuild = true;
            await StartExternalRebuildAsync();
        }
    }

    private async Task StartExternalRebuildAsync()
    {
        var previous = _host;
        await TriggerDurableFullRebuildAsync("external value recovery");
        _needDurableRebuild = ReferenceEquals(previous, _host);
    }

    private void ScheduleReload()
    {
        if (_reloadTimer != null || _isDeactivating || HasLiveProjectionFault) return;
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
            if (!_reloadInProgress || _isDeactivating || HasLiveProjectionFault) return;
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
                    await RestoreExternalHostAsync();

                if (_needDurableRebuild || _host is IRebuildSignalingHost { ExternalValueReloadRequired: true })
                {
                    ScheduleReload();
                    return;
                }
                _reloadInProgress = false;
                _failedMinimum = null;
                _unavailable = null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Retrying external value restore for {ProjectorName}", GetProjectorName());
                ScheduleReload();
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
            if (_isDeactivating || HasLiveProjectionFault || _catchUpProgress.IsActive) return;
            _logger.LogWarning(ex, "Retrying catch-up after external value restore for {ProjectorName}", GetProjectorName());
            _reloadInProgress = true;
            ScheduleReload();
        }
    }

    private async Task RestoreExternalHostAsync()
    {
        var name = GetProjectorName();
        var candidate = _actorHostFactory.Create(name, _mergedActorOptions ?? DefaultActorOptions, _logger);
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
            _durableSnapshotPosition = record.LastSortableUniqueId;
            if (BehindSnapshot(_failedMinimum))
            {
                _needDurableRebuild = true;
                await StartExternalRebuildAsync();
                return;
            }
            await using var stream = await _multiProjectionStateStore!.OpenStateDataReadStreamAsync(record, CancellationToken.None);
            if (stream.CanSeek) stream.Position = 0;
            if (!await candidate.RestoreSnapshotFromStreamAsync(stream, CancellationToken.None))
                throw new InvalidOperationException("External checkpoint restore was declined.");
        }

        if (slot is { IsActive: true }) _checkpointMutation!.AdoptActive(slot);
        ResetHostProgress();
        _host = candidate;
        _firstQueryGate.AllowSnapshotReads();
        _hostIsPristine = record is null;
        _eventsProcessed = record?.EventsProcessed ?? 0;
        _lastPersistedSafeWindowThreshold = record?.SafeWindowThreshold;
        _durableSnapshotPosition = record?.LastSortableUniqueId;
        _catchUpStartPositions.Restore(string.IsNullOrEmpty(_durableSnapshotPosition)
            ? null : new SortableUniqueId(_durableSnapshotPosition));
        MarkProjectionStatusDirty(_durableSnapshotPosition, _durableSnapshotPosition);
        VerifyPinnedProjectionStatusWriterIdentityAfterHostRecreation();
    }

    private async Task DeliverStreamAsync(IEnumerable<SerializableEvent> events)
    {
        using var lease = await EnterApplyAsync();
        if (ReloadBlocked) await ObserveFailedDeliveryAsync(events);
        else EnqueueStreamEvents(events);
    }
}
