#!/usr/bin/env bash
# Proves that check-workflows.sh (F1.7-BR3) refuses a workflow that reads the secrets context in any form, and still
# accepts the real workflow. Each case is a temp copy of this repo's workflows and .dockerignore with one line added.
# The offending lines are built at run time, so they never appear in a workflow of this repo.
#
# Usage: check-workflows-selftest.sh
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

failures=0
open='$''{{'
close='}}'

# expect <case-name> pass|fail [line to append to ci.yml]
expect() {
  local name=$1 want=$2 line=${3:-} copy code
  copy="$work/$name"
  mkdir -p "$copy/.github/workflows"
  cp "$root"/.github/workflows/* "$copy/.github/workflows/"
  cp "$root/.dockerignore" "$copy/"
  if [ -n "$line" ]; then
    printf '%s\n' "$line" >>"$copy/.github/workflows/ci.yml"
  fi
  set +e
  "$here/check-workflows.sh" "$copy" >"$copy.log" 2>&1
  code=$?
  set -e
  if { [ "$want" = pass ] && [ "$code" -eq 0 ]; } || { [ "$want" = fail ] && [ "$code" -eq 1 ] && grep -q '^FAIL F1_7_BR3_Workflows_HaveNoPullRequestTargetOrSecrets' "$copy.log"; }; then
    echo "PASS $name"
  else
    echo "FAIL $name: wanted $want, check exited $code"
    sed 's/^/    /' "$copy.log"
    failures=$((failures + 1))
  fi
}

expect F1_7_BR3_Guard_RealWorkflows_Pass pass
expect F1_7_BR3_Guard_SecretsDotSyntax_Fails fail "          FAKE_VALUE: $open secrets.FAKE_NAME $close"
expect F1_7_BR3_Guard_SecretsIndexSyntax_Fails fail "          FAKE_VALUE: $open secrets['FAKE_NAME'] $close"
expect F1_7_BR3_Guard_ToJsonOfSecrets_Fails fail "          FAKE_VALUE: $open toJSON(secrets) $close"
expect F1_7_BR3_Guard_SecretsWithoutSpaces_Fails fail "          FAKE_VALUE: ${open}secrets.FAKE_NAME$close"
# Negative controls: the word outside an expression, or as part of another name, is not the secrets context.
expect F1_7_BR3_Guard_WordSecretsInComment_Passes pass "# this workflow reads no secrets"
expect F1_7_BR3_Guard_OtherNameContainingSecrets_Passes pass "          FAKE_VALUE: $open steps.no_secrets.outputs.value $close"

if [ "$failures" -ne 0 ]; then
  echo "$failures workflow-guard self-test case(s) failed"
  exit 1
fi
echo "All workflow-guard self-test cases passed"
