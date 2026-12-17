using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Storage;

namespace Sekiban.Dcb.MaterializedView.SqlServer;

// ============================================================================
// Unsafe Window Materialized View — SQL Server runtime (issue #1035).
//
// Mirrors the Postgres runtime shape (UnsafeWindowMvPostgresRuntime.cs) but
// uses SQL Server SQL dialect:
//   - NVARCHAR(MAX) for TEXT, NVARCHAR(450) for PRIMARY KEY columns so
//     the index stays within SQL Server's 900-byte key limit.
//   - BIT for BOOLEAN.
//   - DATETIMEOFFSET for TIMESTAMPTZ, SYSUTCDATETIME() for NOW().
//   - UNIQUEIDENTIFIER for UUID.
//   - UPDATE … WITH (UPDLOCK, HOLDLOCK) + conditional INSERT in place of
//     ON CONFLICT (same upsert pattern as the classic SQL Server MV
//     registry; avoids MERGE's concurrency pitfalls).
// ============================================================================

public sealed class UnsafeWindowMvSqlServerSchemaResolver
{
    // SQL Server object names allow up to 128 Unicode chars, but we stay within
    // 63 bytes to keep identifiers portable with Postgres and MySQL. The 13-byte
    // "_current_live" suffix still needs to fit within the bound.
    private const int MaxSharedPrefixLength = 63 - 13;

    public UnsafeWindowMvSqlServerSchemaResolver(string viewName, int viewVersion, UnsafeWindowMvSchema schema)
    {
        if (string.IsNullOrWhiteSpace(viewName))
        {
            throw new ArgumentException("View name must be non-empty.", nameof(viewName));
        }
        if (viewVersion <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(viewVersion), "View version must be positive.");
        }
        if (schema.Columns.Count == 0)
        {
            throw new ArgumentException("Unsafe window MV schema must declare at least one business column.", nameof(schema));
        }

        var reserved = new HashSet<string>(UnsafeWindowMvReservedColumns.AllReservedNames, StringComparer.OrdinalIgnoreCase);
        foreach (var column in schema.Columns)
        {
            if (reserved.Contains(column.Name))
            {
                throw new InvalidOperationException(
                    $"Unsafe window MV '{viewName}' declares a business column '{column.Name}' that clashes with a framework-managed metadata column. Rename the business column.");
            }

            MvPhysicalName.ValidateIdentifier(column.Name);
            ValidateSqlType(column.Name, column.SqlType);
        }

        var sanitized = MvPhysicalName.SanitizeSegment(viewName);
        var rawPrefix = $"sekiban_uwmv_{sanitized}_v{viewVersion}";
        var prefix = rawPrefix.Length <= MaxSharedPrefixLength
            ? rawPrefix
            : BuildBoundedPrefix(sanitized, viewVersion);

        SafeTable = $"{prefix}_safe";
        UnsafeTable = $"{prefix}_unsafe";
        Tables = new WindowTables(SafeTable, UnsafeTable, $"{prefix}_tombstone", $"{prefix}_checkpoint", WindowDialect.SqlServer, Classify);
        CurrentView = $"{prefix}_current";
        CurrentLiveView = $"{prefix}_current_live";

        foreach (var identifier in new[] { SafeTable, UnsafeTable, CurrentView, CurrentLiveView, Tables.Tombstone, Tables.Checkpoint })
        {
            MvPhysicalName.ValidateIdentifier(identifier);
        }

