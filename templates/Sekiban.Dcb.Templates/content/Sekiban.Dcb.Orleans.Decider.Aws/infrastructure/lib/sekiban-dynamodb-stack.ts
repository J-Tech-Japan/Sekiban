import * as cdk from 'aws-cdk-lib';
import * as ec2 from 'aws-cdk-lib/aws-ec2';
import * as rds from 'aws-cdk-lib/aws-rds';
import * as sqs from 'aws-cdk-lib/aws-sqs';
import * as s3 from 'aws-cdk-lib/aws-s3';
import * as ecs from 'aws-cdk-lib/aws-ecs';
import * as ecr from 'aws-cdk-lib/aws-ecr';
import * as elbv2 from 'aws-cdk-lib/aws-elasticloadbalancingv2';
import * as logs from 'aws-cdk-lib/aws-logs';
import * as secretsmanager from 'aws-cdk-lib/aws-secretsmanager';
import * as servicediscovery from 'aws-cdk-lib/aws-servicediscovery';
import * as acm from 'aws-cdk-lib/aws-certificatemanager';
import * as cloudfront from 'aws-cdk-lib/aws-cloudfront';
import * as origins from 'aws-cdk-lib/aws-cloudfront-origins';
import * as cr from 'aws-cdk-lib/custom-resources';
import { Construct } from 'constructs';
import { viewerAllowListCode } from './viewer-allow-list';

// A project name can contain a dot, which several AWS resource names do not allow.
export const awsName = (name: string): string => name.replace(/[^A-Za-z0-9-]/g, '-');

//#if (react)
const webPort = 3000;
const webHealthPath = '/';
//#endif
//#if (blazor)
const webPort = 8080;
const webHealthPath = '/health';
//#endif

export interface SekibanDynamoDbStackProps extends cdk.StackProps {
  config: any;
  envName: string;
  imageTag: string;
}

