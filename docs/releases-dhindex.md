# IndexNode releases: dhindex/releases (switch of 2026-12-20)

IndexNode and IndexNode for Android publish to the **public** repository `dhindex/releases`. The source stays in `lancec-codebox/appbox` (private) and is mirrored to the private `dhindex/appbox`. Medusa, tab-reveal and blob-proxy are unchanged (they still release from `lancec-codebox/appbox`).

## New URLs
Base: `https://github.com/dhindex/releases/releases/download/<tag>/<asset>`

| What | Tag | Assets |
|---|---|---|
| Versioned IndexNode | `indexnode-v<ver>` | `indexnode-<ver>-{win-x64.exe,win-x64-fdd.exe,linux-x64,linux-x64-fdd,linux-x64-gpu}` + `.sha256` |
| Newest IndexNode | `indexnode-latest` | version-free names (`indexnode-linux-x64`...) + `.sha256` + `latest.json` (uploaded last) |
| Dev build | `indexnode-dev` | still only in lancec-codebox/appbox (manual); `ensure dev` falls back there |
| Android host | `indexnode-android-v<ver>` | `indexnode-android.apk` |
| Android rolling | `indexnode-android-plugin` | `host.json`, `manifest.json`, `IndexNode.Plugin.dll`, `ui.json`, `ui.html` |
| sherpa-onnx natives | `tools-sherpa-onnx-2.0.1-msort-1.23.2-glibc2.34` | copied 2026-12-20, sha256 verified |
| ffmpeg mirror | `tools-ffmpeg-n9.0.2-982-g836df4e858` | copied 2026-12-20, sha256 verified |

Tags in dhindex/releases point at that repo's default branch (the source commit does not exist there); `indexnode-latest` is not moved to a commit.

## Asset inventory (lancec-codebox/appbox, 2026-12-20)
- `tools-sherpa-onnx-2.0.1-msort-1.23.2-glibc2.34` (used by IndexNode.csproj): build-sherpa-msort.sh 2243, docker-build-sherpa-msort.sh 954, libsherpa-onnx-c-api.so 4929408, libsherpa-onnx-cxx-api.so 185224. **Copied.** (The older `tools-sherpa-onnx-2.0.1-msort-1.23.2` is unused: not copied.)
- `tools-ffmpeg-n9.0.2-982-g836df4e858`: linux64 62627364, linuxarm64 52496960, win64 zip 198451723. **Copied.**
- `indexnode-v0.13.223`: win-x64 63600718, win-x64-fdd 35576123, linux-x64 67220177, linux-x64-fdd 45268812, linux-x64-gpu 300605161 (+ .sha256). Not copied: 0.13.224 is the first dual-published version.
- `indexnode-latest`: same assets under version-free names + latest.json 523. Created in the new repo by the first dual publish.
- `indexnode-dev`: linux-x64-gpu 285247103, win-x64.exe 48017644 (+ .sha256). Manual, old repo only.
- `indexnode-android-plugin`: host.json 229, IndexNode.Plugin.dll 2620928, manifest.json 143, ui.html 96360, ui.json 132. Rebuilt by the dual publish.
- `indexnode-android-v0.1.0`..`v0.1.11` (apk 39.9-40.3 MB each): only the newest (0.1.11) is rebuilt in the new repo by the dual publish (host release for the current host version).
- Not copied, not used: `indexnode-latest-scratch`, `spike-dotnet-node-1`, older `indexnode-vX`.

