using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sekiban.Dcb.Events;

namespace Sekiban.Dcb.MaterializedView;

public enum MvDbType
{
    Postgres = 1,
    SqlServer = 2,
    MySql = 3,
    Sqlite = 4
}

public enum MvStatus
{
    Initializing = 0,
    CatchingUp = 1,
    Ready = 2,
    Active = 3,
    Retired = 4,
    Faulted = 5
}

public enum MvApplySource
{
    CatchUp = 0,
    Stream = 1
}

public delegate string PhysicalNameResolver(string viewName, int viewVersion, string logicalTable);

public sealed class MvTable
{
    public MvTable(string logicalName, string physicalName, string viewName, int viewVersion)
    {
        LogicalName = logicalName;
        PhysicalName = physicalName;
        ViewName = viewName;
        ViewVersion = viewVersion;
    }

    public string LogicalName { get; }
    public string PhysicalName { get; }
    public string ViewName { get; }
    public int ViewVersion { get; }
}

public enum MvParamKind
{
    // Wire contract for non-CLR hosts. Values are append-only and must not be reordered.
    Null = 0,
    String = 1,
    Int32 = 2,
    Int64 = 3,
    Boolean = 4,
    Guid = 5,
    DateTimeOffset = 6,
    Decimal = 7,
    Double = 8,
    Bytes = 9,
    DateTime = 10
}

public readonly record struct MvParam(string Name, MvParamKind Kind, string? ValueJson);

public readonly record struct MvSqlStatement(string Sql, object? Parameters = null);
public readonly record struct MvSqlStatementDto(string Sql, IReadOnlyList<MvParam> Parameters);
public readonly record struct MvApplyHostRegistration(string ViewName, int ViewVersion);

public sealed record MvRegistryEntry
{
    public string ServiceId { get; init; } = string.Empty;
    public string ViewName { get; init; } = string.Empty;
    public int ViewVersion { get; init; }
    public string LogicalTable { get; init; } = string.Empty;
    public string PhysicalTable { get; init; } = string.Empty;
    public MvStatus Status { get; init; }
    public string? CurrentPosition { get; init; }
    public string? TargetPosition { get; init; }
    /// <summary>
    ///     Authoritative checkpoint truth. This is separate from the nullable legacy position fields so an old
    ///     null row cannot be silently interpreted as a zero position.
    /// </summary>
    public MvCheckpointTruth CurrentCheckpointTruth { get; init; } = MvCheckpointTruth.Unknown();
    public MvCheckpointTruth TargetCheckpointTruth { get; init; } = MvCheckpointTruth.Unknown();

    [JsonIgnore]
    public MvCheckpointTruth CurrentCheckpoint
    {
        get => CurrentCheckpointTruth;
        init => CurrentCheckpointTruth = value;
    }

    [JsonIgnore]
    public MvCheckpointTruth TargetCheckpoint
    {
        get => TargetCheckpointTruth;
        init => TargetCheckpointTruth = value;
    }

    [JsonIgnore]
    public string? EffectiveCurrentPosition => CurrentPosition ?? CurrentCheckpointTruth.PositionValue;

    [JsonIgnore]
    public string? EffectiveTargetPosition => TargetPosition ?? TargetCheckpointTruth.PositionValue;

    [JsonIgnore]
    public MvCheckpointDiagnostic CheckpointDiagnostic =>
        new(
            ServiceId,
            ViewName,
            ViewVersion,
            LogicalTable,
            Status,
            CurrentCheckpointTruth,
            TargetCheckpointTruth);
    public string? LastSortableUniqueId { get; init; }
    public long AppliedEventVersion { get; init; }
    public string? LastAppliedSource { get; init; }
    public DateTimeOffset? LastAppliedAt { get; init; }
    public string? LastStreamReceivedSortableUniqueId { get; init; }
    public DateTimeOffset? LastStreamReceivedAt { get; init; }
    public string? LastStreamAppliedSortableUniqueId { get; init; }
    public string? LastCatchUpSortableUniqueId { get; init; }
    public DateTimeOffset LastUpdated { get; init; }
    public string? Metadata { get; init; }
}

/// <summary>Secret-free diagnostics DTO exposing authoritative MV checkpoint truth for operators and query tooling.</summary>
public sealed record MvCheckpointDiagnostic(
    string ServiceId,
    string ViewName,
    int ViewVersion,
    string LogicalTable,
    MvStatus Status,
    MvCheckpointTruth Current,
    MvCheckpointTruth Target);

