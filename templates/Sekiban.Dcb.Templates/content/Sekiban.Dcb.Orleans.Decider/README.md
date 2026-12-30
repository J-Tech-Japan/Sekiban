# SekibanDcbDecider

Start locally from the solution directory with Docker running:

```bash
dotnet build SekibanDcbDecider.slnx
dotnet run --project SekibanDcbDecider.AppHost --launch-profile http
```

Use the Aspire dashboard for the API, Blazor Web and database endpoints. The AppHost and project launch profiles set `ASPNETCORE_ENVIRONMENT=Development`. Stop the AppHost when finished. The AppHost configures the event store and the separate PostgreSQL MV target; `/api/mv/status`, `/api/mv/students`, `/api/mv/classrooms` and `/api/mv/enrollments` demonstrate the read model. `waitForSortableUniqueId` can wait for a command's position. `/api/weatherforecast-uwmv` demonstrates unsafe-window reads.

[DCB 11.2.1](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.en.md) fixes bugs in commits, storage providers and materialized views ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.ja.md)).

[DCB 11.2.0](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.0-library.en.md) adds projection status counters and replay from event history ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.0-library.ja.md)).

## Missed Orleans stream events

The default fallback check interval (60 seconds) exceeds the safe window of 20 seconds (5 seconds with SQLite).
The safe position can advance past a missed event before the next check, leaving it out of the projection.
To check more often, set `FallbackCheckIntervalSeconds` on `GeneralMultiProjectionActorOptions` in the
`dynamicOptions` initializer in [SekibanDcbDecider.ApiService/Program.cs](SekibanDcbDecider.ApiService/Program.cs).
A shorter interval reads the event store more often and cannot guarantee recovery.

- `GET /api/projections/status?name=WeatherForecastProjection` reports check activity in `fallbackChecks`, `lastFallbackCheckTime` and `fallbackRefreshes`. Inspect `fallbackAppliedEvents` and `eventsSkippedBeforeSafeHead` for applied and skipped events. These counts cannot prove completeness.
- `POST /api/projections/rebuild?name=WeatherForecastProjection` reads the entire event history. Success means replay has started. It may still be running when the request returns.

