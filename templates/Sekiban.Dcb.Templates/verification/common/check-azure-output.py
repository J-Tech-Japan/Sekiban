#!/usr/bin/env python3
"""Check the network and secret rules in the output of `aspire publish`.

usage: check-azure-output.py <publish output> <aca|appservice-api> <allowed range> <page> [<page> ...]

The App Service plan is expected to be the one in AzureDeployment__AppServicePlan, or B1.
"""
import os, pathlib, re, sys

output, shape, allowed, pages = pathlib.Path(sys.argv[1]), sys.argv[2], sys.argv[3], sys.argv[4:]
problems = []


def read(name):
    return (output / name / f"{name}.bicep").read_text()


def expect(condition, message):
    if not condition:
        problems.append(message)


api, database = read("apiservice"), read("dcbOrleansPostgres")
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
    expect(not re.search(r"127\.0\.0\.1|localhost|ASPNETCORE_URLS", file.read_text()), f"{file.name} has a local address")
public = {file.stem for file in output.rglob("*.bicep") if "external: true" in file.read_text()}
expect(public == set(pages), f"public applications: {sorted(public)}")

print("\n".join(problems) or f"ok: {output}")
sys.exit(bool(problems))
