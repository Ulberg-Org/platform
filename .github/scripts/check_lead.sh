#!/usr/bin/env bash
# Whether a person may pull the leads' lever for an app (D102): a member of platform-leads or of its repo's
# <repo>-leads (access/people.yaml's repo-leads, as teams). Asks GitHub with a token that may read the org's teams;
# when it can't, nobody gets through.
#
#   check_lead.sh <GitHub handle> <the app's repo>
set -euo pipefail
person=${1:?usage: check_lead.sh <GitHub handle> <repo>}
app=${2:?usage: check_lead.sh <GitHub handle> <repo>}
owner=${GITHUB_REPOSITORY_OWNER:?}
for team in platform-leads "$app-leads"; do
  state=$(gh api "orgs/$owner/teams/$team/memberships/$person" --jq .state 2>/dev/null || true)
  [ "$state" = active ] && { echo "$person may run another commit of $app in dev ($team)"; exit 0; }
done
echo "$person is in neither platform-leads nor $app-leads, so may not change what dev runs" >&2
exit 1
