# Deployment Guide - Running DCB in Production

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
> - [Common Issues and Solutions](13_common_issues.md)
> - [ResultBox](14_result_box.md)
> - [Value Objects](15_value_object.md)
> - [Deployment Guide](16_deployment.md) (You are here)

This guide summarizes the moving parts required to deploy a DCB solution and keep it healthy in production. DCB supports both Azure and AWS cloud platforms.

## Platform Comparison

| Component | Azure | AWS |
|-----------|-------|-----|
| Container Hosting | Container Apps / App Service | ECS Fargate |
| Event Store | Postgres / Cosmos DB | DynamoDB |
| Orleans Clustering | Azure Table / Cosmos DB | RDS PostgreSQL (ADO.NET) |
| Orleans Streams | Event Hubs / Azure Queue | In memory |
| Snapshots | Azure Blob Storage | Amazon S3 |
| CDN | None in the templates | CloudFront |

## Pre-Deployment Checklist

- ✅ Prepare event store (Postgres/Cosmos/DynamoDB)
- ✅ Configure secrets (connection strings, credentials) in your secret manager
- ✅ Verify `DcbDomainTypes` registration is identical across API, silo, and background services
- ✅ Enable logging, metrics, and distributed tracing (`builder.AddServiceDefaults()` covers Aspire + OTLP setup)

---

## Azure Deployment

This part and the next one describe the DCB templates **after version 11.2.1**. Older template packages contain other
deployment files. The README of the generated project has all commands and settings; this guide says how to choose, what it
costs, and what to expect.

The Azure templates deploy with `aspire deploy`: the AppHost of the generated project describes the Azure resources
(`AzureDeployment.cs`). By default serverless Cosmos DB holds the events and the grains, Event Hubs carries the stream, and
Azure SQL Database holds the materialized views. `Stack` in the settings of the AppHost changes the first two to PostgreSQL,
Azure Storage and Queue Storage. A project generated with `--ViewDatabase postgres` keeps the views in PostgreSQL.

### Choose where the API runs

The pages always run on Container Apps and are the only part with a public entrance for users. `AzureDeployment:Shape`
decides about the API with the Orleans silo:

