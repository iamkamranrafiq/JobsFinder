#!/usr/bin/env bash
# F1.7-BR3 guards for the CI itself and for the Docker build context:
#   - no workflow uses pull_request_target or reads the secrets context in any expression (secrets.X, secrets['X'],
#     toJSON(secrets)): the gate runs PR code, so it must never hold secrets
#   - every workflow sets top-level `permissions: {}` (jobs then ask for the least they need)
#   - every third-party action is pinned to a full 40-character commit SHA
#   - the root .dockerignore keeps secrets, working notes and build output out of image build contexts
#
# Usage: check-workflows.sh [repo-dir]   (defaults to the repo this script lives in)
set -euo pipefail

root=${1:-$(cd "$(dirname "$0")/../.." && pwd)}
failures=0

check() {
  local name=$1 ok=$2 detail=${3:-}
  if [ "$ok" = yes ]; then
    echo "PASS $name"
  else
    echo "FAIL $name"
    [ -n "$detail" ] && printf '%s\n' "$detail" | sed 's/^/    /'
    failures=$((failures + 1))
  fi
}

shopt -s nullglob
workflows=("$root"/.github/workflows/*.yml "$root"/.github/workflows/*.yaml)
if [ "${#workflows[@]}" -eq 0 ]; then
  echo "FAIL no workflow files found under $root/.github/workflows"
  exit 1
fi

# Any expression that names the secrets context: secrets.X, secrets['X'], toJSON(secrets), ${{secrets}} ...
hits=$(grep -nE 'pull_request_target|\$\{\{([^}]*[^A-Za-z0-9_.-])?secrets([^A-Za-z0-9_-]|$)' "${workflows[@]}" || true)
check F1_7_BR3_Workflows_HaveNoPullRequestTargetOrSecrets "$([ -z "$hits" ] && echo yes || echo no)" "$hits"

missing=""
for f in "${workflows[@]}"; do
  grep -qE '^permissions: \{\}[[:space:]]*$' "$f" || missing+="$f"$'\n'
done
check F1_7_BR3_Workflows_DefaultToNoPermissions "$([ -z "$missing" ] && echo yes || echo no)" "$missing"

unpinned=$(grep -nE '^[[:space:]-]*uses:' "${workflows[@]}" | grep -vE 'uses:[[:space:]]*\./' | grep -vE 'uses:[[:space:]]*[^@[:space:]]+@[0-9a-f]{40}([[:space:]]|$)' || true)
check F1_7_BR3_Workflows_PinActionsToFullSha "$([ -z "$unpinned" ] && echo yes || echo no)" "$unpinned"

absent=""
for pattern in '**/bin' '**/obj' '.git' '.work' '.env*' '**/secrets.json'; do
  grep -qxF "$pattern" "$root/.dockerignore" 2>/dev/null || absent+="$pattern"$'\n'
done
check F1_7_BR3_DockerContext_ExcludesEnvWorkAndBuildOutput "$([ -z "$absent" ] && echo yes || echo no)" "missing from .dockerignore:"$'\n'"$absent"

if [ "$failures" -ne 0 ]; then
  echo "$failures workflow check(s) failed"
  exit 1
fi
echo "All workflow checks passed"
