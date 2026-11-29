#!/usr/bin/env bash
# check_lead.sh lets platform-leads and the app's own leads through, and nobody else (D102). A fake gh answers
# GitHub's team membership API: `alice` leads the platform, `bob` leads todo, `carol` is only a member elsewhere.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
fake=$(mktemp -d)
trap 'rm -rf "$fake"' EXIT
cat > "$fake/gh" <<'GH'
#!/usr/bin/env bash
case "$2" in
  orgs/o/teams/platform-leads/memberships/alice | orgs/o/teams/todo-leads/memberships/bob) echo active ;;
  orgs/o/teams/other-leads/memberships/carol) echo active ;;
  *) exit 1 ;;
esac
GH
chmod +x "$fake/gh"
lead() { PATH="$fake:$PATH" GITHUB_REPOSITORY_OWNER=o "$here/check_lead.sh" "$@" >/dev/null 2>&1; }
lead alice todo || { echo "a platform lead was refused" >&2; exit 1; }
lead bob todo || { echo "the app's lead was refused" >&2; exit 1; }
! lead bob other || { echo "another app's lead got through" >&2; exit 1; }
! lead carol todo || { echo "someone who leads nothing here got through" >&2; exit 1; }
! lead dave todo || { echo "a stranger got through" >&2; exit 1; }
echo "check_lead: only platform-leads and the app's leads"
