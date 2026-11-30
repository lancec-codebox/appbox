# Medusa

An Android app (package `io.ref12.medusa`) that downloads a video link (YouTube, Bilibili, TikTok and other sites yt-dlp supports) on the phone: the video as 720p MP4 by default and its subtitles in any language (the video's original spoken language by default, or the language you pick). It plays the download itself, with app-drawn subtitles you can nudge into sync, and serves it to a web app on the same phone over a local HTTP API. The first client is LinguaWeave. The API is in [docs/PROTOCOL.md](docs/PROTOCOL.md).

Install: download the APK from <https://github.com/lancec-codebox/appbox/releases> (tags `medusa-v*`) and allow your browser or file manager to install apps. yt-dlp inside the app updates itself.

## Using it

- **Library**: downloaded media on the phone. Tap to play, long-press to delete.
- **Player**: Media3/ExoPlayer with subtitles drawn by the app. Buttons: Earlier / Later 0.25 s, Sync to this line, Reset here, Reset all. Sync is stored per media as anchors and shared with web apps through the API.
- **Download** field on the main screen: paste a link to test without a web app. Choose the subtitle language (original by default, none, or a language from the video's own list after "List this video's languages"). A default language can be set in the same screen.
- **Player track menu**: switch the subtitle track live, and optionally show a second track under the first (for example the original and English).

- **Added subtitles**: other apps can add a track through the API (`POST /v1/media/{id}/tracks`), or you open or share a `.srt`, `.vtt` or `.medusa-track.json` file with Medusa (or use **Import subtitles** on the item screen): pick the video, language and label. Added tracks show up in the player's subtitle menu (main and second line) and can be removed on the item screen.
- **Export subtitles** (item screen or player menu): any track or all, as SRT, WebVTT or JSON, with **Share...** or **Save to Downloads**.

### Translate with another app

1. In Medusa open the item, tap **Export subtitles**, choose SRT and **Share...** it to the app (for example hexad); ask it for a translated SRT.
2. Open the translated file with Medusa (share or open it, check the video, language and label, Add). It appears in the subtitle menu.

## Index node (1.7.0)

Medusa can work as a background **download node** for the drama index. It runs only the `download` stage of the work protocol in [docs/INDEX-NODE.md](docs/INDEX-NODE.md), through a container SAS URL. The code is in the package `io.ref12.medusa.node` and is kept apart from the player and the helper server so that it can move into its own app.

- **Settings > Index node:** enable switch, node name, conditions (Wi-Fi and charging, the default, or Wi-Fi any time), daily cap (default 20), the SAS URL (paste it or scan a QR code), the control state, the last run and the recent jobs, and **Test connection** (lists `index/jobs/download/` and shows what the SAS's `sp=` allows).
- **Schedule:** a WorkManager periodic worker every 15 minutes. It needs an unmetered network, battery not low and storage not low, and charging unless you chose "Wi-Fi any time". When there is work it becomes a foreground worker (type dataSync) with the notification "Downloading for the index: <title> (n left)". On Android 15 the system limits dataSync foreground work; when it stops the work, Medusa releases its lease and does not try to keep running by other means. The next period carries on.
- **Each job:** claim it (60 s lease, renewed every 30 s), download with the job's `maxHeight` or `format` (default 480p), subtitles (Chinese first), `info.json` and the thumbnail, upload to `index/videos/<jobId>/` (video in 8 MiB blocks), write `downloaded.json` last, create the `process` job if missing, mark the job done, release the lease and delete the local files. A permanent, transient or bot-block failure releases the lease at once; a bot block backs off for an hour. There are 20-40 s between downloads.
- **Control and registry:** the node obeys `index/control.json` (run, drain, stop) before each claim and at every lease renewal, and keeps `index/nodes/<nodeId>.json` up to date while it runs.
- **The SAS is a secret:** it is stored encrypted with an Android Keystore AES-GCM key, never logged, and `sig=` is redacted everywhere, error messages and crash reports included.

## Updates

Medusa checks the GitHub Releases of lancec-codebox/appbox when it opens (at most once a day; switch it off in the main screen) and on **Check for updates**. It considers only published, non-prerelease releases tagged `medusa-vX.Y.Z`. A newer one appears as a card with its release notes and Update / Later. It never starts while a download runs. The APK is downloaded to the app's cache, its SHA-256 is checked against the release asset's `digest` (or the `medusa-X.Y.Z.apk.sha256` asset the release workflow attaches) and it is installed through Android's PackageInstaller. The first time, Android asks you to allow Medusa to install apps. Only APKs signed with the same key can replace the installed app.

## Building

```
cd medusa
./gradlew :app:testDebugUnitTest :app:assembleDebug   # app/build/outputs/apk/debug/medusa-<version>-debug.apk
./gradlew :app:connectedDebugAndroidTest              # local-server smoke tests, needs an emulator or phone
```

JDK 17, Android SDK 36. Releases: bump `appVersion` in `app/build.gradle.kts`, add `docs/RELEASE-NOTES-X.Y.Z.md` and land it on main. The main build (`.github/workflows/medusa.yml`) tests, then, when the tag `medusa-vX.Y.Z` does not exist yet, builds `medusa-X.Y.Z.apk` once, signs it (secrets and key alias: see `docs/RELEASE.md`), creates the tag at that commit and publishes the GitHub Release (notes from the notes file) and `medusa-latest`. A push without a version bump only builds. Do not push release tags by hand.

## How it works

`JobActivity` takes `medusa://open` links. `HelperService` (foreground) runs NanoHTTPD on `127.0.0.1:38917`. `JobManager` runs one job at a time through `YtDlpFetcher` (youtubedl-android and ffmpeg): subtitles via `--dump-single-json` plus one subtitle download (`TrackSelector`, `SubtitleConverter`), video via an MP4 format selection merged with ffmpeg. `MediaStore` keeps each download as plain files under `media/<id>/`. `SyncMath` holds the sync rules, `RangeSupport` the HTTP Range logic.

Track choice: without a requested language, the video's original spoken language (manual captions, then its auto-captions); with requested languages, the first one that has a track, manual before auto. Auto-captions are only the spoken-language track, never a machine translation. Every offered track is listed in the item's `tracks` and can be fetched on demand.

yt-dlp is updated when over a day old at job start, and once more with a retry after a yt-dlp failure. The library bundles QuickJS for YouTube's JS challenges.

## Library storage (1.11.0)

Finished library downloads are uploaded to Cloudflare R2 (cache, 7 days) and Nexis (lasting copy) with all subtitle files. Set the R2 endpoint, key id and secret in Settings > Library storage (or in the setup JSON: `r2Endpoint`, `r2AccessKeyId`, `r2SecretAccessKey`); Nexis uses the index node's SAS. Since 1.11.1 the keys come from `medusa/config/library.json` in the Nexis drive (`{"v":1,"r2Endpoint":"https://…","r2AccessKeyId":"…","r2SecretAccessKey":"…"}`): Medusa loads it once at startup when no R2 keys are set and a Nexis key exists, and **Load from Nexis** in Settings > Library storage reads it again and replaces the keys (for a rotation). Typing keys and the setup JSON still work. Nexis pulls from R2 in 100 MiB blocks; without R2 keys or if Azure refuses the pull, Medusa uploads directly. One item at a time, on WiFi unless you allow mobile data. After Nexis has the video you can **Clear local copy** on the item page. Play position and sync anchors are kept in `state.json` and copied to Nexis.
