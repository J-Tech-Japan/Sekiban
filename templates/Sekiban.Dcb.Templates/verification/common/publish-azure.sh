#!/usr/bin/env bash
# Generate the Azure files of a generated app with `aspire publish`, check them and compile them. No Azure account.
# usage: publish-azure.sh <AppHost project dir> <output dir> <all|ends> <sqlserver|postgres> <page> [<page> ...]
#   all    every single alternative of Stack too; ends = only all defaults and all alternatives
#   sqlserver or postgres  the --ViewDatabase of the app
#   page   webnext or webfrontend
#   BICEP  command that compiles one file (default: az bicep build --file)
set -euo pipefail
usage='usage: publish-azure.sh <AppHost dir> <output dir> <all|ends> <sqlserver|postgres> <page>...'
app=${1:?$usage}; out=${2:?$usage}; range=${3:?$usage}; views=${4:?$usage}; page=${5:?$usage}; shift 4
here=$(cd "$(dirname "$0")" && pwd); mkdir -p "$out"; out=$(cd "$out" && pwd)
bicep=${BICEP:-az bicep build --file}
export AzureDeployment__AllowedIpRanges__0=203.0.113.7/32

# name  event store  grains  stream  tier of Event Hubs  Cosmos DB holds  size of the SQL database
variants='defaults cosmos cosmos eventhubs Basic events,grains Basic
alternatives postgres azurestorage queue Basic - S0'
[ "$range" = ends ] || variants+='
postgres postgres cosmos eventhubs Basic grains S1
azurestorage cosmos azurestorage eventhubs Basic events S2
queue cosmos cosmos queue Basic events,grains Basic
standard cosmos cosmos eventhubs Standard events,grains Basic'

dotnet build "$here/../cosmos-containers" -v q --nologo -o "$out/cosmos-containers"
while read -r name events grains stream tier holds size; do
  export Stack__EventStore=$events Stack__GrainStorage=$grains Stack__Stream=$stream AzureDeployment__EventHubsTier=$tier
  [ "$views" = postgres ] || export AzureDeployment__SqlDatabaseSize=$size
  for shape in aca appservice-api; do
    target=$out/$name-$shape
    (cd "$app" && AzureDeployment__Shape=$shape aspire publish --non-interactive --nologo --output-path "$target" < /dev/null > "$target.log" 2>&1) ||
      { cat "$target.log"; exit 1; }
    python3 "$here/check-azure-output.py" "$target" "$shape" "$views" "$AzureDeployment__AllowedIpRanges__0" "$@"
    find "$target" -name '*.bicep' | while read -r file; do $bicep "$file" --stdout < /dev/null > "${file%.bicep}.arm.json"; done
    [ "$holds" = - ] ||
      dotnet "$out/cosmos-containers/cosmos-containers.dll" check "$target/SekibanDcbCosmos/SekibanDcbCosmos.arm.json" "$holds"
  done
done <<< "$variants"
