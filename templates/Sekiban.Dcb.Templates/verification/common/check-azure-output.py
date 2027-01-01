#!/usr/bin/env python3
"""Check the resources, network and secret rules in the output of `aspire publish`.

usage: check-azure-output.py <publish output> <aca|appservice-api> <sqlserver|postgres> <allowed range> <page> [<page> ...]

The variables that `aspire publish` had are expected here too, or their defaults: AzureDeployment__AppServicePlan,
AzureDeployment__EventHubsTier, AzureDeployment__SqlDatabaseSize, Stack__EventStore, Stack__GrainStorage and
Stack__Stream. sqlserver or postgres is the --ViewDatabase of the application.
"""
import os, pathlib, re, sys

output, shape, views, allowed, pages = pathlib.Path(sys.argv[1]), sys.argv[2], sys.argv[3], sys.argv[4], sys.argv[5:]
event_store = os.environ.get("Stack__EventStore", "cosmos")
grain_storage = os.environ.get("Stack__GrainStorage", "cosmos")
stream = os.environ.get("Stack__Stream", "eventhubs")
problems = []


def read(name):
    return (output / name / f"{name}.bicep").read_text()


def exists(name):
    return (output / name / f"{name}.bicep").exists()


def expect(condition, message):
    if not condition:
        problems.append(message)


def expect_resource(name, needed, role, private):
    """The resource exists only when it is needed. The identity of the API has the role, and nobody has a key."""
    expect(exists(name) == needed, f"{name} is {'missing' if needed else 'not needed'}")
    if not (needed and exists(name)):
        return
    text, endpoint = read(name), f"private-endpoints-{name}-pe"
    expect("disableLocalAuth: true" in text, f"{name} accepts keys")
    access = "Disabled" if private else "Enabled"
    expect(f"publicNetworkAccess: '{access}'" in text, f"the public access of {name} is not {access}")
    expect(exists(endpoint) == private, f"{name} has {'no' if private else 'a'} private endpoint")
    expect(role in read(f"apiservice-roles-{name}"), f"the identity of the API has no role for {name}")


api = read("apiservice")
expect_resource("SekibanDcbCosmos", "cosmos" in (event_store, grain_storage), "00000000-0000-0000-0000-000000000002", True)
if exists("SekibanDcbCosmos"):
    expect("name: 'EnableServerless'" in read("SekibanDcbCosmos"), "Cosmos DB is not serverless")
    expect(re.search(r"name: 'CosmosDb__CreateContainers'\s*value: 'false'", api), "the API creates containers")
tier = os.environ.get("AzureDeployment__EventHubsTier", "Basic")
expect_resource("eventhubs", stream == "eventhubs", "f526a384-b230-433a-b45c-95f59c4a2dec", tier == "Standard")
if exists("eventhubs"):
    expect(re.search(rf"sku: \{{\s*name: '{tier}'\s*tier: '{tier}'", read("eventhubs")), f"the tier of Event Hubs is not {tier}")
expect("allowSharedKeyAccess: false" in read("azurestorage"), "the storage account accepts keys")
storage_roles = read("apiservice-roles-azurestorage")
for role in ("StorageBlobDataContributor", "StorageTableDataContributor", "StorageQueueDataContributor"):
    expect(role in storage_roles, f"the identity of the API is not {role}")

connections = {"MultiProjectionOffload", "DcbMaterializedViewSqlServer" if views == "sqlserver" else "DcbMaterializedViewPostgres"}
connections |= {"DcbPostgres"} if event_store == "postgres" else set()
connections |= {"SekibanDcbCosmos"} if exists("SekibanDcbCosmos") else set()
connections |= {"DcbOrleansClusteringTable", "DcbOrleansGrainState"} if grain_storage == "azurestorage" else set()
connections |= {"DcbOrleansEvents", "DcbOrleansStreamCheckpoints"} if stream == "eventhubs" else {"DcbOrleansStreamQueue"}
found = set(re.findall(r"'ConnectionStrings__(\w+)'", api))
expect(found == connections, f"the connections of the API are {sorted(found)}")
for name, value in (("Sekiban__Database", event_store), ("Stack__GrainStorage", grain_storage), ("Stack__Stream", stream)):
    expect(re.search(rf"name: '{name}'\s*value: '{value}'", api), f"{name} is not {value}")

