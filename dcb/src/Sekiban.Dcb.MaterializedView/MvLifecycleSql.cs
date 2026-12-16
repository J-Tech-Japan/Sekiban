using System.Data;
using System.Data.Common;

namespace Sekiban.Dcb.MaterializedView;

/// <summary>Shared current reads. The caller owns the initialization lock or already holds the registry locks.</summary>
internal static class MvLifecycleSql
{
    private const string View = "service_id = @ServiceId AND view_name = @ViewName";
    private const string Version = View + " AND view_version = @ViewVersion";

    internal static IsolationLevel Isolation(MvDbType? db) => db switch
    {
        MvDbType.Sqlite => IsolationLevel.Serializable, // Microsoft.Data.Sqlite starts IMMEDIATE by default.
        null => IsolationLevel.Unspecified,
        _ => IsolationLevel.ReadCommitted
    };

    private static string LockRead(MvDbType db, string columns, string table, string predicate)
    {
        var hint = db == MvDbType.SqlServer ? " WITH (UPDLOCK, HOLDLOCK)" : "";
        var suffix = db is MvDbType.Postgres or MvDbType.MySql ? " FOR UPDATE" : "";
        return $"SELECT {columns} FROM {table}{hint} WHERE {predicate}{suffix};";
    }

    private static Dictionary<string, object?> Parameters(MvTransitionIdentity id) => new()
    {
        ["ServiceId"] = id.ServiceId, ["ViewName"] = id.ViewName, ["ViewVersion"] = id.ViewVersion
    };

    private static async Task<int?> LockActiveAsync(DbTransaction tx, MvDbType db, MvTransitionIdentity id,
        CancellationToken ct)
    {
        await using var command = MvDbCommandHelper.CreateCommand(tx,
            LockRead(db, "active_version", "sekiban_mv_active", View), Parameters(id));
        var active = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return active is null or DBNull ? null : Convert.ToInt32(active);
    }

    internal static async Task<bool> IsRetiredAsync(DbTransaction tx, MvDbType db, MvTransitionIdentity id,
        CancellationToken ct, bool lockActive = false)
    {
        if (lockActive) await LockActiveAsync(tx, db, id, ct).ConfigureAwait(false);
        await using var command = MvDbCommandHelper.CreateCommand(tx,
            LockRead(db, "status", "sekiban_mv_registry", Version + " AND status = 'retired'"), Parameters(id));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    internal static async Task<MvRetirementOutcome> RetireAsync(DbTransaction tx, MvDbType db,
        MvTransitionIdentity id, int expectedActiveVersion, CancellationToken ct)
    {
        var parameters = Parameters(id);
        await MvLifecycleTestHooks.ObserveLock(MvDbCommandHelper.CountRowsAsync(tx,
            LockRead(db, "logical_table", "sekiban_mv_registry", View + " ORDER BY view_version, logical_table"),
            parameters, ct), MvLifecycleTestHooks.LockKind.Registry).ConfigureAwait(false);
        await MvLifecycleTestHooks.InvokeAfterRegistryLockAsync(MvLifecycleLockPoint.Retirement, ct).ConfigureAwait(false);
        var active = await LockActiveAsync(tx, db, id, ct).ConfigureAwait(false);
        if (active is null) return MvRetirementOutcome.RejectedNoActiveVersion;
        if (active != expectedActiveVersion) return MvRetirementOutcome.RejectedActiveMismatch;
        if (active == id.ViewVersion) return MvRetirementOutcome.RejectedActiveVersion;

        // A no-op update may report zero affected rows on MySQL. Check existence separately.
        if (await MvDbCommandHelper.CountRowsAsync(tx,
                LockRead(db, "logical_table", "sekiban_mv_registry", Version), parameters, ct)
                .ConfigureAwait(false) == 0)
            return MvRetirementOutcome.NotFound;

        var now = DateTime.UtcNow;
        parameters["Now"] = db == MvDbType.Sqlite ? now.ToString("O") : now;
        await MvDbCommandHelper.ExecuteNonQueryAsync(tx,
            "UPDATE sekiban_mv_registry SET status = 'retired', last_updated = @Now WHERE " + Version +
            " AND status <> 'retired'", parameters, ct).ConfigureAwait(false);
        return MvRetirementOutcome.Retired;
    }

    internal static async Task ValidateCallerAsync(DbTransaction tx, MvDbType db, CancellationToken ct)
    {
        if (db == MvDbType.MySql)
        {
            if (Owner.Value is not { Active: true } owner || !ReferenceEquals(owner.Transaction, tx) ||
                !ReferenceEquals(owner.Connection, tx.Connection))
                throw new NotSupportedException("MySQL requires a library-owned initialization lock.");
            return;
        }
        if (db == MvDbType.Sqlite)
        {
            // Upgrade even a caller's deferred transaction before inspecting the target.
            await MvDbCommandHelper.ExecuteNonQueryAsync(tx,
                "UPDATE sekiban_mv_registry SET last_updated = last_updated WHERE 1 = 0", null, ct).ConfigureAwait(false);
            return;
        }
        var sql = db == MvDbType.Postgres ? "SHOW transaction_isolation" :
            "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        await using var command = MvDbCommandHelper.CreateCommand(tx, sql, null);
        var level = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (level?.ToString() != (db == MvDbType.Postgres ? "read committed" : "2"))
            throw new InvalidOperationException("Registration and legacy activation require READ COMMITTED.");
    }

    private static readonly AsyncLocal<SessionOwner?> Owner = new();

    internal static IDisposable? EnterSession(MvDbType db, DbTransaction tx) =>
        db == MvDbType.MySql ? Owner.Value = new SessionOwner(tx, Owner.Value) : null;

    private sealed class SessionOwner(DbTransaction tx, SessionOwner? previous) : IDisposable
    {
        internal DbTransaction Transaction { get; } = tx;
        internal DbConnection? Connection { get; } = tx.Connection;
        internal bool Active { get; private set; } = true;
        public void Dispose()
        {
            Active = false;
            Owner.Value = previous;
        }
    }
}
