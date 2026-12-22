# Sekiban DCB 11.2.0

- Version `11.2.0` updates the same 26 DCB library packages as 11.1.1.
- Targets **net10.0 and net11.0**. The build pins .NET 11 SDK `11.0.101`.
- No DCB event data migration is required. Library dependencies are unchanged.

## Missed Orleans stream events (SEK-G184, Refs #1461)

`MultiProjectionGrain` now checks the event store on every eligible timer tick, even while the stream is delivering events.
It skips ticks during catch-up, another check, deactivation or a projection fault. It also skips checks when the host is missing,
reload is blocked, restore retirement failed or an external-value replay retry or reload timer is pending.

**Event-store reads can increase**, especially on request-billed stores such as Cosmos DB and DynamoDB.
Each eligible tick reads the store head. If it is ahead of the projection’s safe position, the grain reads events
in that unsafe range again. A failed store-head read ends the check. An unknown safe position or a pending save can also trigger a refresh.

- Set `GeneralMultiProjectionActorOptions.FallbackCheckIntervalSeconds` globally or override it with `ProjectorPersistenceOverrides[projectorName].FallbackCheckIntervalSeconds`.
- The default is 60 seconds. Negative values select the default and 0 disables checks. Values above 2,863,311 seconds are clamped to that limit with a warning. The first tick occurs after 50–150% of the interval.
- **The default interval (60 seconds) is longer than the default safe window (`SafeWindowMs`, 20,000 ms), so with the defaults a missed event can stay missing.** An interval shorter than the effective safe window makes recovery near-certain at the cost of more reads. Recovery is still **not guaranteed**. Once the safe position passes a missed event, refreshes start too late to recover it.

Delivery, checks and rebuilds assume **one Orleans cluster per `serviceId`**.
See [chapter 11, Missed Orleans stream events](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md#missed-orleans-stream-events).

## Projection status and rebuilds (SEK-G184, SEK-G185)

`MultiProjectionGrainStatus` retains its earlier constructor and `Deconstruct` overload. Five new fields reset on activation.

- `FallbackChecks` includes head-only checks and failed reads. `LastFallbackCheckTime` records the latest check’s UTC start time.
- `FallbackRefreshes` counts refresh starts. `FallbackAppliedEvents` counts new events applied from the store, including events still in transit on the stream.
- `EventsSkippedBeforeSafeHead` counts wrapper skips strictly before the safe position, including old redeliveries.

To repair a gap beyond the safe window, call `IMultiProjectionGrain.RebuildFromEventsAsync()`.
The built-in grain durably invalidates the checkpoint and starts a full event-store replay. The call returns before replay finishes.
Monitor `IsCatchUpActive` and `CatchUpBatchesProcessed` through `GetStatusAsync()`.

A faulted projection refuses the request until you clear the fault with `ResetProjectionFaultAsync`.
The grain also refuses if reload is blocked, its state is superseded, it is deactivating or the host is otherwise unavailable.
The call fails if the rebuild marker or checkpoint clear cannot be committed or external invalidation cannot be confirmed.
Custom `IMultiProjectionGrain` implementations inherit a default method that returns a task faulted with `NotSupportedException` unless they implement it themselves.

## Behaviour changes

- **Persistence.** `PersistStateAsync` can return `true` for a skipped save (including a stale host) or after a logged external save failure if the grain metadata write succeeds. It does not prove an external snapshot is durable. A blocked reload returns `false`.
- **Checkpoints.** Stale or superseded hosts no longer write checkpoint metadata, even on retries. On stores without compare-and-swap, deletion also prevents the old host from writing its state back.
- **Custom stores.** `IMultiProjectionStateStore.DeleteAsync` must throw on failure, return `true` for removal and `false` for no record. On `false`, the non-CAS caller checks the version again and throws if a record remains.
- **Fallback saves.** Events applied by fallback follow the normal save policy. They do not force an immediate save on completion. Previously pending saves and required rebuild commits still apply.

## Upgrade checklist

1. Update all DCB package references to `11.2.0`.
2. Update every silo before calling `RebuildFromEventsAsync`. Mixed old and new silos have not been verified.
