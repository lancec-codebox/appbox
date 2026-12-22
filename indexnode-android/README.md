# IndexNode for Android

A phone node of the drama index. A small .NET 11 (CoreCLR, untrimmed) Android host with a WebView UI loads the node logic as a **plugin DLL**, which uses the same `IndexNode.Core` as the desktop node (same protocol, claim order, download stage, registry record). yt-dlp, ffmpeg and ffprobe run in Medusa on the same phone.

## Layout
- `Contract/` (netstandard2.1, `IndexNode.Contract`): `IHost`, `IPlugin`, `ITools`, `IToolWorkspace`. The only thing host and plugin share.
- `Loader/` (net10.0, plain): `UiManager` (0.1.8: the page's own updates), `ServiceCalls` (the page's calls to `indexnode serve`), hash-verified plugin loading in a collectible context, `PluginManager` (update, smoke test, last good, bundled fallback), `Bridge` (WebView message router), `HostPolicy` (run conditions, setup parsing, node id, redaction), `StoreGate` (the SAS is added here only).
- `Medusa/` (net10.0): `MedusaClient` + `MedusaV2Tools` (pairing, runs, workspaces, Range reads), `MedusaV1Tools` (plain-video fallback).
- `Plugin/` (net11.0): `NodePlugin`: the node loop on `IndexNode.Core`, using only `IHost` and `ITools`. One DLL: Core is embedded as a resource.
- `Host/` (net11.0-android): activity, WebView page (`Assets/web/index.html`), WorkManager worker, `AndroidHost`, settings. No node logic.
- `Tests/`: xunit (loader, bridge, policy, Medusa against a fake server, the plugin on a fake store). Linux, no Android needed.

## Build and test
```
dotnet test indexnode-android/Tests -c Release            # 67 tests
dotnet workload install android                            # once; SDK 11
dotnet build indexnode-android/Plugin -c Release           # -> Plugin/bin/Release/net11.0/IndexNode.Plugin.dll
dotnet build indexnode-android/Host -c Release <signing>   # -> Host/bin/Release/net11.0-android/*-Signed.apk
```
Debug signing: `keytool -genkeypair -keystore debug.keystore -storepass android -keypass android -alias androiddebugkey -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=Android Debug"`, then `-p:AndroidKeyStore=true -p:AndroidSigningKeyStore=debug.keystore -p:AndroidSigningStorePass=android -p:AndroidSigningKeyAlias=androiddebugkey -p:AndroidSigningKeyPass=android`.

## Release notes

