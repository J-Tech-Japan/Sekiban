using Sekiban.Dcb.MultiProjections;
namespace Sekiban.Dcb.Storage.Checkpoints;

// A missing CAS response is indeterminate. Only an observed absent slot proves absence.
internal enum CheckpointInvalidationResult { Indeterminate, Absent, Tombstoned }

/// <summary>
///     Outcome of a checkpoint persist: saved, or not saved with the reason. A rejected or failed CAS is an expected
///     outcome the caller branches on (it takes the not-saved branch), so it is a value rather than an exception.
/// </summary>
internal readonly record struct CheckpointPersistOutcome(Exception? Failure)
{
    public bool Saved => Failure is null;

    public static CheckpointPersistOutcome Committed => default;

    public static CheckpointPersistOutcome NotSaved(Exception failure) => new(failure);
}

/// <summary>
///     SEK-G20 SOLE checkpoint-mutation coordinator. This is the ONE production type that holds the generation-aware CAS
///     surface (<see cref="IGenerationAwareCheckpointStore" />) and the ONLY type that calls ANY mutation — the CAS
///     transitions (ConditionalUpsert / InvalidateWithTombstone / CommitRebuilt) or the legacy fallbacks
///     (UpsertFromStream / Delete) — on the external checkpoint store. The Orleans grain, the CLI
///     <c>MultiProjectionStateBuilder</c>, and the admin-delete path call the SEMANTIC methods here and never touch a raw
///     mutation interface, so a stale writer cannot re-contaminate the shared row and the no-bypass IL guard has an exact,
///     single owner. A per-activation instance owns the adopted-token + rebuilt-pending state and arms the caller's query
///     barrier through the injected callback.
/// </summary>
internal sealed class CheckpointMutationCoordinator
{
    private readonly IMultiProjectionStateStore _store;
    private readonly IGenerationAwareCheckpointStore? _cas;
    private readonly Action _armQueryBarrier;

    public CheckpointMutationCoordinator(IMultiProjectionStateStore store, Action armQueryBarrier)
    {
        _store = store;
        _cas = CheckpointCapabilityResolver.SupportsGenerationCas(store)
            ? store as IGenerationAwareCheckpointStore
            : null;
        _armQueryBarrier = armQueryBarrier;
    }

    /// <summary>Whether the underlying store advertises the generation/tombstone CAS capability.</summary>
    public bool IsCapable => _cas is not null;

    /// <summary>The exact control-plane token this activation currently CASes against (null = expected-absence create).</summary>
    public CheckpointSlot? AdoptedSlot { get; private set; }

    /// <summary>True when this activation rebuilt over a tombstone and must CommitRebuilt on the exact tombstone token.</summary>
    public bool PendingRebuiltCommit { get; private set; }

    /// <summary>Reads the control-plane slot (capable stores only). Callers gate on this BEFORE binding any payload.</summary>
    // The async boundary also turns synchronous provider throws into capturable task failures.
    public async Task<CheckpointSlot> ReadSlotAsync(string projectorName, string projectorVersion, CancellationToken ct = default) =>
        await _cas!.ReadCheckpointSlotAsync(projectorName, projectorVersion, ct);

    /// <summary>Adopts an ACTIVE slot on restore so the first persist CASes on its exact token (stale writers rejected). An absent slot clears any previous token.</summary>
    public void AdoptActive(CheckpointSlot slot)
    {
        AdoptedSlot = slot.Exists ? slot : null;
        PendingRebuiltCommit = false;
    }

    /// <summary>Adopts an observed TOMBSTONE on restore, flipping this activation into rebuilt-commit mode.</summary>
    public void AdoptTombstone(CheckpointSlot slot)
    {
        AdoptedSlot = slot;
        PendingRebuiltCommit = true;
    }

