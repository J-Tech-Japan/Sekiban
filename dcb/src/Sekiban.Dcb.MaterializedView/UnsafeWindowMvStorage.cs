using System.Data;
using System.Data.Common;

namespace Sekiban.Dcb.MaterializedView;

internal enum WindowDialect { Postgres, MySql, SqlServer, Sqlite }
internal enum WindowFailure { Fatal, Retry, Busy }

internal sealed record WindowTables(
    string Prefix,
    WindowDialect Dialect, Func<DbException, WindowFailure> Classify)
{
    internal string Safe { get; } = Prefix + "_safe";
    internal string Pending { get; } = Prefix + "_unsafe";
    internal string Tombstone { get; } = Prefix + "_tombstone";
    internal string Checkpoint { get; } = Prefix + "_checkpoint";
    internal string Current { get; } = Prefix + "_current";
    internal string Live { get; } = Prefix + "_current_live";

    internal static WindowTables Resolve(string viewName, int version, WindowDialect dialect,
        Func<DbException, WindowFailure> classify)
    {
        // Preserve the legacy physical names, including the eight-digit hash.
        const int budget = 63 - 13; // longest suffix is _current_live
        var name = MvPhysicalName.SanitizeSegment(viewName);
        var suffix = $"_v{version}";
        var prefix = $"sekiban_uwmv_{name}{suffix}";
        if (prefix.Length > budget)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes(name)))[..8].ToLowerInvariant();
            var length = budget - "sekiban_uwmv__".Length - hash.Length - suffix.Length;
            prefix = $"sekiban_uwmv_{name[..length]}_{hash}{suffix}";
        }

        var result = new WindowTables(prefix, dialect, classify);
        foreach (var identifier in new[] { result.Safe, result.Pending, result.Tombstone, result.Checkpoint, result.Current, result.Live })
            MvPhysicalName.ValidateIdentifier(identifier);
        return result;
    }

    internal bool Server => Dialect == WindowDialect.SqlServer;
    internal bool MySql => Dialect == WindowDialect.MySql;
    internal bool Postgres => Dialect == WindowDialect.Postgres;
    internal string Now => Dialect switch
    {
        WindowDialect.Postgres => "clock_timestamp()",
        WindowDialect.MySql => "CURRENT_TIMESTAMP(6)",
        WindowDialect.SqlServer => "SYSUTCDATETIME()",
        _ => "CURRENT_TIMESTAMP"
    };

    internal string Resume => $"SELECT _last_sortable_unique_id FROM {Checkpoint} WHERE _id = 1";
    internal string PromotionCeiling => MySql ? Resume + " FOR SHARE" : Resume;
    internal string Advance => $"""
        UPDATE {Checkpoint} SET _last_sortable_unique_id = @pos, _updated_at = {Now}
        WHERE _id = 1 AND COALESCE(_last_sortable_unique_id, '') < @pos
        """;

    private string Create(string table, string columns) => Server
        ? $"IF OBJECT_ID(N'{table}', N'U') IS NULL CREATE TABLE {table} ({columns})"
        : $"CREATE TABLE IF NOT EXISTS {table} ({columns})";

    internal async Task InitializeAsync(DbConnection connection, IReadOnlyList<string> statements, CancellationToken ct)
    {
        // Serialize view replacement as well as the seed. MySQL DDL implicitly
        // commits and uses CREATE OR REPLACE and an atomic duplicate-key insert.
        await using var tx = MySql ? null : await connection.BeginTransactionAsync(
            Postgres ? IsolationLevel.ReadCommitted : IsolationLevel.Unspecified, ct).ConfigureAwait(false);
        var session = new WindowSession(this, connection, tx, ct);
        if (Server)
            await session.ExecuteAsync("""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource=@k, @LockMode='Exclusive', @LockOwner='Transaction';
                IF @result < 0 THROW 50001, 'Unsafe window initialization lock failed', 1;
                """, Checkpoint).ConfigureAwait(false);
        if (Postgres)
            await session.ExecuteAsync("SELECT pg_advisory_xact_lock(1431784791, hashtext(@k))", Checkpoint).ConfigureAwait(false);
        foreach (var statement in statements)
            await session.ExecuteAsync(statement).ConfigureAwait(false);
        await InitializeMetadataAsync(session).ConfigureAwait(false);
        if (tx is not null) await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    // Read catalog attributes only for the supported character types. The
    // character set must be explicit when the MySQL database default changed.
    private async Task<string> CharacterDefinitionAsync(WindowSession db, string table, string column)
    {
        var sql = Server
            ? $"""
                SELECT CONCAT(t.name, '(', c.max_length / CASE WHEN t.name = 'nvarchar' THEN 2 ELSE 1 END,
                              ') COLLATE ', c.collation_name)
                FROM sys.columns c JOIN sys.types t ON c.user_type_id = t.user_type_id
                WHERE c.object_id = OBJECT_ID(@k, 'U') AND c.name = '{column}'
                  AND t.name IN ('nvarchar', 'varchar') AND c.max_length > 0
                """
            : $"""
                SELECT CONCAT(DATA_TYPE, '(', CHARACTER_MAXIMUM_LENGTH, ') CHARACTER SET ',
                              CHARACTER_SET_NAME, ' COLLATE ', COLLATION_NAME)
                FROM information_schema.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @k AND COLUMN_NAME = '{column}'
                  AND DATA_TYPE = 'varchar'
                """;
        return await db.ScalarAsync(sql, table).ConfigureAwait(false) as string
            ?? throw new InvalidOperationException($"Missing or unsupported character column {table}.{column}.");
    }

    private async Task InitializeMetadataAsync(WindowSession db)
    {
        var (key, position, time) = Dialect switch
        {
            WindowDialect.SqlServer => ("NVARCHAR(450)", "NVARCHAR(64)", "DATETIMEOFFSET"),
            WindowDialect.MySql => ("VARCHAR(191)", "VARCHAR(64)", "DATETIME(6)"),
            WindowDialect.Postgres => ("TEXT", "TEXT", "TIMESTAMPTZ"),
            _ => ("TEXT", "TEXT", "TEXT")
        };
        if (Server || MySql)
        {
            key = await CharacterDefinitionAsync(db, Safe, "_projection_key").ConfigureAwait(false);
            position = await CharacterDefinitionAsync(db, Safe, "_last_sortable_unique_id").ConfigureAwait(false);
        }
        await db.ExecuteAsync(Create(Tombstone, $"""
            _projection_key {key} NOT NULL PRIMARY KEY,
            _last_sortable_unique_id {position} NOT NULL,
            _last_event_version BIGINT NOT NULL, _erased_at {time} NOT NULL
            """)).ConfigureAwait(false);
        if (Server || MySql)
        {
            foreach (var table in new[] { Pending, Tombstone })
            {
                var actual = await CharacterDefinitionAsync(db, table, "_projection_key").ConfigureAwait(false);
                if (actual != key)
                    throw new InvalidOperationException(
                        $"{table}._projection_key type or collation ({actual}) differs from {Safe} ({key}).");
            }
        }
        await db.ExecuteAsync(Create(Checkpoint, $"""
            _id INTEGER NOT NULL PRIMARY KEY, _last_sortable_unique_id {position},
            _updated_at {time} NOT NULL
            """)).ConfigureAwait(false);

        // Resolve all required columns even on empty tables before starting workers.
        await db.ExecuteAsync($"SELECT _projection_key, _last_sortable_unique_id, _last_event_version, _erased_at FROM {Tombstone} WHERE 1=0").ConfigureAwait(false);
        await db.ExecuteAsync($"SELECT _id, _last_sortable_unique_id, _updated_at FROM {Checkpoint} WHERE 1=0").ConfigureAwait(false);
        await ReadOrSeedAsync(db).ConfigureAwait(false);
    }

    internal async Task<string?> ReadOrSeedAsync(WindowSession db)
    {
        var value = await db.ScalarAsync(Resume).ConfigureAwait(false);
        if (value is not null) return value as string;

        var absent = Server
            ? $"WHERE NOT EXISTS (SELECT 1 FROM {Checkpoint} WITH (UPDLOCK, HOLDLOCK) WHERE _id = 1)"
            : "";
        var conflict = Server ? "" : MySql ? "ON DUPLICATE KEY UPDATE _id = 1" : "ON CONFLICT (_id) DO NOTHING";
        await db.ExecuteAsync($"""
            INSERT INTO {Checkpoint} (_id, _last_sortable_unique_id, _updated_at)
            SELECT 1, COALESCE((SELECT MAX(p) FROM (
                SELECT _last_sortable_unique_id AS p FROM {Safe}
                UNION ALL SELECT _last_sortable_unique_id FROM {Pending}
            ) positions), ''), {Now}
            {absent}
            {conflict}
            """).ConfigureAwait(false);
        return await db.ScalarAsync(Resume).ConfigureAwait(false) as string;
    }

    // Candidate reads are hints only. Even uncommitted SQL Server results must
    // pass the locked due and position checks before any replay or mutation.
    internal string Candidates(int limit)
    {
        var hint = Server ? " WITH (READUNCOMMITTED)" : "";
        return $"""
            SELECT {(Server ? $"TOP ({limit})" : "")} _projection_key FROM {Pending}{hint}
            WHERE _safe_due_at <= {Now} AND _last_sortable_unique_id <=
                (SELECT _last_sortable_unique_id FROM {Checkpoint}{hint} WHERE _id = 1)
            ORDER BY _safe_due_at {(Server ? "" : $"LIMIT {limit}")}
            """;
    }

    internal string Locked(string table, bool tryLock = false, bool due = false)
    {
        var hint = Server ? " WITH (UPDLOCK, HOLDLOCK, ROWLOCK)" : "";
        var suffix = Postgres || MySql ? " FOR UPDATE" : "";
        if (MySql && tryLock) suffix += " NOWAIT";
        return $"SELECT * FROM {table}{hint} WHERE _projection_key = @k" +
            (due ? $" AND _safe_due_at <= {Now}" : "") + suffix;
    }

    // The caller holds the key lock and has already checked the boundary.
    // MySQL evaluates assignments left to right, so update the position last.
    internal string EraseSql
    {
        get
        {
            var insert = $"""
                INSERT INTO {Tombstone} (_projection_key, _last_sortable_unique_id, _last_event_version, _erased_at)
                VALUES (@k, @pos, @version, {Now})
                """;
            var update = $"_last_event_version = @version, _erased_at = {Now}, _last_sortable_unique_id = @pos";
            if (Server) return $"""
                IF EXISTS (SELECT 1 FROM {Tombstone} WHERE _projection_key = @k)
                    UPDATE {Tombstone} SET {update} WHERE _projection_key = @k AND _last_sortable_unique_id < @pos
                ELSE {insert}
                """;
            if (MySql) return $"""
                {insert} ON DUPLICATE KEY UPDATE
                _last_event_version = IF(_last_sortable_unique_id < @pos, @version, _last_event_version),
                _erased_at = IF(_last_sortable_unique_id < @pos, {Now}, _erased_at),
                _last_sortable_unique_id = GREATEST(_last_sortable_unique_id, @pos)
                """;
            return $"""
                {insert} ON CONFLICT (_projection_key) DO UPDATE SET {update}
                WHERE {Tombstone}._last_sortable_unique_id < @pos
                """;
        }
    }
}