| | `aca` (default) | `appservice-api` |
|---|---|---|
| API | Container Apps | App Service, `B1` by default |
| An update | does not interrupt | interrupts for about 30 seconds on a Basic plan |
| More instances | one to ten, by the [default HTTP rule](https://learn.microsoft.com/azure/container-apps/scale-app) of Container Apps | by editing `AzureDeployment.cs`; [at most three](https://learn.microsoft.com/azure/azure-resource-manager/management/azure-subscription-service-limits#azure-app-service-limits) on a Basic plan, no autoscaling |
| Choose it when | the application must stay reachable during updates | the lower price of the plan matters more |

[Deployment slots](https://learn.microsoft.com/azure/app-service/deploy-staging-slots) avoid the interruption on App Service. They need the plan Standard or
higher, and the templates do not set them up.

### Steps

1. Install the .NET 11 SDK, Docker, the Azure CLI and the Aspire CLI 17.0.2. Your account needs the role Owner, or
   Contributor and User Access Administrator.
2. Choose the subscription: `az login`, then `az account set --subscription <name or ID>`.
3. Enter in `appsettings.json` of the AppHost who may open the pages (`AzureDeployment:AllowedIpRanges`). The templates have
   no login, so nothing is deployed while the list is empty.
4. Run `aspire deploy` in the folder of the AppHost. It asks for the subscription, the region and the resource group. Use a
   new resource group: removing the application deletes the whole group.
5. Open the address of the pages that it prints. Until the materialized views are built for the first time, lists answer 503
   with `Retry-After`.
6. Decider template only: nobody is registered yet. Register the first administrator on the page "Users", and choose that
   user in "Acting as".

To deploy a new version, run `aspire deploy` again. The first deployment took 11 to 14 minutes in our trials, an update about
2 minutes, with `aspire deploy` on our own computer.

To deploy from GitHub instead, start the workflow `.github/workflows/deploy.yml` of the generated project by hand. It logs in
without a stored key of the cloud. The setup is in the README, under "Deploy from GitHub Actions".

We ran the workflow twice on 2027-01-01, in West US 3 with the Decider template (React, default `Stack`, shape `aca`). The step
"Deploy" took 11 min 46 s the first time and 3 min 24 s for an update. The rights that the README gives to the identity, on the
resource group of the application only, were enough. During the update we sent one read and one write every half second. None of
the 1175 reads and 1175 writes failed, and all written records were there afterwards. *We have not run the workflow with the
shape `appservice-api`, with other values of `Stack`, or with the other templates, and not against AWS.*

### What it costs

Approximate prices per month (730 hours) in West US 3, in US dollars without tax, computed on 2026-12-31 from the
[Azure Retail Prices API](https://learn.microsoft.com/rest/api/cost-management/retail-prices/azure-retail-prices) for the
default settings with one instance each:

| | `aca` | `appservice-api` |
|---|---|---|
| API | 39 | 12 (`B1`) |
| Pages (idle all month to busy all month) | 12 to 39 | 12 to 39 |
| Load balancer and two public addresses of the Container Apps network | 26 | 26 |
| Event Hubs Basic | 11 | 11 |
| Azure SQL `Basic` | 5 | 5 |
| Private endpoints (2 or 3) | 15 | 22 |
| Container registries (1 or 2) | 5 | 10 |
| Cosmos DB, without users | 1 | 1 |
| **Total** | **about 115 to 140** | **about 100 to 125** |

- Not contained: requests to Cosmos DB and its storage (0.25 per million RU and per GB), logs above the free 5 GB, storage
  transactions, network traffic. The free monthly amount of Container Apps is not deducted.
- This is a calculation, not a bill. Look at the cost analysis of your subscription after the first days.
- The API on Container Apps does not get the lower idle price: it used about 0.02 vCPU without users, and the
  [limit is 0.01](https://learn.microsoft.com/azure/container-apps/billing).
- A PostgreSQL server (`B1ms`, 32 GB) costs about 16 and takes the place of Azure SQL with `--ViewDatabase postgres`. With
  `EventStore` `postgres` and views in Azure SQL you pay for both, and for one more private endpoint.

### What to expect in operation

Measured on 2026-12-31 in West US 3 with the Decider template (React, default `Stack`, library 11.3.0). Requests came from
outside the region. The other choices of `Stack`, the Blazor pages, the other two templates, and more than one day of
operation were not tried in Azure.

- **Time until a new user is in the list**: 1.6 to 1.7 seconds (median), and 1.5 to 2.2 seconds with four parallel writers on
  two instances.
- **Update**: with `aca`, none of 648 reads and writes failed during an update. With `appservice-api` on `B1`, requests got no
  answer for about 30 seconds, also with two instances.
- **Restart on App Service**: with two instances, 5 of 860 list reads answered 500 during four restarts, and none of 859
  writes. A read fails when it waits for an answer from the instance that is leaving (`SiloUnavailableException`). Repeat the
  read; no data is lost.
- **Memory of `B1`**: about 80 % used. Use `B2` or `P0v3` when the API needs more.
- **Azure SQL `Basic`**: about 60 % load with two writes and two lists per second. Use `S0` or larger for more.
- **Cosmos DB without users**: about 119 RU per minute with one instance, 155 with two.

Logs are in the Log Analytics workspace of the deployment; the README has a query for each shape. A new line appears after a
few minutes.

### When a deployment does not work

- **403, or the wrong subscription**: with several accounts in the Azure CLI, Aspire uses the account of the default
  subscription. Run `az account set` first.
- **Aspire does not ask, or deploys to the old place**: it keeps your answers for each environment name on your machine and
  uses them again. For a second copy of the application use another name, `aspire deploy --environment <name>`, and another resource
  group.
  `--clear-cache` also forgets a generated PostgreSQL password, so use it only for an application that has no PostgreSQL or
  that you deploy new.
- **The Container Apps environment cannot be created**: the [number of environments](https://learn.microsoft.com/azure/container-apps/quotas) is limited, to
  a very small number in some subscriptions. Remove one, or ask for a higher quota in the portal.
- **A setting has no effect on App Service**: App Service for Linux does not keep a
  [dot in the name of a setting](https://learn.microsoft.com/azure/app-service/configure-common#configure-app-settings); it becomes `_`. Use names without a dot, for example `Logging__LogLevel__Orleans`.

### Remove it

`aspire destroy` deletes the resource group with everything in it, the events too. **When you deployed with
`--environment <name>`, give the same name here.** Without it the command is about the application of the default name
`Production`. Read what it lists before you confirm. Check in the portal that the group is gone. An identity for GitHub Actions is in a group of its own; the README has the command.

### Write your own deployment

- **Orleans Cluster** – Deploy silos behind a load balancer. Use Azure App Service, AKS, or container orchestrators.
- **Event Store** – Managed Postgres (Azure Database for PostgreSQL Flexible Server) or Cosmos DB.
- **Streams** – Event Hubs, with checkpoints in Azure Table storage, or Queue Storage.
- **Azure Storage** – Blobs (snapshots); also Tables (clustering), Queues (streams) and Blobs (grain state) without Cosmos DB and Event Hubs.
- **Redis** (optional) – For caching API responses or storing session state if you run Blazor Server at scale.

---

## AWS Deployment

*The present AWS stack was checked with `cdk synth` and local stand-ins. It has not been deployed to an AWS account.*

The two AWS templates deploy with a CDK project in the folder `infrastructure`:

- **ECS Fargate** – the API with the Orleans silo, and the pages, on ARM
- **CloudFront + ALB** – the entrance
- **DynamoDB** – the events; the application creates the tables
- **RDS PostgreSQL** – Orleans clustering and reminders, and the materialized views in a database of their own
- **Amazon S3** – snapshots
- **Amazon SQS** – queues are created but not used. Streams and grain state are in memory: they are lost at a restart, the
  events are not

### Steps

You need the AWS CLI with the login of an administrator, Docker with buildx, Node.js 22 or later, and `jq`.

```bash
cd infrastructure
cp config/dev.sample.json config/dev.json
bash scripts/deploy.sh dev
```

Enter the region in `config/dev.json` before the last command, and in the Decider template also who may use the application
(`access.allowedCidrs`). The script prepares the account for CDK, creates the image repositories, builds the images and
deploys. At the end it prints the address. Run it again to deploy a new version. In the Decider template register the first administrator on the page "Users".

**The template without the Decider pattern (`sekiban-dcb-orleans-aws`) has no such list: everybody who knows the address can
use the application.** Add a login or a restriction before you deploy it for more than a short trial.

The logs are in CloudWatch, in the groups `/ecs/<name>-api-dev` and `/ecs/<name>-web-dev`, and are kept for one week.

The workflow for GitHub Actions is there too. Its setup is in `infrastructure/README.md`.

### What it costs

Approximate prices per month (730 hours) in Tokyo, in US dollars without tax, computed on 2026-12-31 from the
[AWS price lists](https://docs.aws.amazon.com/awsaccountbilling/latest/aboutv2/price-changes.html) for
`config/dev.sample.json`:

| | |
|---|---|
| API, one to two tasks | 18 to 36 |
| Pages, one to two tasks | 9 to 18 |
| NAT gateway with its address | 49 |
| RDS PostgreSQL `db.t4g.micro`, 20 GB | 21 |
| Load balancer | 18 |
| **Total** | **about 115 to 142** |

Not contained: requests and storage of DynamoDB, CloudFront, S3, load balancer capacity, logs, traffic through the NAT gateway
(0.062 per GB), and two public addresses of the load balancer (7) in `sekiban-dcb-orleans-aws`.

### Remove it

`npx cdk destroy -c env=dev -c imageTag=none` removes the stack. The image repositories and the DynamoDB tables stay, because
they are created outside the stack; delete them yourself. In `prod` the databases and the snapshot bucket stay too.

### AWS-Specific Notes

- DynamoDB tables are auto-created on application startup
- RDS PostgreSQL Orleans schema is auto-created by `OrleansSchemaInitializer`
- The sample `dcb/internalUsages/DcbOrleansDynamoDB.Infrastructure` in this repository has a similar structure

## Observability

- Enable OpenTelemetry exporters (e.g., Azure Monitor, Grafana Tempo).
- Log `ExecutionResult` at Information level to track command throughput and conflicts.
- Surface health endpoints (`/health`) for readiness/liveness probes.
- Monitor consumer lag for Event Hubs, queue depths for Azure Queue streams and RU consumption for Cosmos.

## Scaling Guidance

- **Orleans** – Scale silos horizontally. Hot tags move automatically; consider pinning by hash range if needed.
- **Postgres** – Use connection pooling and read replicas for analytical workloads.
- **Cosmos** – Enable autoscale RU and monitor partition distribution.
- **Blazor/API** – Deploy separately from the silo for independent scaling; they communicate via Orleans clients.

## Deployment Strategies

1. **Blue/Green** – Spin up a second cluster and switch traffic once projections catch up.
2. **Rolling Upgrade** – Orleans supports rolling restarts; ensure all nodes share the same schema and domain types.
3. **Zero-Downtime Migrations** – Use additive database migrations; rebuild projections after code changes that affect
   projector logic.

## Disaster Recovery

- Back up Postgres regularly (point-in-time recovery).
- Enable Cosmos continuous backup or account-level failover.
- Store projection snapshots in redundant storage; they can be rebuilt from the event log if lost.
- Document manual steps for rehydrating projections and clearing stuck reservations.

## Automation

- Use CI to run `dotnet publish` for API, Web, and Orleans projects.
- Containerize with `aspire deploy`, or with `dotnet publish /t:PublishContainer` when you deploy by yourself.
- Deploy with GitHub Actions or Azure DevOps using Bicep/Terraform for infrastructure.

## Post-Deployment Validation

- Execute smoke commands (`CreateStudent`) and confirm projections respond with `waitForSortableUniqueId`.
- Check Orleans dashboard for silo membership, activation counts, and queue lag.
- Validate event store metrics (latency, throughput) align with expectations.

Keeping DCB healthy hinges on monitoring reservation conflicts, watching projection lag, and ensuring storage backends are
provisioned for peak throughput. With those practices in place you gain the flexibility of dynamic consistency while
retaining operational confidence.

## Orleans 10.4.2 dependency migration

DCB hosts consuming `Sekiban.Dcb.Orleans.*` must align their direct `Microsoft.Orleans.*` references on 10.4.2 and
upgrade the whole cluster together. The DCB authority keeps the source, internal-use projects, tests, and five
generated template families on that same version. The Orleans 10.4.2 host/runtime packages publish only `net8.0` and `net10.0`
groups: net9 resolves the net8 group with applicable `Microsoft.Extensions.*` 8.0.x floors (for example,
`Microsoft.Extensions.Hosting` 8.0.1), while net10 resolves the net10 group with a 10.0.5 floor. `Polly` 8.6.4
and `Polly.Extensions` 8.6.5 are normal transitives in both groups. Do not mix Orleans versions during a rolling upgrade.

The PostgreSQL schema upgrade below preserves stored state and reminders. This alignment does not make Azure Queue
rewindable, and does not include #1185 subscriber recovery. Pure and Samples are deliberately outside this DCB
upgrade boundary.

> **10.4.2 upgrade:** Upgrade the whole cluster together; mixed Orleans versions are unsupported. AWS template PostgreSQL scripts were refreshed. See [the deployment upgrade steps](16_deployment.md#orleans-1042-postgresql-upgrade). Orleans 10.4.0 changed request-latency instruments and grain metric dimensions; update dashboards and alerts.

<a id="orleans-1042-postgresql-upgrade"></a>

### Orleans 10.4.2 PostgreSQL upgrade

New AWS template databases and the DynamoDB internal host use the v10.4.2 PostgreSQL scripts. Main and Reminders are unchanged; Clustering updates membership concurrency and dead-silo cleanup; Persistence uses `timestamptz`/`now()` and includes `DeleteStorageKey`.

`OrleansSchemaInitializer` does **not** upgrade an existing valid database: it only checks for `orleansquery` and `CleanupDefunctSiloEntriesKey`. Keep those checks intact. Forcing reinitialization drops grain state and reminder tables. Back up the database and stop all cluster nodes, then apply these changes in a transaction without dropping tables:

1. From the shipped `PostgreSQL-Clustering.sql`, execute only the definitions of `update_i_am_alive_time`, `insert_membership`, and `update_membership`, changing `CREATE FUNCTION` to `CREATE OR REPLACE FUNCTION`. Leave the unchanged `insert_membership_version` alone.
2. Replace the existing `CleanupDefunctSiloEntriesKey` row's `QueryText` using `UPDATE OrleansQuery SET QueryText = ... WHERE QueryKey = 'CleanupDefunctSiloEntriesKey'`, taking the complete query string from the refreshed script. It now requires old `IAmAliveTime` **and** `StartTime`, empty `SuspectTimes`, and dead status (`6`). Execute the script's `INSERT` for `CleanupDefunctSiloEntryKey` if absent (or update its query text if already installed).
3. Optionally align the storage timestamp column, interpreting the old values as UTC:

   ```sql
   ALTER TABLE OrleansStorage
     ALTER COLUMN modifiedon TYPE timestamptz
     USING modifiedon AT TIME ZONE 'UTC';
   ```

   Execute the `CREATE OR REPLACE FUNCTION writetostorage` definition from the refreshed Persistence script. If retaining the old timestamp column, keep database sessions in UTC so `now()` is converted consistently. The new `DeleteStorageKey` row can also be inserted if absent; no existing state is deleted merely by registering this query. Do not rerun the full table-creation scripts.
4. Commit, then start the whole cluster on 10.4.2 together. The [10.4.2 query reader](https://github.com/dotnet/orleans/blob/v10.4.2/src/AdoNet/Shared/Storage/DbStoredQueries.cs) treats `CleanupDefunctSiloEntryKey` as optional and [falls back to the installed bulk query](https://github.com/dotnet/orleans/blob/v10.4.2/src/AdoNet/Shared/Storage/RelationalOrleansQueries.cs), so the previous schema can still start; it does not gain the refreshed cleanup behavior until explicitly upgraded.

Orleans 10.4.0 replaced `orleans-app-requests-latency-bucket`, `-count`, and `-sum` with the `orleans-app-requests-latency` histogram in fractional milliseconds. Configure OpenTelemetry View boundaries and update dashboards/alerts. `orleans-grains` replaces the `type` label with canonical `grain_type`; activation lifecycle metrics also gain `grain_type`. See the [10.4.0 upgrade notes](https://github.com/dotnet/orleans/releases/tag/v10.4.0).
