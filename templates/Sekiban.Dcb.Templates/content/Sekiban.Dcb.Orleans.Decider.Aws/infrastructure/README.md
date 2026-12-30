# SekibanDcbDeciderAws Infrastructure

AWS CDK Infrastructure for deploying SekibanDcbDeciderAws with DynamoDB.

## Architecture

```mermaid
flowchart TD
    CloudFront[CloudFront with an address allow list] -->|VPC origin| ALB[Internal ALB]
    ALB --> Web
    Web[Frontend on ECS] -->|Cloud Map HTTP| API[API and Orleans silo on ECS]
    API --> DynamoDB[Durable events in DynamoDB]
    API --> S3[Snapshots in S3]
    API --> RDS[RDS: cluster membership, reminders and materialized views]
    API --> Memory[In-memory streams and grain storage]
```

The shipped CDK stack sets `Orleans__UseInMemoryStreams=true`: both Orleans stream providers, PubSubStore and grain storage are in memory. Restarting a silo loses queued stream delivery, subscriptions and grain state; durable DCB events remain in DynamoDB and projections can rebuild from them. This configuration does not provide durable stream delivery across restarts or multi-silo stream routing. SQS is provisioned as a reserved resource but is not used. RDS backs cluster membership and reminders, not grain state. Configure and verify durable streaming and grain persistence before relying on those guarantees in production.

The materialized views are in the database `DcbMaterializedViewPostgres` on the same RDS instance. The API creates the database at the first start and fills it from the events.

## Components

| Service | Purpose |
|---------|---------|
| CloudFront | HTTPS entrance with caching disabled. A CloudFront function answers 403 to addresses outside `access.allowedCidrs` |
| ALB | Load balancer for the service with the pages. It is internal: only CloudFront reaches it, through a VPC origin |
| RDS PostgreSQL | Orleans cluster membership and reminders, and the materialized views; grain state is in memory |
| DynamoDB | DCB Event Store (auto-created by app) |
| SQS | Provisioned but unused by the application; streams are in memory |
| S3 | Snapshot Offload |
| ECS Fargate (API) | Orleans Silos + REST API (internal only) |
| ECS Fargate (Web) | The pages (external) |
| Cloud Map | Internal Service Discovery (pages → API) |

**RDS storage encryption:** the stack creates RDS storage encrypted. AWS cannot encrypt an existing DB instance in place, so adding `storageEncrypted: true` to a stack deployed without it replaces the database with an empty one. Before you deploy the change, take a manual snapshot and plan the restore, or leave the setting out for that stack.

## Quick Start

You need the AWS CLI with credentials, Docker with buildx, Node.js 22 or later, and `jq`.

```bash
cd infrastructure
cp config/dev.sample.json config/dev.json   # edit it, see below
./scripts/deploy.sh dev
```

The script bootstraps CDK, creates the ECR repositories, builds and pushes the container images with a new tag, and deploys the stack with that tag. The first deployment also creates the databases. Run the same command to deploy a new version of the application. It prints the CloudFront URL at the end. Commit the `package-lock.json` files that npm creates.

**This creates resources that cost money.** To remove them: `npx cdk destroy -c env=dev -c imageTag=none`. The ECR repositories and the DynamoDB tables, which the script and the application create outside the stack, stay. In `prod` the databases and the snapshot bucket stay too.

### Configuration

| Setting | Meaning |
|---|---|
| `region` | The AWS region |
| `access.allowedCidrs` | **Required.** The IPv4 and IPv6 ranges that may use the application, for example `["203.0.113.7/32"]`. The deployment stops when it is empty |
| `alb.certificateArn`, `alb.domainName` | Optional. An ACM certificate in the same region, and a name in it. CloudFront then connects to the ALB with HTTPS. Without them the connection inside the VPC is HTTP |
| `ecs`, `web` | Size and number of the tasks of the API and of the pages |

### Scripts

| Script | Purpose |
|--------|---------|
| `scripts/deploy.sh dev` or `prod` | Build, push and deploy |
| `scripts/build-push.sh dev all` | Only build and push. It prints the tag for `npx cdk deploy -c env=dev -c imageTag=<tag>` |

## Local Development

Run locally with Aspire and LocalStack:

```bash
cd ../SekibanDcbDeciderAws.AppHost
dotnet run
```

## Cost Estimate (Dev Environment)

| Component | Monthly Cost (Est.) |
|-----------|---------------------|
| ECS Fargate API | ~$28-40 |
| ECS Fargate Web | ~$8-12 |
| RDS PostgreSQL | ~$12 |
| ALB | ~$18-24 |
| CloudFront | ~$1-5 |
| DynamoDB/S3/SQS | ~$0-10 |
| **Total** | **~$67-103** |

## Who can reach the application

The application has no login: everybody who reaches it can choose to act as an administrator. So the stack lets in only the addresses in `access.allowedCidrs`. A person whose network has IPv6 may arrive with an IPv6 address: list both. `["0.0.0.0/0", "::/0"]` opens the application to everybody. Do that only after you have added a login (see "Who acts" in the [README of the project](../README.md)).

After the first deployment nobody is registered. Open the page "Users", register the first administrator there, and choose that user in "Acting as".

VPC origins do not work in every availability zone. In Tokyo (`ap-northeast-1`) the zone `apne1-az3` is not supported.

## A stack that was deployed with the login

Deploying this version over it deletes the RDS instance of the login in `dev`, with its accounts. In `prod` the instance stays, outside the stack. The load balancer is replaced, because an internet-facing one cannot become internal.

<!--#if (react) -->
The section `webnext` of the configuration file, the ECR repository and the ECS service are now named `web`. Rename the section, without `httpPort`. The old repository stays until you delete it.
<!--#endif -->
