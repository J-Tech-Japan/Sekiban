# Common Issues and Solutions - DCB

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
> - [Common Issues and Solutions](13_common_issues.md) (You are here)
> - [ResultBox](14_result_box.md)
> - [Value Objects](15_value_object.md)
> - [Deployment Guide](16_deployment.md)

## Failed to Reserve Tags

**Symptoms**: `InvalidOperationException` with message "Failed to reserve tags: ..."

**Causes**:
- Optimistic concurrency mismatch (someone else wrote newer events).
- Tag already reserved and not yet confirmed (long-running command, actor restart).

**Fixes**:
- Include `ConsistencyTag.FromTagWithSortableUniqueId` when retrying after a read to guarantee correct version.
- Inspect `TagConsistentActorOptions.CancellationWindowSeconds` to adjust hold timeout.
- Monitor reservations via custom telemetry around `MakeReservationAsync`.

## Missing Type Registration

**Symptoms**: `InvalidOperationException` about unknown event/tag/projector.

**Fixes**: Ensure the type is registered in `DomainType.GetDomainTypes()` (`internalUsages/Dcb.Domain/DomainType.cs`).
Remember to register query types when introducing new projections.

## Projection Not Updating

**Symptoms**: API returns stale data, `WaitForSortableUniqueId` times out.

**Causes**:
- MultiProjection grain fell behind due to stream disconnection.
- Projection version mismatch (bumped in code but not deployed).

**Fixes**:
- Check Orleans dashboard for grain exceptions.
- Restart the silo to force catch-up.
- Verify that projection version strings match what is registered in domain types.

## Postgres Errors on Startup

**Symptoms**: Migration failures or missing tables.

**Fixes**:
- Run `dotnet run --project Sekiban.Dcb.Postgres.MigrationHost` before starting the silo.
- Ensure connection string points to a database where the user has create/alter permissions.
- Confirm `Sekiban:Database` configuration is set to `postgres`.

### `relation "dcb_events" does not exist` although the application started

**Symptoms**: The application uses `AddSekibanDcbPostgresWithAspire(connectionName)`, starts normally, and every write fails. The database has other tables, often only `dcb_projection_statuses`. A restart does not help.

**Cause**: Up to version 11.2.1 the initializer created the event tables only in a database without any table. A table that was created earlier, by a hosted service, a materialized view or the application itself, stopped it. Later versions create the event tables when none of them exists.

**Fixes**:
- Upgrade and restart the application.
- On 11.2.1 or earlier, run the migrations once (`Sekiban.Dcb.Postgres.MigrationHost`, or `await app.MigrateSekibanDcbDatabaseAsync()` before `app.Run()`).

If migrations are to own the tables, run them before the application starts for the first time. The overload with a type parameter and `AddSekibanDcbPostgres` have no initializer and always need the migrations. The initializer changes nothing when one of the event store tables or the table `__EFMigrationsHistory` exists.

## Cosmos Throughput Limits

**Symptoms**: `429` (Request rate too large) exceptions.

**Fixes**:
- Increase RU/s on the `events` and `tags` containers.
- Use `WaitForSortableUniqueId` sparingly in read-heavy scenarios to reduce polling frequency.

## Cosmos: an event is visible globally but missing from tag-scoped reads

**Symptoms**: `ReadAllEventsAsync` returns the event, but `ReadEventsByTagAsync` does not. `TagExistsAsync` says false, tag projectors never see it, and `GetLatestTagAsync` — which feeds `GeneralTagConsistentActor`'s optimistic-concurrency baseline — reports a value older than the event you just wrote.

