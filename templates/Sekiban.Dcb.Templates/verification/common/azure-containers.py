#!/usr/bin/env python3
"""Run the container images of an Azure deployment on local Docker, with the settings `aspire publish` generated.

usage: azure-containers.py <publish output of one shape> <image tag of the API> [<page image>=<bicep name> ...]

Two containers of the API must form one Orleans cluster: a command goes to the first, the query to the second.
Only the addresses and credentials of storage and PostgreSQL are replaced, by Azurite and a PostgreSQL container.
This does not replace a deployment: managed identities, Key Vault and the network of Azure are not covered.
"""
import json, pathlib, re, secrets, subprocess, sys, time, urllib.error, urllib.parse, urllib.request, uuid

RUN = "dcbazure-" + secrets.token_hex(3)
SUBNET = "10.213.7"
PASSWORD = secrets.token_hex(12)
# The published development account of Azurite.
KEY = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw=="
STORAGE = ("DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=" + KEY + ";" + ";".join(
    f"{service}Endpoint=http://{SUBNET}.10:{port}/devstoreaccount1"
    for service, port in (("Blob", 10000), ("Queue", 10001), ("Table", 10002))) + ";")
DROP = {"AZURE_CLIENT_ID", "AZURE_TOKEN_CREDENTIALS"}


def docker(*args, check=True):
    result = subprocess.run(["docker", *args], capture_output=True, text=True)
    if check and result.returncode:
        sys.exit(f"docker {' '.join(args[:3])}: {result.stderr.strip()}")
    return result.stdout + result.stderr if args[0] == "logs" else result.stdout.strip()


def settings(output, name):
    text = (pathlib.Path(output) / name / f"{name}.bicep").read_text()
    found = {}
    for key, kind, value in re.findall(r"\{\s*name: '([^']+)'\s*(value|secretRef): ([^\n]+)\s*\}", text):
        if not re.match(r"^[A-Za-z_][\w-]*$", key) or key in DROP or (kind == "value" and "--" in key):
            continue
        database = re.search(r"connectionstrings(?:--|__)(\w+)", value)
        if database:
            name_of = key.removeprefix("ConnectionStrings__")
            value = f"Host={SUBNET}.11;Username=postgres;Password={PASSWORD};Database={name_of}"
        elif "azurestorage_outputs" in value:
            value = STORAGE
        elif "containerport" in value:
            value = "8080"
        elif "outputs_websitesuffix" in value or "default_domain" in value:
            value = f"http://{SUBNET}.21:8080"
        elif value.startswith("'") and "${" not in value:
            value = value.strip("'")
        elif value in ("default_cluster_id_value", "default_service_id_value"):
            value = "azure-check"
        else:
            sys.exit(f"{name}: no local value for {key} = {value}")
        found[key] = value
    if not found:
        sys.exit(f"{name}: no settings found")
    return found


def run(name, ip, image, env, port=None):
    args = ["run", "-d", "--name", f"{RUN}-{name}", "--network", RUN, "--ip", f"{SUBNET}.{ip}"]
    for item in env.items():
        args += ["-e", "%s=%s" % item]
    docker(*args, *(["-p", f"127.0.0.1::{port}"] if port else []), *(image if isinstance(image, list) else [image]))
    if not port:
        return None
    published = docker("port", f"{RUN}-{name}", str(port)).splitlines()[0].rsplit(":", 1)[1]
    return f"http://127.0.0.1:{published}"


