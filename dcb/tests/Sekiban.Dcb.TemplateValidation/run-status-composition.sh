#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$script_dir/../../.." && pwd)"
version=""
feed=""

while (( $# > 0 )); do
  case "$1" in
    --repo-root) repo_root="$(cd "$2" && pwd)"; shift 2 ;;
    --version) version="$2"; shift 2 ;;
    --feed) feed="$(cd "$2" && pwd)"; shift 2 ;;
    *)
      echo "Usage: $0 [--repo-root <path>] [--version <version>] [--feed <directory>]" >&2
      exit 2
      ;;
  esac
done

[[ -n "$version" ]] || version="$(bash "$script_dir/read-template-version.sh" --repo-root "$repo_root")"

dcb_package_ids=(
  Sekiban.Dcb.BlobStorage.AzureStorage Sekiban.Dcb.BlobStorage.S3 Sekiban.Dcb.ColdStorage
  Sekiban.Dcb.Core Sekiban.Dcb.Core.Model Sekiban.Dcb.Core.Testing Sekiban.Dcb.CosmosDb
  Sekiban.Dcb.DynamoDB Sekiban.Dcb.MaterializedView Sekiban.Dcb.MaterializedView.MySql
  Sekiban.Dcb.MaterializedView.Orleans Sekiban.Dcb.MaterializedView.Postgres
  Sekiban.Dcb.MaterializedView.SqlServer Sekiban.Dcb.MaterializedView.Sqlite
  Sekiban.Dcb.Orleans.AzureQueue Sekiban.Dcb.Orleans.Core Sekiban.Dcb.Orleans.WithResult
  Sekiban.Dcb.Orleans.WithoutResult Sekiban.Dcb.Postgres Sekiban.Dcb.Sqlite
  Sekiban.Dcb.WithResult Sekiban.Dcb.WithResult.Model Sekiban.Dcb.WithResult.Testing
  Sekiban.Dcb.WithoutResult Sekiban.Dcb.WithoutResult.Model Sekiban.Dcb.WithoutResult.Testing
)

temp_root="$(cd -P "${TMPDIR:-/tmp}" && pwd)"
work_root="$(mktemp -d "${temp_root%/}/sek-g44-status-composition.XXXXXX")"
# A dotnet process may still be writing here. A leftover directory must not fail a finished validation.
trap 'rm -rf "$work_root" || echo "Could not remove $work_root." >&2' EXIT
export NUGET_PACKAGES="$work_root/nuget-packages"
export NUGET_HTTP_CACHE_PATH="$work_root/nuget-http-cache"
export DOTNET_CLI_HOME="$work_root/dotnet-home"
mkdir -p "$NUGET_PACKAGES" "$NUGET_HTTP_CACHE_PATH" "$DOTNET_CLI_HOME"
net10_host="$work_root/net10-host"
mkdir -p "$net10_host"
printf '%s\n' '{"sdk":{"version":"10.0.100","rollForward":"latestFeature","allowPrerelease":false}}' > "$net10_host/global.json"
run_net10() { (cd "$net10_host" && echo "SDK $(dotnet --version): dotnet $*" >&2 && dotnet "$@"); }
net11_host="$work_root/net11-host"
mkdir -p "$net11_host"
printf '%s\n' '{"sdk":{"version":"11.0.101","rollForward":"latestPatch","allowPrerelease":false}}' > "$net11_host/global.json"
run_net11() { (cd "$net11_host" && echo "SDK $(dotnet --version): dotnet $*" >&2 && dotnet "$@"); }
legacy_nuget_packages="$work_root/legacy-nuget-packages"
legacy_nuget_http_cache="$work_root/legacy-nuget-http-cache"
mkdir -p "$legacy_nuget_packages" "$legacy_nuget_http_cache"
run_legacy_net10() {
  (cd "$net10_host" && NUGET_PACKAGES="$legacy_nuget_packages" NUGET_HTTP_CACHE_PATH="$legacy_nuget_http_cache" dotnet "$@");
}

