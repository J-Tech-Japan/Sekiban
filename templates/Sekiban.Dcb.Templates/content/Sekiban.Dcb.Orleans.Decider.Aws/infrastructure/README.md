# SekibanDcbDeciderAws Infrastructure

AWS CDK Infrastructure for deploying SekibanDcbDeciderAws with DynamoDB.

## Architecture

```mermaid
flowchart TD
    CloudFront --> ALB
    ALB --> Web
    Web[Frontend on ECS] -->|Cloud Map HTTP| API[API and Orleans silo on ECS]
    API --> DynamoDB[Durable events in DynamoDB]
    API --> S3[Snapshots in S3]
    API --> RDS[RDS: cluster membership and reminders]
    API --> Memory[In-memory streams and grain storage]
    API --> Identity[RDS: Identity database]
```

The shipped CDK stack sets `Orleans__UseInMemoryStreams=true`: both Orleans stream providers, PubSubStore and grain storage are in memory. Restarting a silo loses queued stream delivery, subscriptions and grain state; durable DCB events remain in DynamoDB and projections can rebuild from them. This configuration does not provide durable stream delivery across restarts or multi-silo stream routing. SQS is provisioned as a reserved resource but is not used. RDS backs cluster membership and reminders, not grain state. Configure and verify durable streaming and grain persistence before relying on those guarantees in production.

The local AppHost also supplies a PostgreSQL database for the MV sample. The deployed stack does not supply `ConnectionStrings__DcbMaterializedViewPostgres`; provide a separate MV target connection and schema permissions to enable that sample in a cloud deployment.

## Components

| Service | Purpose |
|---------|---------|
| CloudFront | HTTPS frontend with caching disabled |
| ALB | HTTP load balancer for WebNext service |
| RDS PostgreSQL (Orleans) | Orleans cluster membership and reminders; grain state is in memory |
| RDS PostgreSQL (Identity) | ASP.NET Identity (Authentication) |
| DynamoDB | DCB Event Store (auto-created by app) |
| SQS | Provisioned but unused by the application; streams are in memory |
| S3 | Snapshot Offload |
| ECS Fargate (API) | Orleans Silos + REST API (internal only) |
| ECS Fargate (WebNext) | Next.js Frontend (external) |
| Cloud Map | Internal Service Discovery (WebNext → API) |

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
| `auth.initialAdminEmail` | When set, the first start creates an administrator with this address. The password is generated in Secrets Manager; `deploy.sh` prints the command that reads it |
| `alb.certificateArn`, `alb.domainName` | Optional. An ACM certificate in the same region, and a name in it that points to the ALB with a DNS record. CloudFront then connects to the ALB with HTTPS |
| `ecs`, `webnext` | Size and number of the tasks of the API and of WebNext |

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
| ECS Fargate WebNext | ~$8-12 |
| RDS PostgreSQL (Orleans) | ~$12 |
| RDS PostgreSQL (Identity) | ~$12 |
| ALB | ~$18-24 |
| CloudFront | ~$1-5 |
| DynamoDB/S3/SQS | ~$0-10 |
| **Total** | **~$79-115** |

## Accounts and secrets

The stack generates the JWT signing key in Secrets Manager and passes it to the API as `Jwt__SecretKey`. An application that used another key before has to let its users sign in again. Sample users are created only in Development. With `auth.initialAdminEmail`, the first administrator is created when no administrator exists; an existing account is never promoted by this setting. Identity tables and roles are created in every environment.