public sealed record MvActiveEntry(
    string ServiceId,
    string ViewName,
    int ActiveVersion,
    DateTimeOffset ActivatedAt)
{
    /// <summary>
    ///     Monotonic compare-and-switch generation. Legacy active rows migrate with generation zero.
    /// </summary>
    public long Generation { get; init; }

    /// <summary>Durable audit classification for the transition that produced this pointer.</summary>
    public MvSwitchKind SwitchKind { get; init; } = MvSwitchKind.Legacy;

    /// <summary>Actor-supplied reason for a break-glass forced reverse; null for ordinary switches.</summary>
    public string? SwitchReason { get; init; }

    /// <summary>Timestamp persisted atomically with the active-pointer transition.</summary>
    public DateTimeOffset? SwitchedAtUtc { get; init; }
}

public sealed record MvPositionUpdate(
    string ServiceId,
    string ViewName,
    int ViewVersion,
    string SortableUniqueId,
    MvApplySource Source,
    long AppliedEventVersionDelta = 1)
{
    /// <summary>Optional explicit truth. Null retains source-compatible position-update behavior.</summary>
    public MvCheckpointTruth? CheckpointTruth { get; init; }

    /// <summary>Optional target truth update used by registry diagnostics.</summary>
    public MvCheckpointTruth? TargetCheckpointTruth { get; init; }
}

public interface IMvTableBindings
{
    string GetPhysicalName(string logicalName);
    IReadOnlyDictionary<string, string> LogicalToPhysical { get; }
    MvTable RegisterTable(string logicalName, string? physicalName = null);
}

/// <summary>
///     Additive apply-time capability exposing the immutable logical-to-physical bindings owned by the current
///     invocation. Native hosts provide a fresh snapshot for every apply call; existing apply contexts remain valid
///     without implementing this optional capability.
/// </summary>
public interface IMvApplyTableBindings
{
    IReadOnlyDictionary<string, string> OwnTables { get; }

    bool TryGetPhysicalName(
        string logicalName,
        [NotNullWhen(true)] out string? physicalName);
}

public interface IMvApplyQueryPort
{
    Task<IReadOnlyList<JsonElement>> QueryRowsAsync(
        string sql,
        IReadOnlyList<MvParam> parameters,
        CancellationToken ct);

    Task<JsonElement?> QuerySingleOrDefaultAsync(
        string sql,
        IReadOnlyList<MvParam> parameters,
        CancellationToken ct);

    Task<string?> ExecuteScalarJsonAsync(
        string sql,
        IReadOnlyList<MvParam> parameters,
        CancellationToken ct);
}

public interface IMvApplyDbConnectionPort : IMvApplyQueryPort
{
    IDbConnection Connection { get; }
    IDbTransaction Transaction { get; }
}

public interface IMvApplyHost
{
    string ViewName { get; }
    int ViewVersion { get; }
    /// <summary>
    ///     Some hosts only discover logical tables during <see cref="InitializeAsync" /> and may return an empty list before initialization.
    /// </summary>
    IReadOnlyList<string> LogicalTables { get; }

    Task<IReadOnlyList<MvSqlStatementDto>> InitializeAsync(
        IMvTableBindings tables,
        CancellationToken ct);

    Task<IReadOnlyList<MvSqlStatementDto>> ApplyEventAsync(
        SerializableEvent ev,
        IMvTableBindings tables,
        IMvApplyQueryPort queryPort,
        string sortableUniqueId,
        CancellationToken ct);

    /// <summary>
    ///     Returns the provider-neutral schema contract used by verify-only initialization. Existing custom hosts may
    ///     omit this additive member; verify-only then fails closed when the host registers tables.
    /// </summary>
    IReadOnlyList<MvSchemaTableRequirement> GetSchemaRequirements(IMvTableBindings tables) => [];

    /// <summary>
    ///     Optional versioned form of the declarative verify-only contract. Existing hosts may continue to implement
    ///     <see cref="GetSchemaRequirements"/>; the executor treats that representation as format version one.
    /// </summary>
    MvSchemaContract? GetSchemaContract(IMvTableBindings tables) => null;
}

public interface IMvApplyHostFactory
{
    IReadOnlyList<MvApplyHostRegistration> GetRegistrations();
    IMvApplyHost Create(string viewName, int viewVersion);
}

