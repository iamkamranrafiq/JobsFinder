#!/usr/bin/env bash
# Scans the commits in a git log range for secrets with gitleaks (F1.7-AC3). Exit 1 means a secret was found.
# CI and secret-scan-selftest.sh both call this script, so the self-test proves the exact command the gate runs.
#
# Usage: secret-scan.sh <repo-dir> <git-log-range> [json-report-path]
#   <git-log-range> is passed to `git log`, e.g. "<base-sha>..<head-sha>", "-1 <sha>" or "HEAD" (whole history).
# Env:   GITLEAKS         gitleaks binary (default: gitleaks on PATH)
#        GITLEAKS_CONFIG  config file (default: <repo-dir>/.gitleaks.toml)
set -euo pipefail

if [ "$#" -lt 2 ] || [ "$#" -gt 3 ]; then
  echo "usage: secret-scan.sh <repo-dir> <git-log-range> [json-report-path]" >&2
  exit 2
fi

repo=$1
range=$2
report=${3:-}
config=${GITLEAKS_CONFIG:-$repo/.gitleaks.toml}

args=(git --no-banner --redact --exit-code 1 --config "$config" "--log-opts=$range")
if [ -n "$report" ]; then
  args+=(--report-format json --report-path "$report")
fi

"${GITLEAKS:-gitleaks}" "${args[@]}" "$repo"
