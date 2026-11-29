#!/usr/bin/env bash
# Tests check_postgres_sku.sh with a stand-in az (tests/fake-az-skus) answering from tests/postgres-skus/.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
bin=$(mktemp -d)
trap 'rm -rf "$bin"' EXIT
ln -s "$here/tests/fake-az-skus" "$bin/az"
check() { # description, fixture, configured size, expected exit code, text the output must contain
  code=0
  output=$(PATH="$bin:$PATH" SKUS="$here/tests/postgres-skus/$2.json" POSTGRES_SKU="$3" LOCATION=swedencentral \
    "$here/check_postgres_sku.sh" dev 2>&1) || code=$?
  [ "$code" = "$4" ] || { echo "FAIL  $1: exit $code, want $4"; echo "$output"; exit 1; }
  grep -qF -- "$5" <<<"$output" || { echo "FAIL  $1: output lacks '$5'"; echo "$output"; exit 1; }
  echo "ok    $1"
}
check "an offered size passes, with its zones listed" offered Standard_B2s 0 "Standard_B2s zones: 1,2,3"
check "a size the region doesn't offer fails the preview" not-offered Standard_B2s 1 "isn't offered"