Both endpoints exist only in Development. Production applications must provide their own protected operation.
See [Missed Orleans stream events](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md#missed-orleans-stream-events).

## New in DCB 11.1.0

For opt-in features, see [external values](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/25_external_values.md),
[materialized view version retirement](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/20_materialized_view.md)
and [unsafe-window `Erase`](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/21_unsafe_window_materialized_view.md).

## Development settings

Debug event inspection and projection persist, deactivate, refresh, snapshot and overwrite-version routes exist only in Development. Any-origin CORS is limited to Development. Local streams use memory; they do not guarantee durable delivery on restart.

Sample users (including `admin@example.com`, password `Sekiban1234%`) and the fixed JWT signing key are Development-only. Identity tables and roles are initialized in every environment. Registration grants only User. The Blazor Web has no authentication client or login page; use WebNext for registration and login. The AppHost runs WebNext with `next dev`. Its server uses `NODE_ENV` to gate quick login and test-data controls and rejects test-data procedures outside development. Test-data API routes are Development-only and require the Admin role (they create rooms and sample users).

Meeting-room rules: creating and updating rooms, confirming and rejecting reservations, and approval decisions require the Admin role. Only the organizer or an administrator can hold or cancel a reservation. "Administrator" always means the Admin role of the signed-in Identity user (from the token): the API copies it onto the command, so it also decides who is exempt from the booking window and monthly limit. Cancelled reservations still count toward the monthly limit. The domain UserAccess roles are kept for display only and are not used for authorization. Holding a draft uses the draft's room; for a room that requires approval the hold starts the approval request itself (an explicit `approvalRequestId` must be a pending request for the same reservation).

`Orleans:UseInMemoryStreams` selects memory streams locally. For deployed Azure Queue or Event Hub streams, supply the existing storage/queue configuration in the infrastructure guides; PubSubStore must be persistent.

## Before production

> **Azure:** the files in `infrastructure/azure_*` still configure a .NET 10 runtime. Change it to .NET 11 before you use them, or this application does not start there.

If the auth database cannot be initialized, `/health` stays unhealthy and the instance must be restarted. The shipped Azure Container Apps definition restarts it through its startup probe; the shipped App Service definitions configure no health probe, and a local run is not restarted.

- Set and keep `Sekiban:ServiceId` stable. Its default is `sekiban-app`; it partitions events, projections, streams and materialized views. Use a distinct identity when applications share a backend. `Orleans:ServiceId` is a separate cluster setting. For a project generated earlier with data under `default`, retain its existing identity.
- Configure durable storage, clustering, stream delivery, snapshot access and allowed CORS origins for your deployment. Test restart recovery and your multi-silo topology.
- Keep debug and maintenance routes disabled. If operators need them, explicitly map them behind your own authenticated operator policy, for example `.RequireAuthorization("Operators")`; define the policy and its permissions before exposing routes.
- Grant only the database and blob permissions required by the configured stores, bootstrap schemas with an appropriate deployment identity, then review runtime schema permissions.
- Supply `Jwt__SecretKey` (at least 32 characters) from a secret store before deployment. Docker images use Production; Azure defaults to Production and AWS uses Staging/Production, so the development key is not loaded. The shipped infrastructure does not wire this secret: use an App Service Key Vault reference, a Container Apps secret reference or an ECS task definition `secrets` entry backed by Secrets Manager. Startup fails without a valid key.
- To create the first administrator outside Development, supply `Auth__InitialAdmin__Email` and `Auth__InitialAdmin__Password` from secrets when no administrator exists. An existing registered account is never promoted. Omit these settings after bootstrap. Build WebNext with `npm install` and `npm run build`; production startup uses `npm start` and `NODE_ENV=production`. The WebNext Dockerfile runs `npm ci`, so commit the `package-lock.json` that the first `npm install` creates (the AppHost runs it on the first local start).
- Configure the bundled CLI with the same `Sekiban:ServiceId` (environment variable `Sekiban__ServiceId` or CLI user secrets) and store connection as the API. Its SQLite cache path includes the service identity and a keyed hash of the connection settings (connection string, database and PG* environment variables; the key lives in `.cache-key` in the cache root), so a cache is only reused for exactly the connection it was synced from; a password change starts a new cache. The CLI user secrets ID is unique to each generated application. Commands exit with code 1 and write the error to stderr on failure; `delete` and `cache-clear` need `--yes` when stdin is not interactive. The CLI can also read the SQLite event store (`-d sqlite --sqlite-path <ApiService>/events.db`).

## State machines

Reservations, approval requests and users are state machines: each state is its own record type, and an
operation is an extension method on exactly the states that allow it. The operation checks the rules
of that state and returns the event:

```csharp
// Only a held reservation can be confirmed. Calling this on a draft does not compile.
public static ReservationConfirmed Confirm(this ReservationState.ReservationHeld held, ...)
```

A command handler loads the current state, narrows it with a type switch that rejects every other
state, and calls the operation. `Evolve` applies the event during projection. It names the states
that ignore the event, and throws for a state it does not know.

What each command does in each state (`x` = rejected, nothing is written):

| State | Create draft | Quick reservation | Hold | Confirm | Cancel | Reject | Approve | Reschedule |
|---|---|---|---|---|---|---|---|---|
| Empty | Draft | Confirmed (1) | x | x | x | x | x | x |
| Draft | x | x | Held (1, 2) | x | Cancelled | x | x | x |
| Held | x | x | x | Confirmed (2) | Cancelled | x | x | x |
| Held, awaiting approval | x | x | x | x | Cancelled | Rejected | Confirmed (2) | x |
| Confirmed | x | x | x | x | Cancelled (3) | x | x | Confirmed (2, 4) |
| Cancelled | x | x | x | x | x | x | x | x |
| Rejected | x | x | x | x | x | x | x | x |

1. In a room that requires approval, the reservation is held and awaits approval.
2. Only before the start time.
3. Only before the end time. A draft or a hold can be cancelled at any time, so that it never gets stuck.
4. Only without an approval, because an approval is for one time. The new time must be in the same month.

`RescheduleReservation` is the correction for a wrong time. Cancelling and booking again would count twice
toward the monthly limit. When you add an event, ask what a user does when it was a mistake.

A user has two states: the directory entry and the access.

| Directory / access | Register | Change limit | Deactivate | Reactivate | Grant access | Grant role | Revoke role |
|---|---|---|---|---|---|---|---|
| Empty / Empty | Active | x | x | x | x | x | x |
| Active / Empty | x | Active | Deactivated | x | Active access | x | x |
| Active / Active | x | Active | both Deactivated | x | x | role added | role removed |
| Deactivated / Empty | x | x | x | Active | x | x | x |
| Deactivated / Deactivated | x | x | x | both Active | x | x | x |

`DeactivateUser` and `ReactivateUser` write the events of both in one command, and a reactivated user has the
same roles as before. Granting a role that the user has, or revoking one that the user does not have, writes
nothing. The template has no API route or page for `DeactivateUser`, `ReactivateUser` and `RevokeUserRole`.
Decide these before you add one:

- A deactivated user cannot make new reservations, but can still sign in, because the sign-in belongs to
  ASP.NET Core Identity.
- The reservations that the user already has stay as they are.

The tables are not written by hand. [formal/Reservation.lean](formal/README.md) models the reservations in
[Lean](https://lean-lang.org/) and proves that every combination has an answer, that no reservation gets
stuck, that nothing is confirmed without a required approval, and that every event has an answer to "what if
this was a mistake?". `formal/User.lean` does the same for users, and `formal/Enrollment.lean` proves that a
student and a classroom never disagree about an enrollment. The models generate `formal/transitions.json`, and
`ReservationStateMachineTests`, `UserStateMachineTests` and `EnrollmentStateTests` run every entry through the
real handlers and projectors. `EveryEventIsWrittenByACommand` finds an event without a command. When you add a
state, an event or a command, the tests fail until the table covers it. You need Lean only to change a model.

## Command validation

The other deciders use a `Validate` method: narrow the state, call the event decider’s `Validate`,
then create the event. The framework does not call or enforce `Validate` or the operations.
MeetingRoom rejections throw `CommandRejectedException`, which the API answers with HTTP 400.

Concurrency checks cover only tags the command writes. Reading another tag for a
business rule does not protect it against concurrent changes. For example, `GrantUserAccess` reads the user
and writes only the access. When it runs at the same moment as the `DeactivateUser` of a user without access,
the deactivated user ends up with active access. Reactivate and deactivate the user again to repair this.

## Design guidance

Read the upstream guides before changing defaults:

- [Immutable projection inputs](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/04_multiple_aggregate_projector.md): return new payloads; use `IMutatesProjectionInput` only as a deliberate optimization. Retryable catch-up and rebuild failures return 503 with `Retry-After`; a query during catch-up waits at most 5 seconds for it (`FirstQueryCatchUpMaxWaitMs = 5000`), and the Orleans activation timeout is 5 minutes for large snapshot restores.
- [Snapshot storage and blob prefixes](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md): this template uses a dedicated snapshot container or bucket without a prefix; plan isolation when sharing storage.
- [Orleans and grain directory options](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/10_orleans_setup.md): distributed directory prerequisites must be met before enabling it.
- [Fast and strict consistency](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/04_multiple_aggregate_projector.md): choose the query guarantee deliberately.
- [Storage and schema permissions](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md) and [materialized views](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/20_materialized_view.md).
