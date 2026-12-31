# Materialized View Basics

> **Navigation**
> - [Core Concepts](01_core_concepts.md)
> - [Getting Started](02_getting_started.md)
> - [Commands, Events, Tags, Projectors](03_aggregate_command_events.md)
> - [MultiProjection](04_multiple_aggregate_projector.md)
> - [Query](05_query.md)
> - [Command Workflow](06_workflow.md)
> - [Serialization & Domain Types](07_json_orleans_serialization.md)
> - [API Implementation](08_api_implementation.md)
> - [Client UI (Blazor)](09_client_api_blazor.md)
> - [Orleans Setup](10_orleans_setup.md)
> - [Storage Providers](11_storage_providers.md)
> - [Testing](12_unit_testing.md)
> - [Common Issues and Solutions](13_common_issues.md)
> - [ResultBox](14_result_box.md)
> - [Value Objects](15_value_object.md)
> - [Deployment Guide](16_deployment.md)
> - [Cold Events and Catch-up](19_cold_events.md)
> - [Materialized View Basics](20_materialized_view.md) (You are here)
> - [Unsafe Window Materialized View](21_unsafe_window_materialized_view.md)
> - [External Values](25_external_values.md)

Materialized views are database-backed read models for DCB. Instead of keeping the read model only in Orleans memory,
Sekiban can apply the ordered event stream into SQL tables and let the application query those tables directly.

## What Problem Does It Solve?

MultiProjection is still the default read-model path in DCB. Materialized views are useful when you need:

- SQL paging, filtering, and sorting over large lists
- direct table access from dashboards, BI tools, or external services
- a relational representation that can be indexed independently from the event store
- a read model that survives Orleans grain deactivation without snapshot-specific query code

Use MultiProjection when reads are fully inside Sekiban. Use materialized views when the read side must be exposed as a
database.

## Runtime Shape

The current runtime is split into provider-neutral core plus provider packages:

- `Sekiban.Dcb.MaterializedView`
  Core contracts such as `IMaterializedViewProjector`, `IMvInitContext`, `IMvApplyContext`, `MvRegistryEntry`, and the
  catch-up worker.
- `Sekiban.Dcb.MaterializedView.Postgres`
  PostgreSQL implementation for table registration, row access, registry persistence, and event application.
- `Sekiban.Dcb.MaterializedView.SqlServer`
  SQL Server implementation for registry persistence and ordered event application.
- `Sekiban.Dcb.MaterializedView.MySql`
  MySQL implementation for registry persistence and ordered event application.
- `Sekiban.Dcb.MaterializedView.Sqlite`
  SQLite implementation for registry persistence and ordered event application.
- `Sekiban.Dcb.MaterializedView.Orleans`
  Orleans grain orchestration, startup activation, and `IMvOrleansQueryAccessor`.

The event source of truth is still the DCB event store. Materialized views are downstream projections from that store.

The event source and the materialized-view target are separate dependencies. The source provider may be PostgreSQL,
Cosmos DB, DynamoDB, SQLite, or another `IEventStore` implementation, while the target executor writes to the
database registered by the materialized-view provider.

## High-Level Flow

1. A DCB command writes an event to the global event store.
2. The materialized view runtime reads ordered events from the store.
3. A projector translates each event into SQL statements.
4. The registry records the current catch-up position and active version.
5. Orleans coordinates stream delivery, buffering, and refresh.
6. The application queries the resulting database table.

This means correctness still depends on ordered event application, not on ad-hoc SQL updates.

## Passive Projection Status

Classic materialized views publish their progress through the existing G24 `IProjectionStatusReader` and
`ISerializedProjectionStatusReader` surfaces. No materialized-view-specific reader or target-database status table is
created. The publisher writes to the status store supplied by the event-source provider (PostgreSQL, Cosmos DB,
DynamoDB, or SQLite).

```mermaid
flowchart LR
    R[G26 truth already observed during normal MV work] --> C[In-memory runtime snapshot]
    W[Hosted worker or started Orleans grain] -->|dedicated best-effort heartbeat| C
    C --> P[G24 source-side status store]
    P --> T[IProjectionStatusReader]
    P --> S[ISerializedProjectionStatusReader V1]
    T -. passive read; no grain call .-> C[Caller]
    S -. passive read; no grain call .-> C
```

Use `MvProjectionStatusIdentity.Create(viewName, viewVersion)` to obtain the exact `ProjectorName` and
`ProjectorVersion` filters. The identity is stable and collision-free for punctuation and Unicode names. The worker or
grain always publishes under its already validated, exact service id.

The mapping is fail-closed:

| G26 truth/lifecycle | G24 phase | `IsCaughtUp` eligibility |
| --- | --- | --- |
| `Unknown` | `unknown` | never |
| Known + `Initializing` | `starting` | never |
| Known + `CatchingUp` | `catchingUp` | never |
| Known-zero/nonzero + `Ready` | `caughtUp` | only when the normal G24 freshness, remaining-count, fault, and conflict checks also pass |
| Known-zero/nonzero + `Active` | `active` | only when the same G24 checks pass |
| Known + `Retired` | `stopped` | never |
| `Faulted` | `faulted` | never |

Known-zero carries `SortableUniqueId.MinValue`; it is not represented as `Unknown`. Publication is not performed by
event-apply, stream, query, or reader hot paths. Hosted workers publish after a catch-up cycle, and Orleans starts a
separate publisher timer only after `EnsureStartedAsync`. Status reads therefore do not activate an MV grain. Writes
are best-effort, independently timed out, and use generic secret-free failure diagnostics; publication failure does not
stop event application or queries. The heartbeat consumes only the runtime's cached authoritative snapshot: neither
the heartbeat nor either G24 reader resolves, opens, or queries the materialized-view target database.

## Registering the Runtime

Typical registration in an Orleans host looks like this:

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.BatchSize = 100;
    options.PollInterval = TimeSpan.FromSeconds(1);
});

builder.Services.AddMaterializedView<WeatherForecastMvV1>();