public interface IMvInitContext
{
    MvDbType DatabaseType { get; }
    IDbConnection Connection { get; }
    MvTable RegisterTable(string logicalName);
    Task ExecuteAsync(string sql, object? param = null, CancellationToken cancellationToken = default);
}

public interface IMvApplyContext
{
    MvDbType DatabaseType { get; }
    IDbConnection Connection { get; }
    IDbTransaction Transaction { get; }
    Event CurrentEvent { get; }

    /// <summary>
    ///     Current event position. Materialized view rows can use this value to guard writes and stay idempotent.
    /// </summary>
    string CurrentSortableUniqueId { get; }

    Task<IMvRow?> QuerySingleOrDefaultRowAsync(string sql, object? param = null, CancellationToken cancellationToken = default);
    Task<IMvRowSet> QueryRowsAsync(string sql, object? param = null, CancellationToken cancellationToken = default);
    Task<TScalar> ExecuteScalarAsync<TScalar>(string sql, object? param = null, CancellationToken cancellationToken = default);
    MvTable GetDependencyViewTable(string viewName, string logicalTable);
    MvTable GetDependencyViewTable<TView>(string logicalTable) where TView : IMaterializedViewProjector;
}

public interface IMaterializedViewProjector
{
    string ViewName { get; }
    int ViewVersion { get; }
    Task InitializeAsync(IMvInitContext ctx, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(Event ev, IMvApplyContext ctx, CancellationToken cancellationToken = default);
}

public interface IMvRegistryStore
{
    Task EnsureInfrastructureAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Takes the database-wide initialization lock. Caller transactions must hold no registry locks
    /// and use effective READ COMMITTED on PostgreSQL and SQL Server (READ_COMMITTED_SNAPSHOT accepted).
    /// The lock lasts until transaction end. SQLite takes the writer lock. MySQL accepts only the
    /// library initialization flow and uses a server-wide lock with a 60 second wait.
    /// Retired status is reserved for retirement. Registering a tombstone throws MvVersionRetiredException.
    /// </summary>
    Task RegisterAsync(MvRegistryEntry entry, IDbTransaction? transaction = null, CancellationToken cancellationToken = default);
    Task UpdatePositionAsync(MvPositionUpdate update, IDbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>Whether apply transactions can serialize and re-check registry checkpoints.</summary>
    bool SupportsApplyLocking => false;

    /// <summary>Locks registry rows in logical-table order on the apply transaction before projector SQL.</summary>
    Task<IReadOnlyList<MvRegistryEntry>> LockEntriesForApplyAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        IDbTransaction transaction,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This registry store does not support materialized-view apply locking.");

    Task MarkStreamReceivedAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        string sortableUniqueId,
        DateTimeOffset receivedAt,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>Rejects Retired as input and never changes a retired row.</summary>
    Task UpdateStatusAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        MvStatus status,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MvRegistryEntry>> GetEntriesAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        CancellationToken cancellationToken = default);

