using System.Data;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.Storage;

namespace Sekiban.Dcb.MaterializedView.Postgres;

// ============================================================================
// Unsafe Window Materialized View — Postgres runtime (v1, issue #1028).
//
// Layout:
//   UnsafeWindowMvColumns       — reserved metadata column names.
//   UnsafeWindowMvSchemaResolver— physical table / view naming.
//   UnsafeWindowMvDdl           — CREATE TABLE / CREATE VIEW statements.
//   UnsafeWindowMvValidator     — fail-fast schema validation on startup.
//   UnsafeWindowMvInitializer   — idempotent DDL creation + validation.
//   UnsafeWindowMvStreamApplier — stream-side apply-one-event (fast/repair).
//   UnsafeWindowMvPromoter      — background promotion worker.
//   UnsafeWindowMvRowHydrator   — rebuild TRow from DB row.
// ============================================================================

internal static class UnsafeWindowMvColumns
{
    public const string ProjectionKey = "_projection_key";
    public const string IsDeleted = "_is_deleted";
    public const string LastSortableUniqueId = "_last_sortable_unique_id";
    public const string LastEventVersion = "_last_event_version";
    public const string LastAppliedAt = "_last_applied_at";
    public const string SafeConfirmedAt = "_safe_confirmed_at";
    public const string UnsafeSince = "_unsafe_since";
    public const string SafeDueAt = "_safe_due_at";
    public const string NeedsRebuild = "_needs_rebuild";

    public static readonly string[] CommonMetadata =
    [
        ProjectionKey,
        IsDeleted,
        LastSortableUniqueId,
        LastEventVersion,
        LastAppliedAt
    ];

    public static readonly string[] SafeOnlyMetadata = [SafeConfirmedAt];

    public static readonly string[] UnsafeOnlyMetadata =
    [
        UnsafeSince,
        SafeDueAt,
        NeedsRebuild
    ];
}

public sealed class UnsafeWindowMvSchemaResolver
{
    // PostgreSQL identifier limit minus the "_current_live" suffix (13 chars). Keeping the common
    // prefix under this budget guarantees that every derived table / view name still fits.
    private const int MaxSharedPrefixLength = 63 - 13;

    public UnsafeWindowMvSchemaResolver(string viewName, int viewVersion, UnsafeWindowMvSchema schema)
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

