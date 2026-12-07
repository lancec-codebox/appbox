# dh-deghost

The shared un-ghost Worker. It is the only holder of the media container SAS (secret `SAS_URL`). Callers reach it **only over a service binding**; it has no route and no workers.dev URL.

```jsonc
"services": [{ "binding": "DEGHOST", "service": "dh-deghost", "entrypoint": "Deghost" }]
```

## Interface (RPC on the `Deghost` entrypoint)

| call | does | returns |
|---|---|---|
| `ready(blob)` | IndexNode's own code (wasm): touch with the **storage server's Date** (`RestStore.ReadyAsync` → `TouchForReadAsync`, conditional `x-ms-if-tags`, retried on 412), then make readable: ghost → Nexis hydrate (`NexisGhost`, conditional commit; a lost race re-reads), transitioning → its snapshot (base untouched). No bytes. | `{ ok, where: "base"\|"snapshot", snapshot, size, etag, ms }` or `{ ok:false, status, code, error, retryable }` |
| `read(blob, { offset, length })` | `ready`, then a plain JS `fetch` with `Range` and `If-Match` (snapshot reads need none). Bytes stream straight to the caller and never enter wasm. A 412/404/short answer means the blob moved under us: ready again (2 retries). | `Response` 206 (`content-range`, `etag`, `x-deghost-where`) or a JSON error |

Errors: 400 `BadName`, 403 `Prefix` (outside `PREFIXES`), 404 `NotFound`, 413 `RangeTooBig` / `WholeRead` (over `MAX_RANGE_BYTES`, a whole read of a bigger blob), 416 `BadRange`, **503 `Transitioning` (retryable, `retry-after: 3`)** for a blob that stays transitioning with no snapshot or pending, or whose touch keeps losing.

Vars: `PREFIXES` (`index/`), `MAX_RANGE_BYTES` (4 MiB), `READY_MEMO_SECONDS` (60: a base-blob ready is reused that long; concurrent readies of one blob in an isolate share one call).
Secrets: `SAS_URL`, `ADMIN_KEY`. The HTTP handler (`/ready`, `/read`, `/stats`) answers 404 to anything without `x-admin-key` and is for tests only.

Every Azure fetch (wasm transport and the byte read) uses `cache: "no-store"`: Cloudflare caches subrequests ending in `.zip` (stale ETags and block lists; fix taken from the old `deghost` Worker).

## Build

`./build.sh` (NativeAOT-LLVM 10.0.0-rc.1 from dotnet-experimental, wasi-sdk relink to a WASI P1 core module, wasm-opt). The module is committed, so `wrangler dev/deploy` needs no .NET. 6.4 MB (2.3 MB gzip). Exports `dg_ready` only.
IndexNode change: `RestStore.ReadyAsync` + `ReadyBlob` (indexnode/IndexNode.Core/Storage/RestStore.cs) and 3 tests in `GetFirstReadTests.cs`; plus the spike's four file splits so the files link without the engine.

## Tests

- `test/service.mjs` (Azurite; starts `wrangler dev` with the test caller `test/caller` bound to dh-deghost): **15/15 pass** (`test/azurite-results.json`): the spike's 8 cases through the binding, refusals, retryable transitioning, frames from a ghosted stored `frames.zip` (right JPEG bytes for 3 times incl. a pruned second), two concurrent frame reads of one ghost (one commit, both right), `/v1/frames` and `/v1/actors/shots` shapes, wasm memory flat (52.6 MB after a 3 MB ghost and after a 30 MB ghost + 20 more readies: it no longer grows with the blob; the 52 MB is the Azure SDK's working set at first use, not blob bytes).
- Azurite caveat: Azurite 3.38 refuses a container SAS on `?snapshot=` reads; the fixtures use an account SAS (`test/acct-sas.mjs`). Real Azure accepts the container SAS.
- `test/live.mjs`: the live run (below).

## Live (2026-12-07, local workerd → nexisdrivewus2/media with the owner's `deghost` SAS; `test/live-results.log`)

Frames (t=120 s, ghosted `frames.zip`): cold (ghost → hydrate → directory → manifest → chunk index → one JPEG) **808-1034 ms**; warm other frame of the same zip **48-91 ms**; five-frame `/v1/frames` answer warm **186-247 ms**; the check server for the same five-frame request **944-1894 ms**. Frame times and hit flags **equal the check server's in every case**. Each un-ghost commits the whole zip: 221 MB - 1.06 GB (e.g. 620,961,037 / 1,059,819,424 / 343,990,800 / 288,574,619 / 231,414,138 / 270,674,163 / 272,373,885 bytes). The touch wrote `ghostd_last_access` with the server's time.
Shots (5 people-index units, frames zip already hydrated or cold): ours **1.6-2.8 s** first, **93-105 ms** warm; check server 0.8-2.0 s. **Same 6 shot times, boxes within 0.02, same face counts** in all 5. Differences: `actor` (the check server names people-index actors; the units file has none) and the JPEGs are the stored 360 px frames, not re-encoded to 240 px (answers ~1.3-4x larger; the page scales them).
Re-ghost duration: not yet observed (Nexis had not re-ghosted any of them in this session). Read with `node test/live.mjs`-style tag reads later; ghosting was not changed.

## What the site proxies today and where it goes

| site route | check route | reads | direct? |
|---|---|---|---|
| `/api/frames?u&t&around` | `/v1/frames` | catalog/info.json (title), `frames.zip`: manifest, chunk index, JPEG ranges | **yes** (store reads only) |
| `/api/shots?u&unit` | `/v1/actors/shots` | `actors/units/<id>.bin`, `cast.zip`/`cast/faces.json`, frames | **yes**; actor name stays from the check server's people index (null directly) |
| `/api/actor/<id>` | `/v1/actors/{actor}` | the people/actor **index** (built and held in memory by the check server) + catalog | no: needs the loaded index; porting means publishing the index to R2/storage first |
| `/api/actors/search` (POST image) | `/v1/actors/search` | face detection + embedding (ONNX) of the uploaded image, then a vector search of the index | no: processing (models), the reason the check server stays |
Uploads whose frames are mp4 chunks (old) or have no `off/len` answer 501 directly and fall back to the check server.

## The old `deghost` Worker (webbox-deghost, 2026-11-18)

It takes the SAS from its caller and 302-redirects to the blob, which Medius uses for whole-video playback. dh-deghost refuses whole reads and never returns a SAS URL, so it can't replace that. **Keep `deghost` for Medius**; retire it only when Medius moves to a binding with ranged reads.
