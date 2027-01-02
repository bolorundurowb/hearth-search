#!/usr/bin/env bash
set -euo pipefail

source_dir=docs/wiki
test -s "$source_dir/Home.md" || { echo "Missing wiki Home.md" >&2; exit 1; }
wiki=$(mktemp -d)
trap 'rm -rf -- "$wiki"' EXIT
git clone --depth 1 "${1:?Supply the wiki Git URL}" "$wiki"

# Copy managed pages. Preserve other wiki pages and attachments.
cp "$source_dir"/*.md "$wiki/"
git -C "$wiki" add -- '*.md'
if git -C "$wiki" diff --cached --quiet; then
  echo "Wiki is up to date."
  exit 0
fi

revision=$(git rev-parse --short HEAD)
git -C "$wiki" -c user.name='github-actions[bot]' \
  -c user.email='41898282+github-actions[bot]@users.noreply.github.com' \
  commit -m "Sync wiki from $revision"
git -C "$wiki" push origin HEAD
