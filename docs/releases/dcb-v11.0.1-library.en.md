# Sekiban DCB 11.0.1

- Version: `11.0.1`. The first stable release of the DCB 11 line. 26 DCB library packages.
- Targets **net10.0 and net11.0** (net9.0 is not targeted; projects that still target net9.0 must stay on 10.24.x). Built with C# 15 and the .NET 11 SDK `11.0.100`. Consuming the packages does not require the .NET 11 SDK on net10.0. 11.0.1 replaces the 10.x line for .NET 10 applications as well.
- **ResultBox is now only on the WithResult surface.** This release breaks the public API of 10.25.x: recompile against 11.0.1 and read the migration guide, `docs/dcb_llm/24_migrating_to_11.md` (Japanese: `docs/dcb_llm_ja/24_migrating_to_11.md`).
- No DCB event data migration is required. Events, tags, snapshots and persisted Orleans grain state are unchanged. Orleans clusters need a full restart (see below).
- Every dependency is a stable release. It includes all fixes of 10.25.1.

## ResultBox only on the WithResult surface

Only `Sekiban.Dcb.WithResult`, `Sekiban.Dcb.WithResult.Model`, `Sekiban.Dcb.Orleans.WithResult` and `Sekiban.Dcb.WithResult.Testing` depend on `ResultBoxes`. Core, Core.Model, Core.Testing, every storage provider, Orleans.Core, MaterializedView and the WithoutResult packages are exception based. The conversion follows four rules:

1. Failures are exceptions of the same type and message as before.
2. Expected outcomes are values (`null`, `false`, an empty string or an empty state), for example a missing event or snapshot.
3. Cancellation stays `OperationCanceledException`.
4. Contracts change shape only: `ResultBox<T>` becomes `T`; names and parameters are kept.

Every intended API break against 10.25.0 is recorded in the `CompatibilitySuppressions.xml` file of each package under `dcb/src/`.

## Who is affected

- **WithResult users.** The API you write against is unchanged: command handlers, projectors, queries, `ICommandContext` and `ISekibanExecutor` still return `ResultBox`. On Orleans, a failed box may now carry the original exception type rather than a flattened `Exception("[TypeName] message")`, for example when `ICommandContext.TagExistsAsync` or `GetTagLatestSortableUniqueIdAsync` fails inside the tag grain (such as `InvalidOperationException("Actor not initialized")`). Call failures (timeouts, transport errors) and event-store failures behave as in 10.x on this path. Reservation failures are still folded into "Failed to reserve tags: ...", whose per-tag text may lose the prefix. A few source changes can still reach your code: `SortableUniqueId.Parse` returns the value and throws `ArgumentException`, `ToTypedResult<T>()` returns the value, `ConsistencyTag.SortableUniqueId` is nullable, `ICommandContext` no longer derives from `ICoreCommandContext`, and code that calls the core contracts directly gets values.
- **WithoutResult users.** The serialized members of `GeneralSekibanExecutor` (`GetSerializableTagStateAsync`, `CommitSerializableEventsAsync`, `CommitSerializableEventsWithExpectedTagPositionsAsync`, `CommitSerializableEventConditionallyAsync`) and the first three on `OrleansDcbExecutor` return `Task<T>` instead of `Task<ResultBox<T>>`. `SimpleMultiProjectorTypes.RegisterProjectorWithCustomSerialization<T>()` returns `bool` and throws the original exception on failure. WithoutResult no longer brings `ResultBoxes` transitively: reference it yourself if you use it. Failures keep their type and the `Sekiban.Boundary.Operation` / `Sekiban.Boundary.Target` data keys.
- **Custom storage providers and `IEventStore` implementers.** Every storage contract returns values and throws: `IEventStore`, `IMultiProjectionStateStore`, `IProjectionStatusStore`, `IGenerationAwareCheckpointStore`, `IConditionalEventStore`, `IExpectedTagPositionEventStore`, the streaming stores, the cold storage contracts and `IDurableSubscriptionStore`. Not-found reads return `null` (`ReadSerializableEventAsync`, `GetLatestForVersionAsync`, `GetLatestAnyVersionAsync`, `IColdObjectStorage.GetAsync`), deletes of a missing item return `false`, and `ReadCheckpointSlotAsync` returns `CheckpointSlot.Absent`.
- **Custom `I*Types` implementers.** `ICoreMultiProjectorTypes`, `IStreamingMultiProjectorTypes`, `ITagProjectorTypes`, `ITagStatePayloadTypes`, `ICoreQueryTypes` and the static core contracts (`ICoreMultiProjector<T>.Project`, `ICoreMultiProjectionQuery.HandleQuery`, `ICoreMultiProjectionListQuery.HandleFilter` / `HandleSort`, `ICoreCommandContext`) return values. An unknown name throws.
- **Orleans clusters.** A full cluster restart is required: grain interfaces changed (`IMultiProjectionGrain`, and `ITagConsistentGrain`, which gains `TryGetLatestSortableUniqueIdAsync`), so 10.x and 11 silos and clients cannot run together. Persisted grain state, snapshots and events did not change. A custom `IProjectionActorHost` returns values.
- **Exception transport.** Sekiban's conflict, in-doubt, key-reuse and tag-head validation exceptions now have Orleans converters, and the formerly boxed grain members send a failure as itself when Orleans can serialize it; callers of those members get a faulted task. The `[TypeName]` prefix is gone wherever a codec exists (10.x already kept `SekibanProjectionFaultException` intact). Types without a codec, and exceptions without a Sekiban converter whose `Data` holds non-simple values, still arrive as `Exception("[TypeName] message")`; the five Sekiban converter types travel through their converters regardless of `Data`. Cancellation stays `OperationCanceledException`.
- **Queries.** A query that implements only `IQueryCommon` with a static `HandleQuery` returning `ResultBox` is no longer supported and fails with an `InvalidOperationException` that names the interface to implement. List queries with value-type outputs now work through the core contract.
- **MaterializedView.** The protected `MvExecutorBase.CompleteCatchUpAsync` overloads take `IEnumerable<SerializableEvent>`, and a new overload takes the `Exception` of a failed read.