    /// <summary>
    ///     The stateful product persist (grain). On a capable store this is an EXPECTED-TOKEN CAS — a stale writer is
    ///     ConditionRejected and NEVER re-contaminates the row; a rebuilt commit is one atomic same-row CAS on the exact
    ///     tombstone token; a rejection refetches + adopts and, on a tombstone, arms the query barrier. Non-capable stores
    ///     keep the legacy unconditional upsert. Returns a not-saved outcome on a rejected/failed CAS so the caller takes the
    ///     not-saved branch. MUST run inside the caller's external-store serialisation gate.
    /// </summary>
    public async Task<CheckpointPersistOutcome> PersistAsync(
        MultiProjectionStateWriteRequest request, Stream stream, int offloadThreshold, bool sameVersion)
    {
        if (_cas is null)
        {
            // LEGACY-FALLBACK (non-capable): unconditional upsert (byte-for-byte).
            return await LegacyUpsertAsync(request, stream, offloadThreshold, CancellationToken.None);
        }

        // The adopted slot is per (projectorName, projectorVersion). A request that targets a DIFFERENT version (a version
        // rewrite) is not governed by the adopted token: read that version's current slot fresh and CAS on it (Absent =>
        // a first-ever create). The adopted-token anti-recontamination applies only to same-version persists.
        if (!sameVersion)
        {
            var freshSlot = await ReadSlotOrNullAsync(
                _cas.ReadCheckpointSlotAsync(request.ProjectorName, request.ProjectorVersion, CancellationToken.None));
            var freshExpectation = freshSlot is { IsActive: true } freshActive
                ? CheckpointExpectation.FromSlot(freshActive)
                : CheckpointExpectation.Absent;
            var freshOutcome = await _cas.ConditionalUpsertAsync(request, stream, freshExpectation, offloadThreshold, CancellationToken.None);
            if (freshOutcome.Status == CheckpointCasStatus.Committed)
            {
                return CheckpointPersistOutcome.Committed;
            }
            return CheckpointPersistOutcome.NotSaved(freshOutcome.Cause ?? new InvalidOperationException(
                $"Checkpoint CAS for version {request.ProjectorVersion} was {freshOutcome.Status}."));
        }

        // Only own-version operations adopt slots. Never refresh a missing token before writing:
        // a peer could have completed an entire rebuild since activation.
        bool MatchesKey(MultiProjectionStateRecord record) =>
            record.ProjectorName == request.ProjectorName && record.ProjectorVersion == request.ProjectorVersion;

        // A metadata-free slot is scoped by the own-version read that supplied it.
        if (AdoptedSlot?.Record is { } prior && !MatchesKey(prior)) AdoptActive(CheckpointSlot.Absent);
        var held = AdoptedSlot is { Exists: true } slot ? slot : null;
        var expectation = held is null ? CheckpointExpectation.Absent : CheckpointExpectation.FromSlot(held);
        // Rebuilt commit: this activation rebuilt over a tombstone — commit on the exact tombstone token (one atomic CAS
        // that also clears the tombstone).
        // Normal persist: CAS on the adopted Active token, or a first-ever expected-absence create.
        var outcome = held is { IsTombstoned: true }
            ? await _cas.CommitRebuiltAsync(request, stream, expectation, offloadThreshold, CancellationToken.None)
            : await _cas.ConditionalUpsertAsync(request, stream, expectation, offloadThreshold, CancellationToken.None);
        switch (outcome.Status)
        {
            case CheckpointCasStatus.Committed:
                // A post-commit refetch may already see a peer's next generation.
                AdoptedSlot = outcome.ResultingSlot is { IsActive: true, Record: { } record } result
                    && result.Generation == (held?.Generation ?? 0)
                    && MatchesKey(record) ? result : null;
                PendingRebuiltCommit = false;
                return CheckpointPersistOutcome.Committed;
            case CheckpointCasStatus.ConditionRejected:
                // A peer rebuilt first (row is now Active at the bumped generation) OR re-tombstoned. Adopt the
                // current slot; if it is Active a peer's rebuilt commit is authoritative and ours is unnecessary.
                AdoptAfterRejection(outcome.CurrentSlot);
                return CheckpointPersistOutcome.NotSaved(new InvalidOperationException(
                    "Checkpoint CAS was rejected (a peer moved the shared row); refetched — no stale write applied."));
            default:
                return CheckpointPersistOutcome.NotSaved(outcome.Cause ?? new InvalidOperationException("Checkpoint CAS failed."));
        }
    }