everything = "\n".join(file.read_text() for file in output.rglob("*.bicep"))
needs_postgres = "postgres" in (views, event_store)

# A value that Aspire generates becomes a parameter. It is kept only on the deploying machine, so another machine would
# deploy another value. Every parameter must come from the deployment itself.
for name in ("ClusterId", "ServiceId"):
    expect(re.search(rf"name: 'Orleans__{name}'\s*value: 'sekiban-app'", api), f"the {name} of Orleans is not the fixed one")
main = (output / "main.bicep").read_text()
parameters = {"resourceGroupName", "location", "principalId"}
if needs_postgres:
    parameters |= {"dcbOrleansPostgres_username", "dcbOrleansPostgres_password"}
found = set(re.findall(r"^param (\w+)", main, re.M))
expect(found == parameters, f"the parameters of main.bicep are {sorted(found)}")
defaults = re.findall(r"^param (\w+) \w+ = (.*)$", main, re.M)
expect(all(default == ("dcbOrleansPostgres_username", "'sekiban'") for default in defaults), "a parameter of main.bicep has a generated default")
modules = "|".join(re.sub(r"\W", "_", file.parent.name).lower() for file in output.glob("*/*.bicep"))
for name in ("apiservice", *pages):
    unknown = [parameter for parameter, default in re.findall(r"^param (\w+) \w+( = .*)?$", read(name), re.M)
               if not re.fullmatch(rf"location|({modules})_outputs_\w+|{name}_container(image|port)", parameter)
               or default and parameter != "location"]
    expect(not unknown, f"{name} has the parameters {unknown}")
expect(exists("dcbOrleansPostgres") == needs_postgres, f"PostgreSQL is {'missing' if needs_postgres else 'not needed'}")
if needs_postgres and exists("dcbOrleansPostgres"):
    postgres = read("dcbOrleansPostgres")
    expect(("'DcbPostgres'" in postgres) == (event_store == "postgres"), "the database DcbPostgres is wrong")
    expect(("'DcbMaterializedViewPostgres'" in postgres) == (views == "postgres"), "the database of the views is wrong")
    expect(re.search(r"publicNetworkAccess: 'Disabled'", postgres), "PostgreSQL allows public access")
    expect("firewallRules" not in postgres, "PostgreSQL has a firewall rule")
    expect(exists("private-endpoints-dcbOrleansPostgres-pe"), "PostgreSQL has no private endpoint")
else:
    # The Key Vault holds only the password of PostgreSQL.
    for word in ("Microsoft.DBforPostgreSQL", "Microsoft.KeyVault", "postgres.database.azure.com"):
        expect(word not in everything, f"{word} is not needed")
    expect(not re.search(r"password", everything, re.I), "a file has a password")
