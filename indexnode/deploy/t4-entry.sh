#!/bin/sh
# 0.13.158: entry of the T4 processing nodes (container apps ddindex-t4-N; image ghcr.io/lancec-codebox/indexnode-gpu as the base): mkt4.py's boot, with the
# build pulled at start instead of baked in. Upgrade = Drain then Run (the fleet sets INDEXNODE_VERSION and INDEXNODE_BREAKER_JSON in the app's template).
# The app's environment (as mkt4.py sets it): INDEXNODE_SAS_URL (secret sas), INDEXNODE_MEDIA_TABLE_SAS_URL (secret mediatable), HOME=/tmp/home,
#   NVIDIA_VISIBLE_DEVICES=all, NVIDIA_DRIVER_CAPABILITIES=compute,utility,video, INDEXNODE_DEVICE=cuda; workload profile gpu-t4.
# Set by the fleet: INDEXNODE_VERSION (latest | x.y.z), INDEXNODE_BREAKER_JSON (the StorageBreaker object of config.json; the fleet setting t4Breaker).
# Node name: INDEXNODE_NODE_NAME, else t4-N from the app name ddindex-t4-N. Releases are public: no credential.
set -u
BASE="${INDEXNODE_RELEASE_BASE:-https://github.com/lancec-codebox/appbox/releases/download}"
REPO_API="https://api.github.com/repos/lancec-codebox/appbox/releases?per_page=50"
V="${INDEXNODE_VERSION:-latest}"; V="${V#v}"
APP="${CONTAINER_APP_NAME:-$(hostname)}"
NAME="${INDEXNODE_NODE_NAME:-$(echo "$APP" | sed -n 's/^ddindex-\(t4-[0-9][0-9]*\).*/\1/p')}"; NAME="${NAME:-$APP}"
fail() { echo "$1"; sleep 600; exit 1; }
mkdir -p /tmp/home/ix /tmp/home/cfg /tmp/home/work
cd /tmp/home
if [ "$V" = "latest" ]; then   # the highest indexnode-vX.Y.Z release (the repo's own "latest" is Medusa's)
  for i in 1 2 3 4 5; do
    V=$(curl -fsSL -H 'User-Agent: indexnode-t4' "$REPO_API" | grep -o '"tag_name": *"indexnode-v[0-9][0-9.]*"' | sed 's/.*indexnode-v//; s/"//' | sort -t. -k1,1n -k2,2n -k3,3n | tail -1) && [ -n "$V" ] && break
    V=latest; sleep 20
  done
  [ "$V" != "latest" ] || fail "t4 boot: no release found"
fi
ASSET="indexnode-$V-linux-x64-gpu"; EXE=/tmp/home/ix/indexnode
WANT=$(curl -fsSL --retry 5 --retry-delay 10 "$BASE/indexnode-v$V/$ASSET.sha256" | cut -d' ' -f1 | tr 'A-F' 'a-f')
[ -n "$WANT" ] || fail "t4 boot: sha256 mismatch"
HAVE=$( [ -f "$EXE" ] && sha256sum "$EXE" | cut -d' ' -f1 )
if [ "$HAVE" != "$WANT" ]; then
  curl -fsSL --retry 5 --retry-delay 10 -o "$EXE" "$BASE/indexnode-v$V/$ASSET" || fail "t4 boot: sha256 mismatch"
  [ "$(sha256sum "$EXE" | cut -d' ' -f1)" = "$WANT" ] || fail "t4 boot: sha256 mismatch"
fi
chmod 755 "$EXE"
nvidia-smi -L || true
echo "t4 boot: $V as $NAME"
export TMPDIR=/tmp/home/work INDEXNODE_CONFIG_DIR=/tmp/home/cfg INDEXNODE_REGION=westus2
printf '{"StorageBreaker": %s}\n' "${INDEXNODE_BREAKER_JSON:-{\}}" > /tmp/home/cfg/config.json
"$EXE" config set storage.step.group 500
exec "$EXE" run --stages process,actors --set stage.check=stop --set stage.search-index=stop --set stage.actors-index=stop --set stage.classify=stop --device cuda --lanes 2 --threads 8 --node-name "$NAME"
