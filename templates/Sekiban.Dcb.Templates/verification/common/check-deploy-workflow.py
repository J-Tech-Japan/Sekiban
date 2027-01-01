#!/usr/bin/env python3
"""Checks .github/workflows/deploy.yml of a generated application, without a cloud account.

check-deploy-workflow.py <application> azure|aws [password]

"password" means that the application cannot be deployed without the secret POSTGRES_PASSWORD.
The steps "check", "settings" and "deploy" are run in a copy, the last one with a stand-in for the tool it starts.
"""
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

import yaml

application, cloud = Path(sys.argv[1]).resolve(), sys.argv[2]
password = "password" in sys.argv[3:]
text = (application / ".github/workflows/deploy.yml").read_text()
workflow = yaml.safe_load(text)
job = workflow["jobs"]["deploy"]
steps = {step["id"]: step for step in job["steps"] if "id" in step}
failures = []


def expect(condition, message):
    if not condition:
        failures.append(message)


expect(list(workflow["jobs"]) == ["deploy"], "there must be one job")
expect(list(workflow[True]) == ["workflow_dispatch"], "it must start only by hand")  # YAML reads the key "on" as true
expect(workflow["permissions"] == {"contents": "read", "id-token": "write"} and "permissions" not in job, "wrong permissions")
expect(workflow["concurrency"] == {"group": "deploy-${{ inputs.environment }}", "cancel-in-progress": False}, "wrong concurrency")
expect(job["environment"] == "${{ inputs.environment }}", "the job must use the chosen environment")
expect(0 < job.get("timeout-minutes", 0) <= 120, "the job needs a time limit")
for line in re.findall(r"uses:.*", text):
    expect(re.fullmatch(r"uses: [\w./-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+", line), f"not pinned: {line}")
for step in job["steps"]:
    expect("${{" not in step.get("run", ""), f"{step.get('name')}: a script must read values from the environment")
expect(set(re.findall(r"secrets\.(\w+)", text)) == ({"POSTGRES_PASSWORD"} if cloud == "azure" else set()), "wrong secrets")


def run(copy, name, **values):
    folder = copy / job["defaults"]["run"]["working-directory"]
    environment = {"PATH": f"{copy / 'stand-in'}:{os.environ['PATH']}", "HOME": str(copy), "RUNNER_TEMP": str(copy), **values}
    return subprocess.run(["bash", "--noprofile", "--norc", "-eo", "pipefail", "-c", steps[name]["run"]],
                          cwd=folder, env=environment, capture_output=True, text=True)


names = [*job["env"], *(["POSTGRES_PASSWORD"] if password else [])]
complete = {name: "value" for name in names} | ({"DEPLOY_ENVIRONMENT": "dev"} if cloud == "aws" else {})
with tempfile.TemporaryDirectory() as temporary:
    copy = Path(temporary) / "application"
    shutil.copytree(application, copy, ignore=shutil.ignore_patterns("node_modules", "bin", "obj", "cdk.out"))

    result = run(copy, "check", **complete)
    expect(result.returncode == 0, f"all variables are set, but: {result.stdout}{result.stderr}")
    for name in names:
        for values in ({**complete, name: ""}, {key: value for key, value in complete.items() if key != name}):
            result = run(copy, "check", **values)
            expect(result.returncode != 0 and re.findall(r"::error::(\w+) is not set", result.stdout) == [name],
                   f"{name} is missing, but: {result.stdout}{result.stderr}")

    hostile = '$(touch${IFS}hacked)";`touch${IFS}hacked`\'#'
    target = copy / (f"{job['defaults']['run']['working-directory']}/appsettings.json" if cloud == "azure"
                     else "infrastructure/config/dev.json")
    for given, wanted in (("203.0.113.7/32", ["203.0.113.7/32"]),
                          ("203.0.113.7/32, 198.51.100.0/24\n192.0.2.1/32,", ["203.0.113.7/32", "198.51.100.0/24", "192.0.2.1/32"]),
                          (hostile, [hostile])):
        result = run(copy, "settings", **{**complete, "ALLOWED_IP_RANGES": given, "AWS_REGION": "eu-west-1"})
        expect(result.returncode == 0, f"the settings were not written: {result.stderr}")
        settings = json.loads(target.read_text())
        if cloud == "azure":
            expect(settings["AzureDeployment"]["AllowedIpRanges"] == wanted, f"wrong ranges: {settings['AzureDeployment']}")
        else:
            expect(settings["region"] == "eu-west-1", f"wrong region: {settings['region']}")
            if "ALLOWED_IP_RANGES" in job["env"]:
                expect(settings["access"]["allowedCidrs"] == wanted, f"wrong ranges: {settings['access']}")

    tool = copy / "stand-in/aspire" if cloud == "azure" else copy / "infrastructure/scripts/deploy.sh"
    tool.parent.mkdir(exist_ok=True)
    tool.write_text('#!/bin/sh\nprintf "%s|" "$@"\nprintenv Parameters__dcbOrleansPostgres_password || echo none\n')
    tool.chmod(0o755 if cloud == "azure" else 0o644)  # `dotnet new` does not make the scripts executable
    for given, wanted in ((hostile, hostile), ("", "none")):
        result = run(copy, "deploy", **{**complete, "POSTGRES_PASSWORD": given})
        wanted = f"deploy|--non-interactive|--nologo|{wanted}\n" if cloud == "azure" else "dev|none\n"
        expect(result.returncode == 0 and result.stdout == wanted, f"the deployment got: {result.stdout}{result.stderr}")
    expect(not list(copy.rglob("hacked")), "a value was run as a command")

print("\n".join(failures) or f"ok: {application}")
sys.exit(bool(failures))
