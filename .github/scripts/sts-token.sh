#!/usr/bin/env bash
# Prints a one-hour token for <owner/repo> from the azdevex STS broker (rule indexnode-release), using this job's OIDC token.
# Needs 'permissions: id-token: write'. On refusal: exits 1 with the broker's reason; there is no fallback.
set -euo pipefail
TARGET=$1; BROKER=${BROKER:-https://sts.ref12cf.workers.dev}
OIDC=$(curl -sf -H "Authorization: bearer $ACTIONS_ID_TOKEN_REQUEST_TOKEN" "$ACTIONS_ID_TOKEN_REQUEST_URL&audience=$BROKER" | jq -r .value)
[ -n "$OIDC" ] && [ "$OIDC" != null ] || { echo "::error::no OIDC token (is 'id-token: write' set?)" >&2; exit 1; }
echo "::add-mask::$OIDC" >&2
RESP=$(mktemp)
CODE=$(curl -s -o "$RESP" -w '%{http_code}' -H "Authorization: Bearer $OIDC" -d "{\"target\":\"$TARGET\",\"rule\":\"indexnode-release\"}" "$BROKER/token")
if [ "$CODE" != 200 ]; then
  echo "::error title=STS broker refused ($CODE) for $TARGET::$(jq -r '.reason // .error // "no reason given"' "$RESP" 2>/dev/null || echo "unreadable response")" >&2
  exit 1
fi
jq -r .token "$RESP"; rm -f "$RESP"
