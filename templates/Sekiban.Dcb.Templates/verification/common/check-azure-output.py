#!/usr/bin/env python3
"""Check the resources, network and secret rules in the output of `aspire publish`.

usage: check-azure-output.py <publish output> <aca|appservice-api> <allowed range> <page> [<page> ...]

The variables that `aspire publish` had are expected here too, or their defaults: AzureDeployment__AppServicePlan,
AzureDeployment__EventHubsTier, Stack__EventStore, Stack__GrainStorage and Stack__Stream.
"""
import os, pathlib, re, sys

output, shape, allowed, pages = pathlib.Path(sys.argv[1]), sys.argv[2], sys.argv[3], sys.argv[4:]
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


api, database = read("apiservice"), read("dcbOrleansPostgres")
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

connections = {"MultiProjectionOffload", "DcbMaterializedViewPostgres"}
connections |= {"DcbPostgres"} if event_store == "postgres" else set()
connections |= {"SekibanDcbCosmos"} if exists("SekibanDcbCosmos") else set()
connections |= {"DcbOrleansClusteringTable", "DcbOrleansGrainState"} if grain_storage == "azurestorage" else set()
connections |= {"DcbOrleansEvents", "DcbOrleansStreamCheckpoints"} if stream == "eventhubs" else {"DcbOrleansStreamQueue"}
found = set(re.findall(r"'ConnectionStrings__(\w+)'", api))
expect(found == connections, f"the connections of the API are {sorted(found)}")
for name, value in (("Sekiban__Database", event_store), ("Stack__GrainStorage", grain_storage), ("Stack__Stream", stream)):
    expect(re.search(rf"name: '{name}'\s*value: '{value}'", api), f"{name} is not {value}")
expect(("'DcbPostgres'" in database) == (event_store == "postgres"), "the database DcbPostgres is wrong")
expect(re.search(r"publicNetworkAccess: 'Disabled'", database), "PostgreSQL allows public access")
expect("firewallRules" not in database, "PostgreSQL has a firewall rule")
if shape == "aca":
    expect(re.search(r"ingress: \{\s*external: false", api), "the ingress of the API is not internal")
    expect(len(re.findall(r"external: false\s*targetPort: \d+", api)) == 2, "the two silo ports are missing")
else:
    expect("publicNetworkAccess: 'Disabled'" in api, "the site of the API allows public access")
    expect("vnetPrivatePortsCount: 2" in api, "the site has no private ports for the silos")
    expect("Microsoft.Network/privateEndpoints@" in api, "the site has no private endpoint")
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
