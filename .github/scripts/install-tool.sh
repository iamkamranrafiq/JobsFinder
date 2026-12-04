#!/usr/bin/env bash
# Downloads a release tarball, refuses it unless its SHA-256 matches the pinned value, and puts one binary in a folder.
#
# Usage: install-tool.sh <url> <sha256> <binary-name> <dest-dir>
set -euo pipefail

if [ "$#" -ne 4 ]; then
  echo "usage: install-tool.sh <url> <sha256> <binary-name> <dest-dir>" >&2
  exit 2
fi

url=$1
expected=$2
name=$3
dest=$4

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

curl --fail --silent --show-error --location --proto '=https' --tlsv1.2 --output "$work/tool.tar.gz" "$url"
echo "$expected  $work/tool.tar.gz" | sha256sum --check --strict --quiet

mkdir -p "$dest"
tar -xzf "$work/tool.tar.gz" -C "$work" "$name"
install -m 0755 "$work/$name" "$dest/$name"
echo "Installed $name from $url (sha256 verified)"
