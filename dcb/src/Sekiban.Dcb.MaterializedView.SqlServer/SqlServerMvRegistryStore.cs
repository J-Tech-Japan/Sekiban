using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Sekiban.Dcb.MaterializedView.SqlServer;

public sealed partial class SqlServerMvRegistryStore : MvForcedReverseRegistryStoreBase<SqlConnection>, IMvRegistryStore, IMvReadOnlyMvInspector
{
    private readonly string _connectionString;
    private readonly Action<string>? _catalogCommandRecorder;
    private readonly Action<string>? _readOnlyConnectionRecorder;
    private readonly string? _inspectionConnectionString;

    public SqlServerMvRegistryStore(string connectionString)
        : this(connectionString, null, null, null)
    {
    }

    public SqlServerMvRegistryStore(string connectionString, Action<string>? catalogCommandRecorder)
        : this(connectionString, catalogCommandRecorder, null, null)
    {
    }

    public SqlServerMvRegistryStore(
        string connectionString,
        Action<string>? catalogCommandRecorder,
        Action<string>? readOnlyConnectionRecorder,
        string? inspectionConnectionString = null)
    {
        _connectionString = connectionString;
        _catalogCommandRecorder = catalogCommandRecorder;
        _readOnlyConnectionRecorder = readOnlyConnectionRecorder;
        _inspectionConnectionString = inspectionConnectionString;
    }

    private string? ReadOnlyConnectionString => _inspectionConnectionString;

    private void RecordReadOnlyConnection() => _readOnlyConnectionRecorder?.Invoke("sqlserver:restricted-inspection-principal");

    private const string DatabaseWritePermissionsSql = """
        SELECT permission_name
        FROM fn_my_permissions(NULL, 'DATABASE')
        WHERE permission_name IN (
            'INSERT', 'UPDATE', 'DELETE', 'ALTER', 'CONTROL', 'TAKE OWNERSHIP', 'IMPERSONATE',
            'CREATE TABLE', 'CREATE VIEW', 'CREATE PROCEDURE', 'ALTER ANY SCHEMA', 'ALTER ANY USER',
            'ALTER ANY ROLE');
        """;

    private const string ObjectWritePermissionsSql = """
        IF OBJECT_ID(@ObjectName, 'U') IS NOT NULL
        BEGIN
            SELECT permission_name
            FROM fn_my_permissions(@ObjectName, 'OBJECT')
            WHERE permission_name IN (
                'INSERT', 'UPDATE', 'DELETE', 'ALTER', 'CONTROL', 'TAKE OWNERSHIP', 'IMPERSONATE');
        END;
        """;

    private const string ReadOnlyIdentitySql = """
        SELECT USER_NAME() AS DatabasePrincipal,
               SCHEMA_NAME() AS SchemaName,
               HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'SELECT') AS CanSelect,
               HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') AS CanViewDefinition;
        """;

