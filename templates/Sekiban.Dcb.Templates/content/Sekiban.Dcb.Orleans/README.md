# SekibanDcbOrleans

Start locally from the solution directory with Docker running:

```bash
dotnet build SekibanDcbOrleans.slnx
dotnet run --project SekibanDcbOrleans.AppHost --launch-profile http
```

<!--#if (sqlserver) -->
Use the Aspire dashboard for the endpoints of the pages, the API and the databases. The AppHost and project launch profiles set `ASPNETCORE_ENVIRONMENT=Development`. Stop the AppHost when finished. The AppHost configures the event store and the separate SQL Server for the materialized views; `/api/mv/status` shows how far the view is. `/api/weatherforecast-uwmv` demonstrates unsafe-window reads.

Names in the lists of the materialized view are ordered by character code: `Beta`, `alpha`, `beta`, then kana and kanji. The binary collation of the column decides this. The connection string of the views is `DcbMaterializedViewSqlServer`. Without it the API does not start. The API creates the database when it does not exist, and turns `READ_COMMITTED_SNAPSHOT` on, so that a query does not wait for an event that is being applied. Azure SQL has this setting on from the start.
<!--#else -->
Use the Aspire dashboard for the endpoints of the pages, the API and the databases. The AppHost and project launch profiles set `ASPNETCORE_ENVIRONMENT=Development`. Stop the AppHost when finished. The AppHost configures the event store and the separate PostgreSQL MV target; `/api/mv/status` shows how far the view is. `/api/weatherforecast-uwmv` demonstrates unsafe-window reads.

Names in the lists of the materialized view are ordered by character code: `Beta`, `alpha`, `beta`, then kana and kanji. The binary collation of the column decides this. The connection string of the views is `DcbMaterializedViewPostgres`. Without it the API does not start.
<!--#endif -->

[DCB 11.3.0](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.3.0-library.en.md) makes an idle materialized view read the event store every 60 seconds instead of about every 5 seconds ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.3.0-library.ja.md)).

[DCB 11.2.1](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.en.md) fixes bugs in commits, storage providers and materialized views ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.ja.md)).

[DCB 11.2.0](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.0-library.en.md) adds projection status counters and replay from event history ([日本語](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.0-library.ja.md)).

## Reading: materialized views

The lists of students, classrooms and enrollments come from the materialized view `ClassRoomEnrollmentMvV1`. The pages read `/api/mv/students` and `/api/mv/classrooms`; `/api/mv/enrollments` gives the enrollments alone. A switch on these pages reads the same lists from the in-memory projection instead (`/api/students`, `/api/classrooms`). Both give the same data. The weather page reads only the in-memory projection.

- **Reading your own change.** Every command returns a `sortableUniqueId`. Pass it as `waitForSortableUniqueId`, and the list answers when the view contains the change. After 10 seconds the API answers 504. The pages do this after each command. When a list cannot be read, the page shows an error and a button to try again.
- **Speed or tolerance.** An event enters the view when it is older than `MaterializedView:SafeWindowMs` in `appsettings.json` of the API (1000), so a change takes one to two seconds to appear. A larger window tolerates slower commits: an event that another instance commits later than the window can be missing in the view until the view is built again.
- **Changing a view.** The tables can always be built again. When you change what an event does to a row, raise `ViewVersion`: the new version builds its own tables from the first event.

## Missed Orleans stream events

The default fallback check interval (60 seconds) exceeds the safe window of 20 seconds (5 seconds with SQLite).
The safe position can advance past a missed event before the next check, leaving it out of the projection.
To check more often, set `FallbackCheckIntervalSeconds` on `GeneralMultiProjectionActorOptions` in the
`dynamicOptions` initializer in [SekibanDcbOrleans.ApiService/Program.cs](SekibanDcbOrleans.ApiService/Program.cs).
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

Debug event inspection and projection persist, deactivate, refresh, snapshot and overwrite-version routes exist only in Development. The browser calls only the server of the pages, and that server calls the API, so the API allows no other origin (no CORS). Add CORS when a page on another origin must call the API itself.

## Event store, grains and streams

The section `Stack` in `appsettings.json` of the AppHost chooses the services, for local runs and for the deployment:

| Setting | Default | Alternative |
|---|---|---|
| `EventStore` | `cosmos` | `postgres` |
| `GrainStorage` (grains, clustering, reminders) | `cosmos` | `azurestorage` |
| `Stream` | `eventhubs` | `queue` (Azure Queue Storage) |

<!--#if (sqlserver) -->
The materialized views are always in SQL Server, and large snapshots in Blob storage. A local run starts only the services it needs, in containers. Their data survives a restart of the AppHost. The choice does not move data. When you change `EventStore`, start with empty stores, because the stored grains and views belong to the old events: locally, stop the AppHost and remove the volumes of the application (`docker volume ls`).

