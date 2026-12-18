# Sekiban DCB 11.1.1

- Version `11.1.1` updates the same 26 DCB library packages as 11.1.0.
- Targets **net10.0 and net11.0**. Built with the .NET 11 SDK `11.0.101`.
- No DCB event data migration is required. Library dependencies are unchanged.
- **Orleans clusters upgrading from 11.1.0 do not require a full restart.** Grain interfaces, persisted grain state and serialized types are unchanged.

## Faster cold-start first queries (SEK-G182)

With `FirstQueryCatchUpMaxWaitMs > 0` (the templates use `5000`), the first query on a cold
`MultiProjectionGrain` can complete soon after catch-up reaches the event-store head captured for that wait.
Previously the timer waited for five consecutive empty batches at one-second intervals.

- The first waiter starts one shared head read per gate generation. It runs off the grain turn without populating the grain's store cache or extending any caller's deadline.
- While a waiter is active, an empty timer batch at or beyond the captured head triggers the final catch-up check early. The query still waits for that check to succeed.
- Projectors without external values can wait up to 200 ms for the silo's catch-up semaphore, capped by the remaining wait budget.

Without an active bounded waiter, timer completion and semaphore behaviour are unchanged. No public API changes.

## Checkpoint safety across clusters (#1467 part C, SEK-G181)

For stores supporting checkpoint compare-and-swap (CAS), `MultiProjectionGrain` skips restore when the slot
is tombstoned, the slot read fails or the payload fails the available metadata checks.
Without a verified token for its own version, the grain can only create an absent checkpoint.
Once the grain marks a host stale, it blocks both saves and query access to that host until replay replaces it.

**Read consistency still matters.** The slot and payload are read separately. Invalidation between reads can
go undetected, and matching metadata cannot verify the payload bytes. Skipped saves do not check the slot.
See [chapter 11, Known limits](../dcb_llm/11_storage_providers.md#known-limits).

- For clusters sharing a store, set `UseConsistentReads = true` on DynamoDB and use Session or stronger consistency on Cosmos DB.
- Run version rewrites only when no other cluster is rebuilding the target. A rewrite can copy a tombstoned source or overwrite a peer's rebuild.

## Fixes (SEK-G180)

- **DynamoDB.** With `DynamoDb:ServiceUrl` set, the client uses the configured `AWS:Region` as `AuthenticationRegion` for signing. Behaviour is unchanged if either setting is absent.
- **Projection status.** PostgreSQL in `LegacyAutoProvision` mode and SQLite file databases remember successful schema creation per store instance. SQLite counts creation in the constructor. Failed attempts can be retried.

## Behaviour changes

- **Activation.** A failed slot read, including a synchronous exception, triggers full replay on a fresh host without a fallback payload lookup. An absent slot follows the existing missing-checkpoint path.
- **Restore.** When the active slot supplies a record, the payload must match its `LastSortableUniqueId`, `EventsProcessed`, `UpdatedAt` and `OffloadKey`. A missing or mismatched payload discards the candidate token and triggers replay, including during external-value reload. A null slot record leaves the existing lookup unchanged.
- **Same-version saves.** A rejected create, a tombstone, a higher generation, a lost rebuild race or an absent slot on rejection refetch forces replay. An ordinary conflict between active writers in the same generation only refreshes the token.
- **Version rewrites.** The grain refuses a rewrite to its live projector version. Rewriting another version preserves the live version's token.
- **Dropped tables.** After the store remembers successful provisioning, the next heartbeat no longer recreates an externally dropped status table. Create a new store instance to provision it again.
- **Provisioning exceptions.** Until PostgreSQL records success, calls inside an ambient transaction run DDL without recording success. SQLite memory, temporary and `file:` URI databases still run DDL on each call.

## Upgrade checklist

1. Align DCB package references at `11.1.1` across all participating clusters.
2. Check shared-store consistency and coordinate version rewrites with other clusters.
3. Verify the signing region for custom DynamoDB endpoints and test a cold first query with your configured timeout.
