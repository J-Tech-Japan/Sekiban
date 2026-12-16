using System.Data;
using System.Data.Common;

namespace Sekiban.Dcb.MaterializedView;

internal static class MvRegistryIdentity
{
    internal static void Validate(MvDbType? provider, string serviceId, string viewName)
    {
        ValidateComponent(provider, serviceId, 200, nameof(serviceId));
        ValidateComponent(provider, viewName, 200, nameof(viewName));
    }

    internal static void ValidateComponent(MvDbType? provider, string value, int limit, string parameter)
    {
        if (provider is not (MvDbType.MySql or MvDbType.SqlServer)) return;

        // NVARCHAR counts UTF-16 units, MySQL VARCHAR counts characters. Padded
        // comparisons can alias a trailing space even when the value fits.
        ArgumentNullException.ThrowIfNull(value, parameter);
        if (value.EndsWith(' ') || (value.Length > limit &&
            (provider == MvDbType.SqlServer || value.EnumerateRunes().Count() > limit)))
            throw new ArgumentException($"Registry identity must fit {limit} characters without trailing spaces.", parameter);
    }
}

public abstract partial class MvForcedReverseRegistryStoreBase<TConnection> where TConnection : DbConnection
{
    internal virtual MvDbType? Provider => null;

    internal virtual Task<IAsyncDisposable?> AcquireWriteLockAsync(
        TConnection connection, DbTransaction? transaction, CancellationToken ct) =>
        Task.FromResult<IAsyncDisposable?>(null);

    internal Task RegisterGuardedAsync(MvRegistryEntry entry, IDbTransaction? caller,
        Func<DbTransaction, object, Task> execute, CancellationToken ct)
    {
        MvRegistryIdentity.ValidateComponent(Provider, entry.LogicalTable, 200, nameof(entry.LogicalTable));
        MvRegistryIdentity.ValidateComponent(Provider, entry.PhysicalTable, 256, nameof(entry.PhysicalTable));
        RejectRetired(entry.Status, nameof(entry));
        object? Timestamp(DateTimeOffset? value) =>
            Provider == MvDbType.Sqlite ? value?.UtcDateTime.ToString("O") : value;
        var parameters = new
        {
            entry.ServiceId,
            entry.ViewName,
            entry.ViewVersion,
            entry.LogicalTable,
            entry.PhysicalTable,
            Status = entry.Status.ToString().ToLowerInvariant(),
            CurrentPosition = entry.EffectiveCurrentPosition,
            TargetPosition = entry.EffectiveTargetPosition,
            CurrentCheckpointTruth = MvCheckpointTruthCodec.Encode(entry.CurrentCheckpointTruth),
            TargetCheckpointTruth = MvCheckpointTruthCodec.Encode(entry.TargetCheckpointTruth),
            entry.LastSortableUniqueId,
            entry.AppliedEventVersion,
            entry.LastAppliedSource,
            LastAppliedAt = Timestamp(entry.LastAppliedAt),
            entry.LastStreamReceivedSortableUniqueId,
            LastStreamReceivedAt = Timestamp(entry.LastStreamReceivedAt),
            entry.LastStreamAppliedSortableUniqueId,
            entry.LastCatchUpSortableUniqueId,
            LastUpdated = Timestamp(entry.LastUpdated),
            entry.Metadata
        };
        return GuardWriteAsync(new(entry.ServiceId, entry.ViewName, entry.ViewVersion), caller,
            tx => execute(tx, parameters), ct);
    }

    internal static void RejectRetired(MvStatus status, string parameter)
    {
        if (status == MvStatus.Retired)
            throw new ArgumentException("Use fenced retirement to write Retired.", parameter);
    }