        Schema = schema;
        ViewName = viewName;
        ViewVersion = viewVersion;
    }

    public string ViewName { get; }
    public int ViewVersion { get; }
    internal WindowTables Tables { get; }

    private static WindowFailure Classify(System.Data.Common.DbException error) => error switch
    {
        SqlException { Number: 1222 } => WindowFailure.Busy,
        SqlException { Number: 1205 or 3960 or 41302 or 41305 or 41325 } => WindowFailure.Retry,
        { SqlState: "40001" } => WindowFailure.Retry,
        _ => WindowFailure.Fatal
    };

    public string SafeTable { get; }
    public string UnsafeTable { get; }
    public string CurrentView { get; }
    public string CurrentLiveView { get; }
    public UnsafeWindowMvSchema Schema { get; }

    private static string BuildBoundedPrefix(string sanitized, int viewVersion)
    {
        var versionSuffix = $"_v{viewVersion}";
        var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(sanitized)))
            .Substring(0, 8)
            .ToLowerInvariant();

        var headroom = MaxSharedPrefixLength - ("sekiban_uwmv__".Length + hash.Length + versionSuffix.Length);
        if (headroom < 1)
        {
            headroom = 1;
        }
        var head = sanitized.Substring(0, Math.Min(headroom, sanitized.Length));
        return $"sekiban_uwmv_{head}_{hash}{versionSuffix}";
    }

    private static void ValidateSqlType(string columnName, string sqlType)
    {
        if (string.IsNullOrWhiteSpace(sqlType))
        {
            throw new ArgumentException($"Business column '{columnName}' has an empty SQL type.");
        }
        foreach (var ch in sqlType)
        {
            if (ch == ';' || ch == '\r' || ch == '\n')
            {
                throw new ArgumentException(
                    $"Business column '{columnName}' declares a SQL type containing illegal characters (semicolon / newline). Type: '{sqlType}'.");
            }
        }
        if (sqlType.Contains("--", StringComparison.Ordinal) || sqlType.Contains("/*", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Business column '{columnName}' declares a SQL type containing SQL comment markers. Type: '{sqlType}'.");
        }
    }
}

internal static class UnsafeWindowMvSqlServerTypes
{
    // Portable Postgres-style keywords a projector can use in SqlType are
    // translated to their SQL Server equivalents when emitting DDL so the
    // same projector definition works on every supported provider.
    private static readonly IReadOnlyDictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["TEXT"] = "NVARCHAR(MAX)",
        ["BOOLEAN"] = "BIT",
        ["BOOL"] = "BIT",
        ["UUID"] = "UNIQUEIDENTIFIER",
        ["TIMESTAMPTZ"] = "DATETIMEOFFSET",
        ["TIMESTAMP"] = "DATETIME2",
        ["BIGINT"] = "BIGINT",
        ["INT"] = "INT",
        ["INTEGER"] = "INT",
        ["DATE"] = "DATE",
        ["REAL"] = "REAL",
        ["DOUBLE"] = "FLOAT",
        ["DOUBLE PRECISION"] = "FLOAT",
        ["SMALLINT"] = "SMALLINT"
    };

    public static string Translate(string declaredType) =>
        UnsafeWindowMvLogicalTypes.Translate(declaredType, Map);

    private static readonly HashSet<string> BinaryTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "VARBINARY", "BINARY", "IMAGE"
    };

    private static readonly HashSet<string> TemporalTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATE", "DATETIME", "SMALLDATETIME", "DATETIME2", "DATETIMEOFFSET", "TIME"
    };

    public static void AddBusinessValue(DynamicParameters parameters, UnsafeWindowMvColumn column, object? value)
    {
        // An untyped null is sent by SqlClient as NVARCHAR, which SQL Server
        // cannot implicitly convert to the binary family (error 257). Bind a
        // null value for a binary column as a typed binary null instead.
        if (value is null && IsTypeIn(column.SqlType, BinaryTypeNames))
        {
            parameters.Add(column.Name, null, DbType.Binary);
            return;
        }
        // Dapper binds DateTime as DbType.DateTime (SQL Server DATETIME:
        // 1753-01-01 onwards, ~3 ms precision). For temporal columns bind
        // DATETIME2, which converts to every temporal type without loss.
        // Other columns keep the default binding (its implicit conversion,
        // e.g. to NVARCHAR, is formatted differently).
        if (value is DateTime && IsTypeIn(column.SqlType, TemporalTypeNames))
        {
            parameters.Add(column.Name, value, DbType.DateTime2);
            return;
        }
        parameters.Add(column.Name, value);
    }

    private static bool IsTypeIn(string declaredType, HashSet<string> typeNames) =>
        LeadingTypeName(Translate(declaredType)) is { } name && typeNames.Contains(name);

    // Returns the base type name of a column declaration, accepting the forms
    // T-SQL allows: bare (VARBINARY(MAX)), bracketed ([VARBINARY](MAX)),
    // double-quoted ("varbinary"), and schema-qualified (sys.[varbinary]).
    // The last identifier of a dotted name is the type name.
    internal static string? LeadingTypeName(string declaredType)
    {
        var text = declaredType.TrimStart();
        string? last = null;
        var i = 0;
        while (i < text.Length)
        {
            string part;
            if (text[i] is '[' or '"')
            {
                var close = text[i] == '[' ? ']' : '"';
                var end = text.IndexOf(close, i + 1);
                if (end < 0)
                {
                    return null;
                }
                part = text[(i + 1)..end];
                i = end + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }
                if (i == start)
                {
                    break;
                }
                part = text[start..i];
            }

            last = part.Trim();
            if (i < text.Length && text[i] == '.')
            {
                i++;
                continue;
            }
            break;
        }
        return string.IsNullOrEmpty(last) ? null : last;
    }
}