The views hold nothing of their own. When you replace their database by an empty one, the API builds them again from the events. Until a view is built for the first time, its lists answer 503 with `Retry-After`. This normally takes a few seconds. When it does not end, the build fails: look into the log of the API.

The image of SQL Server exists for x64 only. On a Mac with Apple silicon Docker Desktop runs it with Rosetta, which its settings must allow ("Use Rosetta for x86_64/amd64 emulation on Apple Silicon"). It needs about 2 GB of memory, and the first start takes longer.
<!--#else -->
The materialized views are always in PostgreSQL, and large snapshots in Blob storage. A local run starts only the services it needs, in containers. Their data survives a restart of the AppHost. The choice does not move data. When you change `EventStore`, start with empty stores, because the stored grains and views belong to the old events: locally, stop the AppHost and remove the volumes of the application (`docker volume ls`).

The views hold nothing of their own. When you replace their database by an empty one, the API builds them again from the events. Until a view is built for the first time, its lists answer 503 with `Retry-After`. This normally takes a few seconds. When it does not end, the build fails: look into the log of the API.
<!--#endif -->

Local streams stay in the memory of the API and do not guarantee delivery on restart. `Orleans:UseInMemoryStreams=false` in the settings of the AppHost uses the emulator of the chosen `Stream` instead.

With Cosmos DB, the weather list `/api/weatherforecast-uwmv` asks for new events every 5 seconds instead of every second, because each read costs money. A new forecast can take that long to appear.

## Deploy to Azure