    Task<MvActiveEntry?> GetActiveAsync(
        string serviceId,
        string viewName,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Stores one authoritative target snapshot without changing the current position or active pointer.
    ///     Providers implement this operation for the G27 activation boundary; the default keeps older custom
    ///     registry implementations source-compatible until they opt into activation.
    /// </summary>
    Task SetTargetCheckpointAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        MvCheckpointTruth targetCheckpointTruth,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This registry store does not support authoritative activation targets.");

    /// <summary>
    ///     Provider-atomic expected-active/generation compare-and-switch. This is the only new activation mutation
    ///     used by the G27 executors; <see cref="SetActiveAsync"/> remains as a legacy compatibility operation.
    /// </summary>
    Task<MvActivationResult> TryActivateAsync(
        MvActivationRequest request,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This registry store does not support atomic materialized-view activation.");

    /// <summary>
    ///     Provider-atomic break-glass reverse. This is a separately named API so ordinary activation can never
    ///     acquire a truth-waiver flag accidentally.
    /// </summary>
    Task<MvActivationResult> TryForceReverseAsync(
        MvForcedReverseRequest request,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This registry store does not support forced materialized-view reverse switching.");

    /// <summary>
    ///     Additive provider-atomic repair for the currently serving version. Implementations lock the complete
    ///     ordered registry row set and the active pointer, validate the generation and checkpoint truth, and repair
    ///     only CatchingUp/Ready legacy statuses. Older custom stores remain source-compatible and fail explicitly.
    /// </summary>
    Task<MvActivationResult> TryRestoreActiveStatusAsync(
        MvActiveStatusRestoreRequest request,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This registry store does not support atomic serving-status restoration.");

    /// <summary>Uses the same initialization lock and transaction restrictions as
    /// <see cref="RegisterAsync"/> and refuses retired targets.</summary>
    Task SetActiveAsync(
        string serviceId,
        string viewName,
        int activeVersion,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default);
}

public sealed record MvStorageInfo(
    MvDbType DatabaseType,
    string ConnectionString);

public interface IMvStorageInfoProvider
{
    MvStorageInfo GetStorageInfo();
}

public interface IMvExecutor
{
    Task InitializeAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default);

    Task<MvCatchUpResult> CatchUpOnceAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default);

    Task<int> ApplySerializableEventsAsync(
        IMvApplyHost host,
        IReadOnlyList<SerializableEvent> events,
        string? serviceId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Additive G27 operation. Older custom executors retain source/binary compatibility and report unsupported
    ///     activation until they implement the authoritative target boundary.
    /// </summary>
    Task<MvCheckpointTruth> CaptureTargetCheckpointAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This materialized-view executor does not support authoritative target capture.");

    /// <summary>Additive G27 provider-atomic cutover operation.</summary>
    Task<MvActivationResult> TryActivateAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This materialized-view executor does not support atomic activation.");
}

/// <summary>
///     Internal Orleans-only catch-up boundary. It keeps the public executor/hosted-worker contract unchanged while
///     allowing the classic grain to receive typed store outcomes before it performs its own epoch-aware settlement.
/// </summary>
internal interface IMvOrleansCatchUpExecutor
{
    Task<MvCatchUpResult> CatchUpOnceForOrleansAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
///     Additive G27 activation surface implemented by the four provider executors. It is separate from
///     <see cref="IMvExecutor"/> so existing custom executors remain binary/source compatible.
/// </summary>
public interface IMvActivationExecutor
{
    Task<MvCheckpointTruth> CaptureTargetCheckpointAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default);

    Task<MvActivationResult> TryActivateAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Classification of one bounded durable catch-up operation.</summary>
public enum MvCatchUpOutcome
{
    Progressed = 0,
    Empty = 1,
    UnsafeWindow = 2,
    NoProgress = 3,
    FailedRead = 4,
    PermanentUnsupported = 5,
    RetryableFailure = 6,
    Superseded = 7,
    ExternalValueUnavailable = 8,
    Retired = 9
}

/// <summary>
///     Result of one bounded durable catch-up operation. The first three constructor fields are intentionally kept
///     positional for source and binary compatibility; all diagnostics are additive init-only metadata.
/// </summary>
public sealed record MvCatchUpResult(int AppliedEvents, bool ReachedUnsafeWindow, string? LastAppliedSortableUniqueId = null)
{
    /// <summary>
    /// Authoritative progress already known at the completed operation boundary. Null preserves compatibility for
    /// custom executors that have not opted into G24 status publication.
    /// </summary>
    public MvProjectionStatusSnapshot? ProjectionStatus { get; init; }

    /// <summary>Typed outcome observed before any lifecycle/active-status overlay is applied.</summary>
    public MvCatchUpOutcome Outcome { get; init; } = AppliedEvents > 0
        ? MvCatchUpOutcome.Progressed
        : ReachedUnsafeWindow
            ? MvCatchUpOutcome.UnsafeWindow
            : MvCatchUpOutcome.Empty;

    /// <summary>Secret-free machine-readable failure code, when the operation did not complete normally.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Safe diagnostic text for operators; provider secrets are never copied here.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Whether the caller may retry this exact kind of failure from a fresh boundary.</summary>
    public bool IsRetryable { get; init; }

    /// <summary>Time at which the failure/no-progress observation was recorded.</summary>
    public DateTimeOffset? ObservedAtUtc { get; init; }

    /// <summary>Event count associated with a typed batch-safety failure, when one was observed.</summary>
    public int? EventCount { get; init; }

    public bool IsFailure => Outcome is
        MvCatchUpOutcome.FailedRead or
        MvCatchUpOutcome.PermanentUnsupported or
        MvCatchUpOutcome.RetryableFailure;
}