    internal async Task<MvActivationResult> ActivateAsync(
        MvActivationRequest request, IDbTransaction? caller,
        Func<IDbTransaction, MvActivationRequest, CancellationToken, Task<MvActivationResult>> withSavepoint,
        Func<IDbTransaction, MvActivationRequest, CancellationToken, Task<MvActivationResult>> activate,
        CancellationToken ct)
    {
        if (ValidateActivationRequest(request) is { } failure) return failure;
        if (caller is not null) return await withSavepoint(caller, request, ct).ConfigureAwait(false);

        await using var connection = CreateForcedReverseConnection();
        await MvQueryRead.OpenOutsideAmbientAsync(connection, ct).ConfigureAwait(false);
        MvLifecycleTestHooks.AttemptingSqliteWrite(Provider);
        await using var tx = await connection.BeginTransactionAsync(MvLifecycleSql.Isolation(Provider), ct)
            .ConfigureAwait(false);
        var result = await activate(tx, request, ct).ConfigureAwait(false);
        if (result.Succeeded)
            await tx.CommitAsync(ct).ConfigureAwait(false);
        else
            await tx.RollbackAsync(ct).ConfigureAwait(false);
        return result;
    }

    private static MvActivationResult? ValidateActivationRequest(MvActivationRequest request)
    {
        if (request.ExpectedActiveGeneration < 0)
        {
            return MvActivationResult.Rejected(
                MvActivationFailureReason.ExpectedGenerationConflict,
                "The expected active generation cannot be negative.");
        }

        if (request.CandidateCount <= 0 || request.ExpectedStatus != MvStatus.Ready)
        {
            return MvActivationResult.Rejected(
                MvActivationFailureReason.UnsafeLifecycle,
                "Atomic activation accepts only a non-empty Ready candidate snapshot.");
        }

        try
        {
            var current = MvCheckpointTruthCodec.Decode(request.ExpectedCurrentCheckpointTruth);
            var target = MvCheckpointTruthCodec.Decode(request.ExpectedTargetCheckpointTruth);
            if (!current.IsKnown)
            {
                return MvActivationResult.Rejected(
                    MvActivationFailureReason.CurrentCheckpointUnknown,
                    "Atomic activation requires Known current checkpoint truth.");
            }

            if (current.Provenance is null || current.Provenance.Kind == MvCheckpointProvenanceKind.LegacyCompatibility)
            {
                return MvActivationResult.Rejected(
                    MvActivationFailureReason.MissingProvenance,
                    "Atomic activation requires non-legacy current checkpoint provenance.");
            }

            if (!target.IsKnown || target.Provenance?.Kind != MvCheckpointProvenanceKind.AuthoritativeTargetCapture)
            {
                return MvActivationResult.Rejected(
                    MvActivationFailureReason.TargetUnknown,
                    "Atomic activation requires an authoritative Known target checkpoint.");
            }

            if (!current.Satisfies(target))
            {
                return MvActivationResult.Rejected(
                    MvActivationFailureReason.BehindTarget,
                    "Atomic activation requires the current checkpoint to satisfy the target.");
            }
        }
        catch (MvCheckpointMalformedException ex)
        {
            return MvActivationResult.Rejected(MvActivationFailureReason.ProviderFailure, ex.Message);
        }

        return null;
    }