The AppHost describes the Azure resources too (`AzureDeployment.cs`). Install the [Aspire CLI](https://aspire.dev/get-started/install-cli/) 17.0.2 and the Azure CLI, start Docker, and set who may open the pages in `appsettings.json` of the AppHost:

```json
"AzureDeployment": {
  "Shape": "aca",
  "AllowedIpRanges": [ "203.0.113.7/32" ]
}
```

```bash
az login
aspire deploy     # asks for the subscription, the region and the resource group, builds the images and deploys them
aspire publish    # only writes the Bicep files, to look at them
aspire destroy    # deletes the whole resource group; read what it lists before you confirm
```

| `Shape` | API with Orleans | Pages |
|---|---|---|
| `aca` (default) | Container Apps | Container Apps |
| `appservice-api` | App Service | Container Apps |

- `AppServicePlan` is used with `appservice-api` only: `B1` (default), `B2` or `P0v3`. A Basic plan has at most three instances and no autoscaling. Use `B2` or `P0v3` when the API needs more memory.
- `AllowedIpRanges` takes IPv4 ranges. All commands stop while it is empty, because the application has no login. `0.0.0.0/0` opens the pages to everybody.
- Only the application with the pages has a public address. The API is reached inside the virtual network.
- `EventHubsTier` is `Basic` (default) or `Standard`. Event Hubs keeps an event for one day. In `Basic` it has a public address; in `Standard` it is reached only through a private endpoint.
<!--#if (sqlserver) -->
- `SqlDatabaseSize` is the size of the Azure SQL database with the views: `Basic` (default, at most 2 GB), `S0`, `S1` or `S2`. Use a larger one when lists get slow or the views get large.
- Cosmos DB and Azure SQL are reached only through private endpoints. Cosmos DB, Event Hubs and the storage account accept no keys: the API has roles through its managed identity. Azure SQL accepts no password: the identity of the API is the administrator of the server and its only login. To look into the database yourself, make a Microsoft Entra group the administrator, with your account and the identity of the API in it.
- With `EventStore` `postgres` there is a PostgreSQL server too, behind a private endpoint. Its password is generated and kept in Key Vault. The storage account and Key Vault keep their public endpoints; access needs a role.
<!--#else -->
- Cosmos DB and PostgreSQL are reached only through private endpoints. Cosmos DB, Event Hubs and the storage account accept no keys: the API has roles through its managed identity. The password of PostgreSQL is generated and kept in Key Vault. The storage account and Key Vault keep their public endpoints; access needs a role.
<!--#endif -->
- The deployment creates the containers in Cosmos DB (`CosmosContainers.cs`), because an identity cannot create them. Add a container of your own there.
<!--#if (sqlserver) -->
- The generated sizes are small: each application starts with one replica, and a PostgreSQL server for the events is burstable and has no standby. Change them in `AzureDeployment.cs`.
<!--#else -->
- The generated sizes are small: each application starts with one replica, and there is a burstable PostgreSQL server without a standby. Change them in `AzureDeployment.cs`.
<!--#endif -->
<!--#if (sqlserver) -->
- Cosmos DB is serverless: it costs per request and per stored gigabyte, and also while nobody uses the application, because the silos and the views keep reading. Event Hubs costs per hour, private endpoints too, and `Standard` more than `Basic`. Azure SQL costs per hour, also when nobody uses it. Look at the prices of the resources before you deploy.
<!--#else -->
- Cosmos DB is serverless: it costs per request and per stored gigabyte, and also while nobody uses the application, because the silos and the views keep reading. Event Hubs costs per hour, private endpoints too, and `Standard` more than `Basic`. PostgreSQL costs per hour even when it holds only the views. Look at the prices of the resources before you deploy.
<!--#endif -->
- In the shape `aca` a new instance of the API gets requests only after `/health` answers 200. Until then the old one keeps answering, so an update does not interrupt the application. In `appservice-api` on a Basic plan an update does interrupt it for a short time; deployment slots, which avoid this, need a higher plan.
- The console logs are in the Log Analytics workspace of the deployment. Open the workspace in the portal, choose Logs and use the table of the shape. It takes a few minutes until a new line appears.
  - `aca`: `ContainerAppConsoleLogs_CL | where ContainerAppName_s == "apiservice" | project TimeGenerated, Log_s | order by TimeGenerated desc`
  - `appservice-api`: `AppServiceConsoleLogs | project TimeGenerated, Host, ResultDescription | order by TimeGenerated desc`. The site is private, so `az webapp log` cannot read them.
- Aspire keeps what you answered, and the values it generated, in `~/.aspire/deployments` on the machine that deploys. Another machine does not have them. So the IDs of the Orleans cluster and the user of PostgreSQL are fixed in `Stack.cs` and `Program.cs` of the AppHost: do not change them after the first deployment. An application that was deployed with generated values must keep those: enter both IDs and the user name from that folder there.
- With PostgreSQL, for the events or for the views, its password is generated at the first deployment. When you deploy from more than one machine, or from a CI system, give the same password every time, from a secret store: `export Parameters__dcbOrleansPostgres_password=...`.
- Deploying creates role assignments, so your account needs the role Owner, or Contributor and User Access Administrator.

### Deploy from GitHub Actions

`.github/workflows/deploy.yml` runs `aspire deploy` on a runner of GitHub. It starts only by hand. GitHub stores no key of Azure: the workflow proves who it is with a token that is valid for one repository and one environment. The setup is done once, with the Azure CLI and the [GitHub CLI](https://cli.github.com/), by a person who is Owner of the subscription.

Enter your values first. `group` is the resource group of the application. `ranges` says who may open the pages; separate several ranges with commas. Look at the subscription and the subject that the last line prints before you go on:

```bash
repo=owner/repository
environment=production
location=westus3
group=booking-production
ranges=203.0.113.7/32
subscription=$(az account show --query id --output tsv)
tenant=$(az account show --query tenantId --output tsv)
subject="$(gh api "repos/$repo/actions/oidc/customization/sub" --jq .sub_claim_prefix):environment:$environment"
echo "$subscription $subject"
```

A new subscription does not know the services yet, so register them. The identity gets a resource group of its own, so that deleting the application does not delete it:

```bash
for service in App ContainerRegistry DBforPostgreSQL DocumentDB EventHub Insights KeyVault \
    ManagedIdentity Network OperationalInsights Sql Storage Web; do
  az provider register --namespace "Microsoft.$service" --wait
done

az group create --name "$group" --location "$location"
az group create --name "$group-deploy" --location "$location"
az identity create --name github-deploy --resource-group "$group-deploy" --location "$location"
az identity federated-credential create --name github --identity-name github-deploy --resource-group "$group-deploy" \
  --issuer https://token.actions.githubusercontent.com --subject "$subject" --audiences api://AzureADTokenExchange
principal=$(az identity show --name github-deploy --resource-group "$group-deploy" --query principalId --output tsv)
for role in "Contributor" "Role Based Access Control Administrator"; do
  az role assignment create --assignee-object-id "$principal" --assignee-principal-type ServicePrincipal \
    --role "$role" --scope "/subscriptions/$subscription/resourceGroups/$group"
done

gh api --method PUT "repos/$repo/environments/$environment" --silent
client=$(az identity show --name github-deploy --resource-group "$group-deploy" --query clientId --output tsv)
gh variable set AZURE_CLIENT_ID --repo "$repo" --env "$environment" --body "$client"
gh variable set AZURE_TENANT_ID --repo "$repo" --env "$environment" --body "$tenant"
gh variable set AZURE_SUBSCRIPTION_ID --repo "$repo" --env "$environment" --body "$subscription"
gh variable set AZURE_LOCATION --repo "$repo" --env "$environment" --body "$location"
gh variable set AZURE_RESOURCE_GROUP --repo "$repo" --env "$environment" --body "$group"
gh variable set ALLOWED_IP_RANGES --repo "$repo" --env "$environment" --body "$ranges"
```

<!--#if (sqlserver) -->
Only when `EventStore` is `postgres`, PostgreSQL needs a password too. Set it once and do not change it:
<!--#else -->
PostgreSQL needs a password too. Set it once and do not change it:
<!--#endif -->

```bash
printf 'Aa1-%s' "$(openssl rand -hex 24)" | gh secret set POSTGRES_PASSWORD --repo "$repo" --env "$environment"
```

Then push the application to GitHub and choose Actions > Deploy to Azure > Run workflow, or run `gh workflow run deploy.yml -f environment=production`. Run it again to deploy a new version.

- The identity can do everything in the resource group of the application, also give roles there, and nothing outside it. Everybody who can push a branch can use it with a changed workflow. So allow only your main branch in the environment: Settings > Environments > Deployment branches and tags. Required reviewers can be set there too.
- The variable `ALLOWED_IP_RANGES` replaces `AllowedIpRanges` of `appsettings.json`. The other settings come from that file.
- The log of a run shows the values of the variables, also the allowed addresses and the ID of the subscription. In a public repository everybody can read it.
- A private repository has environments only on a paid plan of GitHub. Without them, delete the input `environment` and the line `environment:` of the job in `deploy.yml`, end the subject with `:ref:refs/heads/main` in place of `:environment:$environment`, and set the variables and the secret without `--env`.
- When the login fails with `AADSTS700213`, the message shows the subject that GitHub sent. The credential must have exactly the same.
- Runs for one environment wait for each other. GitHub keeps only the newest waiting run.
- To remove everything: `aspire destroy` or `az group delete --name "$group"` for the application, `az group delete --name "$group-deploy"` for the identity, and `gh api --method DELETE "repos/$repo/environments/$environment"`. After only the application was deleted, create its group and the two role assignments again before the next run.

## Before production

- Set and keep `Sekiban:ServiceId` stable. Its default is `sekiban-app`; it partitions events, projections, streams and materialized views. Use a distinct identity when applications share a backend. `Orleans:ServiceId` is a separate cluster setting. For a project generated earlier with data under `default`, retain its existing identity.
- Configure durable storage, clustering, stream delivery and snapshot access for your deployment. Test restart recovery and your multi-silo topology.
- Keep debug and maintenance routes disabled. If operators need them, explicitly map them behind your own authenticated operator policy, for example `.RequireAuthorization("Operators")`; define the policy and its permissions before exposing routes.
- Grant only the database and blob permissions required by the configured stores, bootstrap schemas with an appropriate deployment identity, then review runtime schema permissions.
<!--#if (react) -->
- Build WebNext with `npm install` and `npm run build`; production startup uses `npm start` and `NODE_ENV=production`. `aspire deploy` builds the image of WebNext. Commit the `package-lock.json` that the first `npm install` creates (the AppHost runs it on the first local start), so that the image gets the same package versions.
<!--#endif -->
- Configure the bundled CLI with the same `Sekiban:ServiceId` (environment variable `Sekiban__ServiceId` or CLI user secrets) and store connection as the API. Its SQLite cache path includes the service identity and a keyed hash of the connection settings (connection string, database and PG* environment variables; the key lives in `.cache-key` in the cache root), so a cache is only reused for exactly the connection it was synced from; a password change starts a new cache. The CLI user secrets ID is unique to each generated application. Commands exit with code 1 and write the error to stderr on failure; `delete` and `cache-clear` need `--yes` when stdin is not interactive. The CLI can also read the SQLite event store (`-d sqlite --sqlite-path <ApiService>/events.db`).

## Design guidance

Read the upstream guides before changing defaults:

- [Immutable projection inputs](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/04_multiple_aggregate_projector.md): return new payloads; use `IMutatesProjectionInput` only as a deliberate optimization. Retryable catch-up and rebuild failures return 503 with `Retry-After`; a query during catch-up waits at most 5 seconds for it (`FirstQueryCatchUpMaxWaitMs = 5000`), and the Orleans activation timeout is 5 minutes for large snapshot restores.
- [Snapshot storage and blob prefixes](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md): this template uses a dedicated snapshot container or bucket without a prefix; plan isolation when sharing storage.
- [Orleans and grain directory options](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/10_orleans_setup.md): distributed directory prerequisites must be met before enabling it.
- [Fast and strict consistency](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/04_multiple_aggregate_projector.md): choose the query guarantee deliberately.
- [Storage and schema permissions](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md) and [materialized views](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/20_materialized_view.md).
