# SekibanDcbOrleansAws

Start locally from the solution directory with Docker running:

```bash
dotnet build SekibanDcbOrleansAws.slnx
dotnet run --project SekibanDcbOrleansAws.AppHost --launch-profile http
```

Use the Aspire dashboard for the endpoints of the pages, the API and the databases. The AppHost and project launch profiles set `ASPNETCORE_ENVIRONMENT=Development`. Stop the AppHost when finished. The AppHost starts the event store and a PostgreSQL database for the materialized views; `/api/mv/status` shows how far the view is. `/api/weatherforecast-uwmv` demonstrates unsafe-window reads. It asks for new events every 5 seconds, because DynamoDB charges for each read: a new forecast can take that long to appear.

Names in the lists of the materialized view are ordered by character code: `Beta`, `alpha`, `beta`, then kana and kanji. The binary collation of the column decides this. The connection string of the views is `DcbMaterializedViewPostgres`. Without it, the API uses a database of this name on the PostgreSQL server of Orleans, and creates it when it does not exist. Without any PostgreSQL server the API does not start.

[DCB 11.3.0](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.3.0-library.en.md) makes an idle materialized view read the event store every 60 seconds instead of about every 5 seconds ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.3.0-library.ja.md)).

[DCB 11.2.1](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.en.md) fixes bugs in commits, storage providers and materialized views ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.ja.md)).

[DCB 11.2.0](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.0-library.en.md) adds projection status counters and replay from event history ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.0-library.ja.md)).

## Reading: materialized views

The lists of students, classrooms and enrollments come from the materialized view `ClassRoomEnrollmentMvV1`. The pages read `/api/mv/students` and `/api/mv/classrooms`; `/api/mv/enrollments` gives the enrollments alone. A switch on these pages reads the same lists from the in-memory projection instead (`/api/students`, `/api/classrooms`). Both give the same data. The weather page reads only the in-memory projection.

- **Reading your own change.** Every command returns a `sortableUniqueId`. Pass it as `waitForSortableUniqueId`, and the list answers when the view contains the change. After 10 seconds the API answers 504. The pages do this after each command. When a list cannot be read, the page shows an error and a button to try again.
- **First build.** Until a view is built for the first time, its lists answer 503 with `Retry-After`. This normally takes a few seconds. When it does not end, the build fails: look into the log of the API.
- **Speed or tolerance.** An event enters the view when it is older than `MaterializedView:SafeWindowMs` in `appsettings.json` of the API (1000), so a change takes one to two seconds to appear. A larger window tolerates slower commits: an event that another instance commits later than the window can be missing in the view until the view is built again.
- **Changing a view.** The tables can always be built again. When you change what an event does to a row, raise `ViewVersion`: the new version builds its own tables from the first event.

## Missed Orleans stream events

The default fallback check interval (60 seconds) exceeds the safe window of 20 seconds.
The safe position can advance past a missed event before the next check, leaving it out of the projection.
To check more often, set `FallbackCheckIntervalSeconds` on `GeneralMultiProjectionActorOptions` in the
`dynamicOptions` initializer in [SekibanDcbOrleansAws.ApiService/Program.cs](SekibanDcbOrleansAws.ApiService/Program.cs).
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

Debug event inspection and projection persist, deactivate, refresh, snapshot and overwrite-version routes exist only in Development. The browser calls only the server of the pages, and that server calls the API, so the API allows no other origin (no CORS). Add CORS when a page on another origin must call the API itself. Local streams use memory; they do not guarantee durable delivery on restart.

The AppHost deliberately pins the LocalStack image in the AppHost to a release that starts without a license token. Review licensing requirements before upgrading. DynamoDB is the only event store supported by this AWS template. The shipped cloud stack also uses memory streams and grain storage; see [infrastructure](infrastructure/README.md) for restart limitations and the role of RDS.

## Before production

- Set and keep `Sekiban:ServiceId` stable. Its default is `sekiban-app`; it partitions events, projections, streams and materialized views. Use a distinct identity when applications share a backend. `Orleans:ServiceId` is a separate cluster setting. For a project generated earlier with data under `default`, retain its existing identity.
- Configure durable storage, clustering, stream delivery and snapshot access for your deployment. Test restart recovery and your multi-silo topology.
- Keep debug and maintenance routes disabled. If operators need them, explicitly map them behind your own authenticated operator policy, for example `.RequireAuthorization("Operators")`; define the policy and its permissions before exposing routes.
- Grant only the database and blob permissions required by the configured stores, bootstrap schemas with an appropriate deployment identity, then review runtime schema permissions.
<!--#if (react) -->
- Build WebNext with `npm install` and `npm run build`; production startup uses `npm start` and `NODE_ENV=production`. The WebNext Dockerfile runs `npm ci`, so commit the `package-lock.json` that the first `npm install` creates (the AppHost runs it on the first local start).
<!--#endif -->

## Design guidance

Read the upstream guides before changing defaults:

- [Immutable projection inputs](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/04_multiple_aggregate_projector.md): return new payloads; use `IMutatesProjectionInput` only as a deliberate optimization. Retryable catch-up and rebuild failures return 503 with `Retry-After`; a query during catch-up waits at most 5 seconds for it (`FirstQueryCatchUpMaxWaitMs = 5000`), and the Orleans activation timeout is 5 minutes for large snapshot restores.
- [Snapshot storage and blob prefixes](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md): this template uses a dedicated snapshot container or bucket without a prefix; plan isolation when sharing storage.
- [Orleans and grain directory options](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/10_orleans_setup.md): distributed directory prerequisites must be met before enabling it.
- [Fast and strict consistency](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/04_multiple_aggregate_projector.md): choose the query guarantee deliberately.
- [Storage and schema permissions](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md) and [materialized views](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/20_materialized_view.md).
