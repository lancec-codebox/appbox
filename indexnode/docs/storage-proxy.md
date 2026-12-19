# IndexNode storage proxy (`indexnode storage-proxy`)

A local HTTP server on `127.0.0.1:<port>` that forwards to Azure Blob and Azure Table, keeps a ledger of the traffic, and enforces
per-job budgets (step 1 of `designs/serverless-processing-flow.md`, section 5). The node talks to it over plain `http://127.0.0.1:<port>/blob`
and `/table` addresses with **no SAS**; only the proxy holds the SAS.

## Routing

| Request | Forwarded to |
|---|---|
| `/blob/<path>?<query>` | `<container URL>/<path>?<query>&<blob SAS query>` |
| `/table/<rest>?<query>` | `<table account origin>/<rest>?<query>&<table SAS query>` (`$batch` bodies: the operation URLs are pointed at the account and get the SAS) |
| `POST /_proxy/mark` | stage timing marker (below) |
| `GET /_proxy/ledger` | the current cumulative snapshot (JSON), for diagnostics |

Method, headers (except `Host`, hop-by-hop headers, `X-Stage`, `X-Upload`) and body are forwarded; bodies stream both ways. Status codes and response
headers (ETag, `x-ms-*`) come back unchanged. The SAS and any URL containing it are never logged.

## Config (the proxy's own environment)

| Variable | Meaning | Default |
|---|---|---|
| `INDEXNODE_PROXY_BLOB_SAS` | container SAS URL (required) | |
| `INDEXNODE_PROXY_TABLE_SAS` | table SAS URL | none (no `/table` route) |
| `INDEXNODE_PROXY_LEDGER` | append blob name under the container, e.g. `index/jobs/rounds/<round>/ledger/<node>.jsonl` | none (ledger in memory only) |
| `INDEXNODE_PROXY_NODE`, `INDEXNODE_PROXY_ROUND` | written into every ledger line | empty |
| `INDEXNODE_PROXY_EGRESS_LIMIT` | bytes of response data from Azure per job | 300000000 |
| `INDEXNODE_PROXY_READ_DENY` | classes whose GETs are refused (403) | `video,frames,samples,search` |
| `INDEXNODE_PROXY_RPM` / `INDEXNODE_PROXY_BURST` | token bucket refill per minute / capacity | 1000 / 3000 |
| `INDEXNODE_PROXY_UNATTRIBUTED` | `reject` = 400 for a request without `X-Stage` (default: flag) | flag |
| `INDEXNODE_PROXY_PORT` or `--port N` | listen port (0 = any free port) | 0 |

On start the proxy prints `INDEXNODE_PROXY_URL=http://127.0.0.1:<port>` on stdout. `--stdin-watch` makes it exit (after the final ledger line) when its stdin closes.
SIGTERM / Ctrl-C also write the final snapshot.

## Traffic classes (by blob path)

`video` `index/videos/*/video.*` · `frames` `index/videos/*/frames.zip` · `samples` `index/videos/*/sample/*` · `search` `index/search/*` ·
`actors` `index/actors/*`, `index/people/*` · `videos-small` anything else under `index/videos/*` · `jobs` `index/jobs/*` · `table` · `other`.

## Attribution

Requests carry `X-Stage` (pipeline stage) and `X-Upload` (upload id). The node's store and table clients set them from the step scope the storage
breaker already tracks (`StoreMeter.BeginStep`). A request without `X-Stage` is counted under `unattributed` and logged once (stderr) per distinct (verb, class, path
without query), at most 200 lines per job. `POST /_proxy/mark` with `{"stage","lane","upload","event":"start"|"end"}` records stage timings.

## Budgets

* **Egress**: a GET whose response (Content-Length) would pass the remaining budget is answered `507 {"error":"egress budget","class","path"}` and logged; refusals are counted. Ingress is never limited.
* **Read deny**: GETs of the listed classes are answered `403 {"error":"read denied","class","path"}`. Writes are not affected.
* **Requests**: a token bucket. A dry bucket **delays** the request until a token is free (no error). Every forwarded request costs a token, including ones Azure answers 412/429. Delays are counted.

## Ledger

One JSON line per snapshot, appended every 5 minutes and at shutdown (`final: true`) to the append blob (created if missing; if the blob is not an append blob the
proxy logs once and keeps counting in memory). Cumulative:

```json
{"at":"2026-12-19T21:00:00.0000000+00:00","node":"n1","round":"r1","final":false,
 "bytesOut":0,"bytesIn":0,
 "requests":{"total":0,"byVerb":{"GET":0},"byClass":{"jobs":0}},
 "byStage":{"<stage>":{"bytesOut":0,"bytesIn":0,"requests":0}},
 "byUpload":{"<uploadId>":{"bytesOut":0,"bytesIn":0,"requests":0}},
 "unattributed":{"requests":0,"bytesOut":0,"bytesIn":0},
 "budget":{"egressLimit":300000000,"egressUsed":0,"egressRefusals":0,"tokenDelays":0},
 "stages":[{"stage":"describe","lane":"1","upload":"U2","startedAt":"...","endedAt":"..."}]}
```

`bytesOut` = response bytes from Azure to the node (egress); `bytesIn` = request bytes to Azure (ingress).

## Node side

A store base address that is loopback (`http://127.0.0.1:<port>/blob`) needs no SAS; the table address is `http://127.0.0.1:<port>/table` (table name `media`) or `/table/<name>`.
Under a loopback address the node's own per-node op breaker (per-minute window and failure count) is **off** and the log says so at start; the per-step budget stays.

## Launch

**One command** (`indexnode run` / `serve` with `INDEXNODE_STORE_PROXY=1`): the node starts the proxy as a child with the SAS from its own environment/config
(`INDEXNODE_SAS_URL`, `INDEXNODE_MEDIA_TABLE_SAS_URL`), then sets `INDEXNODE_SAS_URL=http://127.0.0.1:<port>/blob` and `INDEXNODE_MEDIA_TABLE_SAS_URL=http://127.0.0.1:<port>/table`
and removes the SAS variables from its environment (so tools it starts never see them). Set `INDEXNODE_PROXY_ROUND` (and optionally `INDEXNODE_PROXY_NODE`, other `INDEXNODE_PROXY_*`) first; with a round the ledger
defaults to `index/jobs/rounds/<round>/ledger/<node>.jsonl`. On exit the node closes the proxy's stdin and waits up to 15 s for the final ledger line.

**Two steps** (what a fleet workflow can do explicitly):

```bash
export INDEXNODE_PROXY_BLOB_SAS="$SAS" INDEXNODE_PROXY_TABLE_SAS="$TABLE_SAS" \
       INDEXNODE_PROXY_NODE=n1 INDEXNODE_PROXY_ROUND=r1 INDEXNODE_PROXY_LEDGER=index/jobs/rounds/r1/ledger/n1.jsonl
unset SAS TABLE_SAS
indexnode storage-proxy --port 18080 &           # 1. the proxy holds the SAS
env -u INDEXNODE_PROXY_BLOB_SAS -u INDEXNODE_PROXY_TABLE_SAS \
    INDEXNODE_SAS_URL=http://127.0.0.1:18080/blob INDEXNODE_MEDIA_TABLE_SAS_URL=http://127.0.0.1:18080/table \
    indexnode run ...                                # 2. the node never sees a SAS
kill -TERM %1                                      # final ledger line
```
