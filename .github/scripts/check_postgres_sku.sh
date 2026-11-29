#!/usr/bin/env bash
# Evidence before a run (D98): the Postgres size an environment's stack asks for is one Azure offers in its region.
# Prints every size offered there with its zones (the PR's preview log is where to look when Azure says it has no
# capacity), and fails if the configured one isn't among them. Read-only. The size objects are collected wherever
# they sit in az's answer, so a change in its layout doesn't break the check.
#
#   check_postgres_sku.sh <environment>   (POSTGRES_SKU and LOCATION override the stack's config, for tests)
set -euo pipefail
environment=${1:?usage: check_postgres_sku.sh <environment>}
config="$(cd "$(dirname "$0")/../.." && pwd)/stacks/environment/Pulumi.$environment.yaml"
sku=${POSTGRES_SKU:-$(yq '.config["environment:postgresSku"]' "$config")}
location=${LOCATION:-$(yq '.config["azure-native:location"]' "$config")}

offered=$(az postgres flexible-server list-skus --location "$location" -o json |
  jq -r '[.. | objects | select((.name? | type) == "string" and (.name | startswith("Standard_")))
          | "\(.name) zones: \((.supportedZones // []) | join(","))"] | unique | .[]')
echo "Postgres sizes Azure offers in $location:"
echo "$offered"
grep -q "^$sku " <<<"$offered" || { echo "$environment's Postgres size $sku isn't offered in $location" >&2; exit 1; }
echo "$environment asks for $sku: offered"
