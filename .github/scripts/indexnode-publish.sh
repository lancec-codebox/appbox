#!/usr/bin/env bash
# Publish the versioned IndexNode release and update indexnode-latest in ONE repo.
# Usage: indexnode-publish.sh <owner/repo> <dist dir>
# Env: GH_TOKEN (can write <owner/repo>), VERSION, TAG, GITHUB_SHA, GITHUB_REPOSITORY, RUNNER_TEMP.
set -euo pipefail
R=$1; DIST=$2
# the notes go only into the release body: a private temp file, never inside $DIST (everything in $DIST is uploaded as an asset)
NOTESFILE=$(mktemp); trap 'rm -f "$NOTESFILE"' EXIT
awk -v h="## $VERSION" '$0 == h {on=1; next} /^## / {on=0} on' RELEASE-NOTES.md > "$NOTESFILE"
if grep -q '[^[:space:]]' "$NOTESFILE"; then NOTES=(--notes-file "$NOTESFILE"); else NOTES=(--generate-notes); fi
if [ "$R" = "$GITHUB_REPOSITORY" ]; then TARGET="$GITHUB_SHA"; else TARGET="$(gh api "repos/$R" --jq .default_branch)"; fi
if gh release view "$TAG" -R "$R" >/dev/null 2>&1; then
  echo "$TAG already exists in $R: assets only"; gh release upload "$TAG" -R "$R" --clobber "$DIST"/*
elif ! gh release create "$TAG" "$DIST"/* -R "$R" --target "$TARGET" --title "IndexNode $VERSION" "${NOTES[@]}" --latest=false; then
  if gh release view "$TAG" -R "$R" >/dev/null 2>&1; then echo "$TAG was created meanwhile: nothing to do"; else exit 1; fi
fi
PUBLISH_REPO="$R" bash "$(dirname "$0")/indexnode-latest.sh" "$DIST" "$VERSION" "$GITHUB_SHA"