export class SekibanDynamoDbStack extends cdk.Stack {
  constructor(scope: Construct, id: string, props: SekibanDynamoDbStackProps) {
    super(scope, id, props);

    const { config, envName, imageTag } = props;
    const prefix = awsName('sekibandcbdecideraws');
    const queuePrefix = awsName(config.sqs.queueNamePrefix);

    // The application has no login, so the stack does not exist without a list of the addresses that may use it.
    const viewerFunctionCode = viewerAllowListCode(config.access?.allowedCidrs);

    // CloudFront connects to the ALB with HTTPS when a certificate is configured.
    const httpsEnabled = Boolean(config.alb?.certificateArn);
    if (httpsEnabled && !config.alb.domainName) {
      throw new Error('alb.domainName is required with alb.certificateArn: CloudFront connects to the ALB with this name.');
    }

    // ========================================
    // VPC
    // ========================================
    const vpc = new ec2.Vpc(this, 'Vpc', {
      ipAddresses: ec2.IpAddresses.cidr(config.vpc.cidr),
      maxAzs: config.vpc.maxAzs,
      natGateways: 1,
      subnetConfiguration: [
        {
          name: 'Public',
          subnetType: ec2.SubnetType.PUBLIC,
          cidrMask: 24,
        },
        {
          name: 'Private',
          subnetType: ec2.SubnetType.PRIVATE_WITH_EGRESS,
          cidrMask: 24,
        },
      ],
    });

    // ========================================
    // Security Groups
    // ========================================
    const albSg = new ec2.SecurityGroup(this, 'AlbSg', {
      vpc,
      description: 'ALB Security Group',
      allowAllOutbound: true,
    });
    // Only CloudFront reaches the ALB. The ID of its list of addresses differs per region, so the stack reads it during
    // the deployment. This one rule counts as 55 rules in the quota of the security group: open one port only.
    const cloudFrontAddresses = new cr.AwsCustomResource(this, 'CloudFrontPrefixList', {
      onUpdate: {
        service: 'EC2',
        action: 'describeManagedPrefixLists',
        parameters: {
          Filters: [{ Name: 'prefix-list-name', Values: ['com.amazonaws.global.cloudfront.origin-facing'] }],
        },
        physicalResourceId: cr.PhysicalResourceId.of('cloudfront-origin-facing'),
        outputPaths: ['PrefixLists.0.PrefixListId'],
      },
      policy: cr.AwsCustomResourcePolicy.fromSdkCalls({ resources: cr.AwsCustomResourcePolicy.ANY_RESOURCE }),
      installLatestAwsSdk: false,
    });
    albSg.addIngressRule(
      ec2.Peer.prefixList(cloudFrontAddresses.getResponseField('PrefixLists.0.PrefixListId')),
      ec2.Port.tcp(httpsEnabled ? 443 : 80),
      'Allow CloudFront');

    const ecsSg = new ec2.SecurityGroup(this, 'EcsSg', {
      vpc,
      description: 'ECS Task Security Group',
      allowAllOutbound: true,
    });
    // ALB -> ECS HTTP (Web)
    ecsSg.addIngressRule(albSg, ec2.Port.tcp(webPort), 'Allow ALB to Web HTTP');
    // ECS (Web) -> ECS (API) via Cloud Map
    ecsSg.addIngressRule(ecsSg, ec2.Port.tcp(config.orleans.httpPort), 'Allow Web to API HTTP');
    // ECS <-> ECS Orleans Silo
    ecsSg.addIngressRule(ecsSg, ec2.Port.tcp(config.orleans.siloPort), 'Allow Silo-to-Silo');
    // ECS <-> ECS Orleans Gateway
    ecsSg.addIngressRule(ecsSg, ec2.Port.tcp(config.orleans.gatewayPort), 'Allow Gateway');

    const rdsSg = new ec2.SecurityGroup(this, 'RdsSg', {
      vpc,
      description: 'RDS Security Group',
      allowAllOutbound: false,
    });
    rdsSg.addIngressRule(ecsSg, ec2.Port.tcp(5432), 'Allow ECS to RDS');

    // ========================================
    // RDS PostgreSQL (Orleans clustering and reminders, and the materialized views in a database of their own)
    // ========================================
    const rdsSecret = new secretsmanager.Secret(this, 'RdsSecret', {
      secretName: `${prefix}-${envName}-rds`,
      generateSecretString: {
        secretStringTemplate: JSON.stringify({ username: 'orleans' }),
        generateStringKey: 'password',
        excludePunctuation: true,
      },
    });

    const rdsInstance = new rds.DatabaseInstance(this, 'RdsInstance', {
      engine: rds.DatabaseInstanceEngine.postgres({
        version: rds.PostgresEngineVersion.VER_16,
      }),
      instanceType: ec2.InstanceType.of(
        ec2.InstanceClass.T4G,
        config.rds.instanceClass === 'db.t4g.micro' ? ec2.InstanceSize.MICRO : ec2.InstanceSize.SMALL
      ),
      vpc,
      vpcSubnets: { subnetType: ec2.SubnetType.PRIVATE_WITH_EGRESS },
      securityGroups: [rdsSg],
      credentials: rds.Credentials.fromSecret(rdsSecret),
      databaseName: config.rds.databaseName,
      allocatedStorage: config.rds.allocatedStorage,
      // Changing this on a deployed stack replaces the database. See README.md.
      storageEncrypted: true,
      multiAz: config.rds.multiAz,
      deletionProtection: envName === 'prod',
      removalPolicy: envName === 'prod' ? cdk.RemovalPolicy.RETAIN : cdk.RemovalPolicy.DESTROY,
    });

    // ========================================
    // DynamoDB Tables
    // Tables are auto-created by the application with correct schema via DynamoDbContext.EnsureTablesAsync()
    // Here we just reference them by name for IAM permissions
    // ========================================
    const eventsTableName = config.dynamodb.eventsTableName;
    const projectionsTableName = `${config.dynamodb.eventsTableName}-projections`;
    const tagsTableName = `${config.dynamodb.eventsTableName}-tags`;

    // ========================================
    // SQS (Orleans Streams - reserved for future use)
    // ========================================
    const dlq = new sqs.Queue(this, 'OrleansDlq', {
      queueName: `${queuePrefix}-dlq`,
      retentionPeriod: cdk.Duration.days(14),
    });

    const sqsQueues: sqs.Queue[] = [];
    for (let i = 0; i < config.sqs.queueCount; i++) {
      const queue = new sqs.Queue(this, `OrleansQueue${i}`, {
        queueName: `${queuePrefix}-${i}`,
        visibilityTimeout: cdk.Duration.seconds(config.sqs.visibilityTimeoutSec),
        retentionPeriod: cdk.Duration.days(config.sqs.messageRetentionDays),
        deadLetterQueue: {
          queue: dlq,
          maxReceiveCount: 5,
        },
      });
      sqsQueues.push(queue);
    }

    // ========================================
    // S3 (Snapshots)
    // ========================================
    const snapshotBucket = new s3.Bucket(this, 'SnapshotBucket', {
      bucketName: `${awsName(config.s3.snapshotBucketName)}-${this.account}`,
      encryption: s3.BucketEncryption.S3_MANAGED,
      blockPublicAccess: s3.BlockPublicAccess.BLOCK_ALL,
      removalPolicy: envName === 'prod' ? cdk.RemovalPolicy.RETAIN : cdk.RemovalPolicy.DESTROY,
      autoDeleteObjects: envName !== 'prod',
    });

    // ========================================
    // ECR Repositories (use existing or create new)
    // ========================================
    const apiEcrRepoName = `${prefix}-api-${envName}`;
    const webEcrRepoName = `${prefix}-web-${envName}`;

    // Try to use existing repositories first (for cases where images are pre-pushed)
    // If not found, CDK will create new ones
    const apiEcrRepo = ecr.Repository.fromRepositoryName(this, 'ApiEcrRepo', apiEcrRepoName);
    const webEcrRepo = ecr.Repository.fromRepositoryName(this, 'WebEcrRepo', webEcrRepoName);

    // ========================================
    // ECS Cluster
    // ========================================
    const cluster = new ecs.Cluster(this, 'Cluster', {
      vpc,
      clusterName: `${prefix}-${envName}`,
      containerInsights: true,
    });

    // Cloud Map namespace for service discovery
    const namespace = new servicediscovery.PrivateDnsNamespace(this, 'Namespace', {
      name: `${prefix}-${envName}.internal`,
      vpc,
    });

    // ========================================
    // Log Groups
    // ========================================
    const apiLogGroup = new logs.LogGroup(this, 'ApiLogGroup', {
      logGroupName: `/ecs/${prefix}-api-${envName}`,
      retention: logs.RetentionDays.ONE_WEEK,
      removalPolicy: cdk.RemovalPolicy.DESTROY,
    });

    const webLogGroup = new logs.LogGroup(this, 'WebLogGroup', {
      logGroupName: `/ecs/${prefix}-web-${envName}`,
      retention: logs.RetentionDays.ONE_WEEK,
      removalPolicy: cdk.RemovalPolicy.DESTROY,
    });

    // ========================================
    // API Service Task Definition
    // ========================================
    const apiTaskDefinition = new ecs.FargateTaskDefinition(this, 'ApiTaskDef', {
      cpu: config.ecs.cpu,
      memoryLimitMiB: config.ecs.memory,
      runtimePlatform: {
        cpuArchitecture: ecs.CpuArchitecture.ARM64,
        operatingSystemFamily: ecs.OperatingSystemFamily.LINUX,
      },
    });

    // Grant DynamoDB permissions to API
    // Tables are auto-created by the app, so we grant permissions by table name pattern
    apiTaskDefinition.taskRole.addToPrincipalPolicy(new cdk.aws_iam.PolicyStatement({
      effect: cdk.aws_iam.Effect.ALLOW,
      actions: [
        'dynamodb:GetItem',
        'dynamodb:PutItem',
        'dynamodb:UpdateItem',
        'dynamodb:DeleteItem',
        'dynamodb:Query',
        'dynamodb:Scan',
        'dynamodb:BatchGetItem',
        'dynamodb:BatchWriteItem',
        'dynamodb:DescribeTable',
        'dynamodb:CreateTable',
        'dynamodb:TransactWriteItems',
      ],
      resources: [
        `arn:aws:dynamodb:${config.region}:${this.account}:table/${eventsTableName}`,
        `arn:aws:dynamodb:${config.region}:${this.account}:table/${eventsTableName}/index/*`,
        `arn:aws:dynamodb:${config.region}:${this.account}:table/${projectionsTableName}`,
        `arn:aws:dynamodb:${config.region}:${this.account}:table/${projectionsTableName}/index/*`,
        `arn:aws:dynamodb:${config.region}:${this.account}:table/${tagsTableName}`,
        `arn:aws:dynamodb:${config.region}:${this.account}:table/${tagsTableName}/index/*`,
      ],
    }));
    snapshotBucket.grantReadWrite(apiTaskDefinition.taskRole);
    rdsSecret.grantRead(apiTaskDefinition.taskRole);
    sqsQueues.forEach(q => {
      q.grantSendMessages(apiTaskDefinition.taskRole);
      q.grantConsumeMessages(apiTaskDefinition.taskRole);
    });

    apiTaskDefinition.addContainer('ApiService', {
      image: ecs.ContainerImage.fromEcrRepository(apiEcrRepo, imageTag),
      logging: ecs.LogDrivers.awsLogs({
        streamPrefix: 'api',
        logGroup: apiLogGroup,
      }),
      healthCheck: {
        command: ['CMD-SHELL', `curl -f http://localhost:${config.orleans.httpPort}/health || exit 1`],
        interval: cdk.Duration.seconds(30),
        timeout: cdk.Duration.seconds(10),
        retries: 10,
        startPeriod: cdk.Duration.seconds(300), // Give Orleans + RDS connection time to start
      },
      environment: {
        // Use 'Staging' for AWS dev environments to avoid loading appsettings.Development.json
        // which contains LocalStack-specific settings like DynamoDb:ServiceUrl
        'ASPNETCORE_ENVIRONMENT': envName === 'prod' ? 'Production' : 'Staging',
        'Sekiban__Database': 'dynamodb',
        'Orleans__UseInMemoryStreams': 'true',
        'Orleans__ClusterId': config.orleans.clusterId,
        'Orleans__ServiceId': config.orleans.serviceId,
        'Orleans__SiloPort': config.orleans.siloPort.toString(),
        'Orleans__GatewayPort': config.orleans.gatewayPort.toString(),
        'AWS__Region': config.region,
        'DynamoDb__EventsTableName': config.dynamodb.eventsTableName,
        'DynamoDb__TagsTableName': `${config.dynamodb.eventsTableName}-tags`,
        'DynamoDb__ProjectionStatesTableName': `${config.dynamodb.eventsTableName}-projections`,
        'S3BlobStorage__BucketName': snapshotBucket.bucketName,
        'Sqs__QueuePrefix': queuePrefix,
        'Sqs__QueueCount': config.sqs.queueCount.toString(),
      },
      secrets: {
        // Extract individual fields from RDS secret for connection string construction in app
        'RDS_HOST': ecs.Secret.fromSecretsManager(rdsSecret, 'host'),
        'RDS_PORT': ecs.Secret.fromSecretsManager(rdsSecret, 'port'),
        'RDS_USERNAME': ecs.Secret.fromSecretsManager(rdsSecret, 'username'),
        'RDS_PASSWORD': ecs.Secret.fromSecretsManager(rdsSecret, 'password'),
        'RDS_DATABASE': ecs.Secret.fromSecretsManager(rdsSecret, 'dbname'),
      },
      portMappings: [
        { containerPort: config.orleans.httpPort, name: 'http' },
        { containerPort: config.orleans.siloPort, name: 'silo' },
        { containerPort: config.orleans.gatewayPort, name: 'gateway' },
      ],
    });

    // ========================================
    // Service Task Definition of the pages
    // ========================================
    const webTaskDefinition = new ecs.FargateTaskDefinition(this, 'WebTaskDef', {
      cpu: config.web.cpu,
      memoryLimitMiB: config.web.memory,
      runtimePlatform: {
        cpuArchitecture: ecs.CpuArchitecture.ARM64,
        operatingSystemFamily: ecs.OperatingSystemFamily.LINUX,
      },
    });

    // API service URL via Cloud Map (internal HTTP communication)
    const apiServiceUrl = `http://apiservice.${prefix}-${envName}.internal:${config.orleans.httpPort}`;

    webTaskDefinition.addContainer('WebService', {
      image: ecs.ContainerImage.fromEcrRepository(webEcrRepo, imageTag),
      logging: ecs.LogDrivers.awsLogs({
        streamPrefix: 'web',
        logGroup: webLogGroup,
      }),
      environment: {
        //#if (react)
        'NODE_ENV': 'production',
        'PORT': webPort.toString(),
        'API_BASE_URL': apiServiceUrl,
        //#endif
        //#if (blazor)
        'ASPNETCORE_ENVIRONMENT': envName === 'prod' ? 'Production' : 'Staging',
        // The address that the Web project knows as "apiservice"
        'services__apiservice__http__0': apiServiceUrl,
        //#endif
      },
      portMappings: [
        { containerPort: webPort, name: 'http' },
      ],
    });

    // ========================================
    // Internal ALB (Web only): CloudFront reaches it through a VPC origin
    // ========================================
    const alb = new elbv2.ApplicationLoadBalancer(this, 'Alb', {
      vpc,
      internetFacing: false,
      vpcSubnets: { subnetType: ec2.SubnetType.PRIVATE_WITH_EGRESS },
      securityGroup: albSg,
    });

    // Web Target Group
    const webTargetGroup = new elbv2.ApplicationTargetGroup(this, 'WebTargetGroup', {
      vpc,
      port: webPort,
      protocol: elbv2.ApplicationProtocol.HTTP,
      targetType: elbv2.TargetType.IP,
      //#if (blazor)
      // Blazor Server keeps the state of a browser session in one task.
      stickinessCookieDuration: cdk.Duration.hours(8),
      //#endif
      healthCheck: {
        path: webHealthPath,
        interval: cdk.Duration.seconds(30),
        timeout: cdk.Duration.seconds(5),
        healthyThresholdCount: 2,
        unhealthyThresholdCount: 3,
      },
    });

    if (httpsEnabled) {
      // Import certificate
      const certificate = acm.Certificate.fromCertificateArn(
        this, 'Certificate', config.alb.certificateArn
      );

      alb.addListener('HttpsListener', {
        port: 443,
        protocol: elbv2.ApplicationProtocol.HTTPS,
        certificates: [certificate],
        defaultAction: elbv2.ListenerAction.forward([webTargetGroup]),
        open: false,
      });
    } else {
      alb.addListener('HttpListener', {
        port: 80,
        defaultAction: elbv2.ListenerAction.forward([webTargetGroup]),
        open: false,
      });
    }

    // ========================================
    // API ECS Service (internal only - accessible via Cloud Map)
    // ========================================
    const apiService = new ecs.FargateService(this, 'ApiService', {
      cluster,
      taskDefinition: apiTaskDefinition,
      desiredCount: config.ecs.desiredCount,
      securityGroups: [ecsSg],
      vpcSubnets: { subnetType: ec2.SubnetType.PRIVATE_WITH_EGRESS },
      cloudMapOptions: {
        name: 'apiservice',
        cloudMapNamespace: namespace,
        dnsRecordType: servicediscovery.DnsRecordType.A,
        dnsTtl: cdk.Duration.seconds(10),
      },
      circuitBreaker: { rollback: true },
    });

    // Ensure that the RDS instance is fully created before the ECS service starts
    // This prevents tasks from failing due to missing RDS endpoint
    apiService.node.addDependency(rdsInstance);

    // API service is internal only - no external ALB attachment
    // Access via Cloud Map: apiservice.${prefix}-{env}.internal

    // API Auto Scaling
    const apiScaling = apiService.autoScaleTaskCount({
      minCapacity: config.ecs.minCount,
      maxCapacity: config.ecs.maxCount,
    });

    apiScaling.scaleOnCpuUtilization('ApiCpuScaling', {
      targetUtilizationPercent: 70,
    });

    // ========================================
    // Web ECS Service
    // ========================================
    const webService = new ecs.FargateService(this, 'WebService', {
      cluster,
      taskDefinition: webTaskDefinition,
      desiredCount: config.web.desiredCount,
      securityGroups: [ecsSg],
      vpcSubnets: { subnetType: ec2.SubnetType.PRIVATE_WITH_EGRESS },
      cloudMapOptions: {
        name: 'webservice',
        cloudMapNamespace: namespace,
        dnsRecordType: servicediscovery.DnsRecordType.A,
        dnsTtl: cdk.Duration.seconds(10),
      },
      circuitBreaker: { rollback: true },
    });

    webService.attachToApplicationTargetGroup(webTargetGroup);

    // Web Auto Scaling
    const webScaling = webService.autoScaleTaskCount({
      minCapacity: config.web.minCount,
      maxCapacity: config.web.maxCount,
    });

    webScaling.scaleOnCpuUtilization('WebCpuScaling', {
      targetUtilizationPercent: 70,
    });

    // ========================================
    // CloudFront Distribution (HTTPS frontend)
    // Using CloudFront default domain (*.cloudfront.net) for HTTPS
    // This avoids needing a custom domain and ACM certificate
    // ========================================
    const viewerFunction = new cloudfront.Function(this, 'ViewerAllowList', {
      comment: 'Answers 403 to addresses outside access.allowedCidrs',
      code: cloudfront.FunctionCode.fromInline(viewerFunctionCode),
      runtime: cloudfront.FunctionRuntime.JS_2_0,
    });

    const distribution = new cloudfront.Distribution(this, 'Distribution', {
      defaultBehavior: {
        origin: origins.VpcOrigin.withApplicationLoadBalancer(alb, httpsEnabled
          ? { protocolPolicy: cloudfront.OriginProtocolPolicy.HTTPS_ONLY, domainName: config.alb.domainName }
          : { protocolPolicy: cloudfront.OriginProtocolPolicy.HTTP_ONLY }),
        functionAssociations: [
          { function: viewerFunction, eventType: cloudfront.FunctionEventType.VIEWER_REQUEST },
        ],
        viewerProtocolPolicy: cloudfront.ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
        allowedMethods: cloudfront.AllowedMethods.ALLOW_ALL,
        cachePolicy: cloudfront.CachePolicy.CACHING_DISABLED,
        // CloudFront checks the certificate against the Host header if it forwards that header.
        originRequestPolicy: httpsEnabled
          ? cloudfront.OriginRequestPolicy.ALL_VIEWER_EXCEPT_HOST_HEADER
          : cloudfront.OriginRequestPolicy.ALL_VIEWER,
      },
      // Use PriceClass_100 for lowest cost (US, Canada, Europe only)
      // Change to PriceClass_200 if you need Asia/Pacific edge locations
      priceClass: cloudfront.PriceClass.PRICE_CLASS_200,
      comment: `SekibanDcbDeciderAws ${envName} - CloudFront Distribution`,
    });

    // ========================================
    // Outputs
    // ========================================
    new cdk.CfnOutput(this, 'CloudFrontUrl', {
      value: `https://${distribution.distributionDomainName}`,
      description: 'URL of the application, for the addresses in access.allowedCidrs',
    });

    new cdk.CfnOutput(this, 'CloudFrontDistributionId', {
      value: distribution.distributionId,
      description: 'CloudFront Distribution ID',
    });

    new cdk.CfnOutput(this, 'AlbDnsName', {
      value: alb.loadBalancerDnsName,
      description: 'ALB DNS name (reachable only through CloudFront)',
    });

    new cdk.CfnOutput(this, 'InternalApiEndpoint', {
      value: `http://apiservice.${prefix}-${envName}.internal:${config.orleans.httpPort}`,
      description: 'Internal API Endpoint (Cloud Map)',
    });

    new cdk.CfnOutput(this, 'ApiEcrRepositoryUri', {
      value: apiEcrRepo.repositoryUri,
      description: 'API ECR Repository URI',
    });

    new cdk.CfnOutput(this, 'WebEcrRepositoryUri', {
      value: webEcrRepo.repositoryUri,
      description: 'Web ECR Repository URI',
    });

    new cdk.CfnOutput(this, 'RdsEndpoint', {
      value: rdsInstance.instanceEndpoint.hostname,
      description: 'RDS Endpoint (Orleans and materialized views)',
    });

    new cdk.CfnOutput(this, 'EventsTableName', {
      value: eventsTableName,
      description: 'DynamoDB Events Table Name',
    });

    new cdk.CfnOutput(this, 'SnapshotBucketName', {
      value: snapshotBucket.bucketName,
      description: 'S3 Snapshot Bucket Name',
    });

    new cdk.CfnOutput(this, 'ClusterName', {
      value: cluster.clusterName,
      description: 'ECS Cluster Name',
    });

    new cdk.CfnOutput(this, 'ApiServiceName', {
      value: apiService.serviceName,
      description: 'API ECS Service Name',
    });

    new cdk.CfnOutput(this, 'WebServiceName', {
      value: webService.serviceName,
      description: 'Web ECS Service Name',
    });
  }
}
