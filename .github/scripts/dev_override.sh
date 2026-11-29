#!/usr/bin/env bash
# The leads' lever (D102): runs another commit of an app in an environment that follows main, or `main` to follow
# it again. Sets the app's Argo CD Application to that revision (the root application leaves that field alone);
# Argo CD renders the app there and runs the image its CI tagged with that commit. Lasts until the environment is
# rebuilt. Waits until the app is synced and healthy, and says so.
#
#   dev_override.sh <environment> <app> <commit | main>
set -euo pipefail
environment=${1:?usage: dev_override.sh <environment> <app> <commit | main>}
app=${2:?usage: dev_override.sh <environment> <app> <commit | main>}
revision=${3:?usage: dev_override.sh <environment> <app> <commit | main>}
[[ $app =~ ^[a-z0-9-]+$ ]] || { echo "'$app' isn't an app name" >&2; exit 1; }
[[ $revision == main || $revision =~ ^[0-9a-f]{40}$ ]] ||
  { echo "'$revision' must be main or a full 40-character commit (the app's images are tagged with it)" >&2; exit 1; }

export KUBECONFIG
KUBECONFIG=$(mktemp)
trap 'rm -f "$KUBECONFIG"' EXIT
az aks get-credentials --resource-group "rg-$environment" --name "aks-$environment" --file "$KUBECONFIG" --overwrite-existing >/dev/null
kubelogin convert-kubeconfig -l azurecli

kubectl -n argocd patch application "$app" --type merge -p "{\"spec\":{\"source\":{\"targetRevision\":\"$revision\"}}}"
kubectl -n argocd annotate application "$app" argocd.argoproj.io/refresh=normal --overwrite >/dev/null
kubectl -n argocd wait "application/$app" --for=jsonpath='{.status.sync.status}'=Synced --timeout=10m
kubectl -n argocd wait "application/$app" --for=jsonpath='{.status.health.status}'=Healthy --timeout=10m
echo "$environment runs $app at $(kubectl -n argocd get application "$app" -o jsonpath='{.status.sync.revision}') ($revision)"
