# Spike: IndexNode's own ghost-read code inside a Cloudflare Worker (WebAssembly)

Branch `wasm-deghost-spike`, 2026-12-06. Prototype only: nothing deployed, no real storage account touched (Azurite only).

## Verdict

**Route 1 works: NativeAOT-LLVM → wasm32-wasip1 core module, driven by a small JS host.** IndexNode's own C# files (RestStore, NexisAccess, NexisGhost = Nexis's `HydrateBlobAsync`, and the Azure SDK `BlockBlobClient` it calls) run unchanged inside workerd (`wrangler dev`), with every storage request done by the Worker's `fetch`. All 8 Azurite scenarios pass in workerd and in plain Node. Route 2 (Mono browser-wasm) was not needed and not tried.

## How it works

- `wasm/DeghostWasm.csproj` links the IndexNode files (no copies) and builds with componentize-dotnet 0.8.0-preview00011 + NativeAOT-LLVM `10.0.0-rc.1.26306.1` (dotnet-experimental feed). That toolchain only emits a WASI P2 component (workerd can't load one), so `build.sh` takes its objects and `link.rsp` and relinks them with wasi-sdk-29 clang as `-target wasm32-wasip1 -mexec-model=reactor` (a core module, no `main`), then `wasm-opt -Oz`. This is the same trick as the 2026-11-17 spike.
- **Async without blocking, threads, JSPI or WasiEventLoop:** a "step per call" design.
  - `JsFetchHandler` (an `HttpMessageHandler`, used by RestStore's `HttpClient`) hands each request to the import `host.fetch_start` and returns a pending `TaskCompletionSource`.
  - `JsTransport` puts the Azure SDK on the same handler.
  - JS runs `fetch()` and calls the export `dg_fetch_done`. That completes the Task, and the C# continuation runs inline (no SynchronizationContext) until the next request or the end of the operation, which is reported back through `host.op_done`.
  - So JS drives the real C# state machines one HTTP response at a time. Two concurrent reads in one isolate interleave the same way.
- Imports the module really uses: `host.*` (3) plus `wasi_snapshot_preview1` clock_time_get / random_get / fd_write (logs) / environ. The leftover `wasi:http`/`wasi:io` imports from the toolchain's P2 runtime are stubbed to throw; none is ever called.
- One compile-time stub (`wasm/Substitutions.xml`, an ILC substitution): Azure.Core's `HttpClientTransport` static constructor builds a `SocketsHttpHandler`, which throws on WASI. Each client gets `JsTransport` explicitly, so the stub only removes the unused default.
- SDK retries are off (`MaxRetries = 0`) and `RetryDelay = 0`, because the module has no timers. RestStore's own 5xx/429 retries still happen, just without the back-off delay. See the risks.

### Files

| | |
|---|---|
| `src/worker.mjs` | the Worker: `GET /read/<blob path>`, `Range: bytes=a-b` (206) or the whole blob (200). Headers `x-deghost-ms`, `x-deghost-snapshot`. SAS from the secret `SAS_URL`; locally (`.dev.vars` `ALLOW_SAS_HEADER=1`) from the header `x-sas-url`. |
| `src/deghost.mjs` | the JS host: imports, the fetch loop, `read()` |
| `src/deghost.wasm` | the built module (committed, so `wrangler dev` runs without the .NET toolchain) |
| `wasm/DeghostWasm.csproj`, `Host.cs`, `JsTransport.cs`, `Substitutions.xml` | the C# side (exports `dg_read`, `dg_fetch_done`, `dg_alloc`, `dg_free`) |
| `build.sh` | build + relink + wasm-opt (needs .NET SDK 10.0.404; wasi-sdk-29 is fetched by the toolchain into ~/.wasi-sdk) |
| `test/fixtures.mjs`, `check.mjs`, `bench.mjs`, `node-run.mjs` | Azurite fixtures, the scenarios (`TARGET=node` or `TARGET=http://127.0.0.1:8787`), timings |

### IndexNode .cs files compiled in (linked from `indexnode/IndexNode.Core/`)

`Storage/RestStore.cs`, `Storage/NexisAccess.cs`, `Storage/NexisGhost.cs`, `Storage/IStore.cs`, `Storage/StoreMeter.cs`, `Storage/StorageLimitsControl.cs`, `Engine/OpCounter.cs`, `Engine/Traffic.cs`, `Engine/PermanentFailure.cs`, `Redact.cs`, `ProtocolApiVersion.cs`, `Stages/VideoAggregate.Name.cs`, plus the package Azure.Storage.Blobs 12.24.0 (as in IndexNode.Core).

### What changed in IndexNode (small refactor, no behaviour change)

So the ghost path compiles without the engine, four definitions moved to their own files:
- `PermanentFailure` out of NodeEngine.cs.
- `StorageLimitsControl` out of Protocol.cs.
- `Protocol.ApiVersion` into `ProtocolApiVersion.cs` (the class was already partial).
- `VideoAggregate.IsAggregate` into `VideoAggregate.Name.cs` (the class is now partial).

One seam was added: `RestStore.SdkOptions` (the `BlobClientOptions` that `RestGhostBlob`'s `BlockBlobClient` is built with; null = as before).

Tests (Linux only; Windows was not available here):
- `dotnet test IndexNode.Tests`: 1323 passed, 10 skipped, 1 failed. The failure is `ProcessZipStoreTests.Process_job_steps_sscd_redoes_sscd_on_a_store_that_has_only_stage_zips`, which says "ffmpeg and ffprobe are required for this test": the runner has no ffmpeg. It is unrelated to this change.
- The ghost tests on their own (GhostRead, GhostSnapshot, GhostRandomTransition, GhostTransition, HydrateBlob, NexisGhost): 30 passed, 1 skipped by its own attribute, 0 failed.

## Numbers (this runner, x64, Node 24 = V8 / workerd from wrangler 4.171)

| | |
|---|---|
| deghost.wasm | 6,468,345 B raw (9.37 MB before wasm-opt), **2,323,308 B gzip** |
| Worker bundle (`wrangler deploy --dry-run`) | 6323.8 KiB, gzip 2307.3 KiB |
| hello-world C# for comparison | 1.9 MB |
| cold start | compile 9 ms + instantiate 3 ms (Node); `x-deghost-init-ms` 3 ms in workerd |
| first read in an isolate (3 MB blob, whole) | 65 ms CPU inside wasm (one-time runtime and type init), 126 ms wall |
| later reads, CPU inside wasm | active 3 MB whole: 4.3 ms; 200 KB range: 4.0 ms; ghost hydrate + 3 MB read: 12 ms; transitioning (snapshot) 3 MB: 6.5 ms |
| workerd per read (`x-deghost-ms`, wall incl. Azurite) | 12-17 ms for a warm 3 MB read |
| wasm linear memory | 3 MB after instantiate; about 54-56 MB after reads, flat (20 range reads of 1 MiB did not grow it) |

## Azurite results (all pass, in workerd and in Node)

1. active blob, whole read: right bytes, `ghostd_last_access` moved forward, still active
2. active blob, Range 1000-200999: right 200,000 bytes
3. ghost (0 committed, uncommitted blocks with `ghostd_block_prefix`, plus one block of another prefix): hydrated by Nexis's `HydrateBlobAsync` (only the prefix blocks committed, size checked); right bytes; then active and no uncommitted blocks left
4. ghost, Range read at the end: hydrates too, right bytes
5. transitioning (empty, content in the snapshot named by `ghostd_snapshot`): read from the snapshot, right bytes; base blob untouched (still 0 bytes, transitioning)
6. race: two reads of one ghost at once in one isolate. Azurite's log shows two Put Block Lists, one 201 and one **412** (the ETag condition). The loser re-read and both returned the right bytes; the blob ended active.
7. untagged blob: read as is
8. missing blob: 404

Azurite caveat: Azurite 3.38 answers 403 to a **container** SAS (sr=c) on a `?snapshot=` read (real Azure allows it). The fixtures therefore use an account SAS with the same permissions (`test/acct-sas.mjs`).

## Risks for a real Worker

- **Memory (main risk).**
  - Whole-blob reads buffer the body several times: the fetch arrayBuffer, the copy into wasm, a `byte[]` in RestStore, the copy out.
  - The .NET GC heap does not shrink linear memory. Here it stayed about 55 MB for 3 MB blobs.
  - A whole read of a 50-500 MB video.mp4 would exceed the 128 MB isolate limit.
  - So a real Worker must only do Range reads of bounded size (e.g. ≤ 4-8 MiB), or better: let the wasm only do touch + EnsureReadable and return where to read (base blob or snapshot), then stream the bytes with a plain JS `fetch` that never enters wasm. The exports for that already exist in effect (`ReadSnapshots`); this is a small change.
- **Size:** 6.3 MB raw / 2.3 MB gzip, well inside the current 64 MiB Worker limit (re-checked on developers.cloudflare.com/workers/platform/limits: 128 MB memory, 64 MiB size, 1 s startup; the old 10 MB compressed limit no longer applies). Startup is about 12 ms.
- **CPU:** the first read in an isolate costs about 65 ms CPU of one-time init. That fits Paid (5 min/request) but not Free (10 ms). Later reads cost 4-12 ms.
- **Async/concurrency:**
  - The design is single-threaded and reentrancy-safe only because JS always completes a fetch on a later microtask, never inside an import.
  - Requests that share one isolate interleave correctly (the race test shows it).
  - There are no timers: `Task.Delay` in RestStore's retry back-off and "pending" waits returns at once (`RetryDelay = 0`), so a long pending/transitioning state fails fast (503/409) instead of waiting about 2 minutes. That is acceptable for a request path but is a difference to note.
  - `KeepTouched` (a background timer) is not usable; a Worker read is short anyway.
- **Touch clock:**
  - The read path used here is `RestStore.PrepareReadAsync` → `NexisAccess.TouchAsync`, which writes `ghostd_last_access = Timestamp.Now` (the Worker's `Date.now()`, not the storage server's Date header).
  - RestStore's server-Date touch (`TouchForReadAsync`) is private and used only by `DownloadToFileWithPropsAsync` (file-based, not usable in a Worker).
  - If the server time matters, the next step is to expose a server-time touch on RestStore (small refactor) and call it instead.
- **Toolchain maturity:**
  - NativeAOT-LLVM is an experimental, preview-only feed (dotnet-experimental), and the P2→P1 relink is our own step.
  - An exception in an `[UnmanagedCallersOnly]` export is a fail-fast `unreachable`: the isolate dies, so `Host.cs` catches everything per operation.
  - Pin versions (they are pinned in the csproj).
- **The SDK at runtime:** Azure.Core/Blobs work trimmed under NativeAOT here, but only the calls this path makes were exercised (Get Properties/Tags, snapshot Get Properties, Get Block List, Put Block List with tags/metadata/If-Match). Any new SDK call should be tested in wasm.

## What deploying it would need (not done; the owner's decision)

- A container SAS with read + write + tag (`sp` with r, w, t) as the Worker secret `SAS_URL` (`wrangler secret put SAS_URL`).
- Remove `ALLOW_SAS_HEADER` (it is only in the untracked `.dev.vars`).
- Access in front of the route.
- The Range-only / stream-outside-wasm change above.
- Build: .NET SDK 10.0.404 + the dotnet-experimental feed, or just commit `src/deghost.wasm` as here.

## Reproduce (Linux)

```
cd workers/deghost-wasm && npm i && (cd test && npm i)
./build.sh                                   # optional: src/deghost.wasm is committed
npx azurite-blob --blobHost 127.0.0.1 --blobPort 10000 -l /tmp/az --loose &   # or any Azurite 3.x
echo ALLOW_SAS_HEADER=1 > .dev.vars
npx wrangler dev --port 8787 --ip 127.0.0.1 &
cd test && node check.mjs && TARGET=http://127.0.0.1:8787 node check.mjs && node bench.mjs
```
