#!/usr/bin/env bash
# F1.7-BR4: migrations are forward-only. Compared with the merge base of <base> and <head>, this fails when
#   - a migration that already exists on the base is modified, deleted or renamed (shipped migrations are immutable;
#     AppDbContextModelSnapshot.cs is the one file that is meant to change), or
#   - a newly added migration's id is not later than the newest migration on the base (an existing database would
#     never apply a migration that sorts before the ones it already has).
#
# Usage: check-migrations.sh <repo-dir> <base-ref> [head-ref]   (head-ref defaults to HEAD)
# When GITHUB_OUTPUT is set, writes base_latest=<id> and added=<count> to it.
set -euo pipefail

if [ "$#" -lt 2 ] || [ "$#" -gt 3 ]; then
  echo "usage: check-migrations.sh <repo-dir> <base-ref> [head-ref]" >&2
  exit 2
fi

repo=$1
base=$2
head=${3:-HEAD}
dir=src/JobsFinder.Infrastructure/Persistence/Migrations
snapshot=AppDbContextModelSnapshot.cs

merge_base=$(git -C "$repo" merge-base "$base" "$head")
problems=0

# Existing migrations that were touched. -M reports renames as R, so they are caught as well.
changed=$(git -C "$repo" diff -M --name-status --diff-filter=DMR "$merge_base" "$head" -- "$dir" ":(exclude)$dir/$snapshot")
if [ -n "$changed" ]; then
  echo "Shipped migrations must not be edited, deleted or renamed; add a new migration instead:"
  printf '%s\n' "$changed" | sed 's/^/  /'
  problems=$((problems + 1))
fi

# Migration ids are the 14-digit timestamp prefix of the file name.
ids() { { grep -oE '/[0-9]{14}_' || true; } | tr -d '/_' | sort -u; }

base_latest=$(git -C "$repo" ls-tree -r --name-only "$merge_base" -- "$dir" | ids | tail -n 1)
added=$(git -C "$repo" diff --name-only --diff-filter=A "$merge_base" "$head" -- "$dir" | ids)
added_count=$(printf '%s' "$added" | grep -c . || true)

for id in $added; do
  if [ -n "$base_latest" ] && [ "$id" -le "$base_latest" ]; then
    echo "New migration $id is not later than the newest migration on the base ($base_latest); regenerate it."
    problems=$((problems + 1))
  fi
done

if [ -n "${GITHUB_OUTPUT:-}" ]; then
  {
    echo "base_latest=$base_latest"
    echo "added=$added_count"
  } >>"$GITHUB_OUTPUT"
fi

if [ "$problems" -ne 0 ]; then
  exit 1
fi
echo "Migrations are forward-only: $added_count new, none of the shipped ones changed (newest on base: ${base_latest:-none})."