This is the symptom [issue #1046](https://github.com/J-Tech-Japan/Sekiban/issues/1046) reported. Only Cosmos does this; Postgres writes events and tag rows in one transaction and cannot.

### First: is it lag, or is it residue?

They look identical for a few seconds and need completely different responses.

- **Transient lag** — the write is still in flight, or the account's consistency level is letting a reader see a stale replica. **Wait and re-read.** If the tag read catches up on its own, nothing is wrong.
- **Durable residue** — the tag rows never landed. The Cosmos write is two-phase (events first, then tag rows), so a crash between the phases leaves the event durable with no tag rows, and **no amount of waiting fixes it.**

If the event is minutes old and still invisible to tag reads, it is residue.

### Then: check the telemetry

The `Sekiban.Dcb.CosmosDb` meter says whether a write actually failed:

- `sekiban.dcb.cosmos.tag_write.failures` / `.retry_outcomes{outcome=exhausted}` — a tag write gave up. The structured logs and `CosmosTagWriteExhaustedException` name the affected event ids.
- `sekiban.dcb.cosmos.event_write.partial_failures` — a multi-event write landed some events and not others.

A crash leaves no in-process trace at all, so **an empty metric does not mean an empty tags container.** Confirm with a dry run.

### Fix: repair the tag index

The tags container is a **derivable index** — every event document carries its complete `tags` array — so missing rows can be rebuilt from the events. Register the repair service and **always dry-run first**:

```csharp
services.AddSekibanDcbCosmosDb(configuration);
services.AddSekibanDcbCosmosDbTagRepair();   // opt-in; not registered by AddSekibanDcbCosmosDb alone

var repair = await factory.CreateAsync(serviceId);

// Look before you write. DryRun is the default.
var report = await repair.RepairAsync(new CosmosTagRepairOptions
{
    DryRun = true,
    ToSortableUniqueIdInclusive = lastSettledSortableUniqueId,  // pin the upper bound
});
```

**Pin `ToSortableUniqueIdInclusive`** to an event you know is settled. Without it the scan runs to the end and races your live traffic, which the write path is already handling — the repair is for crash residue, not for events that are still being written.

Read the report, then repair with `DryRun = false`. The counts tell you what you are looking at:

| Category | Meaning | Does repair write? |
|---|---|---|
| `Missing` | Nothing indexes this `(event, tag)`. | **Yes — the only category it writes.** |
| `Present` | The derived row exists and matches the event. | No |
| `LegacyPresent` | A row from before the deterministic-id scheme indexes it. It works; migration is optional. | No |
| `Duplicate` | Several legacy rows index it. | No — reported only |
| `Corrupt` | A row indexes it but disagrees with the event. | **No — never overwritten.** Investigate before doing anything. |
| `Overflow` | More rows than the per-key cap. | No — raise `MaxRowsPerKey` to look deeper |

A `Corrupt` or `Duplicate` count is not something the repair will resolve for you, by design.

### Prevent the recurrence you *can* prevent

Set `WriteFailurePolicy = CosmosWriteFailurePolicy.RollForward`:

```csharp
services.AddSekibanDcbCosmosDb(
    configuration,
    options => options.WriteFailurePolicy = CosmosWriteFailurePolicy.RollForward);
```

The default is `Compatible`, which does not retry the tag write and — via the now-obsolete `TryRollbackOnFailure` — **deletes the events it already wrote**, which multi-projections may already have read. `RollForward` retries the tag write instead and never deletes an event.

**The caveat that matters**: `RollForward` only helps when the process survives to retry. **A crash is not an in-process failure**, so it leaves residue no policy can prevent — only a repair pass closes that window. An [opt-in sweep](11_storage_providers.md) can run the repair automatically over a recent window, but it is *eventual* repair: it does not gate tag readers, and the window stays open until a run reaches it.

If your workload cannot tolerate that window at all — money-sensitive workflows above all — **use the Postgres provider**, which has none of these gaps.

**See**: [Consistency Contract](11_storage_providers.md#consistency-contract) for the full per-provider guarantees, the repair service, the sweep, and what none of them promise.

## WithoutResult: a failure that arrived as a bare `NullReferenceException`, or as no failure at all

**Symptoms**: calling a `Sekiban.Dcb.WithoutResult` API — `ISekibanExecutor`, `ICommandContext`, the Orleans executor — and getting a `NullReferenceException` with no message and nothing in it that names the call you made. Or, worse, getting no exception at all and a plainly wrong answer: `TagExistsAsync` reporting `false` for a tag that exists, a value-typed query returning `0`.

**Where this came from**: [issue #1045](https://github.com/J-Tech-Japan/Sekiban/issues/1045) was reported as a `NullReferenceException` from `CosmosDbEventStore.WriteEventsAsync`, and it turned out to have **two separate causes, only one of which was ours**:

- **The reporter's own cause — stale state, not a Sekiban defect.** Their staging environment was redeployed frequently without event/projector-versioning discipline, so stale projection state accumulated until reads began returning null. Recreating the affected stores cleared it, and their production environment (which does version properly) never hit it. If you see this, check your projector versioning before anything else.
- **Sekiban's cause — a diagnostics defect.** That null surfaced through `UnwrapBox()` as a bare `NullReferenceException` with no message, so an environment problem looked exactly like a library bug and took far longer to find than it should have. That is the half we fixed.

**And a third thing, found while fixing it, which nobody had reported**: the same `UnwrapBox()` was *silently swallowing* failures at value-typed boundaries. That is a correctness defect of our own, unrelated to the reporter's stale state, and it is described below.

**Cause (10.x history)**: in 10.x the WithoutResult packages were a facade over a `ResultBox`-native core: internally every operation returned a `ResultBox<T>`, and at the edge the box was opened. Before 10.3.0, opening it was `UnwrapBox()`, whose behaviour depended on the shape of `T`:

| shape of the box (10.x before 10.3.0) | what the caller got |
|---|---|
| failed, `T` is a reference type (e.g. `TagState`) | the carried exception, rethrown — correct |
| failed, `T` is a **value type** (e.g. `bool`, `int`) | `default` — **the failure was silently swallowed** |
| no box at all (an internal path returned `null`) | `NullReferenceException`, no message, no operation name |

Row 3 is what issue #1045 hit. Row 2 is the one nobody hit, and it was worse, because it changed answers rather than just messages. `ICommandContext.TagExistsAsync` returns `bool`, so an event store that could not be reached came back as `false` — indistinguishable from "no, that tag does not exist" — and a command handler guarding on it would go on to create the entity it had just been told, wrongly, was absent.

**Fixed in 10.3.0** by opening every box under one guarded policy (rethrow the carried failure as itself, at reference- and value-typed boundaries alike).

**Since 11.0** there is no box below the WithoutResult surface: the core throws, and every WithoutResult boundary runs the core call under one policy:

- **A failure is rethrown as itself** — same exception, same type, same stack — at reference- and value-typed boundaries alike. Your `catch (SekibanValidationException)` and `catch (OperationCanceledException)` keep working; cancellation still carries its original `CancellationToken`.
- **The boundary is recorded on the exception**, not wrapped around it: `ex.Data["Sekiban.Boundary.Operation"]` (e.g. `ICommandContext.TagExistsAsync`) and `ex.Data["Sekiban.Boundary.Target"]` (e.g. the tag, the command type). The exception type is untouched.
- **When there is no failure to rethrow** — a call produced a null `Task` or a null result — you get a `SekibanBoundaryException` (namespace `Sekiban.Dcb.Boundaries`) naming the operation, instead of a bare `NullReferenceException`. This means an internal path returned something it should not have — please report it, with the message, which tells us where to look.

**What to do if you see `SekibanBoundaryException`**: it is not a domain error and there is nothing to retry. It says a Sekiban internal returned no result. Open an issue with the message — `Operation` and `Target` are on the exception.

## The host refuses to start: "Production requires a distributed runtime"

**Symptoms**: `SekibanDcbProductionGuardException` at startup after opting into `AddSekibanDcbProductionGuard()`.

**This is the guard working.** It resolved your executor and asked what it is, and the answer was not a distributed
runtime — you have an in-process (test) executor, or one that will not say what it is, registered in an environment the
guard treats as Production. In-process actors mean no cluster coordination: two hosts do not see each other's tag
reservations, so the invariants DCB exists to enforce are not enforced. There is no override for it.

**Fix**: use a distributed-runtime executor. If this is a local environment that is *named* Production, either rename
it, or use a single-silo localhost Orleans host — which is a real distributed runtime and needs nothing installed. See
[Localhost Orleans](22_localhost_orleans.md).

## The startup banner says my storage is Volatile

That is data loss, everywhere except a test. See [Storage providers](11_storage_providers.md#durability-descriptors-and-the-production-guard).

## An event's values come back null even though the row clearly has them (#1074)

**Symptoms**: a query returns empty or a projection looks unpopulated; you inspect the stored event and its JSON plainly holds values, but the deserialized payload's properties are all null / 0 / default. No exception was thrown when the payload was read.

**Cause**: the stored payload's property names do not match the casing the reader binds with. Sekiban writes and reads camelCase, case-sensitively. A payload written in PascalCase — e.g. by a producer that serialized with a bare `JsonSerializer.Serialize(x)` instead of the domain's options — has member names (`StudentId`) that do not bind to the declared members (`studentId`). System.Text.Json, binding case-sensitively, simply leaves each unmatched member at its default and reports success. A producer-side data bug becomes an all-null instance on the reader side, with nothing pointing at the cause.

**Fixed in 10.4.0** (SEK-G13): by default the reader now **fails loud** on this exact shape. A top-level member that does not bind AND matches a declared name except for casing throws `SekibanEventPayloadBindingException`, naming the event type, the CLR type, the offending JSON name, the expected name, and the payload location — never a payload value. Genuinely unknown members (an additive field from a newer writer) are still ignored, so forward compatibility is unaffected, and correct camelCase rows are never touched. The check is top-level only, by contract — it does not recurse into nested objects.

**What to do**:

1. **Fix the producer.** Serialize through the domain's options (camelCase), not a bare `JsonSerializer.Serialize`. That is the real fix; the exception is pointing at a real data bug.
2. **To read existing mis-cased rows while you migrate**, choose a deserialization policy when you build the domain types:

   ```csharp
   var domainTypes = DcbDomainTypesExtensions.Simple(
       configure,
       deserializationPolicy: EventPayloadDeserializationPolicy.CaseInsensitiveLegacy);
   ```

   `CaseInsensitiveLegacy` binds a top-level member to its declared counterpart regardless of casing. It is a migration aid, not a fix: it does not rewrite your stored data and does nothing for nested casing.

### The four policies

| policy | top-level case mismatch | unknown field | when |
|---|---|---|---|
| `FailOnCaseMismatch` (default) | throws | ignored | new systems; catches #1074 |
| `CompatibleCaseSensitive` | binds to null (pre-G13) | ignored | temporary escape hatch while migrating off the old silence |
| `StrictUnmapped` | throws | throws | when any non-exact payload must be rejected |
| `CaseInsensitiveLegacy` | binds (top-level) | ignored | reading legacy mis-cased rows during migration |

For identifiers and other members that must be present, declare them `required` (C#) or `[JsonRequired]` — a missing required member then fails through the same descriptive exception, which is the only safe way to enforce presence (blanket null-checking would reject legitimately-default values).

## A query returns empty, but the events are there and durable (#1075)

**Symptoms**: a list query returns zero rows, or a projection reads as unpopulated, yet the events plainly exist in the store. No exception, no error — just "no data". Often paired with #1074: a payload that cannot be folded produces exactly this silence.

**Cause**: a projection could not apply one of its events — a fold that threw, or a payload that would not deserialize — and the failure was swallowed. The projection stopped advancing at the poison event and presented whatever it had built so far (often nothing) as a *successful* empty result. "Durable events exist but cannot be projected" was masked as "there is no data", which is the most expensive kind of failure to notice.

**Fixed in 10.4.0** (SEK-G14). A projection that cannot fold an event now **faults**, and a fault fails queries with context instead of answering empty:

- The in-memory replay no longer swallows: a failed read or a failed fold surfaces as an error from the executor's normal `ResultBox`/exception boundary.
- An Orleans multi-projection records a **confirmed fault** — event id, type, projector, position — and every query surface (state, scalar, list) fails with that context while the fault is unresolved. The fault is persisted, so a freshly-activated grain re-establishes it before answering the first query rather than briefly reporting empty.
- **Ordinary catch-up lag is not a fault.** A projection that is simply behind still answers queries; only a projection that has *crashed* on an event fails them.

### The fault-vs-lag contract

| situation | query behavior |
|---|---|
| healthy, caught up | succeeds |
| healthy, still catching up (lag) | succeeds (partial/current state) |
| **faulted** (an event could not be folded) | **fails with fault context** — event id, type, projector, position; never a payload value |

**What to do when a query fails with a projection fault**:

1. The message names the event, the projector and the position. Find that event.
2. If it is a casing/deserialization problem, it is #1074 — fix the producer, or read the row with the `CaseInsensitiveLegacy` deserialization policy while you migrate.
3. If the projector's fold logic is at fault, fix the projector.
4. Once the cause is resolved, **rebuild the projection** with the operator reset below. A fault clears only by a deterministic rebuild that successfully replays the same position — an unrelated later event never clears it. If the poison is still there, the rebuild simply faults again at the same event.

Poison-event skip/quarantine is deliberately **not** a default: a projection silently skipping events it cannot apply is a return to the same class of silence. It may arrive later as an explicit, opt-in policy.

### Operator reset: `ResetProjectionFaultAsync` (admin-plane, operator-only)

Clearing a persisted projection fault is an **operator-only** action on the grain admin interface (`IMultiProjectionGrain`, alongside `GetStatusAsync`). It is **never invoked automatically** and is **not** exposed through `ISekibanExecutor` — application/query code cannot trigger it.

- **Read the committed token first.** On an **upgraded serving silo**, call `TryGetProjectionFaultAsync()` before reset. A successful `ProjectionFaultReadResult` with `HasFault = true` carries `Fault` (projector name, event id, event type, position, message, and first-observed UTC); use its projector name, event id, and position verbatim for `ResetProjectionFaultAsync`. `HasFault = false` and `Fault = null` means only that **no committed descriptor** exists. Do not synthesise a token or make a failed query/`Exception.Data` inspection the normal recovery flow (the legacy annotations remain compatible, but are no longer the canonical operator API).
- **Treat the other read outcomes as errors, never as no-fault.** The default interface body is only an implementer-compatibility guard: a direct old fake returns explicit unsupported. It does **not** make an old serving silo expose the new RPC; upgrade the silo first. A failed read (a faulted task in 11; a `ResultBox` error in 10.x) can
instead be a committed-state read failure. During a transient fault-descriptor write outage, ordinary queries still fail closed while this read correctly reports no *committed* fault — wait for/retry the durable write rather than attempting a reset with a live-only identity.
- **The persisted descriptor is the authority.** The token is compared against the current *persisted* fault inside the single-writer gate. A stale token, a descriptor changed by a concurrent write, a wrong projector, or no fault present is rejected with a normal error and **no write and no fault clear**. A same-token race commits at most once.
- **Derived state is rebuilt.** A correct token durably clears the descriptor **and** the derived projection checkpoint, so the projection **rebuilds from the beginning** by catch-up. This does not delete any authoritative events — only the grain's derived snapshot/checkpoint. The first-query barrier prevents any early "healthy" answer before the rebuild reaches the head.
- **The clear is earned, not assumed.** Only after the durable clear commits is the live actor fault cleared and a fresh activation requested. If the poison still cannot be folded, the per-event boundary **re-establishes and re-persists** the fault on rebuild — the reset never skips or quarantines. A permanent clear happens only when the same position replays successfully.
- **Recognise a re-raise.** The original fold exception keeps its real stack and four existing `Exception.Data` annotations, and has no re-raise marker. A fault reconstructed from durable state is `SekibanProjectionFaultException`: `IsReRaise` and `Sekiban.Projection.IsReRaise` are true, and its message says it was **previously faulted** at the recorded position with its **first observed** UTC time. The first observed fault has a dedicated log event with the original stack; later re-raises use a different event id, so searches do not conflate them.
- **A version change scopes away an old fault.** Before catch-up, reset, query, or this admin read can run, activation compares the committed projector version with the running version. A mismatch performs one awaited metadata write which clears only the five fault fields, then continues without restoring the old fault. If that write fails, activation fails before serving anything; it never exposes an in-memory-only no-fault answer. Matching versions still restore and fail closed as before.
- **Partial-failure semantics (two stores).** The reset touches two derived stores — the grain state (the descriptor) and the external snapshot store — in this order, under the single-writer gate: validate the token, then invalidate the external snapshot, then durably clear the descriptor. It is **not** a single atomic transaction, so:
  - If the **external invalidation fails**, the descriptor clear is skipped: descriptor, live fault and the external snapshot are all retained — nothing changed. Retry the same token once the store recovers.
  - If the external invalidation **succeeds but the descriptor clear fails**, the external snapshot is already gone but the descriptor and live fault are retained, so every query stays rejected (fail-closed). This is coherent: a later rebuild regenerates the snapshot, and the retained descriptor keeps the projection rejecting queries until you retry the same token, which then completes the clear. A deleted-but-not-yet-regenerated snapshot is harmless — it is derived-only, and no authoritative events are ever deleted.
  - No **in-flight upsert can race the delete**: **every** external snapshot mutation goes through one activation-local coordinator — all three upsert paths (normal persist, streaming persist, version rewrite) **and every delete**, including the public `DeleteExternalStateAsync` admin call and the reset's own invalidation. No direct-to-store bypass remains. So the delete waits for any parked/in-flight upsert to finish before it deletes, and no upsert runs concurrently with it. On top of that, the coordinator **rejects any upsert while a live or committed fault exists**, so a faulted projection persists no derived state and no stale upsert can recreate what the reset removes. Catch-up runs on an interleaving grain timer, so this coordinator — not just non-reentrancy — is what makes the ordering hold. (A durable epoch/tombstone would only be needed for a hypothetical multi-writer or cross-silo persister, which the current model does not have.)
  - The fault rejection is an **explicit failure, not a silent success**: a blocked upsert is reported as a failed attempt carrying a stable `ExternalPersistenceBlockedByFaultException` (a `ResultBox.Error` in 10.x), never a success carrying `false`. This matters because callers that inspect only the success flag would otherwise mistake a rejection for a completed save — so normal and streaming persistence never report "saved" or advance any persisted metadata after a rejection, and a version rewrite keeps `updated = false` and performs no projector-version write.

## Conditional (unique-key) append: in-doubt, key-reuse, and the Cosmos tag-repair gate

This concerns the optional SEK-G15/G16 `IConditionalEventStore.AppendIfUniqueAsync` contract (see [Storage Providers](11_storage_providers.md)). It is not on the unconditional write path.

**Symptoms & what each outcome means**:
- `ResultBox.Error` carrying `ConditionalAppendInDoubtException` (WithoutResult: the same exception is thrown). The append could **not** be resolved to a definite outcome. This is **retryable** (`IsRetryable == true`) — it is NOT a fifth success/conflict status.
- `KeyReuseConflictException`. The idempotency key is already claimed by a **different** operation (the persisted fingerprint differs). This is a programming error surfaced loudly, not a transient.
- `DynamoConditionalAppendLimitException`. The request would exceed a DynamoDB `TransactWriteItems` limit (more than 100 items = 1 event + 100 tags, or a duplicate item key from duplicate tag strings). Raised **before any network call**; permanent, not retryable.
- `ConditionalAppendCommittedStateCorruptionException`. A same-operation retry found an existing committed index/tag row that **disagrees** with the event. This is **NOT retryable** (`IsRetryable == false`) — the row is never overwritten. Investigate; do not loop retrying.
- `ConditionNotSupportedException`. The resolved store cannot enforce the requested write condition — fails closed before any store call rather than degrading to an unconditional write.

**Causes & fixes**:
- **In-doubt after a conflict with no readable winner, or after a cancellation/timeout** (`ReasonCode` `winner-unreadable-after-conflict` / `ambiguous-after-write`): the store signalled a claim collision (or the call was cancelled after a possible durable commit) but no committed winner could be read back to verify it. **Retry** — the retry converges to `AlreadyCommittedSameOperation` once the winner commits. A post-durable-commit cancellation/timeout is first resolved by an authoritative read + fingerprint (and, on Cosmos, the committed-state gate) to `AlreadyCommittedSameOperation` when possible, and only otherwise surfaced as in-doubt.
- **In-doubt because the committed state could not be verified** (`ReasonCode` `committed-state-unverified`): this is **Cosmos-specific**. Cosmos writes the event document and its tag rows in separate phases, so a crash after the event create leaves a committed event whose tag-scoped visibility is not yet restored. A same-operation retry idempotently repairs every **missing** tag row **before** returning `AlreadyCommittedSameOperation`; if that repair still fails transiently (the tag store is still faulting) the outcome is in-doubt — never a false `AlreadyCommitted` while tag rows are missing. **Fix**: retry; if it persists, run the Cosmos tag repair/sweep (see [Storage Providers](11_storage_providers.md)).
- **Non-retryable committed-state corruption** (`ConditionalAppendCommittedStateCorruptionException`): a same-operation retry found a tag row that already exists under the deterministic identity but **disagrees** with the event (strict content mismatch). Unlike a missing row, a disagreeing row is an integrity violation: it is never overwritten and retrying will not clear it. **Fix**: investigate how a conflicting row came to occupy that identity (an out-of-band writer, a botched migration); do not loop retrying.
- **A key-reuse conflict you did not expect**: two different payloads/tags were submitted under the same idempotency key. Keys must name the *operation*, not the caller. Use a stable key derived from the operation identity (e.g. the migration name), and build the identical event on every host.
- **A DynamoDB limit error**: reduce the tag count to ≤ 99 (1 event + 99 tags = the 100-item cap) and deduplicate tag strings; a conditional append is single-event by contract.
- **Secret-safety**: none of these exceptions carry the raw idempotency key or the payload — only opaque fingerprints, the provider name, the ServiceId, and the *derived* EventId (and, for corruption, a derived row-id hash). Do not add logging that reconstructs the key from the request.

### Post-write failure taxonomy (what to do on each)

A failure's timing relative to the durable commit decides the recipe. These are distinct — do not treat every post-write error as retryable or as success:

- **(a) Rollback before commit (known pre-commit failure)** — the write failed (or was cancelled) BEFORE it committed; no durable claim exists. It surfaces as the EXACT original provider/cancellation/transport exception (the original `OperationCanceledException` and its `CancellationToken` are preserved) — NEVER a typed `AmbiguousAfterWrite`, which is reserved for provider-declared post-commit ambiguity. **Recipe**: retry; it converges by claiming the key. *Proven by*: SQLite and Postgres "cancelled-before-commit" tests (real DB) — nothing durable, original cancellation surfaced, retry appends.
- **(b) Response loss after a durable commit (transport OR cancellation)** — the transaction/event+rows committed durably, then the response was lost. The provider signals an internal post-commit ambiguity marker (never the raw transport exception), and the shared orchestrator resolves it authoritatively **on the same call** under a BOUNDED, caller-independent verification budget — an authoritative winner read + fingerprint (and, on Cosmos, the committed-state gate). It returns `AlreadyCommittedSameOperation` with the original winner's receipt. **Recipe**: usually nothing — the same call already returned the winner's receipt. *Proven by*: Postgres (real DB), SQLite (real DB), Cosmos multi-tag (production fault seam over an in-memory double) post-commit tests, all asserting same-call AlreadyCommitted with the exact stored-winner receipt.
- **(c) Bounded verification cannot complete** — the same-call authoritative verification exceeds its independent budget (a hung/failed provider) or finds no readable winner. Surfaces as typed retryable `ConditionalAppendInDoubtException` (`AmbiguousAfterWrite`) preserving the original cause and its exact `CancellationToken`; the caller's own cancellation never cancels the verification. **Recipe**: retry; it converges once the winner is readable/committed. *Proven by*: a bounded-verification unit test over the shared orchestrator (readback within budget → AlreadyCommitted; readback hangs past budget → prompt typed `AmbiguousAfterWrite`).
- **(d) Conflict with unresolvable winner** — a claim conflict could not be resolved because the winner could not be read (or its committed state could not be verified). Surfaces as typed retryable `ConditionalAppendInDoubtException` with a closed `Reason`. **Recipe**: retry; it converges once the winner is readable/committed. *Proven by*: Cosmos bare-409-no-winner and repair-failure tests; DynamoDB bare-conflict-no-winner test.

Provider-test fidelity: Postgres uses a real container (Testcontainers) and SQLite a real temp-file database; Cosmos uses the production fault seams over an in-memory faithful double; DynamoDB uses a thread-safe fake. Claims of "real provider" apply only to Postgres/SQLite.

## Serialization Exceptions

**Symptoms**: `JsonException` during event replay or API responses.

**Fixes**:
- Keep event payloads backward compatible; avoid removing required properties.
- When renaming records, register both old and new names via custom converters.
- Validate that `[GenerateSerializer]` attributes exist for Orleans-managed payloads.

## Azure Queue Stream Issues

**Symptoms**: Missing events in projections when using Azure Queue streams.

**Fixes**:
- Ensure queues exist and the service principal has permissions.
- Adjust `BatchContainerBatchSize` and `GetQueueMsgsTimerPeriod` for throughput vs latency trade-offs.
- If running locally, verify Azurite connection strings.

## Dapr Integration

Not yet available. If you see references to `Sekiban.Pure.Dapr`, they apply to the pure aggregate runtime, not DCB.
Stick with Orleans until Dapr support ships.

## Serialized-Commit Wire Contract Compatibility (SEK-G17)

**Symptoms**: A mixed-version deployment reports the serialized-commit wire contract as "broken", or an endpoint returns a
null-reference 500 on a request that looks structurally off.

**Causes**:
- The official contract (`eventCandidates` + base64 `payload` + `eventPayloadName` + **per-event `tags`** +
  `consistencyTags`) has NOT changed across dcb-v10.2.2 → 10.6.0. Issues #1087/#1088 traced the reported break to a
  DIFFERENT downstream shape (`events` / `payloadJson` / per-commit-`tags`) exposed under the same route and misdescribed as
  mirroring the framework contract.
- The framework contract historically had no version discriminator, no pinned property names, no normative spec, and no
  golden-wire tests, so a wrong compatibility claim had nothing to fail against.

**Fixes**:
- Treat the normative spec in `07_json_orleans_serialization.md` ("Serialized Commit Wire Contract") as authoritative, and
  make any compatibility claim pass the golden vectors (`SerializedCommitWireGoldenTests`).
- Do NOT add serialization attributes to the positional DTOs to "fix" naming; pin via the contract-owned
  `SerializedCommitWireContract` / `SerializedCommitWireJsonContext` instead. Attributes would change fresh-options
  consumers' PascalCase output.
- For an explicit version and typed errors, accept requests through `ISerializedCommitAcceptor` /
  `SerializedCommitAcceptor`: an unknown `version` fails closed with `UnsupportedSerializedCommitEnvelopeVersionException`
  and a malformed shape with `MalformedSerializedCommitException` — before any side effect, instead of a null-reference 500.
- A downstream adapter that collapses per-event tags into per-commit tags may do so ONLY when every event in the commit
  shares an identical tag set, and must reject the rest explicitly.

## Multi-Projection Cross-Instance Divergence / Checkpoint Drift (SEK-G18)

**Symptoms**: In a scale-out topology (2+ instances over one shared event store), two
instances answer the SAME query with DIFFERENT values for a racing-create entity and never
converge, yet report `IsSafeState=true`. Or, across an independent-host restart with zero new
events, the persisted checkpoint's position/`EventsProcessed` changes.

**Causes**:
- The served (unsafe) multi-projection state used to fold events in ARRIVAL order and was
  never reconciled against the globally-ordered safe state (#1092), so first-arrival won
  permanently and `IsSafeState` was attached from a timestamp comparison (a lie for an
  unreconciled payload).
- On checkpoint restore, catch-up start was re-inferred rather than taken from the record's
  `LastSortableUniqueId`, re-folding an already-reflected event (#1086).
- The persisted `EventsProcessed` was the TOTAL served count (safe + still-unsafe), but the
  record's position is the SAFE position. On restore the total seeded the counter and the
  exclusive catch-up from the safe position re-added the still-unsafe events, DOUBLE-COUNTING
  them; the cross-cluster staleness guard then compared total-vs-total instead of
  safe-vs-safe (#1086 / #2).

**Fixes** (framework, SEK-G18 — no action required beyond upgrading):
- The served state is now re-derived at every graduation as `safe + ordered remaining buffer`;
  `IsSafeState=true` means served-identical-to-safe. Out-of-global-order safe promotions on a
  compacted baseline trigger a full ordered rebuild from the authoritative store; queries await
  the rebuild barrier or fail closed (never a stale success).
- Catch-up after restore starts exclusive of the record's `LastSortableUniqueId`.
- The persisted `EventsProcessed` is now the SAFE-checkpoint count (the events reflected in the
  safe state at the persisted safe position), paired with that position, so restore + exclusive
  catch-up re-adds the still-unsafe events exactly once (no double count) and the cross-cluster
  staleness guard compares safe-vs-safe. A legacy record written with the old total count is
  `>=` its safe count, so the comparison is at worst conservatively skip-biased, never a stale
  overwrite. (The exclusive-after-position boundary is pinned with EXECUTABLE vectors for every
  provider path — in-memory + SQLite in the core tests, real Postgres in CI Testcontainers, and
  Cosmos, DynamoDB and Hybrid each driving the real store's production read construction through a
  faithful seam that fails if `> since` regresses to `>= since`.)
- Application projectors should still implement create arms as true first-event-wins
  (`if (state.Contains(id)) return state;`) so the globally-earliest event is authoritative.

### Cross-cluster shared-store convergence — CLOSED in G20 (10.8.0)

**This was the SEK-G18 residual; SEK-G20 closes it.** When two or more *independent* clusters share
one external checkpoint row (`dcb_multi_projection_states`, keyed by
`serviceId/projectorName/projectorVersion`), and one cluster performs a retrograde full-rebuild, a
peer still holding the old checkpoint used to be able to re-upsert (re-contaminate) the row — with
the LATER (post-retrograde) safe position — before it observed the retrograde event. That was a
**permanent false-safe**: a fresh activation restoring the recontaminated later-position checkpoint
would let the exclusive-after-position catch-up start *after* that position and **permanently skip
the missing earlier event**, reporting `IsSafeState=true` over a state that omits an authoritative
event, never self-healing.

**How G20 closes it** — a two-layer CAS on the shared checkpoint row (see
[Storage Providers → Generation-aware checkpoint CAS](11_storage_providers.md#sek-g20-generation-aware-checkpoint-cas)):
- Every product checkpoint persist is an **expected-token CAS**. A stale writer (a peer that parked
  before another cluster tombstoned the row) is `ConditionRejected` and **never re-contaminates** the
  row — this is the core fix.
- Invalidation is a durable **generation bump + tombstone** (not a delete), visible to other clusters
  before the local rebuild proceeds. The prior payload is retained under the tombstone.
- A fresh activation reads the control plane (generation / exact token / lifecycle) **before** binding
  any payload: a tombstone forces a full ordered replay and a rebuilt-commit on the exact tombstone
  token (one atomic same-row CAS). Exactly one rebuilder wins; losers refetch.
- Non-capable stores (a custom `IMultiProjectionStateStore` that does not implement the capability)
  **fail closed** to the G14 fault path on a retrograde invalidation, rather than silently rebuilding.

Existing checkpoint rows read as generation 0, revision 0, Active — an additive per-provider schema
upgrade (proven against a real pre-G20 database), no event/payload migration. **Mixed-version
hazard**: on SQLite the legacy `INSERT OR REPLACE` upsert resets the control columns, so a pre-G20
WRITER can erase a tombstone — protection is complete only when every writer is upgraded to 10.8.0.
The release gate for the full fix is G18 + G19 + G20.

## Duplicate first-writes within one activation — CLOSED in G19 (10.8.0)

**Symptom.** Two create commands for the *same* consistency tag both succeed on a single cluster (non-overlapping
reservations), so applications cannot rely on a "this ID already exists" command error and every create projector must be
duplicate-tolerant.

**Cause.** The tag first-write reservation compared versions only when *both* the expected and the current version were
non-empty. An empty expected version (a first write) skipped the check, so a second first write against a tag that already
had committed state passed.

**How G19 closes the single-activation race.** In the actor lock and after catch-up, an empty expected version means
"expect the tag to be empty",
so a second non-overlapping first write **conflicts** through the existing failure channel (a `ResultBox.Error` on
WithResult, the thrown exception on WithoutResult; no new public exception type). SEK-G30 subsequently separated an unobserved tag (`null`, Unspecified: reserve without comparison) from
an observed-empty tag (`""`, AssertEmpty); non-empty versions remain ExactMatch. See
[Three-state reservation semantics](03_aggregate_command_events.md#three-state-reservation-semantics-sek-g19--sek-g30-10110).

<a id="fast-and-strict-tag-consistency"></a>

### Choosing between fast and strict tag consistency

Reservations serialize writes within one `TagConsistentGrain` activation. The default Orleans directory is eventually
consistent and “Allows occasional duplicate activations during cluster instability.” Microsoft recommends starting
with it. No probability is published. The opt-in `AddDistributedGrainDirectory()` is available from Orleans 10.0
and is in preview; Microsoft says it “prevents duplicate grain activations even during cluster instability.”
See [Orleans grain directory](https://learn.microsoft.com/en-us/dotnet/orleans/host/grain-directory).

A silo declared dead, even mistakenly during a partition, continues running until it reads its status from the membership
table; “it terminates its process” once it learns that status. See
[Cluster management in Orleans](https://learn.microsoft.com/en-us/dotnet/orleans/implementation/cluster-management).
Our inference is that a stronger directory lowers the probability of competing writes, but cannot cancel a command
already running on that silo. Each Sekiban activation has its own reservation lock and cached head: two activations can
both reserve the same head and append. Independent clusters also have independent reservations.

- **Fast:** trust Orleans, with the derived storage fence `Off`. A rare stale write can be accepted during membership
  churn (deployments, scaling, crashes, pauses or partitions). Choose this when the domain can compensate.
- **Strict:** use PostgreSQL with `DeriveFromReservations`. Stale writes are rejected within the documented boundaries:
  provision the enablement epoch and follow the all-writer protocol; unread emitted tags and non-consistency tags are
  unfenced. This does not make external effects exactly-once or promise that mistakes cannot happen.

Both Orleans facades explicitly implement `IConditionalCommandExecutor` to select `TagConsistencyFence` per typed
`ExecuteAsync` command: null inherits the global mode, while `Off` / `DeriveFromReservations` overrides it.
The serialized commit path and `ExecuteCommandAsync` follow the global mode. Interface detection means execution options
are accepted; `ConditionalAppend` is always rejected with `ConditionNotSupportedException`. Use the store-level API for
unique-key append. For a strict command ([details](11_storage_providers.md#derived-fence-tagconsistencyfenceoptions)):

```csharp
if (executor is IConditionalCommandExecutor conditional)
{
    await conditional.ExecuteAsync(command, new CommandExecutionOptions
    {
        TagConsistencyFence = TagConsistencyFenceMode.DeriveFromReservations
    }, cancellationToken);
}
```

| Provider | Fast / ordinary writes | Available storage protection and Orleans reachability |
|---|---|---|
| PostgreSQL | Reservations; canonical head maintenance still runs | Durable multi-tag expected-position CAS and derived fence; Orleans supports global and per-command typed selection |
| Cosmos DB | Reservations | No expected-position fence and none is planned. Single-event unique-key append for create-once operations is available through a separate General executor or the store, **not** an Orleans executor option |
| DynamoDB | Reservations | Single-event unique-key append; no expected-position fence; Orleans execution options always reject unique-key conditions |
| SQLite | Reservations | Single-event unique-key append; no expected-position fence; Orleans execution options always reject unique-key conditions |
| InMemory | Reservations; volatile state | Ordinary `InMemoryEventStore` does not support conditional append; testing-only `InMemoryConditionalEventStore` claims are instance-local and volatile |

Cosmos DB has no expected-position fence and none is planned. Strict workloads should use PostgreSQL.
Events and tags are in separate Cosmos containers, without a transaction spanning them.
Single-event unique-key append remains available for create-once operations.

Costs here describe code operations, not measured performance: PostgreSQL already inserts, locks, reconciles and advances
heads with the fence off. Enabling the derived fence adds epoch existence queries and comparison/validation, rather than
another head transaction. See
[derived-fence costs and boundaries](11_storage_providers.md#derived-fence-tagconsistencyfenceoptions).
Projection convergence over durable duplicate events does not provide create uniqueness.

**Behavior change**: from 10.8.0, competing asserted-empty creates handled by the same activation result in a
consistency error for one side. The G18 + G19 + G20 release gate addressed convergence, the single-activation
first-write check and checkpoint CAS; it did not add a storage fence to normal command writes.

## Valid cross-cluster update is rejected against an empty actor cache — CLOSED in 10.8.2 (SEK-G22)

**Symptom.** A command's tag-state fold sees a durable write from another cluster, but its reservation fails with a
non-empty-expected/empty-current conflict. Retrying or reactivating the actor may make the same command succeed.

**Cause.** The tag-consistent actor had successfully cached the tag as empty before the remote commit. Nothing notified
that activation, while the command fold independently read the newer shared-store state.

**Fix.** Only this stale-empty shape gets one authoritative `GetLatestTagAsync` re-check under the reservation lock. A
match succeeds; still-empty, another version, or a read failure fails closed. Every successful result is adopted before
the exact-match decision, preventing a subsequent expect-empty reservation from reopening G19. All normal and
empty-expected paths remain read-free.

**Boundary.** This removes a false rejection; it does not add cross-cluster uniqueness. Use G15/G16 conditional append
for uniqueness across clusters. Version 10.8.2 changes no public API, schema, default, or migration requirement.

## Cold first query waits for the full SafeWindow — CLOSED in 10.8.1 (SEK-G21)

**Symptom.** Immediately after a write, the first query to a cold multi-projection activation can fail closed for almost
one full `SafeWindow`, even though that query's catch-up logs show `CurrentPosition == TargetPosition == head`.

**Cause.** The first-query barrier correctly started at the safe/restored checkpoint, but incorrectly judged completion
using the safe position. An event inside the SafeWindow therefore could not count as reached until graduation.

**Fix.** START remains the safe/restored checkpoint so G14 poison events are re-read. REACHED now comes only from the
authoritative cursor returned by the specific in-call read; shared timer progress is never proof. Cold state, snapshot,
scalar, and list queries can therefore return the current `IsSafeState=false` result as soon as their own catch-up reaches
the fixed head. Genuine short reads and read failures remain fail-closed and retryable, and poison faults, G18 rebuilds,
G20 tombstone/CAS handling, public APIs, schemas, and SafeWindow settings are unchanged.

## Events show "GeneralSekibanExecutor" instead of the real user — CLOSED in SEK-G23

**Symptom.** Every event in the store has `ExecutedUser = "GeneralSekibanExecutor"`, even though the API knows the
caller identity.

**Cause.** The command path has no access to HTTP context or caller identity unless you provide it explicitly.

**Fix.** Implement `IExecutedUserProvider` and register it in DI. The command path evaluates it once per command and
writes the returned value into every `EventMetadata.ExecutedUser` produced by that command. If the provider is absent or
returns `null`/empty, the value falls back to `"GeneralSekibanExecutor"` to preserve the historical default. The
serialized/WASM commit path always uses `"SerializedSekibanExecutor"` regardless of the provider.

```csharp
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IExecutedUserProvider>(sp =>
    new HttpContextExecutedUserProvider(sp.GetRequiredService<IHttpContextAccessor>()));
```

> **Lifetime guidance.** The executor captures the provider. A scoped or transient provider requires a scoped or
transient executor registration. The ambient HTTP-context pattern keeps the provider singleton, so the executor may also
be singleton.

The provider parameter is optional on all executor facades, so existing call sites require no changes.

## Events disappear after a host clock rollback — CLOSED in 10.13.0 (SEK-G31)

**Symptom.** An event is committed successfully but an incremental projection that reads `> checkpoint` never sees it.
This can happen when the writer's UTC clock moves behind the tick prefix of the last persisted `SortableUniqueId`.

**Fix.** All production executor write paths use one DI-singleton monotonic generator. Before the first event-producing
operation for each normalized service id, the executor reads that service's persisted head and atomically seeds the
logical tick floor. Allocation uses `max(TimeProvider.GetUtcNow().UtcTicks, previous + 1)` and keeps the existing fresh
Guid-derived suffix and 30-digit wire format. A head-read failure fails before reservations, allocation, or writes and
is retryable; it never falls back to wall-clock time.

**Guarantee boundary.** This protects writes made through the store-aware Sekiban executor paths within one process and
across their restarts. It is not a distributed sequencer. Size projection `SafeWindow` for the maximum expected skew
between different hosts. A caller that writes directly to `IEventStore` and constructs ids itself owns this ordering
responsibility.

**WSL2.** If the clock repeatedly jumps, check for competing Hyper-V and `systemd-timesyncd` synchronization. Update WSL,
run `wsl --shutdown` from Windows, restart the distribution, and ensure only the intended time-sync mechanism is active.
The monotonic allocator prevents same-host rollback from hiding events, but correcting persistent clock drift remains an
operational requirement.

**10.13.0 release note.** DCB executor-generated `SortableUniqueId` values are now monotonic under host-clock rollback
and are seeded lazily from the per-service store head after restart. Public legacy constructors and static signatures,
the 30-digit format, and random-suffix semantics remain compatible.

## Clock skew between processes (SEK-G116)

Previously, a slower process could observe a faster writer's event and commit an id below that observation.
The tag head then stayed unchanged, so a cached tag state omitted the new event and a later command could lose
an update without duplicate activation.

The executor now seeds its generator after **all** reservations succeed and before allocating any event ids.
On typed commands and serialized commits, every allocated id exceeds the reserved positions of consistency tags
attached to the emitted events. A failed reservation causes no observation-derived seed; the existing once-per-service
startup seed still runs before reservations. On typed unique-key (`ConditionalAppend`) commands, allocation exceeds
the last position of every state the handler read through tracked state access, without adding a reservation.

The reserved paths do not cover a tag read but not attached to an event, non-consistency tags, or unobserved tags
in a multi-tag write. `GetTagLatestSortableUniqueIdAsync` and direct store head reads are not tracked, including on
the typed unique-key path; callers using those heads must ensure their event id exceeds the head themselves,
by seeding their generator or checking the allocated position.
Serialized unique-key commits, writers in other clusters or older versions, and already stored inverted events
are also outside this fix. A cached activation missing an already inverted event does not recover through this change.
The derived PostgreSQL fence remains the backstop that rejects remaining inversions on enforced tags.

Ids encode **logical time**, at least the allocating generator's wall clock, and no bound on how far they run ahead
is promised. A real stored far-future position becomes the floor of every process that observes it **without a restart**.
The floor remains after clocks are corrected because `Seed` never lowers it. Allocation fails when logical ticks reach
`DateTime.MaxValue`. While ids are ahead of wall time, multi-projection safe-window logic keeps those events unsafe
and cold-event export waits until wall time catches up. The generator is still not a distributed sequencer;
configure `SafeWindow` to cover expected clock skew and correct clock drift. This change adds neither a cap nor a warning
for large jumps. Cache validity for already inverted events and lifting from the reservation actor's latest for
unobserved writes remain follow-ups.

## Verify-only materialized-view startup and SQL policy — dcb-v10.14.0 (SEK-G32)

`MvInitializationMode.VerifyOnly` is the explicit BYO-database path. It verifies a versioned declarative schema contract
and pre-provisioned registry bindings through a read-only provider inspector. It never ensures infrastructure, invokes
projector initialization, executes fallback DDL, or seeds registry rows. The four provider inspectors use catalog reads;
the SQLite verifier uses a read-only metadata path and does not run the normal session PRAGMAs. SQL Server requires
`MvOptions.SqlServerInspectionConnectionString` to name a distinct least-privilege inspection principal; it must have
no database/object write permission and enough non-writing catalog metadata visibility (such as database `VIEW
DEFINITION`) for the schema contract. Verify-only returns typed `UnsupportedProviderCapability` before catalog reads
when that principal is absent or cannot establish the capability. `ApplicationIntent=ReadOnly` is not used as a
standalone-instance enforcement mechanism.

`MvSqlStatementPolicyMode.Enforced` is opt-in. It preflights every initialization/apply batch and gates rows, single-row,
and scalar query ports before provider execution. It removes raw connection/transaction access from the projector while
`Legacy` remains the compatibility default. Missing, throwing, invalid, or denying policies fail closed with typed safe
reasons, and cancellation remains cancellation. Hosted workers retry verification and do not fall back to schema ensure.

## Strict sortable-unique-id waits — dcb-v10.15.0 (SEK-G33)

`IWaitForSortableUniqueId` remains the legacy, fail-open contract. Orleans WithResult and WithoutResult single-query and
list-query facades still wait with the adaptive policy and execute the query after a timeout. InMemory keeps its historical
legacy no-wait behavior. Cancellation is never converted to a timeout or a query result.

Opt in to fail-closed freshness with the memberless marker:

```csharp
public sealed record FreshStudentQuery(string? WaitForSortableUniqueId, string StudentId)
    : IStrictWaitForSortableUniqueId;
```

Strict waits use the same policy on all four Orleans surfaces and on strict InMemory queries. A timeout is reported as
`SortableUniqueIdWaitTimeoutException` before query serialization or execution, with the target, selected timeout,
monotonic elapsed time, and best-effort last observed projection position. A diagnostic head read may be unavailable;
that does not mask the timeout. Probe failures and `OperationCanceledException` pass through unchanged.

Adaptive timing preserves the legacy boundaries: a target more than five seconds old uses a five-second timeout; a target
exactly five seconds old, in the future, or not parseable uses thirty seconds. Probes are separated by a maximum 200 ms
interval. The strict marker has no members, so it adds no JSON/Orleans wire property (G17 negative wire shape).

Wait metrics use bounded `surface`, `mode`, and `outcome` labels only; target IDs are never metric dimensions. The
acceptance tests inject a `TimeProvider` and delay seam, so 5-second, 30-second, and 200-ms behavior is deterministic
and uses no real sleeps. Existing consumers compiled against the published 10.14.0 packages are also executed against
the current binaries without recompilation to guard the public constructor and wire compatibility boundary.

## Materialized-view verified execution and honest refusals — dcb-v10.15.0 (SEK-G34)

`VerifyOnly` is now an observation-only mode with honest command results: event apply, catch-up (including an empty
batch), checkpoint capture, lifecycle promotion, and public refresh fail with the secret-free typed
`MvTransitionNotAllowedException`; activation and forced reverse return
`MvActivationFailureReason.TransitionNotAllowed`. A zero result in this mode is no longer a plausible success value.

Hosts that provision schema separately and need a worker to execute use the additive
`MvInitializationMode.VerifyAndExecute = 2`. It verifies the existing schema and registry bindings, never performs
DDL/ensure/seed work, and permits projector and lifecycle DML only with an explicit non-allow-all
`MvSqlStatementPolicyMode.Enforced` policy. The full event batch is authorized before its first DML or registry
command. A real PostgreSQL DDL-denied-role proof covers allow, reject, checkpoint/active-pointer atomicity, and the
no-post-authorization-execution boundary.

**Migration note.** Existing `CreateOrEnsure`, public CLR signatures, and enum values 0/1 remain compatible. Move only
deliberate pre-provisioned execution hosts to `VerifyAndExecute`, provide an enforced policy, and grant their runtime
role DML rather than DDL. A 10.14.1-built binary consumer and an additions-only public API comparison run in CI.

## Projection-status heartbeats stay live across row loss and rolling versions — dcb-v10.16.0 (SEK-G35)

Projection-status heartbeat writes now keep an activation-pinned writer identity. Recreating an actor host during a
rolling deployment does not move an existing activation from its original projector version to the newly registered
one. The next activation is the intentional boundary at which the new version begins to write.

All providers retain a fail-closed expected-sequence CAS. Since dcb-v10.10.0, PostgreSQL and SQLite had an unreachable
update path; it is now a reachable guarded update, so a missing row with `expectedSequence > 0` is rejected rather
than becoming an unconditional insert. The producer rebases its local fence after that conflict and lets a later
scheduled operation use the ordinary sequence-zero create path. Before this release, Cosmos DB could derive a different
document identity after snapshot-derived committed-version metadata changed within a live activation, leaving every
expected-sequence update pointed at an absent row and freezing the heartbeat. Its activation-pinned physical identity
and conditional replacement behavior now prevent that failure. Rows from older versions or other clusters are
diagnostics, not garbage collection candidates: no automatic deletion is performed.

The serialized V1 status envelope and public CLR constructors remain compatible. The additive V2 status protocol is
the opt-in path for expected-versus-observed projector-version diagnostics and reports `Current`, `VersionMismatch`,
or `StaleOrOrphan` without changing V1 golden payloads.

## Projection-status rows expose their committed timestamp and version-match axis — dcb-v10.17.0 (SEK-G36)

The passive reader now returns the exact row `RecordedAtUtc` and an independent `VersionMatch` observation. V1 JSON,
the 15-parameter `ProjectionStatusSnapshot` constructor and deconstructor, and the 5-parameter V2 wrapper constructor
and deconstructor remain compatible. The V2 wrapper carries the new timestamp and `Unknown` / `Match` / `Mismatch`
axis while its nested snapshot stays V1-shaped.

`VersionDisposition` deliberately keeps its legacy freshness-first behavior: a stale row is still
`StaleOrOrphan`. `VersionMatch` reports equality independently, so stale equal and stale unequal rows are no longer
indistinguishable to the consumer. `IsFresh` still requires both a recent committed timestamp and a live optional
lease. A stale mismatch remains an orphan candidate, not a deletion authorization, and dcb still performs no
selection, folding, retention, or cleanup policy.

### Catch-up turn-length warnings (#1253 item 6)

**Cause.** Applying a catch-up batch and the snapshot serialization that may follow perform synchronous work inside a grain turn. A large batch or state can keep that activation busy. Orleans measures each synchronous scheduler-task execution, not the total elapsed time of an asynchronous batch (I/O awaits can split it into multiple turns). The warning itself reports a busy activation, not a correctness failure; calls to that activation wait while the long turn runs.

**Threshold.** After diagnosing the warning as catch-up work, raise Orleans `SchedulingOptions.TurnWarningLengthThreshold` only as far as needed. The Orleans 10.4.2 default is **1 second**. For example, in the silo's service configuration:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;

services.Configure<SchedulingOptions>(options =>
    options.TurnWarningLengthThreshold = TimeSpan.FromSeconds(3));
```

This setting is silo-wide: raising it also silences long-turn warnings from every other grain for durations below the new threshold, and reduces the long-turn metric observations counted at that threshold.

The [10.4.2 scheduling options](https://github.com/dotnet/orleans/blob/v10.4.2/src/Orleans.Runtime/Configuration/Options/SchedulingOptions.cs) retain this default; the [scheduler logger registration](https://github.com/dotnet/orleans/blob/v10.4.2/src/Orleans.Runtime/Catalog/GrainTypeSharedContext.cs) still uses `WorkItemGroup`.

**Log filtering alternative.** Filter `Orleans.Runtime.Scheduler.WorkItemGroup`, for example:

```csharp
using Microsoft.Extensions.Logging;

logging.AddFilter("Orleans.Runtime.Scheduler.WorkItemGroup", LogLevel.Error);
```

This is the category of the scheduler logger that emits the warning in Orleans 10.4.2. The category filter is equally broad across grains and also suppresses other scheduler warnings in that category. Neither raising the threshold nor filtering logs makes catch-up or calls faster.

**Batch sizes and queries.** The other lever is to lower the two configurable batch sizes: `GeneralMultiProjectionActorOptions.CatchUpBatchSize` (default **500**) and `ColdEventStoreOptions.ColdCatchUpBatchSize` (default **100,000**). After a cold read, the requested batch size is at least the configured cold size (the maximum of the normal and cold sizes). The streaming path applies fixed chunks of **4096** (`StreamingCatchUpApplyChunkSize`), which is not configurable. Smaller configurable batches can reduce synchronous work per batch; snapshot serialization can still be expensive. For the query side, see [First query times out during catch-up](#first-query-times-out-during-catch-up-sek-g90-1253-item-5): `FirstQueryCatchUpMaxWaitMs` bounds the first-query gate wait when positive, but excludes activation and request queuing and is not a total response-time guarantee.

### First query times out during catch-up (SEK-G90; #1253 item 5)

`GeneralMultiProjectionActorOptions.FirstQueryCatchUpMaxWaitMs` defaults to `0`.
Values ≤ 0 preserve the blocking first-query barrier. Set a positive value, for example
`1000`, to bound the gate wait after query admission. A nullable
`ProjectorPersistenceOverrides[projectorName].FirstQueryCatchUpMaxWaitMs` overrides it;
null inherits, and zero or negative restores blocking behaviour for that projector.
Choose N well below Orleans `ResponseTimeout` and client/HTTP timeouts. N excludes
activation and request queuing; it is not a total response-time guarantee.

With this option enabled, the first query after activation joins the activation's background
catch-up and the gate settles only after that run completes. By default, completion requires
`MaxConsecutiveEmptyBatches` (5) empty batches at the catch-up interval (1 s). Even a short
tail can therefore take about 5 s before the gate settles, while the default in-call path
takes milliseconds. Choose N accordingly (for example, ≥ 10 s, within the timeouts above),
or expect an initial "catching up" response for a small N. Reducing this latency is a follow-up.

Only the generic activation arm without a pending durable rebuild marker is eligible,
including activation after snapshot restore failure and host recreation. Tombstones keep
SEK-G85 fail-closed behaviour; durable markers keep SEK-G18 behaviour. Checkpoint mutation,
operator reset/rebuild and in-activation host recreation re-arms remain blocking. Any
re-arm ends the bounded episode; extending bounded waits to those sites is a follow-up.

The query observes the activation's in-flight timer catch-up, or kicks a shared incremental
restart (`forceFull: false`) and background gate settlement. It never performs the full
replay inside an eligible query. Timer batches interleave, but global catch-up concurrency
limits can skip batches, so progress within N is not guaranteed. When the gate settles,
queries succeed; otherwise state/snapshot fail (in 11 the grain call faults for every caller; 10.x returned
`ResultBox.Error`), while scalar/list queries throw `InvalidOperationException` with `MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix`
(`Projection catch-up is in progress:`), current/target position and events processed.
A later query succeeds after background completion. Live projection faults take precedence
(SEK-G14), including faults discovered during the wait. The fail-closed query does not
change `LastError`; actual background failures still can.

`GetStatusAsync` exposes `FirstQueryCatchUpPending`, `CatchUpTargetPosition` (possibly null
before the first batch), and `LastBackgroundCatchUpError` (message and UTC timestamp, scoped
to the episode generation). It can remain visible in status after a successful settle until
the next arm. The last background failure is also included in the catching-up error, so an
outage remains visible. The appended status constructor parameters have defaults.
`MultiProjectionQueryFailClosedMessages.RebuildPendingPrefix` (`Projection rebuild is pending:`)
covers SEK-G18 and SEK-G85; `checkpoint tombstone` identifies the latter.

SEK-G21's authoritative start-position contract still holds. A background settle can use
an authoritative head read before the query arrived, so successful opt-in queries have
ordinary projection lag semantics, rather than guaranteed freshness at admission.
The existing 30-second `waitForCatchUp` helpers are unchanged.

The constants identify the start of the grain-generated message. Transport wrappers (for example the
`[TypeName] message` form that 11 still uses for exceptions Orleans cannot serialize) may prepend text, so hosts must
match with `Contains(prefix, StringComparison.Ordinal)`.
When catch-up is inactive and no initiation or settlement is in flight, a poll schedules the
shared background Ensure immediately. An already refreshed host can settle within N without
waiting for the timer's empty-batch threshold; the query never runs Ensure inline.

A minimal ASP.NET Core host mapping (adapt the error source to your query surface):

```csharp
using Sekiban.Dcb.Orleans.Grains;

// Map a thrown exception, or ResultBox.GetException() on the WithResult facade.
static IResult MapProjectionError(Exception error, HttpResponse response)
{
    if (error.Message.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix,
            StringComparison.Ordinal) ||
        error.Message.Contains(MultiProjectionQueryFailClosedMessages.RebuildPendingPrefix,
            StringComparison.Ordinal))
    {
        response.Headers["Retry-After"] = "2";
        return Results.Problem(statusCode: 503, detail: error.Message);
    }
    return Results.Problem(statusCode: 500);
}
```

### Missing snapshot after a projector version change (SEK-G93; #1253 item 7)

When activation finds no external snapshot for the current projector version while
`LastGoodSafeVersion > 0`, the log depends on the committed grain-state `ProjectorVersion`.
A non-blank previous version that differs from the current version (an upgrade or rollback)
is an expected rebuild. It logs at **Information**, event **1029** (`VersionChangeRebuildFromEvents`):

```text
No snapshot for {ProjectorName} v{CurrentVersion} yet (previous committed version {PreviousVersion}); resetting the integrity guard and rebuilding from events.
```

For the same version, or an unknown previous version (null, empty or whitespace), the existing
**Warning** remains unchanged and needs investigation:

```text
Resetting integrity guard: LastGoodSafeVersion was {LastGood} but external snapshot is missing. This allows catch-up to rebuild and persist a new snapshot. {ProjectorName}
```

Both paths reset `LastGoodSafeVersion`, `LastGoodPayloadBytes`, `LastGoodOriginalSizeBytes`
and `LastGoodEventsProcessed` to zero with the same write, allowing catch-up to rebuild from events.
The same-version Warning can also appear if a reset write did not commit and a later write
advanced the committed projector version; this classification errs toward the Warning.
See [#1253](https://github.com/J-Tech-Japan/Sekiban/issues/1253) item 7.

### Permanently tombstoned checkpoint blocked by the store-ahead check (SEK-G97)

**From 10.24.2.** This checkpoint heals on the next activation with no manual step. The activation
resets the integrity watermark, replays from a fresh host, and saves the rebuilt checkpoint at its
first persist, even when the retained event count exceeds every replayable event. Queries remain
fail-closed until catch-up completes; a later activation restores the Active checkpoint without a
full replay.

**Symptoms before 10.24.2.** After catch-up completes, Warning **1030** (`DurableRebuildObligationNotSaved`)
and `GetStatusAsync().LastError` report
`External store has newer safe state (X) than local (Y)`. The checkpoint slot remains
`Tombstoned`, and every activation fully replays the events. Queries remain correct after
the fail-closed catch-up gate settles; the rebuilt checkpoint cannot be saved. Confirm the
lifecycle in the multi-projection state store: grain status does not expose the durable slot
lifecycle after the gate clears.

**Temporary or permanent?** With no new writes, wait longer than the configured `SafeWindow`
(and any known clock skew), then allow catch-up and a persist retry to complete. Status reads
alone do not advance catch-up; use fail-closed queries (`GetStateAsync(canGetUnsafeState: false,
waitForCatchUp: false)`) to drive progress. If more events become safe and Y reaches X, the
checkpoint can heal. Differences caused by clock skew, a peer's smaller SafeWindow, or legacy
counts that remain reachable are temporary. If Y has stopped at the total number of replayable
events and X still exceeds Y, no waiting can fix this checkpoint.

**Likely causes.** The event store was reset or restored while the projection store was retained,
or a legacy checkpoint has an inflated `EventsProcessed` count. Tombstoning preserves that
payload and count; before 10.24.2, the store-ahead integrity check still compares them against the
rebuilt safe count. A retained Orleans `LastGoodSafeVersion` can instead stop persistence earlier
with `Integrity guard blocked persist` (1021), without 1030 or the store-ahead error. From 10.24.2,
the fresh activation also resets that watermark before replaying the tombstoned checkpoint.

**Recovery for versions before 10.24.2, for the affected checkpoint only.** Identify the **ServiceId, projector name, and
projector version**; the service scope is part of the checkpoint identity.

1. Delete that checkpoint row/document at the **provider level** from the multi-projection state
   table/container. For PostgreSQL and Cosmos DB, delete only the checkpoint for that service,
   projector name, and version, including its lifecycle/generation metadata. Do not delete events.
   If the checkpoint payload is offloaded to blob storage (an `OffloadKey` is set on the row), deleting
   the row does not delete the blob, and the key is lost with the row. Record the `OffloadKey` before
   deleting, confirm no other checkpoint references it, and clean it up under your blob retention
   policy; `IBlobStorageSnapshotAccessor` has no delete API, and the PostgreSQL/Cosmos `DeleteAsync`
   leave blob cleanup to the operator.
2. Immediately deactivate the grain with `RequestDeactivationAsync` so the next request uses a
   fresh activation. Restarting the host is an alternative way to replace the activation.
   A stale-token save rejection during deactivation
   just after the provider delete is expected and may appear as a persistence failure in logs.
3. Query with the fail-closed options above until catch-up completes. Confirm correct query results
   and an **Active** checkpoint in the provider store with the rebuilt event count. A subsequent
   deactivation/reactivation restores that checkpoint without a full replay.

`DeleteExternalStateAsync` is **not** the provider delete in step 1. On capable stores it tombstones
an Active row rather than removing it; on an already tombstoned row it preserves the existing
tombstone (no generation change). Before 10.24.2, it does not clear this stuck state.

The end-to-end contract is in
[`PermanentlyTombstonedCheckpointRunbookTests`](../../dcb/tests/Sekiban.Dcb.Orleans.Tests/PermanentlyTombstonedCheckpointRunbookTests.cs):
50 safe replayable events, retained count 100, and an unchanged tombstone after
`DeleteExternalStateAsync`. The first fresh activation serves the correct count and saves an
Active checkpoint with 50 events, no Warning 1030 and no store-ahead error. A later activation
restores it without a full replay. It uses the in-memory provider; no provider deletion or whole-host
restart is exercised by this test.

> **10.4.2 upgrade:** Upgrade the whole cluster together; mixed Orleans versions are unsupported. AWS template PostgreSQL scripts were refreshed. See [the deployment upgrade steps](16_deployment.md#orleans-1042-postgresql-upgrade). Orleans 10.4.0 changed request-latency instruments and grain metric dimensions; update dashboards and alerts.

## Multi-projection missing a committed event

If later events appear but an earlier change is missing, [check delivery and decide whether to rebuild](11_storage_providers.md#missed-orleans-stream-events).
