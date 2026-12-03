#!/usr/bin/env bash
# Proves that check-migrations.sh enforces F1.7-BR4 (forward-only migrations). Each case is a throwaway git repo
# in a temp folder: a base commit with two migrations, then one change on a branch.
#
# Usage: check-migrations-selftest.sh
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

dir=src/JobsFinder.Infrastructure/Persistence/Migrations
failures=0

git_in() { git -C "$1" -c user.name=selftest -c user.email=selftest@example.invalid -c commit.gpgsign=false -c core.hooksPath=/dev/null -c core.autocrlf=false "${@:2}"; }

write() { mkdir -p "$(dirname "$1")"; printf '%s\n' "$2" >"$1"; }

# Creates a repo whose base commit (tagged "base") has two migrations and a snapshot, and prints its path.
new_repo() {
  local repo="$work/$1"
  git init -q "$repo"
  write "$repo/$dir/20260101000000_First.cs" "// First"
  write "$repo/$dir/20260101000000_First.Designer.cs" "// First designer"
  write "$repo/$dir/20260201000000_Second.cs" "// Second"
  write "$repo/$dir/20260201000000_Second.Designer.cs" "// Second designer"
  write "$repo/$dir/AppDbContextModelSnapshot.cs" "// snapshot v2"
  git_in "$repo" add -A
  git_in "$repo" commit -q -m base
  git_in "$repo" tag base
  printf '%s\n' "$repo"
}

commit_all() { git_in "$1" add -A; git_in "$1" commit -q -m change; }

expect() {
  local name=$1 repo=$2 want=$3 code
  set +e
  GITHUB_OUTPUT='' "$here/check-migrations.sh" "$repo" base HEAD >"$repo.log" 2>&1
  code=$?
  set -e
  if { [ "$want" = pass ] && [ "$code" -eq 0 ]; } || { [ "$want" = fail ] && [ "$code" -eq 1 ]; }; then
    echo "PASS $name"
  else
    echo "FAIL $name: wanted $want, check exited $code"
    sed 's/^/    /' "$repo.log"
    failures=$((failures + 1))
  fi
}

repo=$(new_repo edited)
write "$repo/$dir/20260101000000_First.cs" "// First, edited after it shipped"
commit_all "$repo"
expect F1_7_BR4_EditedExistingMigration_Fails "$repo" fail

repo=$(new_repo deleted)
rm "$repo/$dir/20260201000000_Second.cs" "$repo/$dir/20260201000000_Second.Designer.cs"
commit_all "$repo"
expect F1_7_BR4_DeletedMigration_Fails "$repo" fail

repo=$(new_repo renamed)
git_in "$repo" mv "$dir/20260201000000_Second.cs" "$dir/20260201000000_SecondRenamed.cs"
git_in "$repo" commit -q -m rename
expect F1_7_BR4_RenamedMigration_Fails "$repo" fail

repo=$(new_repo older)
write "$repo/$dir/20250601000000_Older.cs" "// Older"
write "$repo/$dir/20250601000000_Older.Designer.cs" "// Older designer"
write "$repo/$dir/AppDbContextModelSnapshot.cs" "// snapshot v3"
commit_all "$repo"
expect F1_7_BR4_NewMigrationOlderThanBase_Fails "$repo" fail

repo=$(new_repo later)
write "$repo/$dir/20260301000000_Third.cs" "// Third"
write "$repo/$dir/20260301000000_Third.Designer.cs" "// Third designer"
write "$repo/$dir/AppDbContextModelSnapshot.cs" "// snapshot v3"
commit_all "$repo"
expect F1_7_BR4_NewLaterMigrationWithSnapshotChange_Passes "$repo" pass

repo=$(new_repo unrelated)
write "$repo/src/Other.cs" "// not a migration"
commit_all "$repo"
expect F1_7_BR4_NoMigrationChange_Passes "$repo" pass

if [ "$failures" -ne 0 ]; then
  echo "$failures migration self-test case(s) failed"
  exit 1
fi
echo "All migration self-test cases passed"
