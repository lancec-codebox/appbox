#!/usr/bin/env bash
# Publish the Android host APK, plugin, page and host.json to ONE repo's releases (the same steps for the old and the new repo).
# Usage: indexnode-android-release.sh <owner/repo> <host version> <plugin version> <ui version>   (artifacts in ./out)
# Env: GH_TOKEN (can write <owner/repo>). host.json names THAT repo's APK URL: an old install reads the old repo's file (old prefix), a new one the new repo's.
set -euo pipefail
export GH_REPO=$1; HOST=$2; PLUGIN=$3; UI=$4
TAG="indexnode-android-v$HOST"
if gh release view "$TAG" >/dev/null 2>&1; then echo "$TAG exists in $GH_REPO: no host release"; else
  gh release create "$TAG" out/indexnode-android.apk --latest=false --title "$TAG" --notes "IndexNode for Android host $HOST (bundled plugin $PLUGIN)"
fi
TAG="indexnode-android-plugin"
if gh release view "$TAG" >/dev/null 2>&1; then
  CUR="$(gh release download "$TAG" --pattern manifest.json -O - 2>/dev/null | sed -nE 's/.*"version":"([^"]+)".*/\1/p')" || CUR=""
  if [ "$CUR" = "$PLUGIN" ]; then echo "plugin $PLUGIN is already on $TAG"; else
    gh release upload "$TAG" out/IndexNode.Plugin.dll out/manifest.json --clobber
  fi
else
  gh release create "$TAG" out/IndexNode.Plugin.dll out/manifest.json --latest=false --title "IndexNode Android plugin (rolling)" --notes "The newest plugin DLL and its manifest. The app checks manifest.json before each run."
fi
CUR="$(gh release download "$TAG" --pattern ui.json -O - 2>/dev/null | sed -nE 's/.*"version":"([^"]+)".*/\1/p')" || CUR=""
# the page first, then the manifest that names it
if [ "$CUR" = "$UI" ]; then echo "page $UI is already on $TAG"; else gh release upload "$TAG" out/ui.html --clobber; gh release upload "$TAG" out/ui.json --clobber; fi
# host.json: the hash must be the PUBLISHED apk's (an earlier run of the same version may have made that release)
HOSTTAG="indexnode-android-v$HOST"
D="$(mktemp -d)"
gh release download "$HOSTTAG" --pattern indexnode-android.apk -O "$D/published.apk"
SHA="$(sha256sum "$D/published.apk" | cut -d' ' -f1)"; BYTES="$(stat -c %s "$D/published.apk")"
printf '{"version":"%s","apk":"https://github.com/%s/releases/download/%s/indexnode-android.apk","sha256":"%s","bytes":%s}\n' "$HOST" "$GH_REPO" "$HOSTTAG" "$SHA" "$BYTES" > "$D/host.json"
cat "$D/host.json"
CUR="$(gh release download "$TAG" --pattern host.json -O - 2>/dev/null || true)"
if [ "$CUR" = "$(cat "$D/host.json")" ]; then echo "host.json is current"; else gh release upload "$TAG" "$D/host.json" --clobber; fi
