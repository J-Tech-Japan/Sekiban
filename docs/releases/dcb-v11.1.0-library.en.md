# Sekiban DCB 11.1.0

- Version `11.1.0` includes 26 DCB library packages.
- Targets **net10.0 and net11.0**. Built with the .NET 11 SDK `11.0.101`.
- No DCB event data migration is required.
- **Orleans clusters upgrading from 11.0.1 do not require a full restart.** Existing grain signatures are unchanged. `MultiProjectionGrainState` adds a serialized `CheckpointRevision`. During a rolling upgrade, writes from older silos can hide a change that returns the checkpoint to its original value, and a state write from an older silo (without `CheckpointRevision`) makes the guard fail safe: upgraded silos can reject later writes until the rollout finishes.

## External values (deletable personal data)

Store personal data outside the event log. Events keep an opaque `ExternalValueRef` (provider name and ID) and declare references through `IReferencesExternalValues`. The application owns storage and deletion. `ExternalValueCrypto` supports AES-256-GCM encryption with a separate key identified by `KeyId`.

- Register an `IExternalValueProvider` or delegate with `AddSekibanDcbExternalValueProvider`. Values are immutable per ID. Return `Present` for stored bytes and `Absent` only for deletion or nonexistence confirmed by a strongly consistent read or tombstone.
- Throw `ExternalValueUnavailableException` on timeouts, outages or uncertain reads. Omitting a requested ID from `GetManyAsync` also means Unavailable.
- Store the value before appending its reference. **Append the deletion event before deleting the value.** Use the same consistency tag for both events. The deletion event must clear derived copies even while the value is present. Later events must apply independently of the value.

### Multi-projections and snapshots

Implement `ICoreMultiProjectorWithExternalValues<T>` or the WithResult / WithoutResult `IMultiProjectorWithExternalValues<T>` and register with `RegisterProjectorWithExternalValues`. The runtime fetches once per provider per batch. The six-argument `Project` reads declared values synchronously through `IExternalValueAccessor`.

- Supply a provider registry. Custom serialization, self-managed dual state, input mutation and the synchronous `CreateAccumulator` path are unsupported for these projectors. Orleans `AddEventsAsync` requires events already stored durably because reload only replays stored events.
- Unavailable blocks apply and snapshot writes. The in-memory host discards the actor and replays. `MultiProjectionStateBuilder` fails the build. Custom hosts must replace the actor and restore or replay.
- Orleans retries with backoff, restores the latest durable snapshot and catches up from stored events. Queries may see snapshot-time state meanwhile. A tombstoned checkpoint triggers an immediate full rebuild. Three consecutive failures opening or restoring the same snapshot position also trigger one. Provider outages alone do not count.
- Old snapshots may contain plaintext. Persist a clean current snapshot, then stop readers, writers and builders. Use `SnapshotPruner` to list snapshots, delete retired projector versions and prune unreferenced blobs. Include all stores sharing the container and set `DryRun = true` first. Azure honors conditional deletion. S3 ignores the ETag.
- Use `InMemoryExternalValueProvider` and `ExternalValueDeletionEquivalence` in Core.Testing to check that replay through deletion produces the same state with values present or absent from the start.

### Materialized views

- Classic views opt in with `IMvExternalValueProjector`. The native host prefetches before opening the connection. Read `IMvExternalValueContext.Values` synchronously. Direct `Providers` calls run under the lock.
- Unsafe-window views implement `IUnsafeWindowMvExternalValueProjector<TRow>`. Stream processing prefetches before the write transaction and reuses values on database retries. Promotion and rebuild fetch under the key lock and fetch again on retry. Both view types can filter references with `UsesExternalValue`.

See [25. External values](../dcb_llm/25_external_values.md), [20. Classic views](../dcb_llm/20_materialized_view.md) and [21. Unsafe-window views](../dcb_llm/21_unsafe_window_materialized_view.md).

## Unsafe-window materialized views: physical `Erase`

`UnsafeWindowMvApplyOutcome.Erase(key)` removes the key from both `_safe` and `_unsafe`. Logical `Delete` retains business columns. Initialization automatically creates two tables on all four providers.

