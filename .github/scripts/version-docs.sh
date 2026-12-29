#!/usr/bin/env bash
# Adds a docs version for each release after 2026-3.0.0-beta, using the docs at its tag. The newest one is
# the site's default. Versions already in docs/versioned_docs are kept as they are.
#
# This runs on every docs build because main only takes pull requests, so a release can't commit its version.
#
# Usage: version-docs.sh [version commit]
#   version, commit: the release being built, which has no tag yet
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../../docs"

# docs:version copies docs/ and sidebars.ts, so add_version swaps them. Put the current ones back at the end.
current=$(mktemp -d)
cp -r docs sidebars.ts "$current"
trap 'rm -rf docs sidebars.ts && cp -r "$current/docs" "$current/sidebars.ts" . && rm -rf "$current"' EXIT

# Adds the version if it is missing, and puts it first in versions.json.
add_version() {
  local version=$1 commit=$2
  if [[ $version != 20* || $version == *-dev ]]; then return; fi
  if [[ ! -d versioned_docs/version-$version ]]; then
    rm -rf docs sidebars.ts
    git archive "$commit" docs sidebars.ts | tar -x
    npm run --silent docusaurus docs:version "$version"
  fi
  node -e '
    const fs = require("fs");
    const version = process.argv[1];
    const others = JSON.parse(fs.readFileSync("versions.json", "utf8")).filter((v) => v !== version);
    fs.writeFileSync("versions.json", JSON.stringify([version, ...others], null, 2) + "\n");
  ' "$version"
}

# --merged leaves out releases from other branches, such as 2026. The suffixes sort a beta before its release.
tags=$(git -c versionsort.suffix=-beta -c versionsort.suffix=-rc tag --list '20*' \
  --merged HEAD --no-merged 2026-3.0.0-beta --sort=version:refname)
for tag in $tags; do
  add_version "$tag" "$tag"
done

if [[ -n ${1:-} && -z $(git tag --list "$1") ]]; then
  add_version "$1" "$2"
fi
