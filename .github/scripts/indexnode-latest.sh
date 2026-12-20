#!/usr/bin/env bash
# Update the fixed release "indexnode-latest" (static download URLs, no API listing for consumers).
# Usage: indexnode-latest.sh <dist dir with versioned assets> <version> <commit sha>
# Env: GH_TOKEN (must be able to write the target repo), GITHUB_REPOSITORY; PUBLISH_REPO = repo that gets the release (default GITHUB_REPOSITORY);
# LATEST_TAG overrides the tag (scratch tests only). In a repo other than GITHUB_REPOSITORY the commit does not exist, so the tag is made on that repo's default branch.
set -euo pipefail
DIST=$1; VERSION=$2; SHA=$3
LTAG=${LATEST_TAG:-indexnode-latest}
REPO=${PUBLISH_REPO:-${GITHUB_REPOSITORY:?}}
STAGE=$(mktemp -d)
# stable copies: indexnode-<ver>-<rest> -> indexnode-<rest>
assets=()
for f in "$DIST"/indexnode-"$VERSION"-*; do
  b=$(basename "$f"); case "$b" in *.sha256) continue;; esac
  s="indexnode-${b#indexnode-$VERSION-}"
  cp "$f" "$STAGE/$s"
  (cd "$STAGE" && sha256sum "$s" > "$s.sha256")
  assets+=("$s")
done
[ ${#assets[@]} -gt 0 ] || { echo "no assets for $VERSION in $DIST"; exit 1; }
# latest.json, uploaded last: it is the marker that the copy is complete
{
  printf '{"version":"%s","tag":"indexnode-v%s","assets":{' "$VERSION" "$VERSION"
  sep=; for s in "${assets[@]}"; do printf '%s"%s":"%s"' "$sep" "$s" "$(cut -d' ' -f1 "$STAGE/$s.sha256")"; sep=,; done
  printf '}}\n'
} > "$STAGE/latest.json"
# same repo: move the tag to this release's commit (force), creating it the first time. Another repo: the release owns its tag (created on the default branch).
VERIFY=(); TARGET=()
if [ "$REPO" = "${GITHUB_REPOSITORY:-}" ]; then
  if gh api "repos/$REPO/git/ref/tags/$LTAG" >/dev/null 2>&1; then
    gh api -X PATCH "repos/$REPO/git/refs/tags/$LTAG" -f sha="$SHA" -F force=true >/dev/null
  else
    gh api -X POST "repos/$REPO/git/refs" -f ref="refs/tags/$LTAG" -f sha="$SHA" >/dev/null
  fi
  VERIFY=(--verify-tag)
else
  TARGET=(--target "$(gh api "repos/$REPO" --jq .default_branch)")
fi
if gh release view "$LTAG" -R "$REPO" >/dev/null 2>&1; then
  gh release edit "$LTAG" -R "$REPO" --title "IndexNode latest" --prerelease=false --draft=false --latest=false \
    --notes "Always the newest IndexNode: indexnode-v$VERSION. latest.json lists version and sha256 of each asset."
else
  gh release create "$LTAG" -R "$REPO" "${VERIFY[@]}" "${TARGET[@]}" --title "IndexNode latest" --latest=false \
    --notes "Always the newest IndexNode: indexnode-v$VERSION. latest.json lists version and sha256 of each asset."
fi
files=(); for s in "${assets[@]}"; do files+=("$STAGE/$s" "$STAGE/$s.sha256"); done
gh release upload "$LTAG" -R "$REPO" --clobber "${files[@]}"
gh release upload "$LTAG" -R "$REPO" --clobber "$STAGE/latest.json"
cat "$STAGE/latest.json"
