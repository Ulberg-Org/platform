#!/usr/bin/env bash
# The end of every `start` (D98): what the environment actually runs, in the run's own log, so whoever reads it
# (people, or Claude when its network can't reach Azure) sees whether it works and why not. Waits up to 10
# minutes for Argo CD's applications to be synced and healthy, then prints them, the pods that aren't running,
# the gateway's service with its events, and the apps' last log lines. Fails when something isn't healthy.
# Read-only, as the job's az session (kubelogin).
#
#   report_environment.sh <environment>
set -euo pipefail
environment=${1:?usage: report_environment.sh <environment>}
export KUBECONFIG
KUBECONFIG=$(mktemp)
trap 'rm -f "$KUBECONFIG"' EXIT
az aks get-credentials --resource-group "rg-$environment" --name "aks-$environment" --file "$KUBECONFIG" --overwrite-existing >/dev/null
kubelogin convert-kubeconfig -l azurecli

healthy() {
  kubectl -n argocd get applications -o json |
    jq -e '.items | length > 0 and all(.status.sync.status == "Synced" and .status.health.status == "Healthy")' >/dev/null
}
for _ in $(seq 1 60); do healthy && break; sleep 10; done

echo "== Argo CD's applications"
kubectl -n argocd get applications
echo "== Pods that aren't running"
kubectl get pods -A --no-headers | awk '$4 != "Running" && $4 != "Completed"' || true
echo "== The gateway's service"
kubectl -n gateway get services -o wide || true
kubectl -n gateway get events --field-selector involvedObject.kind=Service --sort-by=.lastTimestamp | tail -5 || true
echo "== The apps' last log lines"
for ns in $(kubectl -n argocd get appprojects -o jsonpath='{.items[*].metadata.name}'); do
  [ "$ns" = default ] || kubectl -n "$ns" logs --all-containers --tail=10 --prefix -l app.kubernetes.io/part-of="$ns" || true
done

healthy || { echo "Not every application is synced and healthy (above)" >&2; exit 1; }
echo "$environment: every application is synced and healthy"