- `{prefix}_tombstone` stores the key, position, erasure counter and time, with no business columns. Events through that position are ignored. Later events can recreate the row from empty. An out-of-order erasure takes effect at the next due promotion.
- `{prefix}_checkpoint` keeps the stream position even when the last business row disappears.

**Upgrade every host running the view before using `Erase`. Rollback after `Erase` is unsupported.** Older hosts ignore tombstones. Use opaque canonical keys. Keys equal under database collation must be ordinally identical because the runtime compares them without normalization.

## Classic materialized views: version retirement

Switch versions and remove the old registration everywhere. Upgrade all hosts sharing the database. Use built-in executors, registry stores that lock during apply and SQL that preserves transactions. `VerifyAndExecute` requires `Enforced`.

Set `MvOptions.EnableVersionRetirement = true` (off by default) and call `IMvVersionRetirement.RetireAsync(viewName, viewVersion, expectedActiveVersion)` or use `IMvVersionRetirementGrain`. The active version must match the expectation even on retry. Retirement permanently marks the inactive version as `Retired` for that service.

**Retirement leaves tables intact.** Follow the manual procedure in [chapter 20](../dcb_llm/20_materialized_view.md). Stop readers including holders of existing query contexts and keep the registry tombstones.

## Fixes

- **`MultiProjectionGrain` (#1467 A/B, closes #1451).** After an ETag conflict the store rereads state under its lock. If that fails it refreshes before the next write. Guarded non-checkpoint writes get up to three attempts. Redelivery after restore no longer double-counts `EventsProcessed`. Races between external snapshot invalidation and concurrent saves or tombstones remain open (#1467 C).
- **`InMemoryEventStore` (#1466).** `ReadAllEventsAsync`, `ReadEventsByTagAsync` and `ReadTagsAsync` copy results under the lock. Concurrent writes can no longer change or interrupt enumeration of earlier results.
- **Unsafe-window views.** Each view gets its own workers, hosted loop and projector even when views share a provider and row type. A failed promotion after successful catch-up no longer causes a busy loop.

## Behaviour changes

### Multi-projections

- **The safe-window rule applies to every projector using `DualStateProjectionWrapper`.** After restore or compaction, arrivals and promotions at or before the safe head (sortable ID, event ID) count as duplicates. A restored `Guid.Empty` head matches on sortable ID alone. Skipped events are neither folded nor buffered and advance neither applied count nor version. Fresh mode is unchanged.
- The wrapper no longer requests a rebuild for these events. **A genuinely late commit behind that boundary requires an explicit rebuild.** Allow for commit delays and clock skew when sizing the window.
- Guard rejection, a persisted fault or a blocked reload that prevents checkpoint persistence now reports failure and prevents catch-up completion. Operator resets compare the entire committed state. Even a metadata-only change can reject a stale reset and deactivate the grain.

### Classic views

- `RegisterAsync` and legacy `SetActiveAsync` take the initialization lock. PostgreSQL and SQL Server require caller transactions at `READ COMMITTED` and hold the lock to transaction end. MySQL uses a server-wide lock with up to 60 seconds of waiting and rejects caller transactions outside library initialization. Library lifecycle transactions explicitly use `READ COMMITTED` except on SQLite.
- Registry identifiers exceeding column limits or ending in a space throw `ArgumentException`. `RegisterAsync` and `UpdateStatusAsync` reject `MvStatus.Retired`. Registration and `IMvExecutor.VerifyInitializationAsync` throw `MvVersionRetiredException` for retired versions (verification previously returned a result instead). New enum values: `MvRetirementOutcome` (including `CommitUnknown`) and `MvCatchUpOutcome.Retired = 9`; review exhaustive switches.
- Workers remove retired registrations. `GetStatusAsync` checks the registry at most once per `PollInterval`. The new `MaterializedViewGrainStatus.Status` reads as zero from older silos. Orleans queries recheck active version and generation after grain startup, restarting up to three times.

### Unsafe-window views

- Initialization seeds a missing checkpoint from the legacy maximum across safe and unsafe rows. Catch-up reseeds only if the row disappears. Only committed stream batches advance it, including irrelevant and `NoChange` events. Promotion never advances it. Late commits below an already read position can still be missed.
- Promotion selects due candidates without row locks, tries each key lock and rechecks under lock. Rows ahead of the checkpoint wait. Stream upserts and deletes preserve `_needs_rebuild`.
- Replay stops at the checkpoint inclusive. Normal promotion starts after the later of the safe position and tombstone. Rebuild starts empty after the tombstone or from the beginning. Filtering other keys on shared tags can change row versions relative to a fresh replay.
- Stream and promotion explicitly use `READ COMMITTED` on PostgreSQL and `REPEATABLE READ` on MySQL. MySQL and SQL Server copy the safe key type and collation to the tombstone and reject mismatched unsafe or tombstone keys at initialization. Check PostgreSQL and SQLite definitions manually.
- Duplicate `TProjector` registration on one provider keeps the first and logs a warning. Unkeyed aliases remain. Hosted loops wait after **any** exception, even after committed work, using `idleDelay` or the longer outage backoff.
- Value-using projectors reject direct stream `ApplyEventAsync` without prefetch and reject `Delete` during both stream apply and replay. Return `Erase` or an `Upsert` redacted by the deletion event itself.

### External value failures in views

- Unavailable retries per view without counting as a failure. Delays double from 1 second to 60 seconds, subject to a minimum of `PollInterval` for classic grains or `idleDelay` for unsafe-window loops. Unsafe-window views pause both catch-up and promotion. The failed operation commits no rows or checkpoint changes. In unsafe-window promotion, values are read while the key lock and the write transaction are held (on SQLite, the database writer lock), and one persistently missing ID blocks promotion of the whole view until it is resolved.
- Classic `CatchUpOnceAsync` propagates the exception. Orleans returns `MvCatchUpOutcome.ExternalValueUnavailable` and `RefreshAsync` stops on the first unavailable result. An unknown provider halts that grain's view and can stop the whole hosted worker at its failure limit.
- Unsafe-window views using values fail startup without `IExternalValueProviderRegistry`. An unknown provider name logs a runtime error on each attempt, spaced by `idleDelay`.

## Dependencies

- Security updates for Microsoft.Extensions packages versioned with .NET, EF Core and Microsoft.Data.Sqlite use `10.0.16` on net10.0 and `11.0.1` on net11.0. Microsoft.AspNetCore.Http, Http.Abstractions and WebUtilities move to `2.3.15`.
- Npgsql and Npgsql.EntityFrameworkCore.PostgreSQL use `10.0.4` on net10.0 and stay at `11.0.0` on net11.0. Orleans stays at `10.4.2` on both targets.
- **Microsoft.Data.SqlClient `8.0.0`** requires `Microsoft.Data.SqlClient.Extensions.Azure` for Entra ID. Defaults now include `MultiSubnetFailover=true` and `UseOverallConnectTimeoutForPoolWait=true`. The SQL Server MV provider directly references Microsoft.Bcl.Cryptography `10.0.16` on both targets for security.
- **MySqlConnector `3.0.0`** changes Binary16 GUID handling for `VARBINARY(16)`, pooled database reselection, XA isolation and `GetSchema` column types. Experimental OpenTelemetry conventions were removed.
- **DuckDB.NET.Data.Full `2.0.1`** writes cold segments and object databases with `storage_compatibility_version=v1.4.0`. DuckDB 1.4.4 can read both.
- **AWS SDK 4.1** includes AWSSDK.DynamoDBv2 and AWSSDK.Extensions.NETCore.Setup `4.1.0.7` and AWSSDK.S3 `4.1.4.3`. AWSSDK.Core `4.1.3.1` brings in System.IO.Hashing `11.0.0` transitively even on net10.0.
- Azure.Storage.Blobs `12.30.2` adds Apache.Arrow. Azure.Storage.Queues moves to `12.28.2` and Microsoft.Azure.Cosmos to `3.65.0` (thin-client mode defaults on since 3.62). Dapper moves to `2.1.100` and Microsoft.Sbom.Targets to `4.1.13`.

## Upgrade checklist

1. Align DCB references at `11.1.0`. Check direct driver references, authentication and NuGet source mappings.
2. Review safe windows, canonical keys and caller transactions. Run view initialization and verify the new tables.
3. Finish upgrading every participating host before enabling retirement or emitting `Erase`. Test deletion and replay before pruning snapshots.
