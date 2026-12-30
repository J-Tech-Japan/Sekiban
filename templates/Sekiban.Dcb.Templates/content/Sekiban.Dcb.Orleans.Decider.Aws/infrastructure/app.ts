import * as cdk from 'aws-cdk-lib';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { SekibanDynamoDbStack, awsName } from './lib/sekiban-dynamodb-stack';

const app = new cdk.App();

const envName: string = app.node.tryGetContext('env') ?? 'dev';
const configPath = path.join(__dirname, 'config', `${envName}.json`);
if (!fs.existsSync(configPath)) {
  throw new Error(`${configPath} not found. Copy config/${envName}.sample.json to config/${envName}.json and edit it.`);
}

const config = JSON.parse(fs.readFileSync(configPath, 'utf8'));
// The scripts pass the tag of the images they pushed. A new tag makes ECS start new tasks.
const imageTag: string | undefined = app.node.tryGetContext('imageTag');
if (!imageTag) {
  throw new Error('Pass the tag of the container images: -c imageTag=<tag>. scripts/deploy.sh does this.');
}

for (const section of ['region', 'vpc', 'rds', 'ecs', 'webnext', 'orleans', 'dynamodb', 'sqs', 's3']) {
  if (!config[section]) {
    throw new Error(`"${section}" is missing in ${configPath}.`);
  }
}

const stack = new SekibanDynamoDbStack(app, awsName(`SekibanDcbDeciderAws-${envName}`), {
  config,
  envName,
  imageTag,
  env: { account: process.env.CDK_DEFAULT_ACCOUNT, region: config.region },
});

cdk.Tags.of(stack).add('environment', envName);