builder.Services.AddSekibanDcbMaterializedViewPostgres(
    builder.Configuration,
    connectionStringName: "DcbMaterializedViewPostgres",
    registerHostedWorker: false);

builder.Services.AddSekibanDcbMaterializedViewOrleans();
```

Source: `internalUsages/DcbOrleans.WithoutResult.ApiService/Program.cs`

Notes:

- `AddSekibanDcbMaterializedView` registers shared options.
- `AddMaterializedView<TView>` registers one projector.
- `AddSekibanDcbMaterializedViewPostgres` wires the registry and executor.
- `AddSekibanDcbMaterializedViewSqlServer`, `AddSekibanDcbMaterializedViewMySql`, and `AddSekibanDcbMaterializedViewSqlite`
  provide the same classic MV runtime for their respective databases.
- `AddSekibanDcbMaterializedViewOrleans` adds Orleans-side activation and query access.

Provider-specific registration examples:

```csharp
builder.Services.AddSekibanDcbMaterializedViewSqlServer(configuration, "DcbMaterializedViewSqlServer");
builder.Services.AddSekibanDcbMaterializedViewMySql(configuration, "DcbMaterializedViewMySql");
builder.Services.AddSekibanDcbMaterializedViewSqlite(configuration, "DcbMaterializedViewSqlite");
```

### Service-scoped event sources

Every materialized-view catch-up worker must be bound to one exact, non-empty service id. In a process that hosts more
than one service, disable the provider's automatic worker and register one immutable worker per service:

```csharp
builder.Services.AddSekibanDcbMaterializedView();
builder.Services.AddMaterializedView<WeatherForecastMvV1>();

// Event source and MV target can use different backends/connections.
builder.Services.AddSekibanDcbPostgres(sourceConnectionString);
builder.Services.AddSekibanDcbMaterializedViewPostgres(
    targetConnectionString,
    registerHostedWorker: false);

builder.Services.AddSekibanDcbMaterializedViewWorkerForService("orders");
builder.Services.AddSekibanDcbMaterializedViewWorkerForService("billing");
```

The standard PostgreSQL, Cosmos DB, DynamoDB, and SQLite event-store registrations provide `IEventStoreFactory`. Each
of the four classic target executors resolves `CreateForService(serviceId)` before reading events, so two services
sharing one source backend cannot consume one another's events. A custom event source can use the compatible executor
constructor that accepts `IEventStore`; it must still provide an explicit service identity.

Orleans grain keys carry the same identity. Build a key with
`MvGrainKey.Build("orders", "WeatherForecast", 1)`; the grain validates and forwards that exact service id to the
executor before stream setup or store access.

For a deliberately single-service legacy deployment only, opt into the literal default explicitly:

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.ServiceId = DefaultServiceIdProvider.DefaultServiceId;
    options.AllowDefaultServiceId = true;
});
```

Do not rely on an implicit `default` identity for an ordinary multi-service registration. Missing, blank, default, or
mismatched identities are rejected before materialized-view infrastructure or event-store I/O.