## What changed in the code
- `IndexNode/EnsureCommand.cs`: `Repo = "dhindex/releases"` is the single source (Tools.cs builds the ffmpeg URL from it). `ensure` falls back to `LegacyRepo` (old repository) for versions that exist only there (and for `dev`).
- `IndexNode.csproj`: `SherpaMsortUrl` (MSBuild cannot share the C# const; the comment in EnsureCommand names it).
- Android `Loader/HostUpdate.cs`: `ReleasesBase` is the single source (`PluginManager`, `UiManager`, `RollingUrl` use it). `AllowedPrefix`/`Allowed()` accept **both** `ReleasesBase` and `LegacyReleasesBase`.
- Workflows publish through `.github/scripts/indexnode-publish.sh` and `indexnode-android-release.sh`, once per repo. host.json of each repo names that repo's APK, so an old install updates through the old URL once (APK from the old repo, old prefix), then its new build follows the new URL.

## Token (no hand-made PAT)
`GITHUB_TOKEN` cannot write another repository. The hexad variable `HEXAD_GITHUB_TOKEN` (device flow, user ljcollins25) is a `gho_` OAuth token with scopes `repo, workflow`, sends no expiry header (long-lived until revoked) and has push on dhindex/releases (checked through the API; value never printed). Proposal: set it as the Actions secret `RELEASES_TOKEN` in lancec-codebox/appbox (and dhindex/appbox later) from the environment, never printed:
```
gh secret set RELEASES_TOKEN -R lancec-codebox/appbox --body "$HEXAD_GITHUB_TOKEN"
```
Caveat: it carries the owner's full repo scope, not just dhindex/releases; if it is revoked, the workflow warns (`RELEASES_TOKEN is not set`) and skips the new repo instead of failing. Fallback without the secret: the lander downloads the run's release assets from the old repo and uploads them with the host's gh (steps below).

## Transition plan
1. **Now (0.13.224):** both repos are published on every release. Installed Android loaders (<= 0.1.11) read the old rolling host.json/manifest, which stay current; the first new APK they install reads the new URLs. Plugin/UI rolling manifests at the old URL stay current too.
2. **Runner node scripts** still on the old URL keep working while the old repo is published. Move them to the new base once 0.13.224 is in dhindex/releases (versions <= 0.13.223 are only in the old repo):
   - drama-index: `gpu-test/job_start_runner*.yaml` (indexnode-dev), `rebuild-pack/mkt4.py` (lines 23, 76), `rebuild-pack/t4-boot.sh` (line 13). Docs only: STACK.md, TASKS.md.
   - webbox-fleet: `.github/workflows/fleet-downloaders.yml` (74, 83), `fleet-two-step.yml` (51, 60); `nordvpn-runner-test/yt/setup-node.sh`, `setup-two-nodes.sh`, `setup-four-nodes.sh`.
   - this repo: `indexnode/deploy/t4-entry.sh` (INDEXNODE_RELEASE_BASE default), `indexnode/deploy/fleet-downloaders.yml`, `indexnode/docs/fleet-two-step.yml` (left on the old URL on purpose until cutover; image source labels in the Dockerfiles stay, the images are built from this repo).
3. **Stop dual publishing** when: no node script names the old URL, and Android installs have had time to move (check the old rolling host.json download count, or after two host versions). Then remove the old-repo steps from both workflows, `LegacyRepo`/`LegacyReleasesBase` and the `Allowed` second prefix (an install that has not updated by then must be reinstalled from dhindex/releases).

## Steps for the lander
1. After each landing on lancec-codebox/appbox main: `git push <dhindex/appbox remote> main` (never force).
2. The workflows run on the old repo and publish to both when the `RELEASES_TOKEN` secret exists. Check the run log of "Publish release (RELEASES_REPO...)" and the Android equivalent (a `::warning::RELEASES_TOKEN is not set` means the new repo was skipped).
3. Without the secret (the current plan: RELEASES_TOKEN is NOT set, the workflow's new-repo steps warn and skip): publish to dhindex/releases from the host with its own signed-in gh (unset GH_TOKEN so gh uses its login). V = version, SHA = the landed commit, notes = that version's section of RELEASE-NOTES.md.
   ```
   V=0.13.224; SHA=$(git rev-parse HEAD); D=$(mktemp -d)
   # a) the exact assets the workflow built (old repo release; wait until the run has created it)
   gh release download indexnode-v$V -R lancec-codebox/appbox -D $D
   # b) the versioned release: same tag, same title, same notes, same assets (--clobber makes a rerun safe)
   awk -v h="## $V" '$0==h{on=1;next} /^## /{on=0} on' RELEASE-NOTES.md > $D.notes.md
   gh release create indexnode-v$V -R dhindex/releases --target main --title "IndexNode $V" --notes-file $D.notes.md --latest=false \
     || gh release upload indexnode-v$V -R dhindex/releases --clobber $D/*
   gh release upload indexnode-v$V -R dhindex/releases --clobber $D/*      # no-op when create just uploaded them
   # c) indexnode-latest + latest.json (version-free copies, latest.json last), in dhindex/releases
   PUBLISH_REPO=dhindex/releases GITHUB_REPOSITORY=lancec-codebox/appbox bash .github/scripts/indexnode-latest.sh $D $V $SHA
   # d) checksums
   (cd $D && sha256sum -c indexnode-$V-linux-x64.sha256)
   ```
   Equivalent in one command: `GITHUB_REPOSITORY=lancec-codebox/appbox VERSION=$V TAG=indexnode-v$V GITHUB_SHA=$SHA RUNNER_TEMP=$D bash .github/scripts/indexnode-publish.sh dhindex/releases $D` (run it from the `indexnode/` folder with the script path `../.github/scripts/indexnode-publish.sh`: it reads `RELEASE-NOTES.md` from the current directory, and from the repo root it fails with `cannot open file RELEASE-NOTES.md`, leaving the release without assets).
   Android (when a host/plugin/page version changed): download the run's `indexnode-android` artifact into `./out` (`gh run download <run id> -R lancec-codebox/appbox -n indexnode-android -D out`), then `bash .github/scripts/indexnode-android-release.sh dhindex/releases <host> <plugin> <ui>`. It creates `indexnode-android-v<host>` only if missing, replaces plugin/page assets of `indexnode-android-plugin` only when their version differs, and writes host.json naming the new repo's APK.
4. Verify: `gh release view indexnode-v<ver> -R dhindex/releases` and `curl -fsSL https://github.com/dhindex/releases/releases/download/indexnode-latest/latest.json`.