        var reserved = new HashSet<string>(
            UnsafeWindowMvColumns.CommonMetadata
                .Concat(UnsafeWindowMvColumns.SafeOnlyMetadata)
                .Concat(UnsafeWindowMvColumns.UnsafeOnlyMetadata),
            StringComparer.OrdinalIgnoreCase);
        foreach (var column in schema.Columns)
        {
            if (reserved.Contains(column.Name))
            {
                throw new InvalidOperationException(
                    $"Unsafe window MV '{viewName}' declares a business column '{column.Name}' that clashes with a framework-managed metadata column. Rename the business column.");
            }

            // Business column names are interpolated raw into CREATE TABLE / upsert SQL.
            // Run them through the same strict identifier check the rest of the MV stack uses
            // so a malformed projector definition fails fast instead of producing a SQL-injection
            // footgun for library consumers.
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
        Tables = new WindowTables(SafeTable, UnsafeTable, $"{prefix}_tombstone", $"{prefix}_checkpoint", WindowDialect.Postgres, Classify);
        CurrentView = $"{prefix}_current";
        CurrentLiveView = $"{prefix}_current_live";

        // The derived names are all at most "{prefix}_current_live" (13 chars), so bounding the
        // prefix above keeps every identifier under 63 bytes — re-assert it with the shared helper.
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
        PostgresException { SqlState: "40P01" or "40001" or "55P03" } => WindowFailure.Retry,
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
        // Deterministic shortening: truncate the sanitized name and append an 8-char SHA1
        // hash of the original. Hash stays stable across runs so identifiers remain stable
        // for the same projector between deploys.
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
        // SqlType is concatenated straight into DDL ("<column> <sqlType>"). We reject any character
        // that would let a projector author (or an upstream refactor) escape the column definition
        // into arbitrary DDL — semicolons, comment starters, embedded newlines, etc.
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

internal static class UnsafeWindowMvDdl
{
    public static IReadOnlyList<string> BuildInitializeStatements(UnsafeWindowMvSchemaResolver resolver)
    {
        var businessDdl = string.Join(
            ",\n    ",
            resolver.Schema.Columns.Select(c => $"{c.Name} {c.SqlType}"));

        var safeTable = $"""
            CREATE TABLE IF NOT EXISTS {resolver.SafeTable} (
                {UnsafeWindowMvColumns.ProjectionKey} TEXT PRIMARY KEY,
                {businessDdl},
                {UnsafeWindowMvColumns.IsDeleted} BOOLEAN NOT NULL DEFAULT FALSE,
                {UnsafeWindowMvColumns.LastSortableUniqueId} TEXT NOT NULL,
                {UnsafeWindowMvColumns.LastEventVersion} BIGINT NOT NULL DEFAULT 0,
                {UnsafeWindowMvColumns.LastAppliedAt} TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                {UnsafeWindowMvColumns.SafeConfirmedAt} TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;

        var unsafeTable = $"""
            CREATE TABLE IF NOT EXISTS {resolver.UnsafeTable} (
                {UnsafeWindowMvColumns.ProjectionKey} TEXT PRIMARY KEY,
                {businessDdl},
                {UnsafeWindowMvColumns.IsDeleted} BOOLEAN NOT NULL DEFAULT FALSE,
                {UnsafeWindowMvColumns.LastSortableUniqueId} TEXT NOT NULL,
                {UnsafeWindowMvColumns.LastEventVersion} BIGINT NOT NULL DEFAULT 0,
                {UnsafeWindowMvColumns.LastAppliedAt} TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                {UnsafeWindowMvColumns.UnsafeSince} TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                {UnsafeWindowMvColumns.SafeDueAt} TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                {UnsafeWindowMvColumns.NeedsRebuild} BOOLEAN NOT NULL DEFAULT FALSE
            );
            """;

        var unsafeDueIdx = $"CREATE INDEX IF NOT EXISTS idx_{resolver.UnsafeTable}_safe_due_at ON {resolver.UnsafeTable} ({UnsafeWindowMvColumns.SafeDueAt});";

        var currentView = $"""
            CREATE OR REPLACE VIEW {resolver.CurrentView} AS
            SELECT
                u.{UnsafeWindowMvColumns.ProjectionKey},
                {string.Join(", ", resolver.Schema.Columns.Select(c => $"u.{c.Name}"))},
                u.{UnsafeWindowMvColumns.IsDeleted},
                u.{UnsafeWindowMvColumns.LastSortableUniqueId},
                u.{UnsafeWindowMvColumns.LastEventVersion},
                u.{UnsafeWindowMvColumns.LastAppliedAt}
            FROM {resolver.UnsafeTable} u
            UNION ALL
            SELECT
                s.{UnsafeWindowMvColumns.ProjectionKey},
                {string.Join(", ", resolver.Schema.Columns.Select(c => $"s.{c.Name}"))},
                s.{UnsafeWindowMvColumns.IsDeleted},
                s.{UnsafeWindowMvColumns.LastSortableUniqueId},
                s.{UnsafeWindowMvColumns.LastEventVersion},
                s.{UnsafeWindowMvColumns.LastAppliedAt}
            FROM {resolver.SafeTable} s
            WHERE NOT EXISTS (
                SELECT 1 FROM {resolver.UnsafeTable} u2
                WHERE u2.{UnsafeWindowMvColumns.ProjectionKey} = s.{UnsafeWindowMvColumns.ProjectionKey}
            );
            """;

        var currentLiveView = $"""
            CREATE OR REPLACE VIEW {resolver.CurrentLiveView} AS
            SELECT *
            FROM {resolver.CurrentView}
            WHERE {UnsafeWindowMvColumns.IsDeleted} = FALSE;
            """;

        return [safeTable, unsafeTable, unsafeDueIdx, currentView, currentLiveView];
    }
}

internal static class UnsafeWindowMvValidator
{
    public static async Task ValidateAsync(
        UnsafeWindowMvSchemaResolver resolver,
        NpgsqlConnection connection,
        CancellationToken ct)
    {
        foreach (var table in new[] { resolver.SafeTable, resolver.UnsafeTable })
        {
            // Filter by current_schema() so validation is deterministic when the
            // connection's search_path includes more than the default schema.
            var columns = (await connection.QueryAsync<(string column_name, string data_type)>(
                new CommandDefinition(
                    """
                    SELECT column_name, data_type
                    FROM information_schema.columns
                    WHERE table_schema = current_schema()
                      AND table_name = @Table
                    """,
                    new { Table = table },
                    cancellationToken: ct))).ToList();

            if (columns.Count == 0)
            {
                throw new InvalidOperationException($"Unsafe window MV table '{table}' was not created by initialization.");
            }

            var columnSet = new HashSet<string>(columns.Select(c => c.column_name), StringComparer.OrdinalIgnoreCase);

            foreach (var required in UnsafeWindowMvColumns.CommonMetadata)
            {
                if (!columnSet.Contains(required))
                {
                    throw new InvalidOperationException($"Unsafe window MV table '{table}' is missing required metadata column '{required}'.");
                }
            }

            var tableSpecific = table == resolver.SafeTable
                ? UnsafeWindowMvColumns.SafeOnlyMetadata
                : UnsafeWindowMvColumns.UnsafeOnlyMetadata;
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

public sealed class UnsafeWindowMvInitializer
{
    private readonly UnsafeWindowMvSchemaResolver _resolver;
    private readonly string _connectionString;
    private readonly ILogger _logger;

    public UnsafeWindowMvInitializer(UnsafeWindowMvSchemaResolver resolver, string connectionString, ILogger logger)
    {
        _resolver = resolver;
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        foreach (var statement in UnsafeWindowMvDdl.BuildInitializeStatements(_resolver))
        {
            await connection.ExecuteAsync(new CommandDefinition(statement, transaction: transaction, cancellationToken: ct))
                .ConfigureAwait(false);
        }

        await _resolver.Tables.InitializeAsync(connection, transaction, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        await UnsafeWindowMvValidator.ValidateAsync(_resolver, connection, ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Unsafe window MV '{View}' v{Version} initialized (safe={Safe}, unsafe={Unsafe}, view={Current}, view_live={CurrentLive}).",
            _resolver.ViewName,
            _resolver.ViewVersion,
            _resolver.SafeTable,
            _resolver.UnsafeTable,
            _resolver.CurrentView,
            _resolver.CurrentLiveView);
    }
}

public sealed class UnsafeWindowMvStreamApplier<TRow> where TRow : class, new()
{
    private readonly UnsafeWindowMvSchemaResolver _resolver;
    private readonly IUnsafeWindowMvProjector<TRow> _projector;
    private readonly TimeSpan _safeWindow;

    public UnsafeWindowMvStreamApplier(
        UnsafeWindowMvSchemaResolver resolver,
        IUnsafeWindowMvProjector<TRow> projector)
    {
        _resolver = resolver;
        _projector = projector;
        _safeWindow = projector.SafeWindow;
    }

    public Task ApplyEventAsync(
        NpgsqlConnection connection,
        IDbTransaction transaction,
        Event ev,
        CancellationToken ct) =>
        new WindowProcessor<TRow, NpgsqlConnection>(_resolver.Tables, _projector)
            .StreamAsync(connection, transaction, ev, ct, MirrorSafeIntoUnsafeForRebuildAsync, UpsertUnsafeAsync, UpsertDeletionAsync);

    private async Task MirrorSafeIntoUnsafeForRebuildAsync(
        NpgsqlConnection connection,
        IDbTransaction transaction,
        string projectionKey,
        IDictionary<string, object> _,
        CancellationToken ct)
    {
        var businessCols = string.Join(", ", _projector.Schema.Columns.Select(c => c.Name));

        // Copy safe's business columns + SUID + event_version verbatim inside
        // the database, so values never round-trip through .NET types (JSONB,
        // DATE, ... would otherwise come back as CLR types that bind as a
        // different SQL type). _safe_due_at = NOW() so the promoter picks this
        // key up on the very next tick and rebuilds it with a full-history
        // replay.
        var sql = $"""
            INSERT INTO {_resolver.UnsafeTable}
                ({UnsafeWindowMvColumns.ProjectionKey},
                 {businessCols},
                 {UnsafeWindowMvColumns.IsDeleted},
                 {UnsafeWindowMvColumns.LastSortableUniqueId},
                 {UnsafeWindowMvColumns.LastEventVersion},
                 {UnsafeWindowMvColumns.LastAppliedAt},
                 {UnsafeWindowMvColumns.UnsafeSince},
                 {UnsafeWindowMvColumns.SafeDueAt},
                 {UnsafeWindowMvColumns.NeedsRebuild})
            SELECT {UnsafeWindowMvColumns.ProjectionKey},
                   {businessCols},
                   {UnsafeWindowMvColumns.IsDeleted},
                   {UnsafeWindowMvColumns.LastSortableUniqueId},
                   {UnsafeWindowMvColumns.LastEventVersion},
                   NOW(), NOW(), NOW(), TRUE
            FROM {_resolver.SafeTable}
            WHERE {UnsafeWindowMvColumns.ProjectionKey} = @__projectionKey
            ON CONFLICT ({UnsafeWindowMvColumns.ProjectionKey}) DO UPDATE SET
                {UnsafeWindowMvColumns.NeedsRebuild} = TRUE;
            """;

        await connection.ExecuteAsync(new CommandDefinition(
                sql,
                new { __projectionKey = projectionKey },
                transaction: transaction,
                cancellationToken: ct))
            .ConfigureAwait(false);
    }

    private async Task UpsertUnsafeAsync(
        NpgsqlConnection connection,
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
        var businessValueParams = string.Join(", ", businessCols.Select(c => "@" + c));
        var businessUpdates = string.Join(", ", businessCols.Select(c => $"{c} = EXCLUDED.{c}"));

        var sql = $"""
            INSERT INTO {_resolver.UnsafeTable}
                ({UnsafeWindowMvColumns.ProjectionKey},
                 {string.Join(", ", businessCols)},
                 {UnsafeWindowMvColumns.IsDeleted},
                 {UnsafeWindowMvColumns.LastSortableUniqueId},
                 {UnsafeWindowMvColumns.LastEventVersion},
                 {UnsafeWindowMvColumns.LastAppliedAt},
                 {UnsafeWindowMvColumns.UnsafeSince},
                 {UnsafeWindowMvColumns.SafeDueAt},
                 {UnsafeWindowMvColumns.NeedsRebuild})
            VALUES (@__projectionKey, {businessValueParams}, @__isDeleted, @__suid, @__eventVersion, NOW(), NOW(), @__safeDueAt, FALSE)
            ON CONFLICT ({UnsafeWindowMvColumns.ProjectionKey}) DO UPDATE SET
                {businessUpdates},
                {UnsafeWindowMvColumns.IsDeleted} = EXCLUDED.{UnsafeWindowMvColumns.IsDeleted},
                {UnsafeWindowMvColumns.LastSortableUniqueId} = EXCLUDED.{UnsafeWindowMvColumns.LastSortableUniqueId},
                {UnsafeWindowMvColumns.LastEventVersion} = EXCLUDED.{UnsafeWindowMvColumns.LastEventVersion},
                {UnsafeWindowMvColumns.LastAppliedAt} = NOW(),
                {UnsafeWindowMvColumns.SafeDueAt} = EXCLUDED.{UnsafeWindowMvColumns.SafeDueAt},
                {UnsafeWindowMvColumns.NeedsRebuild} = FALSE;
            """;

        var parameters = new DynamicParameters();
        parameters.Add("__projectionKey", projectionKey);
        parameters.Add("__isDeleted", isDeleted);
        parameters.Add("__suid", ev.SortableUniqueIdValue);
        parameters.Add("__eventVersion", eventVersion);
        parameters.Add("__safeDueAt", safeDueAt);

        foreach (var column in _projector.Schema.Columns)
        {
            parameters.Add(column.Name, column.Getter(row));
        }

        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct))
            .ConfigureAwait(false);
    }

    private async Task UpsertDeletionAsync(
        NpgsqlConnection connection,
        IDbTransaction transaction,
        string projectionKey,
        TRow? currentRow,
        IDictionary<string, object>? fallbackBusinessValues,
        Event ev,
        long eventVersion,
        CancellationToken ct)
    {
        // Tombstones retain the last-known business values so the user's
        // NOT NULL constraints keep holding and a `current` read that
        // consults `_is_deleted` still shows meaningful context. Use (in
        // priority) the currentRow we folded against, the safe row we
        // loaded as fallback, or skip entirely if no prior row exists.
        if (currentRow is null && fallbackBusinessValues is null)
        {
            // Nothing to tombstone yet. A delete of a key we have never seen
            // is effectively a no-op.
            return;
        }

        var safeDueAt = DateTimeOffset.UtcNow.Add(_safeWindow);
        var businessCols = _projector.Schema.Columns.Select(c => c.Name).ToList();
        var businessValueParams = string.Join(", ", businessCols.Select(c => "@" + c));
        var businessUpdates = string.Join(", ", businessCols.Select(c => $"{c} = EXCLUDED.{c}"));

        var sql = $"""
            INSERT INTO {_resolver.UnsafeTable}
                ({UnsafeWindowMvColumns.ProjectionKey},
                 {string.Join(", ", businessCols)},
                 {UnsafeWindowMvColumns.IsDeleted},
                 {UnsafeWindowMvColumns.LastSortableUniqueId},
                 {UnsafeWindowMvColumns.LastEventVersion},
                 {UnsafeWindowMvColumns.LastAppliedAt},
                 {UnsafeWindowMvColumns.UnsafeSince},
                 {UnsafeWindowMvColumns.SafeDueAt},
                 {UnsafeWindowMvColumns.NeedsRebuild})
            VALUES (@__projectionKey, {businessValueParams}, TRUE, @__suid, @__eventVersion, NOW(), NOW(), @__safeDueAt, FALSE)
            ON CONFLICT ({UnsafeWindowMvColumns.ProjectionKey}) DO UPDATE SET
                {businessUpdates},
                {UnsafeWindowMvColumns.IsDeleted} = TRUE,
                {UnsafeWindowMvColumns.LastSortableUniqueId} = EXCLUDED.{UnsafeWindowMvColumns.LastSortableUniqueId},
                {UnsafeWindowMvColumns.LastEventVersion} = EXCLUDED.{UnsafeWindowMvColumns.LastEventVersion},
                {UnsafeWindowMvColumns.LastAppliedAt} = NOW(),
                {UnsafeWindowMvColumns.SafeDueAt} = EXCLUDED.{UnsafeWindowMvColumns.SafeDueAt},
                {UnsafeWindowMvColumns.NeedsRebuild} = FALSE;
            """;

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
            parameters.Add(column.Name, value);
        }

        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct))
            .ConfigureAwait(false);
    }
}

public sealed class UnsafeWindowMvPromoter<TRow> where TRow : class, new()
{
    private readonly UnsafeWindowMvSchemaResolver _resolver;
    private readonly IUnsafeWindowMvProjector<TRow> _projector;
    private readonly IEventStore _eventStore;
    private readonly IEventTypes _eventTypes;
    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly int _batchSize;

    public UnsafeWindowMvPromoter(
        UnsafeWindowMvSchemaResolver resolver,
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

    public Task<int> PromoteOnceAsync(CancellationToken ct) =>
        new WindowProcessor<TRow, NpgsqlConnection>(_resolver.Tables, _projector)
            .PromoteAsync(() => new NpgsqlConnection(_connectionString), _eventStore, _eventTypes,
                _batchSize, _logger, ct, UpsertSafeAsync);

    private async Task UpsertSafeAsync(
        NpgsqlConnection connection,
        IDbTransaction transaction,
        string projectionKey,
        TRow? row,
        bool isDeleted,
        string sortableUniqueId,
        long eventVersion,
        CancellationToken ct)
    {
        var businessCols = _projector.Schema.Columns.Select(c => c.Name).ToList();
        var businessValueParams = string.Join(", ", businessCols.Select(c => "@" + c));
        var businessUpdates = string.Join(", ", businessCols.Select(c => $"{c} = EXCLUDED.{c}"));

        var sql = $"""
            INSERT INTO {_resolver.SafeTable}
                ({UnsafeWindowMvColumns.ProjectionKey},
                 {string.Join(", ", businessCols)},
                 {UnsafeWindowMvColumns.IsDeleted},
                 {UnsafeWindowMvColumns.LastSortableUniqueId},
                 {UnsafeWindowMvColumns.LastEventVersion},
                 {UnsafeWindowMvColumns.LastAppliedAt},
                 {UnsafeWindowMvColumns.SafeConfirmedAt})
            VALUES (@__projectionKey, {businessValueParams}, @__isDeleted, @__suid, @__eventVersion, NOW(), NOW())
            ON CONFLICT ({UnsafeWindowMvColumns.ProjectionKey}) DO UPDATE SET
                {businessUpdates},
                {UnsafeWindowMvColumns.IsDeleted} = EXCLUDED.{UnsafeWindowMvColumns.IsDeleted},
                {UnsafeWindowMvColumns.LastSortableUniqueId} = EXCLUDED.{UnsafeWindowMvColumns.LastSortableUniqueId},
                {UnsafeWindowMvColumns.LastEventVersion} = EXCLUDED.{UnsafeWindowMvColumns.LastEventVersion},
                {UnsafeWindowMvColumns.LastAppliedAt} = NOW(),
                {UnsafeWindowMvColumns.SafeConfirmedAt} = NOW();
            """;

        var parameters = new DynamicParameters();
        parameters.Add("__projectionKey", projectionKey);
        parameters.Add("__isDeleted", isDeleted);
        parameters.Add("__suid", sortableUniqueId);
        parameters.Add("__eventVersion", eventVersion);

        foreach (var column in _projector.Schema.Columns)
        {
            parameters.Add(column.Name, row is null ? null : column.Getter(row));
        }

        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct))
            .ConfigureAwait(false);
    }
}

/// <summary>
///     Orchestrates catch-up from the event store into <c>unsafe</c>. Reads
///     the latest SUID applied to unsafe and streams events since that point
///     through <see cref="UnsafeWindowMvStreamApplier{TRow}" />.
/// </summary>
public sealed class UnsafeWindowMvCatchUpWorker<TRow> where TRow : class, new()
{
    private readonly UnsafeWindowMvSchemaResolver _resolver;
    private readonly IUnsafeWindowMvProjector<TRow> _projector;
    private readonly UnsafeWindowMvStreamApplier<TRow> _applier;
    private readonly IEventStore _eventStore;
    private readonly IEventTypes _eventTypes;
    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly int _batchSize;

    public UnsafeWindowMvCatchUpWorker(
        UnsafeWindowMvSchemaResolver resolver,
        IUnsafeWindowMvProjector<TRow> projector,
        IEventStore eventStore,
        IEventTypes eventTypes,
        string connectionString,
        ILogger logger,
        int batchSize = 256)
    {
        _resolver = resolver;
        _projector = projector;
        _applier = new UnsafeWindowMvStreamApplier<TRow>(resolver, projector);
        _eventStore = eventStore;
        _eventTypes = eventTypes;
        _connectionString = connectionString;
        _logger = logger;
        _batchSize = batchSize;
    }

    public Task<int> CatchUpOnceAsync(CancellationToken ct) =>
        new WindowProcessor<TRow, NpgsqlConnection>(_resolver.Tables, _projector)
            .CatchUpAsync(() => new NpgsqlConnection(_connectionString), _eventStore, _eventTypes,
                _batchSize, _logger, ct, _applier.ApplyEventAsync);
}

/// <summary>
///     BackgroundService that loops the catch-up + promotion cycle forever.
///     Owns a single projector instance; register one per projector type.
/// </summary>
public sealed class UnsafeWindowMvHostedService<TRow> : BackgroundService where TRow : class, new()
{
    private readonly UnsafeWindowMvInitializer _initializer;
    private readonly UnsafeWindowMvCatchUpWorker<TRow> _catchUp;
    private readonly UnsafeWindowMvPromoter<TRow> _promoter;
    private readonly TimeSpan _idleDelay;
    private readonly ILogger<UnsafeWindowMvHostedService<TRow>> _logger;
    private readonly string _viewName;

    public UnsafeWindowMvHostedService(
        UnsafeWindowMvInitializer initializer,
        UnsafeWindowMvCatchUpWorker<TRow> catchUp,
        UnsafeWindowMvPromoter<TRow> promoter,
        string viewName,
        ILogger<UnsafeWindowMvHostedService<TRow>> logger,
        TimeSpan? idleDelay = null)
    {
        _initializer = initializer;
        _catchUp = catchUp;
        _promoter = promoter;
        _viewName = viewName;
        _logger = logger;
        _idleDelay = idleDelay ?? TimeSpan.FromSeconds(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initialized = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!initialized)
            {
                // Initialization can fail if the database is not yet reachable
                // at boot. Retry on the loop cadence instead of bailing out so
                // the service recovers as soon as Postgres comes up, without
                // requiring the entire host to be restarted.
                try
                {
                    await _initializer.InitializeAsync(stoppingToken).ConfigureAwait(false);
                    initialized = true;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unsafe window MV '{View}' initialization failed; retrying after {Delay}.", _viewName, _idleDelay);
                    try
                    {
                        await Task.Delay(_idleDelay, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
            }

            var did = 0;
            try
            {
                did += await _catchUp.CatchUpOnceAsync(stoppingToken).ConfigureAwait(false);
                did += await _promoter.PromoteOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unsafe window MV '{View}' iteration failed; retrying after {Delay}.", _viewName, _idleDelay);
            }

            if (did == 0)
            {
                try
                {
                    await Task.Delay(_idleDelay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