internal sealed class WindowSession(WindowTables tables, DbConnection connection, IDbTransaction? tx, CancellationToken ct)
{
    private DbCommand Command(string sql, string? key, string? position = null, long? version = null)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = (DbTransaction?)tx;
        cmd.CommandText = sql;
        void Add(string name, object? value)
        {
            if (value is null) return;
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            cmd.Parameters.Add(parameter);
        }
        Add("@k", key);
        Add("@pos", position);
        Add("@version", version);
        return cmd;
    }

    internal async Task ExecuteAsync(string sql, string? key = null, string? position = null, long? version = null)
    {
        using var cmd = Command(sql, key, position, version);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task<object?> ScalarAsync(string sql, string? key = null)
    {
        using var cmd = Command(sql, key);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    internal async Task<List<string>> CandidatesAsync(int limit)
    {
        using var cmd = Command(tables.Candidates(limit), null);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var keys = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) keys.Add(reader.GetString(0));
        return keys;
    }

    internal async Task<Dictionary<string, object>?> ReadAsync(string table, string key, bool tryLock = false, bool due = false)
    {
        using var cmd = Command(tables.Locked(table, tryLock, due), key);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++) row.Add(reader.GetName(i), reader.IsDBNull(i) ? null! : reader.GetValue(i));
        return row;
    }

    internal sealed record State(Dictionary<string, object>? Pending, Dictionary<string, object>? Safe,
        Dictionary<string, object>? Tombstone);

    internal async Task<State?> LockAsync(string key, bool promote)
    {
        Dictionary<string, object>? tombstone = null;
        if (tables.Postgres)
        {
            // Two-int namespace "UWMV", disjoint from bigint initialization locks.
            var function = promote ? "pg_try_advisory_xact_lock" : "pg_advisory_xact_lock";
            if (await ScalarAsync($"SELECT {function}(1431784790, hashtext(@k))", key).ConfigureAwait(false) is false)
                return null;
        }
        else
        {
            int? timeout = null;
            Exception? failure = null;
            try
            {
                if (promote && tables.Server)
                {
                    timeout = Convert.ToInt32(await ScalarAsync("SELECT @@LOCK_TIMEOUT").ConfigureAwait(false));
                    await ExecuteAsync("SET LOCK_TIMEOUT 0").ConfigureAwait(false);
                }
                tombstone = await ReadAsync(tables.Tombstone, key, promote).ConfigureAwait(false);
            }
            catch (DbException ex) when (promote && tables.Classify(ex) == WindowFailure.Busy)
            {
                return null;
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }
            finally
            {
                if (timeout.HasValue && connection.State == ConnectionState.Open)
                {
                    try
                    {
                        using var restore = Command($"SET LOCK_TIMEOUT {timeout.Value}", null);
                        await restore.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception restoreError) when (failure is not null)
                    {
                        failure.Data["LockTimeoutRestoreError"] = restoreError;
                    }
                }
            }
        }

        // InnoDB gap locks are compatible when the tombstone is absent.
        // The pending row can therefore be the first conflicting record lock.
        Dictionary<string, object>? pending;
        try
        {
            pending = await ReadAsync(tables.Pending, key, tryLock: promote, due: promote).ConfigureAwait(false);
        }
        catch (DbException ex) when (promote && tables.MySql && tables.Classify(ex) == WindowFailure.Busy)
        {
            return null;
        }
        if (promote && pending is null) return null;
        var safe = promote || pending is null ? await ReadAsync(tables.Safe, key).ConfigureAwait(false) : null;
        if (tables.Postgres) tombstone = await ReadAsync(tables.Tombstone, key).ConfigureAwait(false);
        return new State(pending, safe, tombstone);
    }

    internal Task DeleteAsync(string table, string key) =>
        ExecuteAsync($"DELETE FROM {table} WHERE _projection_key = @k", key);
}