    private async Task<MvInitializationFailure?> CheckInspectionCapabilityAsync(
        IEnumerable<string> objectNames,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ReadOnlyConnectionString))
        {
            return new MvInitializationFailure(
                MvInitializationFailureReason.UnsupportedProviderCapability,
                "SQL Server verify-only inspection requires an explicit least-privilege inspection connection string.");
        }

        try
        {
            await using var connection = new SqlConnection(ReadOnlyConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var identity = await connection.QuerySingleAsync<SqlServerInspectionIdentity>(
                    new CommandDefinition(ReadOnlyIdentitySql, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            if (identity.CanSelect != 1 ||
                identity.CanViewDefinition != 1 ||
                string.IsNullOrWhiteSpace(identity.DatabasePrincipal) ||
                string.IsNullOrWhiteSpace(identity.SchemaName) ||
                string.Equals(identity.DatabasePrincipal, "dbo", StringComparison.OrdinalIgnoreCase))
            {
                return new MvInitializationFailure(
                    MvInitializationFailureReason.UnsupportedProviderCapability,
                    "SQL Server inspection principal does not provide distinct catalog-read and metadata-definition capabilities.");
            }

            var databaseWritePermissions = await connection.QueryAsync<string>(
                    new CommandDefinition(DatabaseWritePermissionsSql, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            if (databaseWritePermissions.Any())
            {
                return new MvInitializationFailure(
                    MvInitializationFailureReason.UnsupportedProviderCapability,
                    "SQL Server inspection principal has database write permissions and cannot be used for verify-only inspection.");
            }

            foreach (var objectName in objectNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var objectWritePermissions = await connection.QueryAsync<string>(
                        new CommandDefinition(
                            ObjectWritePermissionsSql,
                            new { ObjectName = $"{identity.SchemaName}.{objectName}" },
                            cancellationToken: cancellationToken))
                    .ConfigureAwait(false);
                if (objectWritePermissions.Any())
                {
                    return new MvInitializationFailure(
                        MvInitializationFailureReason.UnsupportedProviderCapability,
                        $"SQL Server inspection principal has write permissions on catalog target '{objectName}'.");
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new MvInitializationFailure(
                MvInitializationFailureReason.UnsupportedProviderCapability,
                "SQL Server could not establish the least-privilege inspection capability.");
        }
    }

    private sealed class SqlServerInspectionIdentity
    {
        public string? DatabasePrincipal { get; init; }
        public string? SchemaName { get; init; }
        public int CanSelect { get; init; }
        public int CanViewDefinition { get; init; }
    }

    private CommandDefinition CatalogCommand(
        string sql,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        _catalogCommandRecorder?.Invoke(sql);
        return new CommandDefinition(sql, parameters, cancellationToken: cancellationToken);
    }

    public async Task EnsureInfrastructureAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await SqlServerMvInitializationLock.AcquireAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        const string sql = """
            IF OBJECT_ID(N'sekiban_mv_registry', N'U') IS NULL
            BEGIN
                CREATE TABLE sekiban_mv_registry (
                    service_id NVARCHAR(200) NOT NULL,
                    view_name NVARCHAR(200) NOT NULL,
                    view_version INT NOT NULL,
                    logical_table NVARCHAR(200) NOT NULL,
                    physical_table NVARCHAR(256) NOT NULL,
                    status NVARCHAR(32) NOT NULL,
                    current_position NVARCHAR(64) NULL,
                    target_position NVARCHAR(64) NULL,
                    current_checkpoint_truth NVARCHAR(MAX) NULL,
                    target_checkpoint_truth NVARCHAR(MAX) NULL,
                    last_sortable_unique_id NVARCHAR(64) NULL,
                    applied_event_version BIGINT NOT NULL CONSTRAINT DF_sekiban_mv_registry_applied_event_version DEFAULT 0,
                    last_applied_source NVARCHAR(32) NULL,
                    last_applied_at DATETIMEOFFSET NULL,
                    last_stream_received_sortable_unique_id NVARCHAR(64) NULL,
                    last_stream_received_at DATETIMEOFFSET NULL,
                    last_stream_applied_sortable_unique_id NVARCHAR(64) NULL,
                    last_catch_up_sortable_unique_id NVARCHAR(64) NULL,
                    last_updated DATETIMEOFFSET NOT NULL,
                    metadata NVARCHAR(MAX) NULL,
                    CONSTRAINT PK_sekiban_mv_registry PRIMARY KEY (service_id, view_name, view_version, logical_table)
                );
            END;

            IF OBJECT_ID(N'sekiban_mv_active', N'U') IS NULL
            BEGIN
                CREATE TABLE sekiban_mv_active (
                    service_id NVARCHAR(200) NOT NULL,
                    view_name NVARCHAR(200) NOT NULL,
                    active_version INT NOT NULL,
                    active_generation BIGINT NOT NULL CONSTRAINT DF_sekiban_mv_active_generation DEFAULT 0,
                    activated_at DATETIMEOFFSET NOT NULL,
                    switch_kind NVARCHAR(32) NOT NULL CONSTRAINT DF_sekiban_mv_active_switch_kind DEFAULT 'legacy',
                    switch_reason NVARCHAR(1024) NULL,
                    switched_at_utc DATETIMEOFFSET NULL,
                    CONSTRAINT PK_sekiban_mv_active PRIMARY KEY (service_id, view_name)
                );
            END;
            """;

        await connection.ExecuteAsync(new CommandDefinition(sql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        const string checkpointMigrationSql = """
            IF COL_LENGTH(N'sekiban_mv_registry', N'current_checkpoint_truth') IS NULL
                ALTER TABLE sekiban_mv_registry ADD current_checkpoint_truth NVARCHAR(MAX) NULL;
            IF COL_LENGTH(N'sekiban_mv_registry', N'target_checkpoint_truth') IS NULL
                ALTER TABLE sekiban_mv_registry ADD target_checkpoint_truth NVARCHAR(MAX) NULL;
            """;
        await connection.ExecuteAsync(new CommandDefinition(checkpointMigrationSql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        const string activeGenerationMigrationSql = """
            IF COL_LENGTH(N'sekiban_mv_active', N'active_generation') IS NULL
                ALTER TABLE sekiban_mv_active ADD active_generation BIGINT NOT NULL CONSTRAINT DF_sekiban_mv_active_generation DEFAULT 0;
            IF COL_LENGTH(N'sekiban_mv_active', N'switch_kind') IS NULL
                ALTER TABLE sekiban_mv_active ADD switch_kind NVARCHAR(32) NOT NULL CONSTRAINT DF_sekiban_mv_active_switch_kind DEFAULT 'legacy';
            IF COL_LENGTH(N'sekiban_mv_active', N'switch_reason') IS NULL
                ALTER TABLE sekiban_mv_active ADD switch_reason NVARCHAR(1024) NULL;
            IF COL_LENGTH(N'sekiban_mv_active', N'switched_at_utc') IS NULL
                ALTER TABLE sekiban_mv_active ADD switched_at_utc DATETIMEOFFSET NULL;
            """;
        await connection.ExecuteAsync(new CommandDefinition(activeGenerationMigrationSql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RegisterAsync(MvRegistryEntry entry, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE sekiban_mv_registry WITH (UPDLOCK, HOLDLOCK)
            SET physical_table = @PhysicalTable,
                last_updated = @LastUpdated,
                current_checkpoint_truth = CASE
                    WHEN current_checkpoint_truth IS NULL AND current_position IS NULL THEN @CurrentCheckpointTruth
                    ELSE current_checkpoint_truth
                END,
                target_checkpoint_truth = CASE
                    WHEN target_checkpoint_truth IS NULL AND target_position IS NULL THEN @TargetCheckpointTruth
                    ELSE target_checkpoint_truth
                END,
                last_applied_source = COALESCE(last_applied_source, @LastAppliedSource),
                last_applied_at = COALESCE(last_applied_at, @LastAppliedAt),
                last_stream_received_sortable_unique_id = COALESCE(last_stream_received_sortable_unique_id, @LastStreamReceivedSortableUniqueId),
                last_stream_received_at = COALESCE(last_stream_received_at, @LastStreamReceivedAt),
                last_stream_applied_sortable_unique_id = COALESCE(last_stream_applied_sortable_unique_id, @LastStreamAppliedSortableUniqueId),
                last_catch_up_sortable_unique_id = COALESCE(last_catch_up_sortable_unique_id, @LastCatchUpSortableUniqueId),
                metadata = COALESCE(@Metadata, metadata)
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND view_version = @ViewVersion
              AND logical_table = @LogicalTable;

            IF @@ROWCOUNT = 0 AND NOT EXISTS (
                SELECT 1 FROM sekiban_mv_registry WITH (UPDLOCK, HOLDLOCK)
                WHERE service_id = @ServiceId AND view_name = @ViewName
                  AND view_version = @ViewVersion AND status = 'retired')
            BEGIN
                INSERT INTO sekiban_mv_registry (
                    service_id,
                    view_name,
                    view_version,
                    logical_table,
                    physical_table,
                    status,
                    current_position,
                    target_position,
                    current_checkpoint_truth,
                    target_checkpoint_truth,
                    last_sortable_unique_id,
                    applied_event_version,
                    last_applied_source,
                    last_applied_at,
                    last_stream_received_sortable_unique_id,
                    last_stream_received_at,
                    last_stream_applied_sortable_unique_id,
                    last_catch_up_sortable_unique_id,
                    last_updated,
                    metadata
                )
                VALUES (
                    @ServiceId,
                    @ViewName,
                    @ViewVersion,
                    @LogicalTable,
                    @PhysicalTable,
                    @Status,
                    @CurrentPosition,
                    @TargetPosition,
                    @CurrentCheckpointTruth,
                    @TargetCheckpointTruth,
                    @LastSortableUniqueId,
                    @AppliedEventVersion,
                    @LastAppliedSource,
                    @LastAppliedAt,
                    @LastStreamReceivedSortableUniqueId,
                    @LastStreamReceivedAt,
                    @LastStreamAppliedSortableUniqueId,
                    @LastCatchUpSortableUniqueId,
                    @LastUpdated,
                    @Metadata
                );
            END;
            """;

        await RegisterGuardedAsync(entry, transaction,
            (tx, parameters) => tx.Connection!.ExecuteAsync(new CommandDefinition(sql, parameters, tx, cancellationToken: cancellationToken)),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdatePositionAsync(
        MvPositionUpdate update,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE sekiban_mv_registry
            SET current_position = CASE
                    WHEN current_checkpoint_truth IS NULL
                      OR current_position IS NULL
                      OR current_position < @SortableUniqueId THEN @SortableUniqueId
                    ELSE current_position
                END,
                current_checkpoint_truth = CASE
                    WHEN @CheckpointTruth IS NOT NULL
                      AND (current_checkpoint_truth IS NULL
                        OR current_position IS NULL
                        OR current_position <= @SortableUniqueId) THEN @CheckpointTruth
                    ELSE current_checkpoint_truth
                END,
                target_checkpoint_truth = CASE
                    WHEN @TargetCheckpointTruth IS NOT NULL THEN @TargetCheckpointTruth
                    ELSE target_checkpoint_truth
                END,
                last_sortable_unique_id = CASE
                    WHEN last_sortable_unique_id IS NULL
                      OR last_sortable_unique_id < @SortableUniqueId THEN @SortableUniqueId
                    ELSE last_sortable_unique_id
                END,
                applied_event_version = applied_event_version + @AppliedEventVersionDelta,
                last_applied_source = CASE WHEN @AppliedEventVersionDelta > 0 THEN @Source ELSE last_applied_source END,
                last_applied_at = CASE WHEN @AppliedEventVersionDelta > 0 THEN SYSUTCDATETIME() ELSE last_applied_at END,
                last_stream_applied_sortable_unique_id = CASE
                    WHEN @Source = 'stream'
                      AND (last_stream_applied_sortable_unique_id IS NULL
                        OR last_stream_applied_sortable_unique_id < @SortableUniqueId) THEN @SortableUniqueId
                    ELSE last_stream_applied_sortable_unique_id
                END,
                last_catch_up_sortable_unique_id = CASE
                    WHEN @Source = 'catchup' AND @AppliedEventVersionDelta > 0
                      AND (last_catch_up_sortable_unique_id IS NULL
                        OR last_catch_up_sortable_unique_id < @SortableUniqueId) THEN @SortableUniqueId
                    ELSE last_catch_up_sortable_unique_id
                END,
                last_updated = SYSUTCDATETIME()
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND view_version = @ViewVersion;
            """;

        var parameters = new
        {
            update.ServiceId,
            update.ViewName,
            update.ViewVersion,
            update.SortableUniqueId,
            update.AppliedEventVersionDelta,
            CheckpointTruth = MvCheckpointTruthCodec.Encode(MvCheckpointTruth.FromPositionUpdate(update)),
            TargetCheckpointTruth = update.TargetCheckpointTruth is null
                ? null
                : MvCheckpointTruthCodec.Encode(update.TargetCheckpointTruth),
            Source = update.Source == MvApplySource.Stream ? "stream" : "catchup"
        };
        await ExecuteAsync(sql, parameters, transaction, cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkStreamReceivedAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        string sortableUniqueId,
        DateTimeOffset receivedAt,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE sekiban_mv_registry
            SET last_stream_received_sortable_unique_id = CASE
                    WHEN last_stream_received_sortable_unique_id IS NULL
                      OR last_stream_received_sortable_unique_id < @SortableUniqueId THEN @SortableUniqueId
                    ELSE last_stream_received_sortable_unique_id
                END,
                last_stream_received_at = @ReceivedAt,
                last_updated = SYSUTCDATETIME()
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND view_version = @ViewVersion;
            """;

        await ExecuteAsync(
            sql,
            new
            {
                ServiceId = serviceId,
                ViewName = viewName,
                ViewVersion = viewVersion,
                SortableUniqueId = sortableUniqueId,
                ReceivedAt = receivedAt
            },
            transaction,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateStatusAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        MvStatus status,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        RejectRetired(status, nameof(status));
        const string sql = """
            UPDATE sekiban_mv_registry WITH (UPDLOCK, ROWLOCK)
            SET status = @Status,
                last_updated = SYSUTCDATETIME()
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND view_version = @ViewVersion
              AND status <> 'retired'
              AND (
                    @Status <> 'catchingup'
                    OR NOT EXISTS (
                        SELECT 1
                        FROM sekiban_mv_active
                        WHERE service_id = @ServiceId
                          AND view_name = @ViewName
                          AND active_version = @ViewVersion));
            """;

        await ExecuteAsync(
            sql,
            new { ServiceId = serviceId, ViewName = viewName, ViewVersion = viewVersion, Status = status.ToString().ToLowerInvariant() },
            transaction,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SetTargetCheckpointAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        MvCheckpointTruth targetCheckpointTruth,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetCheckpointTruth);
        const string sql = """
            UPDATE sekiban_mv_registry
            SET target_position = @TargetPosition,
                target_checkpoint_truth = @TargetCheckpointTruth,
                last_updated = SYSUTCDATETIME()
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND view_version = @ViewVersion;
            """;
        await ExecuteAsync(
            sql,
            new
            {
                ServiceId = serviceId,
                ViewName = viewName,
                ViewVersion = viewVersion,
                TargetPosition = targetCheckpointTruth.PositionValue,
                TargetCheckpointTruth = MvCheckpointTruthCodec.Encode(targetCheckpointTruth)
            },
            transaction,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<MvRegistryEntry>> GetEntriesAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        CancellationToken cancellationToken = default) =>
        ReadEntriesWithConnectionAsync(_connectionString, serviceId, viewName, viewVersion, cancellationToken);

    private const string RegistryEntriesSql = MvApplyRegistryLockReader.SqlServerRegistryEntriesSql;
    private static readonly MvApplyRegistryLockReader.ReadOptions ApplyLockOptions = new(MvApplyRegistryLockReader.SqlServerApplyLockSql, RegistryEntriesSql, AllowStringTimestamps: true);

    public bool SupportsApplyLocking => true;
    public Task<IReadOnlyList<MvRegistryEntry>> LockEntriesForApplyAsync(string serviceId, string viewName, int viewVersion, IDbTransaction transaction, CancellationToken cancellationToken = default) => MvApplyRegistryLockReader.ReadAsync(serviceId, viewName, viewVersion, transaction, cancellationToken, ApplyLockOptions);

    private async Task<IReadOnlyList<MvRegistryEntry>> ReadEntriesWithConnectionAsync(
        string connectionString,
        string serviceId,
        string viewName,
        int viewVersion,
        CancellationToken cancellationToken)
    {
        const string sql = RegistryEntriesSql;

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (await MvQueryRead.ReadTombstonesAsync(connection, serviceId, viewName, viewVersion,
                _catalogCommandRecorder, cancellationToken).ConfigureAwait(false) is { } tombstones)
            return tombstones;
        _catalogCommandRecorder?.Invoke(sql);
        return await MvQueryRead.RowsAsync(connection, sql, serviceId, viewName, viewVersion, MapEntry, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MvRegistryEntry>> ReadRegistryEntriesAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        CancellationToken cancellationToken = default)
    {
        var capabilityFailure = await CheckInspectionCapabilityAsync(
                ["sekiban_mv_registry", "sekiban_mv_active"],
                cancellationToken)
            .ConfigureAwait(false);
        if (capabilityFailure is not null)
        {
            throw new MvInitializationException(capabilityFailure);
        }

        RecordReadOnlyConnection();
        return await ReadEntriesWithConnectionAsync(
                ReadOnlyConnectionString!,
                serviceId,
                viewName,
                viewVersion,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<MvActiveEntry?> GetActiveAsync(
        string serviceId,
        string viewName,
        CancellationToken cancellationToken = default) =>
        ReadActiveWithConnectionAsync(_connectionString, serviceId, viewName, cancellationToken);

    private async Task<MvActiveEntry?> ReadActiveWithConnectionAsync(
        string connectionString,
        string serviceId,
        string viewName,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await MvQueryRead.ActiveAsync(connection, serviceId, viewName, ReadActiveEntry, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<MvActiveEntry?> ReadActiveAsync(
        string serviceId,
        string viewName,
        CancellationToken cancellationToken = default)
    {
        var capabilityFailure = await CheckInspectionCapabilityAsync(
                ["sekiban_mv_registry", "sekiban_mv_active"],
                cancellationToken)
            .ConfigureAwait(false);
        if (capabilityFailure is not null)
        {
            throw new MvInitializationException(capabilityFailure);
        }

        RecordReadOnlyConnection();
        return await ReadActiveWithConnectionAsync(
                ReadOnlyConnectionString!,
                serviceId,
                viewName,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task SetActiveAsync(
        string serviceId,
        string viewName,
        int activeVersion,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        SetLegacyActiveAsync(serviceId, viewName, activeVersion, transaction, cancellationToken);

    public Task<MvActivationResult> TryActivateAsync(
        MvActivationRequest request,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        ActivateAsync(request, transaction, TryActivateWithSavepointAsync, TryActivateInTransactionAsync, cancellationToken);

    private async Task<MvActivationResult> TryActivateInTransactionAsync(
        IDbTransaction transaction,
        MvActivationRequest request,
        CancellationToken cancellationToken)
    {
        var parameters = await LockActivationAsync(transaction, request, cancellationToken).ConfigureAwait(false);
        if (parameters is null) return CandidateSnapshotChanged();

        const string sql = """
            SET NOCOUNT ON;
            DECLARE @changed INT = 0;

            UPDATE sekiban_mv_active WITH (UPDLOCK, HOLDLOCK)
            SET active_version = @ViewVersion,
                active_generation = active_generation + 1,
                activated_at = SYSUTCDATETIME()
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND active_version = @ExpectedActiveVersion
              AND active_generation = @ExpectedActiveGeneration;
            IF @@ROWCOUNT = 1
                SET @changed = 1;

            IF @changed = 0
               AND @ExpectedActiveVersion IS NULL
               AND @ExpectedActiveGeneration = 0
               AND NOT EXISTS (
                    SELECT 1
                    FROM sekiban_mv_active WITH (UPDLOCK, HOLDLOCK)
                    WHERE service_id = @ServiceId
                      AND view_name = @ViewName
               )
            BEGIN
                INSERT INTO sekiban_mv_active (service_id, view_name, active_version, active_generation, activated_at)
                VALUES (@ServiceId, @ViewName, @ViewVersion, 1, SYSUTCDATETIME());
                IF @@ROWCOUNT = 1
                    SET @changed = 1;
            END;

            SELECT @changed;
            """;
        var affected = await transaction.Connection!.ExecuteScalarAsync<int>(
                new CommandDefinition(sql, parameters, transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        if (affected == 0)
        {
            return CandidateSnapshotChanged();
        }

        await PersistOrdinarySwitchAuditAsync(transaction, request, cancellationToken).ConfigureAwait(false);

        const string markActiveSql = """
            UPDATE sekiban_mv_registry WITH (UPDLOCK, ROWLOCK)
            SET status = 'active', last_updated = SYSUTCDATETIME()
            WHERE service_id = @ServiceId
              AND view_name = @ViewName
              AND view_version = @ViewVersion
              AND status <> 'retired'
              AND status = @ExpectedStatus
              AND current_checkpoint_truth = @ExpectedCurrentCheckpointTruth
              AND target_checkpoint_truth = @ExpectedTargetCheckpointTruth;
            """;
        var marked = await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(markActiveSql, parameters, transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        if (marked != request.CandidateCount)
        {
            return CandidateSnapshotChanged();
        }

        return MvActivationResult.Success(request.ExpectedActiveGeneration + 1);
    }

    private async Task<MvActivationResult> TryActivateWithSavepointAsync(
        IDbTransaction transaction,
        MvActivationRequest request,
        CancellationToken cancellationToken)
    {
        const string createSavepointSql = "SAVE TRANSACTION sekiban_mv_activation;";
        const string rollbackSavepointSql = "ROLLBACK TRANSACTION sekiban_mv_activation;";
        var connection = transaction.Connection ?? throw new InvalidOperationException("The transaction is not associated with a connection.");
        await connection.ExecuteAsync(
            new CommandDefinition(createSavepointSql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        try
        {
            var result = await TryActivateInTransactionAsync(transaction, request, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(rollbackSavepointSql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }

            return result;
        }
        catch
        {
            await connection.ExecuteAsync(
                new CommandDefinition(rollbackSavepointSql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
            throw;
        }
    }

    private static MvActivationResult CandidateSnapshotChanged() =>
        MvActivationResult.Rejected(
            MvActivationFailureReason.ConcurrentSuperseded,
            "The expected active pointer, generation, or candidate snapshot changed before activation.");

    private async Task ExecuteAsync(
        string sql,
        object parameters,
        IDbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is null)
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
            return;
        }

        await transaction.Connection!.ExecuteAsync(
            new CommandDefinition(sql, parameters, transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static MvRegistryEntry MapEntry(IReadOnlyDictionary<string, object?> row) => MvApplyRegistryLockReader.MapEntry(row, allowStringTimestamps: true);

}
