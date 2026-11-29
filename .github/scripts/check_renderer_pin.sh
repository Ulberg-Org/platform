#!/usr/bin/env bash
# The renderer Argo CD runs in Azure (shared:renderer, D100) can render this tree (D98). Argo CD's plugin runs that
# pinned release, not this checkout, so a format change it doesn't know (a new field in environments/) breaks every
# environment's root application while everything local still works. Runs the pinned image, as the plugin does,
# for each environment in release mode. When it fails: release the renderer that knows the change first, then bump
# the pin (stacks/shared/Pulumi.main.yaml and components/argocd/values-<env>.yaml) with the change.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
pin=$(yq '.config["shared:renderer"]' "$root/stacks/shared/Pulumi.main.yaml")
image="${pin%%:*}@${pin##*@}"
for file in "$root"/environments/*.yaml; do
  environment=$(yq '.name' "$file")
  [ "$(yq '.mode' "$file")" = release ] || continue
  if ! errors=$(docker run --rm -v "$root:/repo:ro" -w /repo -e ARGOCD_ENV_MODE=cluster \
    -e "ARGOCD_ENV_ENVIRONMENT=$environment" "$image" argocd 2>&1 >/dev/null); then
    echo "The pinned renderer ($pin) can't render $environment:" >&2
    echo "$errors" >&2
    exit 1
  fi
  echo "$environment renders with the pinned renderer ($pin)"
done