expect(exists("dcbOrleansSqlServer") == (views == "sqlserver"), "SQL Server is there without need, or missing")
if views == "sqlserver" and exists("dcbOrleansSqlServer"):
    sql, size = read("dcbOrleansSqlServer"), os.environ.get("AzureDeployment__SqlDatabaseSize", "Basic")
    level = "Basic" if size == "Basic" else "Standard"
    expect(re.search(rf"sku: \{{\s*name: '{size}'\s*tier: '{level}'\s*\}}", sql), f"the size of the SQL database is not {size}")
    expect(sql.count("Microsoft.Sql/servers/databases@") == 1 and "FreeLimit" not in sql, "the SQL database is wrong")
    expect("publicNetworkAccess: 'Disabled'" in sql and "firewallRules" not in sql, "SQL Server allows public access")
    expect(exists("private-endpoints-dcbOrleansSqlServer-pe"), "SQL Server has no private endpoint")
    expect("azureADOnlyAuthentication: true" in sql and "administratorLogin" not in sql, "SQL Server accepts a password")
    expect(re.search(r"login: apiservice_identity_outputs_principalname\s*sid: apiservice_identity_outputs_principalid\s", sql),
           "the identity of the API is not the administrator of SQL Server")
    expect("userAssignedIdentities" not in sql, "SQL Server has an administrator that nothing uses")
    expect("'${apiservice_identity_outputs_id}'" in api and "value: apiservice_identity_outputs_clientid" in api,
           "the API does not run as the administrator of SQL Server")
    expect("Microsoft.Resources/deploymentScripts" not in everything, "the deployment runs a script")
    expect(len(re.findall(r"'Microsoft.Storage/storageAccounts@[\w-]+' = \{", everything)) == 1, "there is an extra storage account")
else:
    expect("Microsoft.Sql/" not in everything, "a resource of SQL Server is not needed")
if shape == "aca":
    expect(re.search(r"ingress: \{\s*external: false", api), "the ingress of the API is not internal")
    expect(len(re.findall(r"external: false\s*targetPort: \d+", api)) == 2, "the two silo ports are missing")
    expect(re.search(r"httpGet: \{\s*path: '/health'\s*port: int\(apiservice_containerport\)[^}]*\}[^}]*type: 'Readiness'", api),
           "the API has no readiness probe on /health")
    expect("Microsoft.Insights/diagnosticSettings" not in everything, "a diagnostic setting is not needed")
else:
    expect("publicNetworkAccess: 'Disabled'" in api, "the site of the API allows public access")
    expect("vnetPrivatePortsCount: 2" in api, "the site has no private ports for the silos")
    expect("Microsoft.Network/privateEndpoints@" in api, "the site has no private endpoint")
    logs = re.findall(r"'Microsoft.Insights/diagnosticSettings@[\w-]+' = \{(.*?)\n\}", everything, re.S)
    expect(len(logs) == 1 and "scope: webapp" in logs[0] and re.findall(r"category: '(\w+)'\s*enabled: (\w+)", logs[0]) == [("AppServiceConsoleLogs", "true")]
           and "workspaceId: apps_outputs_azure_log_analytics_workspace_id" in logs[0],
           "the console logs of the site do not go to the workspace of the Container Apps")
    plan, expected = read("api-plan"), os.environ.get("AzureDeployment__AppServicePlan", "B1")
    expect(re.search(rf"sku: \{{\s*name: '{expected}'\s*\}}", plan), f"the App Service plan is not {expected}")
    # Not available in the Basic plans.
    expect("perSiteScaling: true" not in plan and "numberOfWorkers" not in api, "the site is scaled on its own")
expect(not re.search(r"password|_URI'", api, re.I), "a setting of the API contains the password")
for page in pages:
    text = read(page)
    expect(re.findall(r"ipAddressRange: '([^']+)'", text) == [allowed], f"{page} does not have exactly the allowed range")
for file in output.rglob("*.bicep"):
    # The environment of the Container Apps reads the key of its own log workspace.
    keys = re.findall(r"AccountKey=|SharedAccessKey|(?<!apps_law\.)listKeys\(", file.read_text())
    expect(not keys, f"{file.name} has a key")
    expect(not re.search(r"127\.0\.0\.1|localhost|ASPNETCORE_URLS", file.read_text()), f"{file.name} has a local address")
public = {file.stem for file in output.rglob("*.bicep") if "external: true" in file.read_text()}
expect(public == set(pages), f"public applications: {sorted(public)}")

print("\n".join(problems) or f"ok: {output}")
sys.exit(bool(problems))
