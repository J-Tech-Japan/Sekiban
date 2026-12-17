#!/usr/bin/env bash
# Start a generated app's AppHost in the background (Development, http profile) directly from the built executable.
#
# usage: launch.sh <AppHost project dir> <log file> [pid file]
#   AppHost project dir  e.g. MyApp/MyApp.AppHost (build the solution first: dotnet build MyApp/MyApp.slnx)
#   log file             AppHost stdout/stderr
#   pid file             default <log file>.pid; stop.sh reads it
#
# Run aspire setup first. Resolve the real CLI path because dotnet tool install uses a symlink.
# Extra environment variables set before calling this script reach the AppHost and, through it, the ApiService
# (for example Sekiban__Database=sqlite or Orleans__UseInMemoryStreams=false).
set -euo pipefail
dir=${1:?usage: launch.sh <AppHost dir> <log file> [pid file]}
log=${2:?usage: launch.sh <AppHost dir> <log file> [pid file]}
pidf=${3:-$log.pid}
# make log and pid paths absolute before the cd below
abs() { (cd "$(dirname "$1")" && echo "$(pwd)/$(basename "$1")"); }
mkdir -p "$(dirname "$log")" "$(dirname "$pidf")"
log=$(abs "$log"); pidf=$(abs "$pidf")
dir=$(cd "$dir" && pwd)
name=$(basename "$dir")
csproj="$dir/$name.csproj"
[ -f "$csproj" ] || { echo "no $csproj" >&2; exit 2; }
bin=$(ls "$dir"/bin/Debug/net*/"$name" 2>/dev/null | head -1 || true)
[ -n "$bin" ] && [ -x "$bin" ] || { echo "AppHost binary not found; build first: dotnet build $csproj" >&2; exit 2; }

bundle=${ASPIRE_BUNDLE_DIR:-}
if [ -z "$bundle" ]; then
  ver=$(sed -n 's/.*Include="Aspire\.Hosting\.AppHost" Version="\([^"]*\)".*/\1/p' "$csproj")
  root=$(python3 -c 'import pathlib, shutil
cli = shutil.which("aspire")
if not cli:
    raise SystemExit("Install Aspire CLI or set ASPIRE_BUNDLE_DIR")
print(pathlib.Path(cli).resolve().parent.parent)')
  candidates=("$root"/versions/"${ver}"_*)
  if [ "${#candidates[@]}" -ne 1 ]; then
    echo "Multiple Aspire $ver bundles found. Set ASPIRE_BUNDLE_DIR." >&2
    exit 2
  fi
  bundle=${candidates[0]}
fi
bundle=${bundle%/}
for exe in dcp/dcp dashboard/Aspire.Dashboard terminalhost/Aspire.TerminalHost; do
  [ -x "$bundle/$exe" ] || {
    echo "Missing $bundle/$exe. Run aspire setup or set ASPIRE_BUNDLE_DIR." >&2
    exit 2
  }
done
bundle=$(cd "$bundle" && pwd)

# Containers that exist before the start; stop.sh waits until only these are left.
docker ps -a --format '{{.ID}}' > "$pidf.containers"
echo "${name%.AppHost}" > "$pidf.app"
# DCP processes of other AppHosts that are already running; stop.sh ignores them.
pgrep -f '/dcp ' > "$pidf.dcp" || true

cd "$dir"
export DOTNET_LAUNCH_PROFILE=http ASPNETCORE_URLS=http://localhost:15258 ASPIRE_ALLOW_UNSECURED_TRANSPORT=true \
  ASPNETCORE_ENVIRONMENT=Development DOTNET_ENVIRONMENT=Development \
  DOTNET_DASHBOARD_OTLP_ENDPOINT_URL=http://localhost:19266 DOTNET_RESOURCE_SERVICE_ENDPOINT_URL=http://localhost:20220 \
  AspireCliBundlePath="$bundle" ASPIRE_BUNDLE_VERSION_DIR="$bundle" ASPIRE_DCP_PATH="$bundle/dcp" \
  ASPIRE_DASHBOARD_PATH="$bundle/dashboard/Aspire.Dashboard" \
  ASPIRE_TERMINAL_HOST_PATH="$bundle/terminalhost/Aspire.TerminalHost" ASPIRE_TERMINAL_HOST_INVOCATION_ARGS=""
nohup "$bin" > "$log" 2>&1 &
echo $! > "$pidf"
echo "AppHost $name started (pid $(cat "$pidf")), log $log, dashboard http://localhost:15258"