Projectors still emit SQL directly. For portable projectors, branch on `ctx.DatabaseType` and emit the SQL dialect that
matches the selected provider. The Azure templates show the same projectors for SQL Server and for PostgreSQL: generate a
project with `--ViewDatabase sqlserver` and one with `--ViewDatabase postgres`, and compare them. Unsafe Window MV also has
a registration for each of the four databases; see [Unsafe Window MV](21_unsafe_window_materialized_view.md#registration).

## Writing a Projector

A materialized view projector implements `IMaterializedViewProjector`.

```csharp
public sealed class WeatherForecastMvV1 : IMaterializedViewProjector
{
    public string ViewName => "WeatherForecast";
    public int ViewVersion => 1;

    public MvTable Forecasts { get; private set; } = default!;

    public async Task InitializeAsync(IMvInitContext ctx, CancellationToken cancellationToken = default)
    {
        Forecasts = ctx.RegisterTable("forecasts");
        await ctx.ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS {Forecasts.PhysicalName} (
                forecast_id UUID PRIMARY KEY,
                location TEXT NOT NULL,
                forecast_date DATE NOT NULL,
                temperature_c INT NOT NULL,
                summary TEXT NULL,
                is_deleted BOOLEAN NOT NULL DEFAULT FALSE,
                _last_sortable_unique_id TEXT NOT NULL,
                _last_applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """, cancellationToken: cancellationToken);
    }

    public Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(
        Event ev,
        IMvApplyContext ctx,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MvSqlStatement>>([]);
}
```

Source: `internalUsages/Dcb.Domain.WithoutResult/MaterializedViews/WeatherForecastMvV1.cs`

Projector responsibilities:

- `InitializeAsync`
  Register logical tables and issue `CREATE TABLE` / `CREATE INDEX` statements.
- `ApplyToViewAsync`
  Translate one event into one or more SQL statements.

## SQL Parameters and Nullable Values

`MvParamConverter` preserves the distinction between an absent parameter and a present parameter whose value is null.
An anonymous object such as `new { Summary = nullableSummary }` serializes a null value as
`MvParamKind.Null` with no `ValueJson`, then maps it back to CLR `null` at the Dapper boundary. Dapper and the selected
provider can therefore infer SQL `NULL` from the target column or SQL expression:

```csharp
return new MvSqlStatement(
    $"UPDATE {Forecasts.PhysicalName} SET summary = @Summary WHERE forecast_id = @ForecastId",
    new { ForecastId = forecastId, Summary = nullableSummary });
```

Do not pass `DBNull.Value` from application projector parameters; explicit `DBNull` input is unsupported. Passing no
parameter object still means that no parameters are sent, and non-null values retain their existing CLR/wire kinds.
Malformed non-null wire parameters (a non-`Null` kind with missing `ValueJson`) remain errors rather than being treated as
SQL `NULL`.

The wire contract supplies an untyped SQL `NULL`, not a typed-null extension. Nullable text and query shapes that give
the provider an inferable type are supported. UUID, timestamp, binary, and other non-text shapes are provider/query
characterizations: add an explicit SQL cast or another type context when required, and measure the result.
The multi-provider regression measures both the cast query shape and an uncast statement shape through a returned
`MvSqlStatement` executed by the `NativeMvApplyHost`/`MvExecutor` path. It seeds a matching row and reads it back after
the nullable update, so a supported result proves persisted SQL `NULL`. PostgreSQL uses
`SELECT CAST(@UuidValue AS uuid), CAST(@TimestampValue AS timestamptz), CAST(@BytesValue AS bytea)` and
`UPDATE ... SET uuid_probe = @UuidValue, timestamp_probe = @TimestampValue, bytes_probe = @BytesValue`, while SQL Server
uses `SELECT CAST(@IntValue AS int), CAST(@BytesValue AS varbinary(max))` and
`UPDATE ... SET int_probe = @IntValue, bytes_probe = @BytesValue`. In the current SQL Server 2022 fixture, the uncast
`varbinary(max)` statement is provider-limited and measures the exact
`Microsoft.Data.SqlClient.SqlException`: `Implicit conversion from data type nvarchar to varbinary(max) is not allowed. Use the CONVERT function to run this query.`
The characterization retains that provider exception after the catch-up boundary, outside the event transaction. An uncast `UPDATE` assignment has column type context
and is measured separately from a query such as PostgreSQL `SELECT @P`; the latter returned SQL `NULL` in the current
PostgreSQL 16.15 fixture, but remains untyped and must not be assumed portable.

## Pre-Provisioned Schema and Host-Owned SQL Policy

Initialization keeps the historical `CreateOrEnsure` behavior by default. Hosts that provision database objects through
deployment migrations can select `VerifyOnly`:

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.InitializationMode = MvInitializationMode.VerifyOnly;
    options.SqlStatementPolicy = MyHostSqlPolicy.Instance;
});
```

Verify-only derives its bindings and required schema from the declarative contract before it enters the projector
initialization path. It calls the provider's dedicated `IMvReadOnlyMvInspector` for catalog and registry reads only;
`IMvApplyHost.InitializeAsync`, `EnsureInfrastructureAsync`, normal write connections, registration, transactions, and
commits are not fallback paths. A compatible deployment must therefore provision both framework registry tables and
the projector tables, including the registry binding rows. A missing or incompatible binding is a typed failure and is
never seeded automatically. The zero-DDL guarantee covers Sekiban-owned connections; arbitrary user/projector code is
outside that process boundary.

Verify-only remains isolated after the schema gate succeeds. Target-checkpoint capture, empty-history catch-up, public
refresh, and event-apply are mutating commands and fail at their public boundary with the secret-free typed
`MvTransitionNotAllowedException`; activation and forced reverse return
`MvActivationFailureReason.TransitionNotAllowed`. Observations remain legal reads. Registry writes are not a
success-path fallback. The executor and Orleans grain also avoid normal projector initialization, subscriptions,
refresh timers, and write-oriented registry connections in this mode. The dedicated inspector owns its read-only route: SQLite opens with
`Mode=ReadOnly`, PostgreSQL uses `default_transaction_read_only=on`, MySQL starts a read-only transaction session, and
SQL Server uses an explicit inspection principal. Registry entries, the active pointer, and catalog metadata are read
through that inspector only. SQL Server does not use `ApplicationIntent=ReadOnly` as an enforcement mechanism on a
standalone instance: configure `MvOptions.SqlServerInspectionConnectionString` with a distinct least-privilege
inspection principal (for example, a database user in `db_datareader` with no DML or DDL permissions plus the
non-writing catalog metadata visibility needed by the contract, such as database `VIEW DEFINITION`). Verify-only
fails with a typed `UnsupportedProviderCapability` failure before catalog inspection when that capability is absent or
cannot be established. The provider catalog allowlist is read-only; SQLite metadata uses table-valued PRAGMA catalog
functions rather than mutating PRAGMA statements, and derives declared lengths/precision/scale and generated
expressions where SQLite exposes them.

### VerifyAndExecute (pre-provisioned execution)

`VerifyAndExecute = 2` is the mode for a host that owns schema deployment but wants the normal materialized-view
lifecycle to execute against that already-provisioned database. It performs the same declarative schema verification as
`VerifyOnly`, but it never creates/ensures infrastructure or seeds registry bindings. It then permits projector DML,
checkpoint/status updates, and the active-pointer CAS only through an explicit enforced policy:

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.InitializationMode = MvInitializationMode.VerifyAndExecute;
    options.SqlStatementPolicyMode = MvSqlStatementPolicyMode.Enforced;
    options.SqlStatementPolicy = MyHostSqlPolicy.Instance;
});
```

An absent policy, `Legacy` policy mode, or the compatibility allow-all policy produces the typed
`MvVerifiedExecutionConfigurationException` before a store, source, connection, or projector is touched. Unknown
numeric mode values also fail closed before work starts. The mode matrix is intentionally small:

| Mode | Verify schema | Ensure / DDL / registry seed | Projector DML | Lifecycle DML |
| --- | --- | --- | --- | --- |
| `CreateOrEnsure` (0) | no | yes | yes | yes |
| `VerifyOnly` (1) | yes | no | typed refusal | typed refusal |
| `VerifyAndExecute` (2) | yes | no | yes, `Enforced` + explicit policy | yes, `Enforced` + explicit policy |

For PostgreSQL, provision objects with an owner/migration role and grant the runtime role only the required DML and
catalog visibility; do not grant schema creation or object ownership. A typical deployment grants `USAGE` on the
schema plus `SELECT`, `INSERT`, `UPDATE`, and `DELETE` on the named MV and framework-registry tables (and sequence
usage where applicable), while `CREATE`, `ALTER`, and `DROP` remain denied. The integration proof uses such a real
PostgreSQL role and negative controls for all three DDL verbs. No connection strings, passwords, SQL values, or other
secrets are emitted as evidence.

In mode 2, the executor collects and authorizes the whole apply batch before its first projector DML or registry
command. A policy rejection therefore leaves view rows, registry checkpoint/status, and the active pointer unchanged;
a deny test is expected to become red if a future implementation executes before authorization.