write_nuget_config() {
  local destination="$1"
  {
    echo '<configuration>'
    echo '  <packageSources>'
    echo '    <clear />'
    if [[ -n "$feed" ]]; then
      printf '    <add key="dcb-local" value="%s" />\n' "$feed"
    fi
    echo '    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />'
    echo '  </packageSources>'
    echo '  <packageSourceMapping>'
    if [[ -n "$feed" ]]; then
      echo '    <packageSource key="dcb-local">'
      echo '      <package pattern="Sekiban.Dcb.*" />'
      echo '    </packageSource>'
    fi
    echo '    <packageSource key="nuget.org">'
    for pattern in \
      'Microsoft.*' 'Aspire.*' 'Azure.*' 'AWSSDK.*' 'Npgsql*' 'MySqlConnector' \
      'OpenTelemetry.*' 'CommunityToolkit.*' 'AspNetCore.HealthChecks.*' 'Polly*' \
      'SQLitePCLRaw.*' 'SQLite' 'Grpc.*' 'Google.*' 'JsonPatch.*' 'KubernetesClient' \
      'ModelContextProtocol' 'Semver' 'StreamJsonRpc' 'Humanizer.*' 'Dapper' 'DuckDB.*' \
      'Newtonsoft.Json' 'ResultBoxes' 'Scalar.*' \
      'OpenTelemetry' 'Polly' 'Polly.Core' 'Polly.Extensions' 'Polly.RateLimiting' \
      'AspNetCore.HealthChecks.Azure.Data.Tables' 'AspNetCore.HealthChecks.Azure.Storage.Blobs' \
      'AspNetCore.HealthChecks.Azure.Storage.Queues' 'AspNetCore.HealthChecks.Uris' \
      'AspNetCore.HealthChecks.NpgSql' 'Grpc.AspNetCore' 'Grpc.Net.ClientFactory' 'Grpc.Tools' \
      'JsonPointer.Net' 'Json.More.Net' 'Fractions' 'YamlDotNet' 'ModelContextProtocol.Core' \
      'MessagePack' 'MessagePack.Annotations' 'Nerdbank.Streams' 'SQLitePCLRaw.core' \
      'Hex1b' 'NCrontab.Signed' 'Nerdbank.MessagePack' 'PolyType' 'QRCoder' \
      'SQLitePCLRaw.bundle_e_sqlite3' 'SQLitePCLRaw.lib_e_sqlite3' 'SQLitePCLRaw.lib.e_sqlite3' \
      'System.*' 'runtime.*' 'NETStandard.Library' 'NuGet.*' 'NUnit*' 'xunit*' \
      'coverlet.*' 'Microsoft.NET.Test.Sdk'; do
      printf '      <package pattern="%s" />\n' "$pattern"
    done
    if [[ -z "$feed" ]]; then
      echo '      <package pattern="Sekiban.Dcb.*" />'
    fi
    echo '    </packageSource>'
    echo '  </packageSourceMapping>'
    echo '</configuration>'
  } > "$destination"
}

if [[ -n "$feed" ]]; then
  for package in "${dcb_package_ids[@]}"; do
    if [[ ! -f "$feed/$package.$version.nupkg" ]]; then
      echo "The supplied local feed is missing exact DCB artifact $package.$version.nupkg." >&2
      exit 1
    fi
  done
fi

nuget_config="$work_root/NuGet.Config"
write_nuget_config "$nuget_config"

legacy_nuget_config="$work_root/Legacy.NuGet.Config"
printf '%s\n' \
  '<configuration>' \
  '  <packageSources>' \
  '    <clear />' \
  '    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />' \
  '  </packageSources>' \
  '</configuration>' > "$legacy_nuget_config"

composition_project="$script_dir/Sekiban.Dcb.TemplateComposition.csproj"
for tfm in net10.0 net11.0; do
  dotnet_for_tfm=run_net10
  if [[ "$tfm" == net11.0 ]]; then dotnet_for_tfm=run_net11; fi
  "$dotnet_for_tfm" restore "$composition_project" --configfile "$nuget_config" --no-http-cache -p:DcbVersion="$version" -p:TargetFramework="$tfm" --nologo
  "$dotnet_for_tfm" build "$composition_project" -c Release --no-restore -p:DcbVersion="$version" -p:TargetFramework="$tfm" --nologo
  "$dotnet_for_tfm" "$script_dir/bin/Release/$tfm/Sekiban.Dcb.TemplateComposition.dll"
done

legacy_project="$script_dir/Sekiban.Dcb.TemplateLegacyComposition.csproj"
run_legacy_net10 restore "$legacy_project" --configfile "$legacy_nuget_config" --no-http-cache -p:DcbVersion=10.8.2 --nologo
run_legacy_net10 build "$legacy_project" -c Release --no-restore -p:DcbVersion=10.8.2 --nologo

legacy_output=""
if legacy_output="$(run_legacy_net10 "$script_dir/bin/LegacyComposition/Release/net10.0/Sekiban.Dcb.TemplateLegacyComposition.dll" 2>&1)"; then
  printf '%s\n' "$legacy_output"
  echo "The isolated 10.8.2 four-provider graph unexpectedly satisfied the status-reader composition proof." >&2
  exit 1
fi
printf '%s\n' "$legacy_output"
if [[ "$legacy_output" != *"Legacy 10.8.2 four-provider composition failed as required"* ]]; then
  echo "The isolated legacy graph failed without the expected four-provider composition diagnostic." >&2
  exit 1
fi
