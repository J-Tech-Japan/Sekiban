using System.Data;
using System.Data.Common;

namespace Sekiban.Dcb.MaterializedView;

public abstract partial class MvForcedReverseRegistryStoreBase<TConnection> where TConnection : DbConnection
{
    internal virtual MvDbType? Provider => null;

    internal virtual Task<IAsyncDisposable?> AcquireWriteLockAsync(
        TConnection connection, DbTransaction? transaction, CancellationToken ct) =>
        Task.FromResult<IAsyncDisposable?>(null);

    internal async Task GuardWriteAsync(MvTransitionIdentity id, IDbTransaction? caller,
        Func<DbTransaction, Task> write, CancellationToken ct)
    {
        var db = Provider ?? throw new NotSupportedException();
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
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var session = db == MvDbType.MySql
            ? await AcquireWriteLockAsync(connection, null, ct).ConfigureAwait(false) : null;
        await using var transaction = await connection.BeginTransactionAsync(MvLifecycleSql.Isolation(db), ct)
            .ConfigureAwait(false);
        await using var transactionLock = db == MvDbType.MySql
            ? null : await AcquireWriteLockAsync(connection, transaction, ct).ConfigureAwait(false);
        await WriteAsync(transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