    internal async Task<object?> LockActivationAsync(
        IDbTransaction transaction, MvActivationRequest request, CancellationToken ct)
    {
        var activatedAt = Provider == MvDbType.Sqlite ? DateTime.UtcNow.ToString("O") : null;
        var tx = (DbTransaction)transaction;
        var db = Provider ?? throw new NotSupportedException();
        var id = new MvTransitionIdentity(request.ServiceId, request.ViewName, request.ViewVersion);
        var parameters = new Dictionary<string, object?> { ["ServiceId"] = id.ServiceId, ["ViewName"] = id.ViewName };
        // Ordinary activation and forced reversal lock the same rows in the same order.
        var plan = ForcedReversePlan;
        Task<int> Fence(string sql, bool returnsRows) => !returnsRows
            ? MvDbCommandHelper.ExecuteNonQueryAsync(tx, sql, parameters, ct)
            : MvDbCommandHelper.CountRowsAsync(tx, sql, parameters, ct);

        await MvLifecycleTestHooks.ObserveLock(
            Fence(plan.RegistryLockSql!, plan.RegistryLockReturnsRows), MvLifecycleTestHooks.LockKind.Registry)
            .ConfigureAwait(false);
        await MvLifecycleTestHooks.InvokeAfterRegistryLockAsync(MvLifecycleLockPoint.ActivationRegistry, ct)
            .ConfigureAwait(false);
        parameters["ViewVersion"] = id.ViewVersion;
        var count = await Fence(plan.CandidateFenceSql, plan.FenceReturnsRows).ConfigureAwait(false);
        if (await MvLifecycleSql.IsRetiredAsync(tx, db, id, ct, lockActive: true).ConfigureAwait(false)
            || count != request.CandidateCount) return null;

        const string liveCandidates = """
            SELECT COUNT(*)
            FROM sekiban_mv_registry
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND view_version = @ViewVersion
              AND status <> 'retired'
              AND status = @ExpectedStatus
            """;
        const string nativeMatch = liveCandidates + """

              AND current_checkpoint_truth = @ExpectedCurrentCheckpointTruth
              AND target_checkpoint_truth = @ExpectedTargetCheckpointTruth;
            """;
        const string postgresMatch = liveCandidates + """

              AND current_checkpoint_truth = CAST(@ExpectedCurrentCheckpointTruth AS jsonb)
              AND target_checkpoint_truth = CAST(@ExpectedTargetCheckpointTruth AS jsonb);
            """;
        parameters["ExpectedStatus"] = request.ExpectedStatus.ToString().ToLowerInvariant();
        parameters["ExpectedCurrentCheckpointTruth"] = request.ExpectedCurrentCheckpointTruth;
        parameters["ExpectedTargetCheckpointTruth"] = request.ExpectedTargetCheckpointTruth;
        await using var match = MvDbCommandHelper.CreateCommand(tx, db == MvDbType.Postgres ? postgresMatch : nativeMatch,
            parameters);
        if (Convert.ToInt32(await match.ExecuteScalarAsync(ct).ConfigureAwait(false)) != request.CandidateCount)
            return null;

        // Only expose pointer write parameters for a locked, live, matching snapshot.
        return new
        {
            request.ServiceId,
            request.ViewName,
            request.ViewVersion,
            request.ExpectedActiveVersion,
            request.ExpectedActiveGeneration,
            request.CandidateCount,
            ExpectedStatus = request.ExpectedStatus.ToString().ToLowerInvariant(),
            request.ExpectedCurrentCheckpointTruth,
            request.ExpectedTargetCheckpointTruth,
            ActivatedAt = activatedAt
        };
    }

    private async Task GuardWriteAsync(MvTransitionIdentity id, IDbTransaction? caller,
        Func<DbTransaction, Task> write, CancellationToken ct)
    {
        var db = Provider ?? throw new NotSupportedException();
        MvRegistryIdentity.Validate(db, id.ServiceId, id.ViewName);
        async Task WriteAsync(DbTransaction tx)
        {
            if (await MvLifecycleSql.IsRetiredAsync(tx, db, id, ct).ConfigureAwait(false))
                throw new MvVersionRetiredException();
            await MvLifecycleTestHooks.InvokeAfterRegistryLockAsync(MvLifecycleLockPoint.GuardedWrite, ct).ConfigureAwait(false);
            await write(tx).ConfigureAwait(false);
        }

        if (caller is not null)
        {
            if (caller is not DbTransaction supplied || supplied.Connection is not TConnection current)
                throw new InvalidOperationException("Expected a live provider transaction.");
            await MvLifecycleSql.ValidateCallerAsync(supplied, db, ct).ConfigureAwait(false);
            await using var held = db == MvDbType.MySql
                ? null : await AcquireWriteLockAsync(current, supplied, ct).ConfigureAwait(false);
            await WriteAsync(supplied).ConfigureAwait(false);
            return;
        }

        await using var connection = CreateForcedReverseConnection();
        await MvQueryRead.OpenOutsideAmbientAsync(connection, ct).ConfigureAwait(false);
        await using var session = db == MvDbType.MySql
            ? await AcquireWriteLockAsync(connection, null, ct).ConfigureAwait(false) : null;
        MvLifecycleTestHooks.AttemptingSqliteWrite(db);
        await using var transaction = await connection.BeginTransactionAsync(MvLifecycleSql.Isolation(db), ct)
            .ConfigureAwait(false);
        await using var transactionLock = db == MvDbType.MySql
            ? null : await AcquireWriteLockAsync(connection, transaction, ct).ConfigureAwait(false);
        await WriteAsync(transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
