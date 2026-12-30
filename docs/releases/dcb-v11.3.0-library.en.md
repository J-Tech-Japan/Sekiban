# Sekiban DCB 11.3.0

- Version `11.3.0` updates the same 26 DCB library packages as 11.2.1.
- Targets **net10.0 and net11.0**. The build pins .NET 11 SDK `11.0.101`.
- One public property is new: `MvOptions.IdleProbeInterval`. No public API is removed or changed.
- **One default behaviour changes:** an idle materialized view on Orleans reads the event store every 60 seconds instead of about every 5 seconds.
- **`RefreshAsync` of a multi-projection grain now throws** when the event store cannot be read.
- Stored formats and library dependencies are unchanged, and no DCB event data migration is required.
- The project templates are updated separately, after this release.

## Materialized views on Orleans follow the stream (SEK-G224)

A view is updated by stream notifications. Since 10.21.0 it has also read the event store when no notification came, to find events whose notification was lost.
That read used the larger of `PollInterval` and `SafeWindowMs`, which is 5 seconds by default. Stores that charge per read, such as Cosmos DB and DynamoDB, charged for it while nobody used the application.

- **New setting.** `MvOptions.IdleProbeInterval` is the interval of this read, 60 seconds by default. It is never shorter than `PollInterval` or `SafeWindowMs`.
- **What stays the same.** An event whose notification arrives is applied as before.
- **What takes longer.** An event whose notification was lost is applied after up to about 60 seconds plus the safe window.
  An idle view also notices a change of the active version, generation or target made elsewhere at the next read, notification or `RefreshAsync`.
- **Previous interval.** Set `IdleProbeInterval = TimeSpan.Zero`.
- The hosted worker (`MvCatchUpWorker`) has no notifications. It still reads every `PollInterval`.

## Unsafe-window views read one batch (SEK-G224)

The worker of an unsafe-window view used to read all remaining events in every round and keep one batch. It now asks the store for one batch.

These views have no notifications and read every second when idle. On a store that charges per read, pass a longer `idleDelay` at registration, for example to `AddSekibanDcbUnsafeWindowMv`. New events then appear in the view up to that much later.

## Measured

Queries to the Cosmos DB `events` container while nobody used the application:

| | Queries |
| --- | --- |
| 11.2.1 | 316 in 40 seconds |
| 11.3.0 | 80 in 40 seconds |
| 11.3.0, `idleDelay` of 30 seconds | 10 in 60 seconds |

Conditions: Cosmos DB emulator, one replica of an application from the Decider template on the `main` branch, three views with `SafeWindowMs = 1000` and one unsafe-window view. Other settings give other numbers.

## Failed reads no longer complete a catch-up (SEK-G229)

A multi-projection grain counted a failed event store read as an empty page. After five failures its catch-up completed, and events from the stream were applied although earlier events had not been read. The projection could then miss events without reporting it ([#1577](https://github.com/J-Tech-Japan/Sekiban/issues/1577)).

- A failed read no longer counts. The background catch-up stays active and retries every second.
- `RefreshAsync` throws the exception of the store after five consecutive failed reads, and the catch-up continues in the background. A projection with external values throws after the first failure. While that catch-up is active, a further `RefreshAsync` returns without reading, as before.
- A healthy catch-up makes the same reads as before.
- A state that already misses events is not repaired. It needs a full rebuild.

Materialized views were not affected.

## PostgreSQL event tables (SEK-G223)

`AddSekibanDcbPostgresWithAspire(connectionName)` creates the event tables at start. It did so only in a database without any table, so a table that was created earlier, for example for a materialized view, stopped it, and every write failed.
It now creates them when none of the event store tables exists.

- A database that has one of the event store tables, or the table `__EFMigrationsHistory`, is not changed.
- If migrations are to own the tables, run them before the application starts for the first time.

See [chapter 20, Materialized View Basics](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/20_materialized_view.md) and [chapter 13, Common Issues](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/13_common_issues.md).

## Upgrade checklist

1. Update all DCB package references to `11.3.0`. Clusters with both 11.2.1 and 11.3.0 silos have not been tested.
2. Decide whether 60 seconds is acceptable for an event whose notification was lost. If not, set `IdleProbeInterval`.
3. On Cosmos DB or DynamoDB, check the `idleDelay` of unsafe-window views.
4. If you call `RefreshAsync`, handle the exception it throws when the event store cannot be read.
5. If you create the PostgreSQL tables with migrations, run them before the first start.