State-reading projectors have one additional whole-batch boundary. After duplicate and current-position filtering, a
`VerifyAndExecute` batch containing more than one event rejects `QueryRowsAsync`,
`QuerySingleOrDefaultAsync`, `ExecuteScalarJsonAsync`, and their typed row-mapper extensions through the typed
`MvStateReadingBatchNotSupportedException`. The exception exposes the observed `EventCount`; no provider query is
issued. This guard is latched even when a projector catches the exception and returns fallback statements, and the
executor rethrows it before policy authorization, projector DML, or registry checkpoint mutation. A single-event
state read remains supported, as does a query-free multi-event projector. The executor does not split, retry, or
silently fall back to a different projector path.

When the Orleans catch-up boundary observes this condition, it returns the permanent unsupported outcome with the
stable error code `state-reading-batch-not-supported`, the safe diagnostic message, and the event count. The grain
halts visibly with `CatchUpHalted`, leaves the last error observable, and does not synthesize completion or replay.

Callers can configure catch-up with `BatchSize = 1`, and explicit one-event direct calls remain supported. `BatchSize`
is an executor-wide `MvOptions` setting, so `1` folds events sequentially one at a time and trades throughput for one
transaction per event. The guard covers reads made through the framework query ports; it does not detect or control
arbitrary external effects or external-service reads performed by custom user code.

Projectors that support verify-only initialization describe their target schema with the additive, format-versioned
`MvSchemaContract`/`IMvSchemaRequirementsProvider` contract (format version `1`):

```csharp
public IReadOnlyList<MvSchemaTableRequirement> GetSchemaRequirements(
    MvDbType databaseType,
    IMvTableBindings tables) =>
[
    new(
        "forecasts",
        tables.GetPhysicalName("forecasts"),
        [
            new("forecast_id", MvSchemaTypeFamily.Guid, false),
            new("location", MvSchemaTypeFamily.String, false),
            new("forecast_date", MvSchemaTypeFamily.DateTime, false),
            new("temperature_c", MvSchemaTypeFamily.Integer, false),
            new("summary", MvSchemaTypeFamily.String, true)
        ],
        ["forecast_id"])
];
```

The verifier reports all mismatches in deterministic order. In addition to type, nullability, and primary-key shape, the
contract can describe normalized defaults, required indexes (ordered columns and uniqueness), generated-column
semantics and expression, character size, and numeric precision/scale. The provider-neutral checks are mapped to native
metadata by PostgreSQL, MySQL, SQL Server, and SQLite. A missing table/column, incompatible type/nullability/key or
metadata, missing schema contract, or
unsupported metadata capability throws the typed `MvInitializationException` with an
`MvInitializationFailureReason`. These failures happen before event reads, view writes, registry mutation, catch-up,
or activation. A host that has not opted into the schema contract therefore fails closed in verify-only mode.

The compatibility proof includes a binary consumer restored against the published `10.14.1` package and then run
without recompilation against the branch assembly; see
[`Sekiban.Dcb.MaterializedView.BinaryConsumer`](../../dcb/tests/Sekiban.Dcb.MaterializedView.BinaryConsumer/README.md).

Every projector-supplied initialization and apply statement is also presented to the host-owned
`IMvSqlStatementPolicy` before provider execution. `MvSqlStatementContext` contains the exact service id, view name and
version, `Initialization` or `Apply` phase, the exact `ProjectorInitialize`/`ProjectorApply`/`ProjectorQuery` origin,
provider `DatabaseType`, logical/physical table bindings, SQL text, and parameter metadata. A policy can return an
optional rule id with `MvSqlPolicyDecision.Allow(ruleId)` or `Reject(reason, ruleId)`:

```csharp
public sealed class MyHostSqlPolicy : IMvSqlStatementPolicy
{
    public static MyHostSqlPolicy Instance { get; } = new();

    public ValueTask<MvSqlPolicyDecision> EvaluateAsync(
        MvSqlStatementContext context,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(
            context.Phase == MvSqlStatementPhase.Initialization
                ? MvSqlPolicyDecision.Reject("Initialization SQL is migration-owned.")
                : MvSqlPolicyDecision.Allow());
}
```

Rejection is typed as `MvSqlPolicyRejectedException`; its safe failure contains the service/view/version, phase, exact
origin, provider, rule id, statement index/batch size, and SQL fingerprint, but does not copy SQL or parameter values
into the failure. Initialization rejection occurs before `EnsureInfrastructureAsync` or a provider command. Apply
rejection rolls back the event transaction before any projector statement or registry checkpoint is committed. In
`Legacy` mode, existing raw `Connection`/`Transaction` access remains source-compatible.
Hosts that need a hard SQL boundary opt into `Enforced` mode:

```csharp
options.SqlStatementPolicyMode = MvSqlStatementPolicyMode.Enforced;
```

Enforced mode wraps `QueryRowsAsync`, `QuerySingleOrDefaultAsync`, and `ExecuteScalarJsonAsync` before the provider
port, removes raw connection/transaction exposure, and preflights every statement in an initialization or apply batch
before the first statement executes. `VerifyAndExecute` additionally makes this an all-or-nothing whole-event-batch
boundary. Missing policy, policy faults, invalid decisions, and denials fail closed with
typed reasons; cancellation remains `OperationCanceledException`. SQL is treated as opaque text by the runtime, so a
host allowlist must reject mutating CTEs, comments, or multi-statement text according to its own policy.

The hosted worker uses the same central initialization gate. In verify-only mode it publishes a faulted verification
status and waits for the configured retry interval until verification succeeds; after success it stops instead of
silently entering a mutating catch-up lifecycle. It never falls back to ensure mode.

During catch-up, the hosted worker stops only the view that reaches `MaxConsecutiveFailuresBeforeStop` or throws
`NotSupportedException` (immediate stop). That view stays stopped until the host restarts. Other views continue
in the same cycle, and the worker publishes the stopped view's `Faulted` status at the next due heartbeat.
The worker exits when at least one view has stopped and no running views remain. Retired views are removed
and do not count as stopped.

### dcb-v10.15.0 migration note

