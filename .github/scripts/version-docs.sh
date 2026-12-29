#!/usr/bin/env bash
# Adds a docs version for each release after 2026-3.0.0-beta, using the docs at its tag. The newest one is
# the site's default. Versions already in docs/versioned_docs are kept as they are.
#
# This runs on every docs build because main only takes pull requests, so a release can't commit its version.
#
# Usage: version-docs.sh [version]
#   version: the release being built. It has no tag yet, so it gets the docs in the working tree.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../../docs"

# Adds the version if it is missing, and puts it first in versions.json.
add_version() {
  if [[ ! -d versioned_docs/version-$1 ]]; then
    npm run --silent docusaurus docs:version "$1"
  fi
  node -e '
    const fs = require("fs");
    const version = process.argv[1];
    const others = JSON.parse(fs.readFileSync("versions.json", "utf8")).filter((v) => v !== version);
    fs.writeFileSync("versions.json", JSON.stringify([version, ...others], null, 2) + "\n");
  ' "$1"
}

# docs:version copies docs/ and sidebars.ts, so swap in the ones from each tag.
current=$(mktemp -d)
cp -r docs sidebars.ts "$current"
restore() { rm -rf docs sidebars.ts && cp -r "$current/docs" "$current/sidebars.ts" .; }
trap 'restore; rm -rf "$current"' EXIT

# --merged leaves out releases from other branches, such as release/2026.
tags=$(git tag --list '20*' --merged HEAD --no-merged 2026-3.0.0-beta --sort=creatordate)
for tag in $tags; do
  rm -rf docs sidebars.ts
  git archive "$tag" docs sidebars.ts | tar -x
  add_version "$tag"
done
restore

if [[ -n ${1:-} ]]; then
  add_version "$1"
fi
