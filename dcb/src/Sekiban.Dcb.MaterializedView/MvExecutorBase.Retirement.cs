using Microsoft.Extensions.Logging;
using System.Data.Common;

namespace Sekiban.Dcb.MaterializedView;

public abstract partial class MvExecutorBase<TConnection> : IMvRetirementExecutor where TConnection : DbConnection
{
    internal virtual bool SupportsVersionRetirement => false;

    MvDbType IMvRetirementExecutor.Provider => DatabaseType;

    internal virtual bool IsCommitRejected(Exception exception) => false;

    bool IMvRetirementExecutor.SupportsRetirement => SupportsVersionRetirement && _registryStore.SupportsApplyLocking;

    async Task<MvRetirementResult> IMvRetirementExecutor.RetireAsync(
        MvTransitionIdentity identity, int expectedActiveVersion, CancellationToken ct)
    {
        var committing = false;
        var acknowledged = false;
        try
        {
            await using var connection = await OpenLifecycleConnectionAsync(ct).ConfigureAwait(false);
            await using var session = DatabaseType == MvDbType.MySql
                ? await AcquireSessionLockAsync(connection, ct).ConfigureAwait(false) : null;
            MvLifecycleTestHooks.AttemptingSqliteWrite(DatabaseType);
            await using var tx = await connection.BeginTransactionAsync(MvLifecycleSql.Isolation(DatabaseType), ct)
                .ConfigureAwait(false);
            await using var transactionLock = DatabaseType == MvDbType.MySql
                ? null : await AcquireInitializationLockAsync(connection, tx, ct).ConfigureAwait(false);
            using var owner = MvLifecycleSql.EnterSession(DatabaseType, tx);
            var outcome = await MvLifecycleSql.RetireAsync(tx, DatabaseType, identity, expectedActiveVersion, ct)
                .ConfigureAwait(false);
            if (outcome == MvRetirementOutcome.Retired)
            {
                MvLifecycleTestHooks.RetirementCommit.Value?.Invoke(false);
                ct.ThrowIfCancellationRequested();
                committing = true;
                // Only classify errors from COMMIT itself. A lost acknowledgment
                // after it returned cannot establish a rollback.
                try
                {
                    await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsCommitRejected(ex))
                {
                    committing = false;
                    throw;
                }
                MvLifecycleTestHooks.RetirementCommit.Value?.Invoke(true);
                acknowledged = true;
            }
            return MvRetirementResult.From(outcome);
        }
        catch (Exception ex)
        {
            // A cleanup failure after acknowledgment cannot undo a committed tombstone.
            if (acknowledged) return MvRetirementResult.From(MvRetirementOutcome.Retired);
            if (committing)
            {
                _logger.LogDebug(ex, "Materialized view retirement commit outcome unknown.");
                _logger.LogWarning("Materialized view retirement commit outcome unknown ({ExceptionType}).", ex.GetType().Name);
            }
            else
            {
                _logger.LogDebug(ex, "Materialized view retirement aborted before commit.");
                _logger.LogWarning("Materialized view retirement aborted before commit ({ExceptionType}).", ex.GetType().Name);
            }
            return MvRetirementResult.From(committing ? MvRetirementOutcome.CommitUnknown : MvRetirementOutcome.Aborted);
        }
    }
}
