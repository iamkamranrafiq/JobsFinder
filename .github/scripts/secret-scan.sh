#!/usr/bin/env bash
# Scans the commits in a git log range for secrets with gitleaks (F1.7-AC3). Exit 1 means a secret was found.
# CI and secret-scan-selftest.sh both call this script, so the self-test proves the exact command the gate runs.
#
# Two checks, both over every commit in the range (so a secret added and removed again is still caught):
#   1. gitleaks over the text diffs. `-m` makes git show a merge commit's diff against each parent, so a secret typed
#      while resolving a merge conflict is scanned too (plain `git log -p` shows no diff for merges).
#   2. key-store files by name (.pfx, .p12, .jks, .keystore, .bcfks). gitleaks skips binary files in git mode, so it
#      cannot see inside them; committing a key store at all fails the scan. Other binary files are not scanned
#      (see docs/runbooks/ci-and-branch-protection.md).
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

args=(git --no-banner --redact --exit-code 1 --config "$config" "--log-opts=-m $range")
if [ -n "$report" ]; then
  args+=(--report-format json --report-path "$report")
fi

set +e
"${GITLEAKS:-gitleaks}" "${args[@]}" "$repo"
code=$?
set -e
if [ "$code" -gt 1 ]; then
  exit "$code"
fi

# Path names are read NUL-separated (-z) and unquoted (core.quotePath=false). Otherwise git C-quotes names with
# non-ASCII bytes, '"' or '\' (e.g. "M\303\274ller.p12"), so the extension would never match, and a newline in a
# name would split it. grep -z keeps each NUL-terminated name whole, so `$` is the end of the name.
# The range is a list of git log arguments on purpose (e.g. "-1 <sha>"), so it is split into words here.
# shellcheck disable=SC2086
stores=$(git -C "$repo" -c core.quotePath=false log -m -z --format= --name-only --diff-filter=AMR $range \
  | { grep -zaiE '\.(pfx|p12|jks|keystore|bcfks)$' || true; } | sort -zu | tr '\0' '\n')
if [ -n "$stores" ]; then
  echo "key-store-file: key store files must never be committed:"
  printf '%s\n' "$stores" | sed 's/^/  /'
  code=1
fi

exit "$code"
