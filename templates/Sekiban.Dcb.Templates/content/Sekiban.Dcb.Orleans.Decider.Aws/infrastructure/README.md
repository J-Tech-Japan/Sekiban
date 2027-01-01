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
bash scripts/deploy.sh dev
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
| `bash scripts/deploy.sh dev` or `prod` | Build, push and deploy |
| `bash scripts/build-push.sh dev all` | Only build and push. It prints the tag for `npx cdk deploy -c env=dev -c imageTag=<tag>` |

## Deploy from GitHub Actions

`.github/workflows/deploy.yml` runs `scripts/deploy.sh` on an ARM runner of GitHub. It starts only by hand. GitHub stores no key of AWS: the workflow proves who it is with a token that is valid for one repository and one environment. The setup is done once per environment, with the [GitHub CLI](https://cli.github.com/) and the login of an administrator of the AWS account. Run everything in the folder `infrastructure`.

Enter your values first. `ranges` says who may use the application; separate several ranges with commas. Look at the account and the subject that the last line prints before you go on:

```bash
repo=owner/repository
environment=dev
region=ap-northeast-1
ranges=203.0.113.7/32
account=$(aws sts get-caller-identity --query Account --output text)
prefix=$(printf '%s' sekibandcbdecideraws | sed 's/[^A-Za-z0-9-]/-/g')
stack=$(printf '%s' SekibanDcbDeciderAws | sed 's/[^A-Za-z0-9-]/-/g')-$environment
subject="$(gh api "repos/$repo/actions/oidc/customization/sub" --jq .sub_claim_prefix):environment:$environment"
echo "$account $subject"
```

The first `cdk` command runs in the folder `scripts`, because in the folder above it would start the CDK application. The identity provider exists once per AWS account; an error that it exists already is fine:

```bash
npm install --ignore-scripts
(cd scripts && npx cdk bootstrap "aws://$account/$region")
aws ecr create-repository --repository-name "$prefix-api-$environment" --region "$region"
aws ecr create-repository --repository-name "$prefix-web-$environment" --region "$region"

aws iam create-open-id-connect-provider --url https://token.actions.githubusercontent.com --client-id-list sts.amazonaws.com

trust=$(cat <<JSON
{
  "Version": "2012-10-17",
  "Statement": [{
    "Effect": "Allow",
    "Action": "sts:AssumeRoleWithWebIdentity",
    "Principal": { "Federated": "arn:aws:iam::${account}:oidc-provider/token.actions.githubusercontent.com" },
    "Condition": { "StringEquals": {
      "token.actions.githubusercontent.com:aud": "sts.amazonaws.com",
      "token.actions.githubusercontent.com:sub": "$subject"
    } }
  }]
}
JSON
)
policy=$(cat <<JSON
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Action": "sts:AssumeRole", "Resource": "arn:aws:iam::${account}:role/cdk-*-$account-$region" },
    { "Effect": "Allow", "Action": "cloudformation:DescribeStacks", "Resource": [
      "arn:aws:cloudformation:${region}:${account}:stack/CDKToolkit/*",
      "arn:aws:cloudformation:${region}:${account}:stack/$stack/*"
    ] },
    { "Effect": "Allow", "Action": "ecr:GetAuthorizationToken", "Resource": "*" },
    { "Effect": "Allow", "Action": [
      "ecr:DescribeRepositories", "ecr:BatchCheckLayerAvailability", "ecr:BatchGetImage",
      "ecr:InitiateLayerUpload", "ecr:UploadLayerPart", "ecr:CompleteLayerUpload", "ecr:PutImage"
    ], "Resource": [
      "arn:aws:ecr:${region}:${account}:repository/$prefix-api-$environment",
      "arn:aws:ecr:${region}:${account}:repository/$prefix-web-$environment"
    ] }
  ]
}
JSON
)
aws iam create-role --role-name "$prefix-deploy-$environment" --assume-role-policy-document "$trust"
aws iam put-role-policy --role-name "$prefix-deploy-$environment" --policy-name deploy --policy-document "$policy"

gh api --method PUT "repos/$repo/environments/$environment" --silent
gh variable set AWS_ROLE_ARN --repo "$repo" --env "$environment" --body "arn:aws:iam::${account}:role/$prefix-deploy-$environment"
gh variable set AWS_REGION --repo "$repo" --env "$environment" --body "$region"
gh variable set ALLOWED_IP_RANGES --repo "$repo" --env "$environment" --body "$ranges"
```

Then push the application to GitHub and choose Actions > Deploy to AWS > Run workflow, or run `gh workflow run deploy.yml -f environment=dev`. Run it again to deploy a new version.

- **The role can change everything in the AWS account.** Its own rights are small, but it may use the roles of the CDK bootstrap, and the one that CloudFormation uses is administrator by default. The option `--cloudformation-execution-policies <ARN of your policy>` of `cdk bootstrap` limits it. Best use an AWS account only for this application.
- Everybody who can push a branch can use the role with a changed workflow. So allow only your main branch in the environment: Settings > Environments > Deployment branches and tags. Required reviewers can be set there too.
- The log of a run shows the values of the variables, also the allowed addresses and the number of the AWS account. In a public repository everybody can read it.
- `config/dev.json` and `config/prod.json` are not in Git. The workflow makes the file from `config/<environment>.sample.json` and the variables, so change sizes in the sample.
- A private repository has environments only on a paid plan of GitHub. Without them, delete the line `environment:` of the job in `deploy.yml`, end the subject with `:ref:refs/heads/main` in place of `:environment:$environment`, and set the variables without `--env`. They then hold for `dev` and `prod` together, so use one of the two.
- When you cannot use ARM runners, set `runs-on: ubuntu-24.04` and add a step with `docker/setup-qemu-action` before the deployment. The build then takes much longer.
- Runs for one environment wait for each other. GitHub keeps only the newest waiting run.
- To remove the setup, after the stack: `aws iam delete-role-policy --role-name "$prefix-deploy-$environment" --policy-name deploy`, `aws iam delete-role --role-name "$prefix-deploy-$environment"`, `aws ecr delete-repository --force --repository-name ...` for both repositories, and `gh api --method DELETE "repos/$repo/environments/$environment"`. Keep the bootstrap and the identity provider when something else in the account uses them.

## Local Development

Run locally with Aspire and LocalStack:

```bash
cd ../SekibanDcbDeciderAws.AppHost
dotnet run
```

## Cost Estimate (Dev Environment)

Computed on 2026-12-31 from the AWS price lists for Tokyo, 730 hours, without tax:

| Component | Monthly Cost (Est.) |
|-----------|---------------------|
| ECS Fargate API, 1 to 2 tasks | ~$18-36 |
| ECS Fargate Web, 1 to 2 tasks | ~$9-18 |
| NAT gateway with its address | ~$49 |
| RDS PostgreSQL | ~$21 |
| ALB | ~$18 |
| **Total** | **~$115-142** |

DynamoDB, S3, CloudFront, logs and traffic come on top and depend on the use.

## Who can reach the application

The application has no login: everybody who reaches it can choose to act as an administrator. So the stack lets in only the addresses in `access.allowedCidrs`. A person whose network has IPv6 may arrive with an IPv6 address: list both. `["0.0.0.0/0", "::/0"]` opens the application to everybody. Do that only after you have added a login (see "Who acts" in the [README of the project](../README.md)).

After the first deployment nobody is registered. Open the page "Users", register the first administrator there, and choose that user in "Acting as".

VPC origins do not work in every availability zone. In Tokyo (`ap-northeast-1`) the zone `apne1-az3` is not supported.

## A stack that was deployed with the login

Deploying this version over it deletes the RDS instance of the login in `dev`, with its accounts. In `prod` the instance stays, outside the stack. The load balancer is replaced, because an internet-facing one cannot become internal.

<!--#if (react) -->
The section `webnext` of the configuration file, the ECR repository and the ECS service are now named `web`. Rename the section, without `httpPort`. The old repository stays until you delete it.
<!--#endif -->
