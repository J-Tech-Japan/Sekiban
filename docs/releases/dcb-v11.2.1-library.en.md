# Sekiban DCB 11.2.1

- Version `11.2.1` updates the same 26 DCB library packages as 11.2.0.
- Targets **net10.0 and net11.0**. The build pins .NET 11 SDK `11.0.101`.
- This release mainly fixes bugs. Public APIs, stored formats and library dependencies are unchanged, and no DCB event data migration is required.

## Commits (SEK-G195)

- **Tag state after a conditional append.** After an idempotent (unique-key) append, a tag state that was already cached could stay at its old version.
  The executor now notifies the tag actors after typed and serialized conditional appends, also when the append is a replay of an earlier write.
- **Serialized commits.** Cancellation between the write and the notification used to throw although the events were already stored.
  The notification and the publication were skipped. Such a commit now completes. Cancellation before the write still writes nothing.

## Storage providers (SEK-G196)

- **S3 cold storage.** `S3ColdObjectStorage.PutAsync` used to throw `NotSupportedException` when an expected ETag was given, so only the first export could succeed.
  It now sends `If-Match`, and later exports and lease renewal work. A stale ETag throws `InvalidOperationException`, as with Azure Blob Storage.
- **Delete results.** `DeleteAsync` on the S3 and DuckDB cold storages returns `false` when the object did not exist. It used to return `true`.
  The S3 delete checks the object first, which adds one request.
- **DynamoDB.** Reading all events with `maxCount` stops each shard query once that many events are read, instead of reading every shard to the end. The events returned are the same.
- **`ReadSerializableEventAsync`** in Cosmos DB, DynamoDB and SQLite returns the stored event without deserializing its payload, so the payload type does not have to be registered.
- **SQLite tag rows.** Writing the same event again no longer adds a second tag row. Existing duplicates are removed only when that event is written again.
- **UTC timestamps.** DynamoDB and SQLite return projection-state timestamps as UTC. They used to be converted to local time. The same applies to the DynamoDB tag list and the SQLite cache metadata.

## Materialized views and tag state (SEK-G197)

- **Idle views on Orleans.** The catch-up timer did not keep `MaterializedViewGrain` active, so Orleans could collect a view that received no calls, and the view stopped applying events until the next call.
  The timer now keeps a running view active. Set `PollInterval` shorter than the Orleans collection age.
- **Hosted worker.** When one view reaches `MaxConsecutiveFailuresBeforeStop` or throws `NotSupportedException` during catch-up, `MvCatchUpWorker` stops only that view. It used to stop them all.
  **The stopped view stays stopped until the host restarts.**
- **Tag state.** `TagStateGrain` no longer writes grain storage when the state did not change.

See [chapter 20, Materialized View Basics](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/20_materialized_view.md).

## Unsafe-window rows in MySQL and SQLite (SEK-G198)

When an unsafe-window view prepares a row for rebuilding, MySQL and SQLite now copy it inside the database, as PostgreSQL and SQL Server already did.
Values that changed on the way through .NET are now copied unchanged, such as `2` in a MySQL `TINYINT(1)` column.

## Upgrade checklist

1. Update all DCB package references to `11.2.1`. Clusters with both 11.2.0 and 11.2.1 silos have not been tested.
2. If you use S3-compatible storage other than Amazon S3, check that it supports `PutObject` with `If-Match`.
3. If your code treated the DynamoDB or SQLite timestamps above as local time, change it to UTC.
4. Watch for views that stay `Faulted`. A view that is still retrying also shows `Faulted` and can recover by itself. A stopped view needs a host restart. The worker now exits only when every registered view has stopped, so its exit no longer signals a single failure.