    /// <summary>
    ///     The capability-aware invalidation shared by the retrograde-rebuild path and the admin delete path. On a capable
    ///     store it performs a durable bump+tombstone CAS (visible to other clusters before the local rebuild); non-capable
    ///     stores verify the legacy delete result. There is NO direct DeleteAsync bypass anywhere else in a product
    ///     mutation path. MUST run inside the caller's external-store serialisation gate.
    /// </summary>
    public async Task<CheckpointInvalidationResult> InvalidateAsync(
        string projectorName, string projectorVersion, CancellationToken cancellationToken = default)
    {
        if (_cas is not null)
        {
            // The read's own failure is captured (not thrown) so that only the caller's cancellation of the wait
            // propagates as itself; a failed read is reported below after that cancellation check.
            var slotRead = await CaptureSlotReadAsync(
                    _cas.ReadCheckpointSlotAsync(projectorName, projectorVersion, cancellationToken))
                .WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (slotRead.Failure is { } readFailure)
            {
                throw new InvalidOperationException(
                    $"Failed to read the checkpoint slot for tombstone invalidation: {readFailure.Message}",
                    readFailure);
            }
            var slot = slotRead.Slot!;
            if (slot.IsActive)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var outcome = await _cas.InvalidateWithTombstoneAsync(
                    projectorName, projectorVersion, CheckpointExpectation.FromSlot(slot), cancellationToken);
                var resulting = outcome.ResultingSlot ?? outcome.CurrentSlot;
                AdoptInvalidation(resulting);
                if (outcome.Status is CheckpointCasStatus.ProviderFailure or CheckpointCasStatus.Corruption)
                {
                    throw new InvalidOperationException(
                        "Failed to durably bump+tombstone the checkpoint for a full rebuild.", outcome.Cause);
                }
                return outcome.Status == CheckpointCasStatus.InDoubt
                    ? CheckpointInvalidationResult.Indeterminate : Classify(resulting);
            }
            AdoptInvalidation(slot);
            return Classify(slot);
        }

        // Non-capable store: verify absence when the legacy delete returns false. LEGACY-FALLBACK (non-capable).
        cancellationToken.ThrowIfCancellationRequested();
        var delete = _store.DeleteAsync(projectorName, projectorVersion, cancellationToken);
        try
        {
            if (!await delete &&
                await _store.GetLatestForVersionAsync(projectorName, projectorVersion, cancellationToken) is not null)
                throw new InvalidOperationException("Checkpoint still present after delete.");
        }
        catch (Exception deleteFailure)
        {
            throw new InvalidOperationException(
                $"Failed to invalidate the external derived snapshot for a full rebuild: {deleteFailure.Message}",
                deleteFailure);
        }
        AdoptInvalidation(null);
        return CheckpointInvalidationResult.Absent;