The migration guide lists each changed signature and every behaviour change beyond shape.

## Dependencies

- **net10.0** uses the same dependency versions as DCB 10.25.x, except `ResultBoxes` (below).
- **net11.0** uses the .NET 11.0.0 GA packages: `Microsoft.Extensions.*` (those versioned with .NET), `Microsoft.Data.Sqlite`, Entity Framework Core (`Microsoft.EntityFrameworkCore`, `.Relational`), `Npgsql` and `Npgsql.EntityFrameworkCore.PostgreSQL` are `11.0.0`. If a net11.0 project references `Microsoft.Data.Sqlite`, Entity Framework Core, `Npgsql` or `Npgsql.EntityFrameworkCore.PostgreSQL` directly at 10.x, update it to 11.0.0 or later; otherwise NuGet reports a package downgrade (NU1605).
- `Microsoft.Orleans.*` is 10.4.2 on both target frameworks (Orleans has no .NET 11 release yet; on net11.0 its net10.0 assets are used). For the Orleans 10.4.2 upgrade notes, see the 10.24.0 release notes.
- `ResultBoxes` `0.4.1` is a dependency of the four WithResult packages only (10.25.x used 0.4.0; 0.4.1 adds a net11.0 build and has the same API). If your project references `ResultBoxes` 0.4.0 directly, as projects made from the 10.x Orleans template do, update it to 0.4.1; otherwise NuGet reports NU1605.

## Coming from 10.25.0

11.0.1 includes the 10.25.1 fixes. If you skipped 10.25.1, two of them may need action:

- **SQL Server materialized views.** A `DateTime` value is now bound as `DATETIME2` for date and time columns. Rows already written to `DATETIME2`, `DATETIMEOFFSET` or `TIME` columns keep their earlier rounding to about 3 ms until the view is rebuilt.
- **Event delivery statistics.** A custom `IMultiProjectionEventStatistics` implementation is called again and must be thread-safe, because catch-up can call it outside the grain scheduler. The `Event` it receives carries a placeholder payload; only `Id`, `EventType`, `SortableUniqueIdValue`, `Tags` and `EventMetadata` are meaningful.

See the 10.25.1 release notes for the full list.

## Upgrading from the 11.0.1 previews

- From 11.0.1-preview02: no API change and no data migration since then. Only the dependencies above changed (Entity Framework Core and Npgsql EF Core 11.0.0 GA instead of `11.0.0-rc.3`, `Npgsql` 11.0.0 instead of 10.0.3 on net11.0, `ResultBoxes` 0.4.1).
- From 11.0.1-preview01: 11.0.1 also includes the 11.0.1-preview02 fixes, which are the same as in 10.25.1 (see above).

## The 10.x line

From 11.0.1 on, development continues on the 11 line. The 10.x line receives urgent fixes only.

## Templates

The five DCB templates reference `Sekiban.Dcb` `11.0.1` (`SekibanDcbVersion` in each template's `SekibanDcbTemplateVersion.props`) and `Microsoft.Orleans` 10.4.2; generated projects target net10.0. The WithoutResult and Decider templates do not use `ResultBox` or reference `ResultBoxes`; the Orleans (WithResult) template references `ResultBoxes` 0.4.1. The templates are released separately, after these library packages, as `dcbTemplates-v11.0.1`.