internal static class UnsafeWindowMvSqlServerDdl
{
    public static IReadOnlyList<string> BuildInitializeStatements(UnsafeWindowMvSqlServerSchemaResolver resolver)
    {
        var businessDdl = string.Join(
            ",\n    ",
            resolver.Schema.Columns.Select(c => $"{c.Name} {UnsafeWindowMvSqlServerTypes.Translate(c.SqlType)}"));

        var safeTable = $"""
            IF OBJECT_ID(N'{resolver.SafeTable}', N'U') IS NULL
            BEGIN
                CREATE TABLE {resolver.SafeTable} (
                    {UnsafeWindowMvReservedColumns.ProjectionKey} NVARCHAR(450) NOT NULL PRIMARY KEY,
                    {businessDdl},
                    {UnsafeWindowMvReservedColumns.IsDeleted} BIT NOT NULL CONSTRAINT DF_{resolver.SafeTable}_is_deleted DEFAULT 0,
                    {UnsafeWindowMvReservedColumns.LastSortableUniqueId} NVARCHAR(64) NOT NULL,
                    {UnsafeWindowMvReservedColumns.LastEventVersion} BIGINT NOT NULL CONSTRAINT DF_{resolver.SafeTable}_last_event_version DEFAULT 0,
                    {UnsafeWindowMvReservedColumns.LastAppliedAt} DATETIMEOFFSET NOT NULL CONSTRAINT DF_{resolver.SafeTable}_last_applied_at DEFAULT SYSUTCDATETIME(),
                    {UnsafeWindowMvReservedColumns.SafeConfirmedAt} DATETIMEOFFSET NOT NULL CONSTRAINT DF_{resolver.SafeTable}_safe_confirmed_at DEFAULT SYSUTCDATETIME()
                );
            END;
            """;

        var unsafeTable = $"""
            IF OBJECT_ID(N'{resolver.UnsafeTable}', N'U') IS NULL
            BEGIN
                CREATE TABLE {resolver.UnsafeTable} (
                    {UnsafeWindowMvReservedColumns.ProjectionKey} NVARCHAR(450) NOT NULL PRIMARY KEY,
                    {businessDdl},
                    {UnsafeWindowMvReservedColumns.IsDeleted} BIT NOT NULL CONSTRAINT DF_{resolver.UnsafeTable}_is_deleted DEFAULT 0,
                    {UnsafeWindowMvReservedColumns.LastSortableUniqueId} NVARCHAR(64) NOT NULL,
                    {UnsafeWindowMvReservedColumns.LastEventVersion} BIGINT NOT NULL CONSTRAINT DF_{resolver.UnsafeTable}_last_event_version DEFAULT 0,
                    {UnsafeWindowMvReservedColumns.LastAppliedAt} DATETIMEOFFSET NOT NULL CONSTRAINT DF_{resolver.UnsafeTable}_last_applied_at DEFAULT SYSUTCDATETIME(),
                    {UnsafeWindowMvReservedColumns.UnsafeSince} DATETIMEOFFSET NOT NULL CONSTRAINT DF_{resolver.UnsafeTable}_unsafe_since DEFAULT SYSUTCDATETIME(),
                    {UnsafeWindowMvReservedColumns.SafeDueAt} DATETIMEOFFSET NOT NULL CONSTRAINT DF_{resolver.UnsafeTable}_safe_due_at DEFAULT SYSUTCDATETIME(),
                    {UnsafeWindowMvReservedColumns.NeedsRebuild} BIT NOT NULL CONSTRAINT DF_{resolver.UnsafeTable}_needs_rebuild DEFAULT 0
                );
            END;
            """;

        var indexName = $"idx_{resolver.UnsafeTable}_safe_due_at";
        var unsafeDueIdx = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{indexName}' AND object_id = OBJECT_ID(N'{resolver.UnsafeTable}'))
            BEGIN
                CREATE INDEX {indexName} ON {resolver.UnsafeTable} ({UnsafeWindowMvReservedColumns.SafeDueAt});
            END;
            """;

        var dropCurrentView = $"IF OBJECT_ID(N'{resolver.CurrentView}', N'V') IS NOT NULL DROP VIEW {resolver.CurrentView};";
        var createCurrentView = $"""
            EXEC(N'CREATE VIEW {resolver.CurrentView} AS
            SELECT
                u.{UnsafeWindowMvReservedColumns.ProjectionKey},
                {string.Join(", ", resolver.Schema.Columns.Select(c => $"u.{c.Name}"))},
                u.{UnsafeWindowMvReservedColumns.IsDeleted},
                u.{UnsafeWindowMvReservedColumns.LastSortableUniqueId},
                u.{UnsafeWindowMvReservedColumns.LastEventVersion},
                u.{UnsafeWindowMvReservedColumns.LastAppliedAt}
            FROM {resolver.UnsafeTable} u
            UNION ALL
            SELECT
                s.{UnsafeWindowMvReservedColumns.ProjectionKey},
                {string.Join(", ", resolver.Schema.Columns.Select(c => $"s.{c.Name}"))},
                s.{UnsafeWindowMvReservedColumns.IsDeleted},
                s.{UnsafeWindowMvReservedColumns.LastSortableUniqueId},
                s.{UnsafeWindowMvReservedColumns.LastEventVersion},
                s.{UnsafeWindowMvReservedColumns.LastAppliedAt}
            FROM {resolver.SafeTable} s
            WHERE NOT EXISTS (
                SELECT 1 FROM {resolver.UnsafeTable} u2
                WHERE u2.{UnsafeWindowMvReservedColumns.ProjectionKey} = s.{UnsafeWindowMvReservedColumns.ProjectionKey}
            );');
            """;

        var dropCurrentLiveView = $"IF OBJECT_ID(N'{resolver.CurrentLiveView}', N'V') IS NOT NULL DROP VIEW {resolver.CurrentLiveView};";
        var createCurrentLiveView = $"""
            EXEC(N'CREATE VIEW {resolver.CurrentLiveView} AS
            SELECT * FROM {resolver.CurrentView} WHERE {UnsafeWindowMvReservedColumns.IsDeleted} = 0;');
            """;

        return
        [
            safeTable,
            unsafeTable,
            unsafeDueIdx,
            dropCurrentView,
            createCurrentView,
            dropCurrentLiveView,
            createCurrentLiveView
        ];
    }
}

internal static class UnsafeWindowMvSqlServerValidator
{
    public static async Task ValidateAsync(
        UnsafeWindowMvSqlServerSchemaResolver resolver,
        SqlConnection connection,
        CancellationToken ct)
    {
        foreach (var table in new[] { resolver.SafeTable, resolver.UnsafeTable })
        {
            var columns = (await connection.QueryAsync<(string column_name, string data_type)>(
                new CommandDefinition(
                    """
                    SELECT column_name, data_type
                    FROM information_schema.columns
                    WHERE table_schema = SCHEMA_NAME()
                      AND table_name = @Table
                    """,
                    new { Table = table },
                    cancellationToken: ct))).ToList();

            if (columns.Count == 0)
            {
                throw new InvalidOperationException($"Unsafe window MV table '{table}' was not created by initialization.");
            }

            var columnSet = new HashSet<string>(columns.Select(c => c.column_name), StringComparer.OrdinalIgnoreCase);

            foreach (var required in UnsafeWindowMvReservedColumns.CommonMetadata)
            {
                if (!columnSet.Contains(required))
                {
                    throw new InvalidOperationException($"Unsafe window MV table '{table}' is missing required metadata column '{required}'.");
                }
            }

            var tableSpecific = table == resolver.SafeTable
                ? UnsafeWindowMvReservedColumns.SafeOnlyMetadata
                : UnsafeWindowMvReservedColumns.UnsafeOnlyMetadata;
            foreach (var required in tableSpecific)
            {
                if (!columnSet.Contains(required))
                {
                    throw new InvalidOperationException($"Unsafe window MV table '{table}' is missing required metadata column '{required}'.");
                }
            }

            foreach (var business in resolver.Schema.Columns)
            {
                if (!columnSet.Contains(business.Name))
                {
                    throw new InvalidOperationException(
                        $"Unsafe window MV table '{table}' is missing declared business column '{business.Name}'. Drop the table or bump the view version to reshape the schema.");
                }
            }
        }
    }
}

public sealed class UnsafeWindowMvSqlServerInitializer : IUnsafeWindowMvInitializer
{
    private readonly UnsafeWindowMvSqlServerSchemaResolver _resolver;
    private readonly string _connectionString;
    private readonly ILogger _logger;

    public UnsafeWindowMvSqlServerInitializer(UnsafeWindowMvSqlServerSchemaResolver resolver, string connectionString, ILogger logger)
    {
        _resolver = resolver;
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await _resolver.Tables.InitializeAsync(connection, UnsafeWindowMvSqlServerDdl.BuildInitializeStatements(_resolver), cancellationToken)
            .ConfigureAwait(false);
        await UnsafeWindowMvSqlServerValidator.ValidateAsync(_resolver, connection, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Unsafe window MV '{View}' v{Version} initialized on SQL Server (safe={Safe}, unsafe={Unsafe}, view={Current}, view_live={CurrentLive}).",
            _resolver.ViewName,
            _resolver.ViewVersion,
            _resolver.SafeTable,
            _resolver.UnsafeTable,
            _resolver.CurrentView,
            _resolver.CurrentLiveView);
    }
}

public sealed class UnsafeWindowMvSqlServerStreamApplier<TRow> where TRow : class, new()
{
    private readonly UnsafeWindowMvSqlServerSchemaResolver _resolver;
    private readonly IUnsafeWindowMvProjector<TRow> _projector;
    private readonly TimeSpan _safeWindow;

    public UnsafeWindowMvSqlServerStreamApplier(
        UnsafeWindowMvSqlServerSchemaResolver resolver,
        IUnsafeWindowMvProjector<TRow> projector)
    {
        _resolver = resolver;
        _projector = projector;
        _safeWindow = projector.SafeWindow;
    }

    public Task ApplyEventAsync(
        SqlConnection connection,
        IDbTransaction transaction,
        Event ev,
        CancellationToken ct) =>
        ApplyEventAsync(new(_resolver.Tables, _projector), connection, transaction, ev, null, ct);

    internal Task ApplyEventAsync(
        WindowProcessor<TRow, SqlConnection> processor,
        SqlConnection connection,
        IDbTransaction transaction,
        Event ev, IExternalValueAccessor? values,
        CancellationToken ct) =>
        processor.StreamAsync(connection, transaction, ev, values, ct, MirrorSafeIntoUnsafeForRebuildAsync, UpsertUnsafeAsync, UpsertDeletionAsync);

    private async Task MirrorSafeIntoUnsafeForRebuildAsync(
        SqlConnection connection,
        IDbTransaction transaction,
        string projectionKey,
        IDictionary<string, object> _,
        CancellationToken ct)
    {
        var businessCols = string.Join(", ", _projector.Schema.Columns.Select(c => c.Name));

        // SQL Server upsert: UPDATE (HOLDLOCK) then INSERT when no row was
        // updated. HOLDLOCK keeps the key range locked for the branch, so a
        // concurrent caller cannot race an INSERT into the same key. The safe
        // row (already locked by the caller) is copied inside the database so
        // values never round-trip through .NET types (DATE / DATETIME2 would
        // otherwise come back as DateTime and lose range or precision).
        var sql = $"""
            UPDATE {_resolver.UnsafeTable} WITH (UPDLOCK, HOLDLOCK)
            SET {UnsafeWindowMvReservedColumns.NeedsRebuild} = 1
            WHERE {UnsafeWindowMvReservedColumns.ProjectionKey} = @__projectionKey;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO {_resolver.UnsafeTable}
                    ({UnsafeWindowMvReservedColumns.ProjectionKey},
                     {businessCols},
                     {UnsafeWindowMvReservedColumns.IsDeleted},
                     {UnsafeWindowMvReservedColumns.LastSortableUniqueId},
                     {UnsafeWindowMvReservedColumns.LastEventVersion},
                     {UnsafeWindowMvReservedColumns.LastAppliedAt},
                     {UnsafeWindowMvReservedColumns.UnsafeSince},
                     {UnsafeWindowMvReservedColumns.SafeDueAt},
                     {UnsafeWindowMvReservedColumns.NeedsRebuild})
                SELECT {UnsafeWindowMvReservedColumns.ProjectionKey},
                       {businessCols},
                       {UnsafeWindowMvReservedColumns.IsDeleted},
                       {UnsafeWindowMvReservedColumns.LastSortableUniqueId},
                       {UnsafeWindowMvReservedColumns.LastEventVersion},
                       SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), 1
                FROM {_resolver.SafeTable}
                WHERE {UnsafeWindowMvReservedColumns.ProjectionKey} = @__projectionKey;
            END;
            """;

        await connection.ExecuteAsync(new CommandDefinition(
                sql,
                new { __projectionKey = projectionKey },
                transaction: transaction,
                cancellationToken: ct))
            .ConfigureAwait(false);
    }

    private async Task UpsertUnsafeAsync(
        SqlConnection connection,
        IDbTransaction transaction,
        string projectionKey,
        object row,
        bool isDeleted,
        Event ev,
        long eventVersion,
        CancellationToken ct)
    {
        var businessCols = _projector.Schema.Columns.Select(c => c.Name).ToList();
        var safeDueAt = DateTimeOffset.UtcNow.Add(_safeWindow);

        var parameters = new DynamicParameters();
        parameters.Add("__projectionKey", projectionKey);
        parameters.Add("__isDeleted", isDeleted);
        parameters.Add("__suid", ev.SortableUniqueIdValue);
        parameters.Add("__eventVersion", eventVersion);
        parameters.Add("__safeDueAt", safeDueAt);
        foreach (var column in _projector.Schema.Columns)
        {
            UnsafeWindowMvSqlServerTypes.AddBusinessValue(parameters, column, column.Getter(row));
        }

        var businessUpdates = string.Join(", ", businessCols.Select(c => $"{c} = @{c}"));
        var businessInsertCols = string.Join(", ", businessCols);
        var businessInsertValues = string.Join(", ", businessCols.Select(c => "@" + c));

        var sql = $"""
            UPDATE {_resolver.UnsafeTable} WITH (UPDLOCK, HOLDLOCK)
            SET {businessUpdates},
                {UnsafeWindowMvReservedColumns.IsDeleted} = @__isDeleted,
                {UnsafeWindowMvReservedColumns.LastSortableUniqueId} = @__suid,
                {UnsafeWindowMvReservedColumns.LastEventVersion} = @__eventVersion,
                {UnsafeWindowMvReservedColumns.LastAppliedAt} = SYSUTCDATETIME(),
                {UnsafeWindowMvReservedColumns.SafeDueAt} = @__safeDueAt
            WHERE {UnsafeWindowMvReservedColumns.ProjectionKey} = @__projectionKey;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO {_resolver.UnsafeTable}
                    ({UnsafeWindowMvReservedColumns.ProjectionKey},
                     {businessInsertCols},
                     {UnsafeWindowMvReservedColumns.IsDeleted},
                     {UnsafeWindowMvReservedColumns.LastSortableUniqueId},
                     {UnsafeWindowMvReservedColumns.LastEventVersion},
                     {UnsafeWindowMvReservedColumns.LastAppliedAt},
                     {UnsafeWindowMvReservedColumns.UnsafeSince},
                     {UnsafeWindowMvReservedColumns.SafeDueAt},
                     {UnsafeWindowMvReservedColumns.NeedsRebuild})
                VALUES (@__projectionKey, {businessInsertValues}, @__isDeleted, @__suid, @__eventVersion, SYSUTCDATETIME(), SYSUTCDATETIME(), @__safeDueAt, 0);
            END;
            """;

        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct))
            .ConfigureAwait(false);
    }

    private async Task UpsertDeletionAsync(
        SqlConnection connection,
        IDbTransaction transaction,
        string projectionKey,
        TRow? currentRow,
        IDictionary<string, object>? fallbackBusinessValues,
        Event ev,
        long eventVersion,
        CancellationToken ct)
    {
        if (currentRow is null && fallbackBusinessValues is null)
        {
            return;
        }

        var safeDueAt = DateTimeOffset.UtcNow.Add(_safeWindow);
        var businessCols = _projector.Schema.Columns.Select(c => c.Name).ToList();

        var parameters = new DynamicParameters();
        parameters.Add("__projectionKey", projectionKey);
        parameters.Add("__suid", ev.SortableUniqueIdValue);
        parameters.Add("__eventVersion", eventVersion);
        parameters.Add("__safeDueAt", safeDueAt);

        foreach (var column in _projector.Schema.Columns)
        {
            object? value;
            if (currentRow is not null)
            {
                value = column.Getter(currentRow);
            }
            else if (fallbackBusinessValues is not null && fallbackBusinessValues.TryGetValue(column.Name, out var v))
            {
                value = v;
            }
            else
            {
                value = null;
            }
            UnsafeWindowMvSqlServerTypes.AddBusinessValue(parameters, column, value);
        }

        var businessUpdates = string.Join(", ", businessCols.Select(c => $"{c} = @{c}"));
        var businessInsertCols = string.Join(", ", businessCols);
        var businessInsertValues = string.Join(", ", businessCols.Select(c => "@" + c));

        var sql = $"""
            UPDATE {_resolver.UnsafeTable} WITH (UPDLOCK, HOLDLOCK)
            SET {businessUpdates},
                {UnsafeWindowMvReservedColumns.IsDeleted} = 1,
                {UnsafeWindowMvReservedColumns.LastSortableUniqueId} = @__suid,
                {UnsafeWindowMvReservedColumns.LastEventVersion} = @__eventVersion,
                {UnsafeWindowMvReservedColumns.LastAppliedAt} = SYSUTCDATETIME(),
                {UnsafeWindowMvReservedColumns.SafeDueAt} = @__safeDueAt
            WHERE {UnsafeWindowMvReservedColumns.ProjectionKey} = @__projectionKey;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO {_resolver.UnsafeTable}
                    ({UnsafeWindowMvReservedColumns.ProjectionKey},
                     {businessInsertCols},
                     {UnsafeWindowMvReservedColumns.IsDeleted},
                     {UnsafeWindowMvReservedColumns.LastSortableUniqueId},
                     {UnsafeWindowMvReservedColumns.LastEventVersion},
                     {UnsafeWindowMvReservedColumns.LastAppliedAt},
                     {UnsafeWindowMvReservedColumns.UnsafeSince},
                     {UnsafeWindowMvReservedColumns.SafeDueAt},
                     {UnsafeWindowMvReservedColumns.NeedsRebuild})
                VALUES (@__projectionKey, {businessInsertValues}, 1, @__suid, @__eventVersion, SYSUTCDATETIME(), SYSUTCDATETIME(), @__safeDueAt, 0);
            END;
            """;

        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct))
            .ConfigureAwait(false);
    }
}

public sealed class UnsafeWindowMvSqlServerCatchUpWorker<TRow> : IUnsafeWindowMvCatchUpRunner where TRow : class, new()
{
    private readonly UnsafeWindowMvSqlServerSchemaResolver _resolver;
    private readonly IUnsafeWindowMvProjector<TRow> _projector;
    private readonly UnsafeWindowMvSqlServerStreamApplier<TRow> _applier;
    private readonly IEventStore _eventStore;
    private readonly IEventTypes _eventTypes;
    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly int _batchSize;

    private readonly IExternalValueProviderRegistry? _registry;

    public UnsafeWindowMvSqlServerCatchUpWorker(UnsafeWindowMvSqlServerSchemaResolver resolver, IUnsafeWindowMvProjector<TRow> projector,
        IEventStore eventStore, IEventTypes eventTypes, string connectionString, ILogger logger,
        int batchSize, IExternalValueProviderRegistry? registry)
        : this(resolver, projector, eventStore, eventTypes, connectionString, logger, batchSize)
    {
        _registry = registry;
    }

    public UnsafeWindowMvSqlServerCatchUpWorker(
        UnsafeWindowMvSqlServerSchemaResolver resolver,
        IUnsafeWindowMvProjector<TRow> projector,
        IEventStore eventStore,
        IEventTypes eventTypes,
        string connectionString,
        ILogger logger,
        int batchSize = 256)
    {
        _resolver = resolver;
        _projector = projector;
        _applier = new UnsafeWindowMvSqlServerStreamApplier<TRow>(resolver, projector);
        _eventStore = eventStore;
        _eventTypes = eventTypes;
        _connectionString = connectionString;
        _logger = logger;
        _batchSize = batchSize;
    }

    public Task<int> CatchUpOnceAsync(CancellationToken cancellationToken) =>
        new WindowProcessor<TRow, SqlConnection>(_resolver.Tables, _projector, _registry)
            .CatchUpAsync(() => new SqlConnection(_connectionString), _eventStore, _eventTypes,
                _batchSize, _logger, cancellationToken, _applier.ApplyEventAsync);
}

public sealed class UnsafeWindowMvSqlServerPromoter<TRow> : IUnsafeWindowMvPromoter where TRow : class, new()
{
    private readonly UnsafeWindowMvSqlServerSchemaResolver _resolver;
    private readonly IUnsafeWindowMvProjector<TRow> _projector;
    private readonly IEventStore _eventStore;
    private readonly IEventTypes _eventTypes;
    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly int _batchSize;

    private readonly IExternalValueProviderRegistry? _registry;

    public UnsafeWindowMvSqlServerPromoter(UnsafeWindowMvSqlServerSchemaResolver resolver, IUnsafeWindowMvProjector<TRow> projector,
        IEventStore eventStore, IEventTypes eventTypes, string connectionString, ILogger logger,
        int batchSize, IExternalValueProviderRegistry? registry)
        : this(resolver, projector, eventStore, eventTypes, connectionString, logger, batchSize)
    {
        _registry = registry;
    }

    public UnsafeWindowMvSqlServerPromoter(
        UnsafeWindowMvSqlServerSchemaResolver resolver,
        IUnsafeWindowMvProjector<TRow> projector,
        IEventStore eventStore,
        IEventTypes eventTypes,
        string connectionString,
        ILogger logger,
        int batchSize = 32)
    {
        _resolver = resolver;
        _projector = projector;
        _eventStore = eventStore;
        _eventTypes = eventTypes;
        _connectionString = connectionString;
        _logger = logger;
        _batchSize = batchSize;
    }

    public Task<int> PromoteOnceAsync(CancellationToken cancellationToken) =>
        new WindowProcessor<TRow, SqlConnection>(_resolver.Tables, _projector, _registry)
            .PromoteAsync(() => new SqlConnection(_connectionString), _eventStore, _eventTypes,
                _batchSize, _logger, cancellationToken, UpsertSafeAsync);

    private async Task UpsertSafeAsync(
        SqlConnection connection,
        IDbTransaction transaction,
        string projectionKey,
        TRow? row,
        bool isDeleted,
        string sortableUniqueId,
        long eventVersion,
        CancellationToken ct)
    {
        var businessCols = _projector.Schema.Columns.Select(c => c.Name).ToList();

        var parameters = new DynamicParameters();
        parameters.Add("__projectionKey", projectionKey);
        parameters.Add("__isDeleted", isDeleted);
        parameters.Add("__suid", sortableUniqueId);
        parameters.Add("__eventVersion", eventVersion);

        foreach (var column in _projector.Schema.Columns)
        {
            UnsafeWindowMvSqlServerTypes.AddBusinessValue(parameters, column, row is null ? null : column.Getter(row));
        }

        var businessUpdates = string.Join(", ", businessCols.Select(c => $"{c} = @{c}"));
        var businessInsertCols = string.Join(", ", businessCols);
        var businessInsertValues = string.Join(", ", businessCols.Select(c => "@" + c));

        var sql = $"""
            UPDATE {_resolver.SafeTable} WITH (UPDLOCK, HOLDLOCK)
            SET {businessUpdates},
                {UnsafeWindowMvReservedColumns.IsDeleted} = @__isDeleted,
                {UnsafeWindowMvReservedColumns.LastSortableUniqueId} = @__suid,
                {UnsafeWindowMvReservedColumns.LastEventVersion} = @__eventVersion,
                {UnsafeWindowMvReservedColumns.LastAppliedAt} = SYSUTCDATETIME(),
                {UnsafeWindowMvReservedColumns.SafeConfirmedAt} = SYSUTCDATETIME()
            WHERE {UnsafeWindowMvReservedColumns.ProjectionKey} = @__projectionKey;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO {_resolver.SafeTable}
                    ({UnsafeWindowMvReservedColumns.ProjectionKey},
                     {businessInsertCols},
                     {UnsafeWindowMvReservedColumns.IsDeleted},
                     {UnsafeWindowMvReservedColumns.LastSortableUniqueId},
                     {UnsafeWindowMvReservedColumns.LastEventVersion},
                     {UnsafeWindowMvReservedColumns.LastAppliedAt},
                     {UnsafeWindowMvReservedColumns.SafeConfirmedAt})
                VALUES (@__projectionKey, {businessInsertValues}, @__isDeleted, @__suid, @__eventVersion, SYSUTCDATETIME(), SYSUTCDATETIME());
            END;
            """;

        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct))
            .ConfigureAwait(false);
    }
}