`VerifyOnly` command calls that previously appeared to succeed with zero work now fail typed. Hosts that need a
pre-provisioned worker to execute must deliberately move to `VerifyAndExecute`, supply an enforced non-allow-all
policy, and grant only DML to its database role. Existing `CreateOrEnsure`, existing CLR method signatures, and enum
values 0/1 remain unchanged.

The package default remains `CreateOrEnsure` plus `Legacy` and `MvAllowAllSqlStatementPolicy`, preserving existing
callers that do not opt into the new boundary.

## Idempotency and Ordering

Idempotent projector SQL remains defence in depth for replay and event redelivery, including within one Orleans
cluster (see [Grain directory and duplicate activations](10_orleans_setup.md#grain-directory-and-duplicate-activations)).
Distinguish two kinds of rows:

- **Last-write-wins rows** (the row reflects the latest event): use the `_last_sortable_unique_id` guard below so that
  an older redelivery cannot overwrite newer state. An upsert that is idempotent only for the same event is not
  enough.
- **Accumulating rows** (counters, sums, appended lists): a latest-sortable-ID guard alone can drop an older increment
  when overlapping activations apply events out of order. Record applied event IDs in a ledger table in the same
  transaction (and skip events already recorded), or recompute the aggregate from source rows instead of applying
  blind increments such as `count = count + 1`.

Catch-up transactions lock the view's registry rows in `logical_table` order before any target-row SQL. PostgreSQL
and MySQL use `FOR UPDATE`, SQL Server uses `UPDLOCK, HOLDLOCK`, and SQLite uses the activation-style no-op UPDATE
write fence before reading. This order matches activation's `ORDER BY view_version, logical_table` registry locks
(SQLite fences the whole service/view). Projector SQL and checkpoint updates share the locked transaction.

The locked position must equal the batch's starting position. Both use the same normalization: Unknown/LegacyNull
become null, KnownZero becomes `SortableUniqueId.MinValue`, and the first non-null known position wins. An initial
empty-batch write compares against that helper applied to the original registry snapshot that drove the empty decision,
even when status truth is Unknown because a newly added logical table has no checkpoint.

A losing Mode 2 (`VerifyAndExecute`) batch rolls back and reports `MvCatchUpOutcome.Superseded` with zero applied events.
Mode 1 (`CreateOrEnsure`) checks each event against the position it last committed. A conflict after a committed prefix
reports `Progressed`, that prefix's count, and its last applied ID; a conflict before the first commit is `Superseded`.
Superseded consumes neither the failure counter nor the stall budget. Three consecutive conflicts with the same
normalized starting position become a retryable failure (`apply-superseded-without-progress`); a position change or a
non-conflict observation resets the sequence. The hosted worker waits its normal poll interval after Superseded.

`MvApplySource.Stream` skips only the position comparison and Superseded handling. It still locks registry rows before
target rows, but duplicate stream payloads require idempotent projector SQL. The Orleans grain uses stream hints only
to wake catch-up. This guard does not reject stale active generations; generation fencing remains a follow-up.
`IMvRegistryStore.SupportsApplyLocking` is false by default and true for all four built-in providers. A store that
does not support locking degrades to unguarded apply, with one warning per executor; concurrent appliers can then
double-apply events. Implement `LockEntriesForApplyAsync` and report `SupportsApplyLocking = true` to retain the guard.
Decorators MUST forward both `SupportsApplyLocking` and `LockEntriesForApplyAsync`; otherwise they silently lose the
guard. Existing protected executor signatures remain available. The protected `CompleteCatchUpAsync` path compares
against the snapshot's `OriginalEntries`. A manually constructed snapshot supplies its checkpoint as the expectation;
actual registry entries are always read separately for table bindings.

Materialized views must be safe to replay. The usual pattern is:

- keep `_last_sortable_unique_id` on every row
- update a row only when the incoming sortable id is newer
- treat the event store ordering as the source of truth

Example:

```sql
UPDATE some_table
SET value = @Value,
    _last_sortable_unique_id = @SortableUniqueId
WHERE id = @Id
  AND _last_sortable_unique_id < @SortableUniqueId;
```

This lets catch-up and live stream delivery converge on the same final state.

### Classic Orleans notification-driven catch-up (SEK-G57)

In classic Orleans mode 1, a stream payload is a durable receipt and wake-up hint, not inline application input. The
grain records only bounded scalar hint state and then reads the service-scoped event store in strict ascending
sortable-id order, applying at most one `BatchSize` batch at a time. A single-flight guard prevents overlapping
catch-up cycles. A legitimate zero-row catch-up result advances the catch-up boundary when appropriate and does not
stop the durable read from continuing to the next batch; the public caller-sequenced `ApplySerializableEventsAsync`
boundary and its direct stream zero-row semantics are unchanged.

Catch-up reports explicit progress, empty, unsafe-window, no-progress, failed-read, retryable-failure, and permanent
unsupported outcomes. Empty/unsafe observations for a newer hint are deferred while the event is inside `SafeWindowMs`.
Only a safe-eligible, successful empty/unsafe observation consumes `CatchUpStallThreshold`; failed reads and retryable
failures pause that budget and retain the hint for diagnostics. Retryable failures are bounded by
`MaxConsecutiveFailuresBeforeStop`; permanent or exhausted failure halts with `CatchUpHalted`, preserving the error,
hint sortable id, and observation time without fabricating Active or completed lifecycle state. Explicit `RefreshAsync`
or fresh activation is the retry boundary after a halt. Hint re-entry does not set the lifecycle-settlement flag;
activation and `RefreshAsync` remain the settlement boundaries.

G58 extends this notification-driven baseline with periodic no-hint idle polling and settled-epoch invalidation.
Historical repair, cursor rewind and automatic generation switching remain explicit operational actions.

### Classic Orleans idle recovery and settled epochs (SEK-G58)

The catch-up timer keeps a running view active even when idle. Set `PollInterval` shorter than the Orleans
collection age so the timer fires before collection. Orleans may collect halted, retired or verify-only views.

After settlement, the grain continues to probe the durable event store without requiring a new stream notification.
Views follow the stream; the idle probe only finds events whose notification was lost. It runs every
`MvOptions.IdleProbeInterval`, 60 seconds by default, and no faster than `max(PollInterval, max(0, SafeWindowMs))`.
Pending hints and active work use `PollInterval`, so the option does not change how fast a notified event is applied.
A probe that finds an event still inside the safe window is followed by the next one after that shorter interval.
Up to 11.2.1 the probe always used the shorter interval, 5 seconds by default.

- Each probe reads the event store once per view. On stores that charge per read (Cosmos DB, DynamoDB) a short interval
  costs money while nobody uses the application.
- A longer interval delays an event whose notification was lost. An idle grain also notices a change of the active
  version, generation or target made elsewhere at the next probe, notification or `RefreshAsync`.
- `IdleProbeInterval = TimeSpan.Zero` gives the interval of 11.2.1.
- Only the Orleans grain uses the option. The hosted worker has no notifications and reads every `PollInterval`.
- An unsafe-window view has no notifications either and reads every second when idle. Pass a longer `idleDelay` to its
  registration, for example `AddSekibanDcbUnsafeWindowMvSqlServer`, on a store that charges per read; new events then
  appear in the view up to that much later.

The default `SafeWindowMs` remains 5000. The probe is not an absolute latency guarantee. Each tick retains G57's `BatchSize` limit, scalar hint state, single-flight guard and process
semaphore. Failed reads, unsafe-window waits and permanent or exhausted failures retain their existing distinct
outcomes and halt diagnostics; an idle probe cannot fabricate successful completion.

The settled epoch includes the exact serving version, active generation, registry current/target checkpoint truth
and lifecycle state. Duplicate hints and unchanged idle observations reuse the settled epoch. A changed epoch or
explicit `RefreshAsync` requires guarded settlement again, preserving G57's registry/pointer locks, eligibility,
failure and supersession checks.

Recovery tests distinguish durable receipt before application from application committed before restart. A new
activation can discover unapplied durable events without another notification, and already committed events must
not be replayed. These guarantees assume one writer per view and a visible safe prefix; they do not establish
distributed exactly-once delivery. Receipt metadata remains separate from CatchUp application provenance. The
public apply API, hosted worker and other materialized-view modes keep their existing contracts.

## Materialized View Registry

The runtime stores operational metadata per logical table:

- service id
- view name and active version
- logical table name and resolved physical table
- current position / last sortable unique id
- applied event version count
- last stream-applied and catch-up-applied sortable ids

`MvRegistryEntry.CurrentCheckpointTruth` and `TargetCheckpointTruth` are the authoritative checkpoint values. Each value is
explicitly `Known` or `Unknown` and carries its provenance (for example, an applied event or an authoritative empty
history). A known zero uses `SortableUniqueId.MinValue`; it is not the same state as unknown. The nullable
`CurrentPosition` and `TargetPosition` properties remain for source compatibility and display of legacy rows, but they are
not used to make a readiness or ordering decision on their own.

The four relational providers store this truth in additive checkpoint columns and migrate existing registry tables without
discarding rows. A legacy null column decodes as `Unknown(LegacyNull)`. Invalid serialized truth is rejected as a typed
`MvCheckpointMalformedException`; comparisons and readiness checks fail closed whenever either side is unknown or malformed.

This metadata is used to:

- discover the active physical table
- report status to operators
- decide whether a view is catching up, ready, or active

### Authoritative activation (SEK-G27)

An MV version is not active merely because initialization succeeded or because no active row exists. The activation
boundary first captures the event-store head as a `Known` target with
`MvCheckpointProvenanceKind.AuthoritativeTargetCapture`. The candidate must then have matching service/view/version
identity, `Ready` lifecycle, `Known` current and target truth, non-legacy provenance, and a current checkpoint at or
after the captured target. Unknown, malformed, stale, behind, faulted, or unsafe candidates are rejected without
changing the active pointer. G24 sampled status and event counts are diagnostics only; they are never cutover evidence.

The four relational registry stores expose `TryActivateAsync`. It compares the expected active version and monotonic
generation together with the exact candidate checkpoint snapshot inside one provider transaction. A conflicting or
superseded attempt returns a typed conflict and leaves the former pointer unchanged. Initial activation uses this same
capture, eligibility, and compare-and-switch path, so absence of an active row is only an expected input—not an
authorization.

### Parallel generations, switching, and rollback (SEK-G29)

`IMvGenerationCoordinator` prepares and switches one exact `(service, view)` at a time. Preparing N+1 uses the existing
per-version apply engine and does not clear, share a checkpoint with, or stop the active N generation. An ordinary
`SwitchAsync` is the only forward or reverse path: it applies the SEK-G27 authoritative eligibility rules and the
provider's atomic active-version/generation compare-and-switch. A failed, stale, or concurrent request leaves the active
pointer unchanged. The previous generation and its physical tables remain available for diagnostics and an eligible
ordinary reverse switch.

`MvOrleansQueryAccessor.GetAsync` resolves the active pointer once at the start of an ordinary read and returns entries
and the Orleans grain for that version. Use the separately named `GetPinnedAsync` only for explicit version diagnostics;
passing a projector version to `GetAsync` does not override ordinary active routing.

Break-glass rollback is deliberately a different API: `ForceReverseAsync`. It is reverse-only and may waive only
checkpoint freshness/truth. The retained version must exist with the exact service/view/version identity and a safe
`Ready` lifecycle, and the expected active version plus generation are still fenced atomically. A forced switch durably
records `switch_kind=forced`, the operator-supplied reason, and timestamp. That metadata is pushed through the existing
G24 typed and V1 serialized observation surfaces on the lifecycle publication seam; reading it never opens or queries
the MV target database. There is no forced-forward flag or mode on the ordinary API.

### Active-version refresh and atomic status restoration (SEK-G57)

An already-serving version remains `Active` while it replays events after a refresh or restart. The runtime does not
persist a generic `CatchingUp` downgrade for the serving version; the provider status update is also guarded against a
race with an active pointer for the same version. A non-serving candidate may still move through `CatchingUp` and
`Ready`, and ordinary cutovers, faults, and retirements retain their normal lifecycle transitions. G24 publication is
independent of this target-registry lifecycle rule.

The additive `IMvRegistryStore.TryRestoreActiveStatusAsync` boundary repairs a serving version without changing its
active pointer or generation. Its request pins the exact service/view/version, active generation, complete table count,
logical and physical table identities, allowed lifecycle statuses, a minimum current checkpoint truth, and the exact
authoritative target truth. Inside one provider transaction the complete registry row set is locked in deterministic
order before the active pointer is locked. The provider then verifies the pointer generation, exact target truth, and a
current truth that is Known, non-legacy, monotonic relative to the request, and at or beyond the target. Only
`CatchingUp` and `Ready` rows are changed to `Active`; existing `Active` rows and every checkpoint, position, count,
and wire field are preserved. Missing, faulted, unknown, recaptured, regressed, or mismatched rows roll back and do
not synthesize completion. Older custom stores receive the additive default `NotSupportedException`; the runtime keeps
the serving lifecycle unchanged and does not fall back to a `Ready` write.

The four providers use their native serialization boundary: PostgreSQL and MySQL use ordered `FOR UPDATE` row locks,
SQL Server uses `UPDLOCK, HOLDLOCK`, and SQLite uses an ordered registry write fence because it has no row-level lock
primitive. A local deadlock, serialization, or SQLite busy/locked outcome is retried with a fresh connection and a
fresh read, up to the finite request bound; exhaustion is returned as a typed retryable result. A caller-owned
transaction uses a savepoint and rolls back to it on rejection, cancellation, or provider failure. `VerifyOnly` never
invokes this lifecycle mutation.

### Explicit historical recovery (SEK-G58)

Durable reads take the lowest ascending limited prefix strictly after the current cursor. An event becoming visible
at or below that cursor is not automatically detected or repaired; SUID is not a distributed commit sequence.

For historical correction, register the candidate projector/version and run `PrepareGenerationAsync`. Compare the
candidate content and checkpoint with durable events, then use a separately authorized `SwitchAsync` after eligibility
verification. Candidate preparation does not move the serving pointer or repair the serving generation in place.
The N+1 acceptance test checks corrected candidate content while the serving pointer, checkpoint and corruption
remain unchanged. No cursor rewind, table deletion/reset or automatic version selection is introduced.

## Apply-time own-table bindings

The native apply host exposes the additive `IMvApplyTableBindings` capability on each apply context. It is an
immutable, per-invocation snapshot of the logical-to-physical bindings owned by that host; it is not a second table
registration API and it does not change `IMvTableBindings`, `IMvApplyContext`, or existing constructors. A projector
that needs its own physical names can use the optional capability and fail before emitting SQL when a binding is absent:

```csharp
if (ctx is not IMvApplyTableBindings ownTables ||
    !ownTables.TryGetPhysicalName("orders", out var ordersTable))
{
    throw new InvalidOperationException("The required own-table binding 'orders' is unavailable.");
}

var sameTable = ownTables.OwnTables["orders"]; // a missing key throws KeyNotFoundException
```

The host captures the snapshot before projector code runs, so later registration changes do not mutate an in-flight
apply and concurrent applies do not share aliases. A fresh projector instance can therefore run
`VerifyAndExecute` against bindings prepared by another projector instance without calling `InitializeAsync`; the
executor still verifies first and requires the configured enforced SQL policy. `VerifyOnly` does not invoke projector
apply and refuses execution, so it cannot use this capability to perform writes.

Adopting this capability requires updating projector code to read its own apply-time bindings; it does not require a
stored-data migration. The SQL statement policy can enforce the declared table contract, but this capability does not
promise arbitrary query SQL safety in custom projector code; hosts must still choose and validate their own policy.

## Querying the Tables

Applications should not hardcode the physical table name. Use `IMvOrleansQueryAccessor` to resolve it.

```csharp
var context = await mvQueryAccessor.GetAsync(projector);
var forecastEntry = context.GetRequiredTable("forecasts");

await using var connection = new NpgsqlConnection(context.ConnectionString);
await connection.OpenAsync();

var rows = await connection.QueryAsync<WeatherForecastMvRow>(
    $"SELECT * FROM {forecastEntry.PhysicalTable} WHERE is_deleted = FALSE");
```

The query context contains:

- `DatabaseType`
- `ConnectionString`
- `Entries`
- `Grain`

The grain can also be used to check status or wait until a given sortable id has been received.

## External values in classic views

Implement `IMvExternalValueProjector`. By default, `UsesExternalValue(ExternalValueRef reference)` accepts every declared reference. Override it to select only those the view needs. The native host prefetches the entire ordered apply batch before opening the apply connection. It resolves all required providers before the first provider read. An unregistered provider is a configuration error.

Read synchronously with `Values.Get(reference)` on `IMvExternalValueContext`. Undeclared or filtered references throw `InvalidOperationException`. Direct calls through the optional `Providers` registry hold the transaction and registry lock during I/O.

If prefetch or a direct call raises `ExternalValueUnavailableException`, the hosted worker and Orleans `MaterializedViewGrain` retry per view without counting a failure. The delay starts at 1 second and doubles up to 60 seconds. The grain then takes the larger of that delay and `MvOptions.PollInterval` (default 1 second), so a configured minimum can exceed 60 seconds.

Return `DELETE` or `UPDATE` SQL for deletion events. Under `Enforced`, explicitly allow those statements in the SQL policy. See [External values](25_external_values.md) for deletion order and replay.

## Retiring an old version

Retirement is permanent for one service and one classic view version. Unsafe-window views and status heartbeats are outside this API.

1. Switch to another version and remove the old projector registration on **every host**.
2. Upgrade every host sharing the database. Each must use a built-in executor and a store that locks during apply. Legacy decorators without apply locking can still execute in-flight DML. All apply and query statements must preserve transactions. Avoid MySQL DDL that implicitly commits.
3. Set `MvOptions.EnableVersionRetirement` to `true` (default `false`). `VerifyAndExecute` requires `Enforced` even though retirement executes no projector SQL.

Call `IMvVersionRetirement.RetireAsync(viewName, viewVersion, expectedActiveVersion, serviceId, cancellationToken)`. The last two arguments are optional. In Orleans, use `MvGenerationCoordinatorGrainKey.Build(serviceId, viewName)` for `IMvVersionRetirementGrain.RetireAsync(viewVersion, expectedActiveVersion)`. The required `expectedActiveVersion` guards against a concurrent switch. It is checked even for an existing tombstone.

| `MvRetirementOutcome` (`MvRetirementResult.Outcome`) | Meaning and next step |
|---|---|
| `Retired` | Retired or already retired. Physical tables remain. |
| `RejectedNotEnabled` | Retirement is disabled. Check the prerequisites before enabling it. |
| `NotSupported` | Check host, executor and store support. |
| `RejectedActiveVersion` | Switch away from the target first. |
| `RejectedActiveMismatch` | Read the active version again. |
| `RejectedNoActiveVersion` | The view has no active version. |
| `NotFound` | Check the target identity. No registry entries exist. |
| `Aborted` | Aborted before commit. Retry. |
| `CommitUnknown` | Commit was unacknowledged. Inspect registry status or retry with the current active version. A stale expectation can fail even after success. |

A `Retired` entry blocks recreation, apply, switching back and new query contexts (`MvVersionRetiredException`). Final query validation decides issuance. Previously issued contexts remain usable. Stream receipts, positions and target checkpoints can still update non-status columns.

## Dropping a retired version's tables manually

By design there is no drop API. The operator is responsible for this manual procedure.

1. Confirm `Retired` for this version in every service using the tables.
2. Stop all readers, including holders of previously issued contexts.
3. Check other services, registries, schemas, views, foreign keys and permissions for dependencies. Resolve them before proceeding.
4. Drop only the physical tables belonging to the retired version.
5. **Keep the registry tombstone rows.** Removing them would allow recreation.

## Materialized View vs. MultiProjection

| Aspect | MultiProjection | Materialized View |
| --- | --- | --- |
| Storage | Orleans grain state | SQL tables |
| Read path | `ISekibanExecutor.QueryAsync` | SQL / Dapper / database access |
| Best for | application-internal read models | list views, reporting, external consumers |
| Freshness control | `WaitForSortableUniqueId` | grain status + SQL reads |
| Schema ownership | projection payload | explicit table DDL |

They are complementary. A service can use both.

## Current Scope

Current implementation status:

- database backends for materialized views: PostgreSQL, SQL Server, MySQL, and SQLite
- orchestration host: Orleans
- event source: service-scoped existing DCB event store

The sample application in `internalUsages/DcbOrleans.WithoutResult.ApiService` uses:

- DCB event store in Postgres
- materialized view tables in a separate Postgres connection
- Orleans grain orchestration for status, buffering, and refresh

## Practical Guidance

- start with one projector and one logical table
- keep the row schema explicit and simple
- always store `_last_sortable_unique_id`
- use indexes for the query shape you actually expose
- bump `ViewVersion` when table schema or projection logic changes
- do not treat the materialized view as the source of truth; rebuilds must remain possible

<!-- sek-g44:mv-production-guidance -->
## DCB template production default

The DCB templates intentionally leave `MvOptions.InitializationMode` unset. The library default is
`CreateOrEnsure`, which keeps a newly generated application usable on its first run without adding a
template-specific mode or test seam. It is not a promise that production schema changes are automatic:
operators who need `VerifyOnly` must explicitly choose it after the target schema has been pre-provisioned
and after they have accepted that first-run convenience is no longer available. Keep that operational
choice in the application deployment policy rather than changing the template default.

Every DCB template always runs its materialized views, and the pages read their lists from them. Only the weather page
reads the in-memory projection. In the templates without the Decider a switch on the pages reads the same lists from
the in-memory projection instead.

The templates set `PollInterval` to 200 ms and `SafeWindowMs` to 1000 (the setting `MaterializedView:SafeWindowMs` of the
API; the library default is 5000), so the result of a command is normally in the list after one to two seconds. A
smaller window is faster but tolerates less: an event that another instance commits later than the window can be missing
in the view until the view is built again.

## Related Reading

- [MultiProjection](04_multiple_aggregate_projector.md)
- [Query](05_query.md)
- [Storage Providers](11_storage_providers.md)
- `internalUsages/Dcb.Domain.WithoutResult/MaterializedViews/WeatherForecastMvV1.cs`
- `internalUsages/DcbOrleans.WithoutResult.ApiService/Program.cs`

## Cold history during catch-up

Register the event store and `IEventStoreFactory` before `AddSekibanDcbColdEventHybridRead()`. It decorates the last factory registration as well as the singleton, so classic MV catch-up, durable subscriptions, and service-scoped projection catch-up read cold segments followed by the hot tail. The grain's factory branches use the hybrid cold batch size and segment-boundary snapshots when configured. Cold data exists only for services with an exporter; others read hot because they have no manifest.

MV keeps using `MvOptions.BatchSize`. Sequential list reads share one immutable retained segment per service, saving repeated opens and parses; the stream path does not use it. Memory is up to one parsed segment per holder (default 100,000 events, export bounded by `SegmentMaxBytes`, plus parsed-object overhead). Earlier cursors, retries from the filling cursor, other segments and other services miss; alternating segments can parse a whole segment every time. An idle segment is released only on the next list read after a fixed short timeout, so an abandoned consumer keeps it referenced until then. See [the exact hit conditions and limitations](19_cold_events.md#retained-segment-for-list-reads).

Hybrid reads concatenate cold ranges and the hot tail partitioned at the safe boundary, without de-duplication or result sorting. A segment open/parse failure falls back to the complete hot read from the original cursor and retains nothing. A fill parses to the end, so a broken line after the requested batch also triggers fallback. A failed read never advances the MV checkpoint. A failed manifest storage read means no manifest; a manifest that cannot be deserialized throws for MV and subscriptions too. Hot events are not deleted. Manifest gaps and successfully parsed but short segments are not detected.