def call(url, body=None):
    request = urllib.request.Request(url, json.dumps(body).encode() if body else None, {"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()
    except OSError as error:
        return 0, str(error)


def wait(what, condition, seconds=180):
    end = time.time() + seconds
    while time.time() < end:
        if condition():
            print(f"ok    {what}")
            return
        time.sleep(2)
    raise RuntimeError(what)


def check(output, api_image, pages):
    env = settings(output, "apiservice")
    app_service = "Microsoft.Web/sites" in (pathlib.Path(output) / "apiservice/apiservice.bicep").read_text()
    env["Logging__LogLevel__Orleans.Runtime.MembershipService"] = "Information"
    docker("network", "create", "--subnet", f"{SUBNET}.0/24", RUN)
    run("storage", 10, ["mcr.microsoft.com/azure-storage/azurite:3.35.0", "azurite", "--blobHost", "0.0.0.0", "--queueHost",
                        "0.0.0.0", "--tableHost", "0.0.0.0", "--skipApiVersionCheck"], {})
    run("postgres", 11, "postgres:16-alpine", {"POSTGRES_PASSWORD": PASSWORD})
    wait("PostgreSQL is ready", lambda: "1 row" in subprocess.run(
        ["docker", "exec", "-e", f"PGPASSWORD={PASSWORD}", f"{RUN}-postgres", "psql", "-h", f"{SUBNET}.11", "-U", "postgres",
         "-c", "select 1"], capture_output=True, text=True).stdout)
    for database in {re.search("Database=(.*)", v)[1] for v in env.values() if "Database=" in v}:
        docker("exec", f"{RUN}-postgres", "createdb", "-U", "postgres", database)

    apis = []
    for number, ip in ((1, 21), (2, 22)):
        extra = {"WEBSITE_PRIVATE_IP": f"{SUBNET}.{ip}", "WEBSITE_PRIVATE_PORTS": f"2{number}001,2{number}002"} if app_service else {}
        # One after the other: a deployment starts with one replica, which creates the tables.
        apis.append(run(f"api{number}", ip, api_image, env | extra, 8080))
        wait(f"API {number} is healthy", lambda: call(apis[-1] + "/health")[0] == 200)
    wait("both silos are active in one cluster", lambda: re.search(
        r"2 silos, SiloAddress=[^,]*Status=Active, SiloAddress=[^,]*Status=Active", docker("logs", f"{RUN}-api1")))

    location = "Azure-" + secrets.token_hex(3)
    for number in range(20):
        status, body = call(apis[number % 2] + "/api/inputweatherforecast", {
            "forecastId": str(uuid.uuid4()), "location": f"{location}-{number}", "date": "2026-11-20", "temperatureC": 18, "summary": "Mild"})
        if status != 200:
            raise RuntimeError(f"command answered {status}: {body[:300]}")
    print("ok    20 commands, alternating between the two containers")
    for number, api in enumerate(apis, 1):
        wait(f"the query on API {number} shows all 20", lambda: all(
            f"{location}-{n}\"" in call(api + "/api/weatherforecast?pageSize=100")[1] for n in range(20)), 90)

    for index, page in enumerate(pages):
        image, name = page.split("=")
        page_env = settings(output, name)
        url = run(name, 31 + index, image, page_env, int(page_env.get("PORT", 8080)))
        wait(f"{name} answers", lambda: call(url)[0] == 200)
        if name == "webfrontend":
            wait(f"{name} shows data from the API", lambda: location in call(url + "/weather")[1], 60)
        if name == "webnext":
            query = urllib.parse.quote('{"json":{"pageNumber":1,"pageSize":100}}')
            wait(f"{name} returns data from the API", lambda: location in call(f"{url}/api/trpc/weather.list?input={query}")[1], 60)
    for name in docker("ps", "-a", "--filter", f"name={RUN}-", "--format", "{{.Names}}").splitlines():
        errors = [line for line in docker("logs", name).splitlines() if re.match(r"\s*(fail|crit):", line)]
        if errors and "-api" in name or errors and "-web" in name:
            print(f"note  {name}: {len(errors)} error lines, first: {errors[0].strip()}")


try:
    check(sys.argv[1], sys.argv[2], sys.argv[3:])
    print("PASS")
except RuntimeError as problem:
    print(f"FAIL  {problem}")
    for name in ("api1", "api2"):
        print(f"--- {name}\n" + "\n".join(docker("logs", f"{RUN}-{name}", check=False).splitlines()[-40:]))
    sys.exit(1)
finally:
    for name in docker("ps", "-aq", "--filter", f"name={RUN}-").split():
        docker("rm", "-fv", name)
    docker("network", "rm", RUN, check=False)