### Plugin 0.2.2 and page 0.2.2 (no APK): the Pipeline graph and Recent card are back on Status
- **Pipeline** (above Ready to run): a line chart of events per hour (24 hours / 3 days / 7 days) for one step at a time, tap a row of the table to chart it; the one-line summary is dh-table's /status counts. **Recent: entering the index**: the newest uploads whose describe step finished (Newest / By source / 24 h, Show more, Halt a source with a second tap).
- Both read the dh-table **event log** (migration 0005, dhindex/dramahound PR #9) through two read-only plugin ops: `stats` = `GET /events/summary?hours=N&bucket=h|d`, `recent` = `GET /events/recent?limit&step&since&group=source` (table key; only those query names are forwarded). The old 15-minute snapshot feed is not used.
- Differs from the 0.1.x cards: the chart counts events completed per hour per step instead of queue-stage levels (the Worker keeps an event log, not snapshots), and Recent lists describe completions with title, channel and node (no AI score, version or orientation: the event log does not hold them). History before the log began is backfilled from the table's own timestamps (events tagged `backfill`).

### Plugin 0.2.1 and page 0.2.1 (no APK): sign in with GitHub, the keys arrive
- **Nothing to enter on the phone**: the keys are read with the credential the app already holds, the store SAS from the setup QR. The container root has `phone-config.json` (the /config shape plus `v` and `at`); `refreshKeys` reads it through `Host.StoreAsync` (a node run does the same when a key is missing, the page at startup, and the Refresh keys button); only when the app has no store or the read fails does it fall back to the GitHub route below. GitHub sign-in is then needed only for the Fleet tab's dispatch.
- The GitHub sign-in moved from the Fleet tab to Setup step 3. The plugin op `refreshKeys` calls `GET <table address>/config` on the dh-table Worker with the GitHub token (`Authorization: Bearer`); the Worker asks GitHub who it is, requires the owner's login (its var `OWNER_LOGIN`), and returns the table, stage and search addresses and keys, which are stored in the app's settings. The poll that completes the device flow fetches the keys at once; at startup the page fetches them when a token is stored and a key is missing; **Refresh keys** on Setup step 3 asks again. The fields stay editable as the manual fallback. Errors are one line: not signed in / not the owner / the key service unreachable.
- Worker side: dhindex/dramahound PR "dh-table: GET /config" (branch table-config); secrets STAGE_NODE_KEY and SEARCH_KEY on dh-table.

### Plugin 0.2.0 and page 0.2.0 (no APK; needs app 0.1.11; the new flow)
- **The check server is gone from the app.** Status, Sources and Search read the Workers through plugin ops (the page never holds a key): Status = `status` (dh-table `GET /status`: waiting, reserved, done, duplicate, unavailable, failed, per-node reservations) and `describe` (the describe progress records, as before); Sources = `sources` / `sourceSet` / `addSource` / `listSource` on the `source` rows in D1 (trust, priority, halt, list now; a listing claims the row with If-Match and writes the plan through the Worker); Search = `actorSearch` / `actor` on dh-search (`x-search-key`).
- **Gone (no Worker route exists):** the Review tab (AI holds), the Pipeline graph and Recent card, Search sync, scene search by picture and by text (they need a query vector the site computes in its page), `addVideos`, and the frames/shots of a hit.
- **Setup step 3 is the Workers**: table address + key, search address + key, stage address + node key (`setConfig`; stored in the app's settings; `config` answers only "set"). Defaults: dh-table.ref12cf.workers.dev, search-canary.dramahound.com, dh-stage.ref12cf.workers.dev.
- **Fleet tab** (replaces Nodes): GitHub device flow (scopes repo + workflow; `ghStart` / `ghPoll` / `ghOut`; the token is only in the app's settings), a form for each workflow with the workflow's own defaults and limits (two-step: count 1-8, items, round, dry run ON, release; downloaders: run, nodes 1-8, listing on|off, list allowance, hours capped at 5.4, release, regions, rotate test, test arguments; no check_url), a Start button with a plain confirm tap, and the last 10 runs of each (`fleetStart` = `POST /repos/ref12labs/webbox/actions/workflows/<file>/dispatches`, `fleetRuns` = `GET .../runs`), refreshed on opening the tab and on pull.
- **The phone's node run is the runner node's flow** (`PhoneNode`): listing (unless noRefresh), `POST /claim` on dh-table, the Core download (and sample) stage into the app's files, upload to R2 staging through dh-stage (presign, PUT, complete), `POST /complete` with the upload id, `POST /release` for what was not finished, and a heartbeat to `/stage/status/nodes/<node>`. The sealed queue log is not touched.
- Tests: `Tests/NewFlowTests.cs` (settings plumbing, Worker reads, fleet payloads and limits, device flow, the node run on mocks) and `node Tests/PageTest/page-test.mjs` (the page in headless Edge/Chrome against `mock-bridge.js`; screenshots of every tab; checks the payloads the Fleet, Setup, Sources and Search tabs send).

### Page 0.1.17 (no APK; plugin unchanged; needs app 0.1.8 and IndexNode 0.13.191 on the service)
- Search tab: a "Search sync" card with a Sync now button. It calls `POST /v1/search/sync` through the generic api() route (status line first, then one step per call until done). The Worker key stays on the service.

### Plugin 0.1.9 and page 0.1.16 (no APK; need app 0.1.11 and IndexNode 0.13.186 on the service)
- Search tab: a "Describe a scene" box above the picture chooser (no new tab). It runs the plugin's new `clipSearch` op, which sends `POST /v1/clip/search {q, k, perDrama, mode: "codes"}` to the setup's check server (else `index/service.json`) with its token and waits out a waking service. The token never reaches the page.
- Hits (upload + time) show like picture hits: title, time, the frames around the hit (the existing `frames` call) and an Open link. The note under the box shows "Text search covers N dramas so far" when the service reports a count.
- On an older app or plugin, the box says "Text search needs plugin 0.1.9" (and app 0.1.11).
- Only dramas the clip backfill has reached are searched, and only their retained frames.

### Plugin 0.1.7 and page 0.1.11.1 (no APK; need app 0.1.11 and IndexNode 0.13.135 on the service)
- **Add a source** on the Sources tab (owner 2026-12-02): paste a YouTube channel or playlist address, give a priority, Add. The phone asks Medusa what the address is (a @handle works), the service adds it, and it is listed at once; the card says how many were listed. With an older app the address goes to the service, which takes a /channel/UC... or playlist?list=... address and leaves the first listing to a node.
- A source's card has its name on a row of its own, with a picture (its newest upload's thumbnail) when the service knows one; the chips are on the row below.

### App 0.1.11, plugin 0.1.6, page 0.1.11.0 (the app is an APK update; needs IndexNode 0.13.133 on the service)
- **"List on this phone" is direct** (owner 2026-12-02): the phone asks Medusa for the source's full listing and hands it to the service, which writes the table. No queue item and no node run; the card says "Listed N through Medusa" with the listing's result, or why not.
- App 0.1.11: one general bridge call, `plugin` (the plugin's `RunAsync` with `{"op": ...}`): new plugin operations need no new app. Plugin 0.1.6: the operation `listSource`.
- With an older app or plugin the button works as before (the listing is queued and the phone's run started) and says so.

### Page 0.1.10.3 (no APK; needs IndexNode 0.13.132 on the service)
- Sources tab: a source's card accounts for every upload: "25 listed: 1 held as AI · 12 duplicates · 11 processed · 1 failed" from its members in the table when it has been listed in full, otherwise the uploads queued for it, each in one place.

### Page 0.1.10.2 (no APK; needs IndexNode 0.13.129 on the service)
- Sources tab: the list is in the order of the source walk; each source shows "Walk #n" and its subscriber count once a listing has reported it; the summary says whether the walk is on.

### Plugin 0.1.5 (no APK; with IndexNode 0.13.128)
- The same node code, built on IndexNode.Core 0.13.128: a channel listed on the phone reports its subscriber count, which the source walk orders channels by.

### Plugin 0.1.4 and page 0.1.10.1 (no APK; need IndexNode 0.13.127 on the service)
- **Plugin 0.1.4: the same node code, built on today's IndexNode.Core.** Plugin 0.1.3 was built on 2026-11-28, before 0.13.117: its listing of a source reported only the new videos, so the service folded it as an "older node" (nothing compared, no listing time). 0.1.4 lists a source in full and reports what it saw, like the desktop nodes, so "List on this phone" writes the members and the listing time.
- **After "Queue a listing" or "List on this phone" the card follows the listing** (owner, 2026-12-02: "it says that it's going to do it but then you don't really see anything else"): every 8 seconds it says whether the listing is still queued or a node has taken it, how long it has been, and for the phone what its run is doing (its job, or why it is not running); when the listing is in, it shows the time and the result. The two actions are buttons on their own row.
- Sources tab: a source shows the time and the result of its last listing ("25 listed: 25 new, 0 missed, 0 gone, 0 back") and a "Listing queued" chip while a listing asked for by hand waits for a node.

### Page 0.1.10.0 (no APK; needs IndexNode 0.13.126 on the service)
- **A Pipeline card on the Status tab** (owner, 2026-12-01): a one-line summary, the counts of every stage as a table in three groups (Downloads, Processing, Sources) with each count's change over the chosen window beside it, and a graph of one count over time (24 hours, 3 days or 7 days; tap a row of the table to draw that count; touch the graph for a reading). From `GET /v1/stats`; reloads every minute while the tab is open.
- **Status and Activity are one tab**: the log, its filter and Share / Clear are at the bottom of Status; the Activity tab is gone (an old `#activity` link opens Status).
- Seen in a browser at phone width against canned answers (dark theme), and the script run outside a browser; not verified on a phone.

### Page 0.1.9.2 (no APK; needs IndexNode 0.13.125 on the service)
- The one button of 0.1.9.1 is two (owner, 2026-12-01: "queue a list job even if it doesn't go to the phone"): **Queue a listing** only makes the source's listing due now, for whichever node lists next (a downloader on a runner, or this phone at its next run); **List on this phone** also starts this phone's run, which lists through Medusa. Not verified on a phone.

### Page 0.1.9.1 (no APK; needs IndexNode 0.13.125 on the service)
- **Update members** on each source of the Sources tab (owner, 2026-12-01): the service makes that source's listing due now, and the page starts the phone's run (`runNow`), which lists it through Medusa under the phone's usual run conditions; a downloader that asks first takes it instead, with the same result. The members are written by the service from what the listing saw. A run started this way also takes the phone's usual downloads (a listing-only run needs an app update). Not verified on a phone.

### Page 0.1.9.0 (no APK; needs IndexNode 0.13.124 on the service; host 0.1.8 or later)
- **A Sources tab** (owner, 2026-12-01). The list comes from the service (`GET /v1/sources`): each source with its priority, kind, listed count, last listing, schedule, and what waits for it (uploads waiting for a sample, ready to download, held as AI, not classified yet); filters All / Work waiting / Trusted / Halted and by name.
- Each card has **Trust** (the source's uploads skip the AI classify, the rules still apply; the uploads only the AI turned down are opened again), **Set priority** (0 to 999; it goes to everything of the source that is waiting) and **Halt** (tap twice; everything of the source that is waiting stops) or **Resume**. Each is one `POST /v1/sources/<id>` through the page's general `service` call; the service makes the change and the card shows what it did.
- Not verified on a phone. The tab's script was run outside a browser against canned answers (list, filters, the Trust and priority requests).

### 0.1.10 (host 0.1.10, versionCode 11, plugin 0.1.2, page 0.1.8.0)
- **Fix: Search and Review failed with "the request is outside the store container"** on a phone whose setup names no check server (seen on a Pixel 7). Finding the service through the store's `index/service.json` sent the path without the container's name, and the store gate refused it. Now the container path comes first, as in the plugin's requests; a refused read is logged and the page says no service is set up instead of failing.
- A phone set up with a QR that carries the check server never takes this path.

### 0.1.9 (host 0.1.9, versionCode 10, plugin 0.1.2, page 0.1.8.0)
- **Fix: the page was drawn under the status bar and the navigation buttons** (seen on a Pixel 7 with 0.1.8). 0.1.6 padded the WebView by the window insets, but a WebView ignores its own padding for its content. Now the WebView sits in a frame and the frame is padded (system bars, display cutout, keyboard). The strips behind the bars take the colour of the page's header and tab bar, with dark or light system icons to match.
- A native change, so an APK: the page did not change.
- Not verified on a phone (compiled by CI only).

### 0.1.8 (host 0.1.8, versionCode 9, plugin 0.1.2, page 0.1.8.0)
- **The page updates without a new APK** (owner, 2026-11-25: "We seem to be changing the outer app a lot"). The page (`Host/Assets/web/index.html`) has its own version, the meta tag `ui-version`; CI publishes it as `ui.html` with `ui.json` (`{version, sha256, page, minHost}`) on the rolling release whenever that version is new. The app looks on start and from Settings, App, "Check for a newer page": a page newer than the one it shows, whose hash matches, whose own tags agree with the manifest and whose `ui-min-host` is not above the app's version, is kept in the app's files and loaded at once. The page before it stays on disk. Rules in `Loader/UiManager.cs` (tested).
- **A downloaded page that does not come alive is dropped.** After loading one, the app waits 15 s for its first call; without one it marks that version bad, never loads it again, and shows the page before it or the one in the APK. The page in the APK is always the last resort, and a newer APK's page wins over an older downloaded one.
- **The page's service call is general.** `service` also takes `{method: GET|POST, path: "/v1/...", json | image [+ fields]}`: any route of the configured service under `/v1/`, the address and token added by the app; nothing outside `/v1/`, no other host. The page helper is `api(method, path, extra)`. The named operations of 0.1.6 and 0.1.7 still work. A new route of the service plus a new page is now a release without an APK.
- **To change the page from now on:** edit `index.html`, raise `ui-version` (and `ui-min-host` only when the page needs a newer bridge), merge to main. The APK is rebuilt only when `ApplicationDisplayVersion` changes; it then carries that page too.
- The outer app now changes only for what needs Android itself (permissions, share targets, notifications) or a new bridge method.
- Not verified on a phone: loading a page from the app's files folder (`WebViewAssetLoader.InternalStoragePathHandler`, served under `/ui/`).

### 0.1.7 (host 0.1.7, versionCode 8, plugin 0.1.2; needs IndexNode 0.13.63 on the service)
- **A Review tab: the uploads held as AI** (owner, 2026-11-25). The list comes from the service (the two queues as they are now): the AI score, title, channel, length, when it was held and at which step, lowest score first (or newest first), with a filter by title or channel. Each card shows six pictures from the upload's sample, a link to the video on YouTube, and two buttons, **Real** and **AI**.
- **A verdict is written to the store by the service**, with the same call as `indexnode ai set`: the upload's record gets `ai.verdict` (and who gave it: `app:<node name>`); Real releases the holds, AI keeps or sets them. A verdict can be changed afterwards. A held download that is released is fetched the next time downloads are on.
- Three more operations of the page's `service` method (`holds`, `holdframes`, `verdict`), each one fixed route (`GET /v1/ai/holds`, `GET /v1/ai/frames`, `POST /v1/ai/verdict`); the verdict route takes the check server's token only.
- Pictures are fetched for the first three cards at once and for the others as they come into view, one upload at a time (a few seconds each).
- Not verified on a phone. The page was rendered at phone width against the real list (670 holds on 2026-11-25).

### 0.1.6 (host 0.1.6, versionCode 7, plugin 0.1.2; needs IndexNode 0.13.62 on the service)
- **A Search tab** (owner, 2026-11-25). Choose a picture, or share a screenshot to IndexNode from another app (the app is a share target for pictures), then:
  - **Find the scene:** the dramas the picture looks like, best first, each with the matched frame and the frames around it (tap a frame to open the video at that moment), and "Who is in my picture?" to compare the faces with that drama's own cast.
  - **Find the actors:** each face of the picture with the actors it looks like; tap an actor for the dramas they appear in and shots of them in each, the face marked.
- **How it talks to the service.** The page calls one bridge method, `service`, with `{op: status|search|actors|frames|actor|shots, ...}`; `Loader/ServiceCalls.cs` turns each into one fixed route of `indexnode serve` (`/v1/search`, `/v1/frames`, `/v1/actors/...`) with the check server's token, so the page cannot make the app call anything else. The service is the check server of the setup. When the setup has none, or its address never answers, the app reads `index/service.json` in the store (`{"url": "https://...", "token": "..."}`), once per app start. The service sleeps when idle: a call waits up to 150 s while it wakes ("Waking the service…").
- **Links leave the app.** A link to a video opens in the phone's YouTube app or browser, not inside the page.
- **Fix: the top of the page was hidden.** 0.1.5 drew Android's own title bar over the page's header. The activity has no title bar now and the page is padded by the system bars and the keyboard.
- Picture limits: the page reduces a picture to 1600 px on its long side before sending; a shared picture may be up to 24 MB.
- Not verified on a phone (compiled by CI only): the picture chooser, the share target, the window padding. The page itself was rendered at phone width against real answers of the service. Tests: `Tests/ServiceCallsTests.cs`.
- The "Download a video" card and the HD copy planned for 0.1.6 move to the next build.

### 0.1.5 (host 0.1.5, versionCode 6, plugin 0.1.2)
- **The app updates itself, like Medusa.** On start, and from Settings, App, "Check for update", it reads `host.json` on the rolling release (`indexnode-android-plugin`), which CI writes for each new host version: the version, the APK's URL in this repository's releases, its SHA-256 and size. A newer version shows as a banner on the Status tab with an **Update** button. The app downloads the APK, checks the size and hash, and hands it to a PackageInstaller session; Android shows its own confirmation. The first time, Android asks to allow IndexNode to install apps: allow it, come back, tap Update again. An update is refused while a run is in progress. Rules in `Loader/HostUpdate.cs` (tested); the Android part is `Host/AppUpdater.cs`.
- **A new page.** Four tabs: Status (state, Run now and Stop, a "Ready to run" checklist that names what blocks a run: store, Medusa, network, power, daily cap, check server, plugin), Activity (the log with a filter, Share, Clear), Setup (three steps: store, Medusa pairing, check server), Settings (app and update, when to run, limits, work, plugin, diagnostics). Light and dark follow the phone.
- **Reload.** The ↻ button in the header loads the page again from its source (the page in the app, or the UI URL) with the WebView's cache cleared.
- **Fix:** the app reported "host 0.1.3" in 0.1.4. The version is now read from the build (`ApplicationDisplayVersion` as assembly metadata), so the page, the diagnostics and the plugin's host check always match the APK.
- 0.1.4 and older have no updater: 0.1.5 is installed by hand once (the APK from release `indexnode-android-v0.1.5`), and later versions from inside the app.
- Not verified on a phone: the update's install step (the PackageInstaller session and Android's prompt) has only been compiled.

### 0.1.4 (host 0.1.4, versionCode 5, plugin 0.1.2; IndexNode 0.13.42)
- **One downloader for the desktop and the phone.** The plugin no longer has its own copy of the node wiring: it runs `DownloaderNode` from IndexNode.Core, the same class the desktop node uses for its download stages (download, sample, refresh, availability, and the two calls to the check server). The phone differs only in its tools (Medusa instead of local yt-dlp and ffmpeg), its store transport (the host adds the SAS) and where the settings come from. A downloader feature added to Core reaches the phone with the next plugin, without a reinstall.
- **New on the phone because of that:** the `sample` step (two 5-minute segments at 360p; a node that runs `download` takes samples too), the inline check of a sample, and the download service's hand-over (`POST /v1/download/next`) when the work queue has nothing ready.
- **The check server in the setup.** `indexnode medusa-setup` adds this node's check server (config `check.url` and its token) to the QR and the file as `checkUrl` and `checkToken`; `--no-check` leaves them out, and `--no-sas` leaves the token out. The host keeps them in its private preferences and redacts the token like the SAS. A phone set up before 0.1.4 keeps working without a check server (work queue only); scan a new setup QR to add it.
- **Fix (IndexNode.Core):** a download service that had nothing to hand over still counted as one started job, against `--max-jobs` and against the phone's daily cap.
- The plugin published until now (0.1.1, built 2026-11-19) predates the job queue and cannot claim work; 0.1.2 is the first that runs on the current store. Needs a supervised first run on a phone: the sample step has not run through Medusa yet.

### 0.1.3 (host 0.1.3, versionCode 4, plugin 0.1.1)
- **Fixes from the Pixel log:** the diagnostics page loads (the bridge allow-list lacked `getDiagnostics`/`clearDiagnostics`; a test now checks the page, `Bridge.Methods` and `MainActivity` agree), "Run now" or a WorkManager start during a run logs "a run is already in progress" and is a no-op instead of "run failed", and the phone reports one stable node instance (saved `instanceId`) so a restart no longer warns "another process is already reporting" about its own last heartbeat.

### 0.1.1 + 0.1.2 (host 0.1.2, versionCode 3)
- **Fix: "Run now" crashed the app.** WorkManager's `SystemForegroundService` is now declared in the manifest with `foregroundServiceType="dataSync"` (merged into WorkManager's own entry), which `startForeground` needs on Android 10+ (and Android 14 insists on). `RunWorker` waits for the foreground promotion inside its `try`: a refusal is logged and the run continues without the notification instead of killing the app; it also implements `ForegroundInfo` for expedited work on API < 31.
- **Crash diagnostics.** Every unhandled failure (Android/AppDomain/unobserved task/Java default handler) writes `last-crash.txt` in the app's files dir (UTC time, host and plugin versions, device, Android version, exception type, message, full stack) and a rolling log of the last ~500 lines is kept. The top of the app shows the last crash and the recent log, with **Copy diagnostics** (no SAS or `sig=` ever) and **Clear**.
- 0.1.1: a VPN over Wi-Fi counts as Wi-Fi, precise status verdicts (no network, Wi-Fi without internet, on mobile data, Wi-Fi is metered, not charging), WorkManager uses `NetworkType.Connected` and the worker decides, releases are created with `--latest=false`.

## Releases (`.github/workflows/indexnode-android.yml`)
Tests, plugin and APK build on every push; no store secret anywhere. On `main`: a new host version (`ApplicationDisplayVersion` in Host.csproj) publishes release `indexnode-android-v<version>` with the APK; `host.json` on the rolling release then names that version, its APK and the APK's SHA-256 (what the app's own update check reads); a new plugin version (`<Version>` in Plugin.csproj) replaces the DLL and `manifest.json` on the rolling release `indexnode-android-plugin`. Signing uses the Medusa release keystore: secrets `MEDIA_HELPER_KEYSTORE_BASE64`, `MEDIA_HELPER_KEYSTORE_PASSWORD` (store) and `MEDIA_HELPER_KEY_PASSWORD` (key, a separate secret), alias `vars.MEDUSA_KEY_ALIAS` or `media-helper`, the same as `medusa.yml`. On `main` a missing keystore secret **fails the build**, so CI never publishes a debug-signed APK; branches and forks without the secrets are debug-signed (with a warning) so the tests and the build still run. A stable key matters: later APKs install over this one only when signed with the same key. Bump `ApplicationVersion` with the host version.

## How it works
- **Plugin updates**: manifest `{version, sha256, dll, minHost}` at the rolling release; checked on app start and before each run. The DLL is hash-checked, loaded beside the running plugin and must pass its `SmokeAsync` (no network) before the host switches; any failure leaves the running plugin alone. The last good version and the one before it stay on disk; the plugin bundled in the APK is the last resort.
- **Store and SAS**: the SAS lives in the app's private preferences. The plugin builds store requests against the container URL without it; `AndroidHost.StoreAsync` appends the SAS natively, refuses paths outside the container, and redacts logs and exceptions.
- **Refresh (IndexNode 0.10.3):** the plugin runs download and refresh, like a desktop download node: a lookup when a source is added, then its schedule. Setting "No refresh" is `--no-refresh`. Listing calls go to Medusa as background runs (light: `--flat-playlist`, `-J`).
- **Medusa**: `/v2` after pairing (the token is kept in preferences); until Medusa ships /v2 (or when not paired) the setting "Use Medusa /v1" gives plain video downloads only: no subtitles, listings or ffmpeg.
- **Runs**: WorkManager periodic job (default about hourly) plus an expedited "Run now". Conditions Wi-Fi only and charging only (both on by default), daily cap, budget; a foreground notification with a static icon shows during a run.
- **Setup**: `indexnode medusa-setup` QR/file (`medusa://node-setup?d=...`, the https page link, or the JSON): SAS, node name, conditions, cap, budget. Node id `android-<model>-<hex>`, kind `android`.

## Phone checklist
1. **Install** `indexnode-android.apk` from release `indexnode-android-v0.1.0` (https://github.com/dhindex/releases/releases/tag/indexnode-android-v0.1.0); allow installing from your browser or file manager when asked. Medusa 1.10.0 is already on the phone: open it once so its local server runs.
2. **Turn off Medusa's own index node** so the two do not both download: in Medusa open **Settings, Index node settings** and switch **Enable the index node** off (the node shows "Index node is off"). Medusa still serves yt-dlp and ffmpeg to this app.
3. **Setup.** On the desktop where `indexnode` is signed in to the store (and, for the check server, has `check.url` in its config), run `indexnode medusa-setup --name <phone name> --qr` (add `--daily-cap N`, `--budget N` or `--conditions wifi` if wanted; `--file <path>.medusa-node.json` writes a file instead). It draws a QR and saves a PNG and a `.medusa-node.json` in `~/.local/share/indexnode/setup` (on Windows the user profile equivalent). The QR and file contain the store SAS: keep them private. In the app, scan the QR with the phone camera (it opens the app), or paste the `medusa://node-setup?d=...` link, the https link or the file's JSON into the **Setup** box and tap **Import setup**. Status then shows the store, the node name and a node id like `android-<model>-<hex>`.
4. **Pair with Medusa:** tap **Pair with Medusa**, approve the request in Medusa, tap again: Pairing shows **Paired: yes**.
5. **Conditions:** **Wi-Fi only** needs an unmetered, validated Wi-Fi (or ethernet) connection, directly or under a VPN (a VPN over Wi-Fi counts as Wi-Fi, and Metered comes from the Wi-Fi under it). The Status screen shows the verdict (no network, Wi-Fi connected no internet, on mobile data, Wi-Fi is metered, not charging) and the raw facts (active transport, vpn, metered, validated). In Settings keep **Wi-Fi only** and **Charging only** on (both are the default), save; plug the phone in on Wi-Fi.
6. **Run now** with at least one pending download job in the store (`indexnode enqueue <url>`). Success looks like: a foreground notification "IndexNode" with the video and progress; Status shows state running, the current job and progress, then **Today: 1**; in the store `index/videos/<id>/download.zip` and `downloaded.json` appear (`nodeId` is the phone's) and the job is `done`; the node is listed in the registry with kind `android` (`indexnode status`); the log (**Share**) ends without an error.
7. **Plugin update without reinstalling:** Plugin shows the bundled version. After a newer plugin is on the rolling release `indexnode-android-plugin` (bump `<Version>` in `Plugin.csproj`, merge to main), tap **Check for update** (or just start a run: it checks first). The page shows the new version and the log says `plugin switched <old> -> <new>`. A manifest with a lower or equal version does nothing.

## Changes from the spike
- Spike branding, demo plugins (V1, V2, Probe), release assets, the Mono/AOT variant and the trimming variants removed: the product is one variant (CoreCLR, untrimmed); ReadyToRun is not applied when trimming is off (XA0119), so the APK is JIT only.
- The contract grew from three HTTP calls to the capabilities above; the plugin gets the store only through `StoreAsync` (the spike gave plugins raw HTTP).
- The loader verifies, smoke-tests and keeps versions (the spike only verified); the collectible context detaches its `Resolving` handler on unload (otherwise it is never collected).
- The WebView bridge keeps the spike's origin rules but routes through the tested `Bridge` class with a fixed method list.