        static CheckpointInvalidationResult Classify(CheckpointSlot? slot) => slot switch
        {
            { Exists: false } => CheckpointInvalidationResult.Absent,
            { IsTombstoned: true } => CheckpointInvalidationResult.Tombstoned,
            _ => CheckpointInvalidationResult.Indeterminate
        };
    }

    /// <summary>
    ///     Offline maintenance used only by <see cref="Sekiban.Dcb.Snapshots.SnapshotPruner" /> to retire a projector
    ///     version. Deletes the record outright on every store: a tombstone retains the payload and offload reference,
    ///     preventing the retired version's blobs from being pruned. Must only be called after every node running that
    ///     version has stopped; a restarted node would recreate the slot from absence.
    /// </summary>
    public Task<bool> DeleteRetiredVersionAsync(
        string projectorName, string projectorVersion, CancellationToken cancellationToken = default) =>
        _store.DeleteAsync(projectorName, projectorVersion, cancellationToken);

    /// <summary>
    ///     The STATELESS one-shot persist for the CLI/offline build (<c>MultiProjectionStateBuilder</c>): it reads the
    ///     current slot fresh and persists through the CAS (tombstone -> rebuilt commit; active -> exact-token CAS; absent
    ///     -> expected-absence create) so it cannot re-contaminate a shared row outside the tombstone protocol. Non-capable
    ///     stores keep the legacy unconditional upsert.
    /// </summary>
    public async Task<CheckpointPersistOutcome> PersistOnceAsync(
        MultiProjectionStateWriteRequest request, Stream stream, int offloadThreshold, CancellationToken ct)
    {
        if (_cas is null)
        {
            // LEGACY-FALLBACK (non-capable): unconditional upsert (byte-for-byte).
            return await LegacyUpsertAsync(request, stream, offloadThreshold, ct);
        }

        var slot = await ReadSlotOrNullAsync(_cas.ReadCheckpointSlotAsync(request.ProjectorName, request.ProjectorVersion, ct))
            ?? CheckpointSlot.Absent;
        var outcome = slot.IsTombstoned
            ? await _cas.CommitRebuiltAsync(request, stream, CheckpointExpectation.FromSlot(slot), offloadThreshold, ct)
            : await _cas.ConditionalUpsertAsync(
                request, stream,
                slot.IsActive ? CheckpointExpectation.FromSlot(slot) : CheckpointExpectation.Absent,
                offloadThreshold, ct);
        return outcome.Status == CheckpointCasStatus.Committed
            ? CheckpointPersistOutcome.Committed
            : CheckpointPersistOutcome.NotSaved(outcome.Cause ?? new InvalidOperationException(
                $"CLI checkpoint build CAS was {outcome.Status} for {request.ProjectorName}/{request.ProjectorVersion}."));
    }

    // LEGACY-FALLBACK (non-capable): a failed unconditional upsert is a not-saved outcome, as it always was.
    private async Task<CheckpointPersistOutcome> LegacyUpsertAsync(
        MultiProjectionStateWriteRequest request, Stream stream, int offloadThreshold, CancellationToken ct)
    {
        var upsert = _store.UpsertFromStreamAsync(request, stream, offloadThreshold, ct);
        try
        {
            await upsert;
            return CheckpointPersistOutcome.Committed;
        }
        catch (Exception ex)
        {
            return CheckpointPersistOutcome.NotSaved(ex);
        }
    }

    // A failed slot read leaves the slot unknown (null); the persist then proceeds as for an absent slot.
    private static async Task<CheckpointSlot?> ReadSlotOrNullAsync(Task<CheckpointSlot> read)
    {
        try
        {
            return await read;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<(CheckpointSlot? Slot, Exception? Failure)> CaptureSlotReadAsync(Task<CheckpointSlot> read)
    {
        try
        {
            return (await read, null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    // After a rejected CAS, adopt the freshly-observed slot. A TOMBSTONE means a peer began a retrograde rebuild: flip to
    // rebuilt-commit mode and arm the caller's query barrier so the next query replays the authoritative history from the
    // beginning (never serving the stale local state), then commits the rebuilt checkpoint on the exact tombstone token.
    private void AdoptAfterRejection(CheckpointSlot? current)
    {
        var held = AdoptedSlot;
        // Only ordinary Active writer contention can continue serving the existing host.
        if (held is { IsActive: true } && current is { IsActive: true } && current.Generation <= held.Generation)
        {
            AdoptActive(current);
            return;
        }
        AdoptInvalidation(current);
    }

    // Invalidation changes the token without replacing the live host. Even a rejected
    // invalidation or an indeterminate refetch must fence that host until replay.
    private void AdoptInvalidation(CheckpointSlot? current)
    {
        AdoptedSlot = current is { Exists: true } ? current : null;
        PendingRebuiltCommit = current is { IsTombstoned: true };
        _armQueryBarrier();
    }
}
