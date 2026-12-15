# Drama index: work protocol (v1, blob storage)

Nodes (Medusa on Android, and the desktop node) share work through one **Azure Blob Storage container**, reached by a **container SAS URL** that is entered into each node. No account name or key is ever built into an app. The SAS URL looks like:

`https://<account>.blob.core.windows.net/<container>?sv=...&sig=...`

Today that is the owner's Nexis drive container **media-wus2**: hexad variable `media_wus2_sas_url`, Key Vault backed. Everything lives under the prefix **`index/`**. Use `x-ms-version: 2021-12-02` or newer.

## Nexis ghosting applies

A Nexis dehydrate timer runs on this container every 30 minutes with `--min-dehydrate-size 2000000 --expiry 20m`. It turns any blob of 2 MB or more that hasn't been modified or touched for 20 minutes into a "ghost": the data is kept as uncommitted blocks, which is free.

The owner wants that for the index videos. So:

- **Small blobs (under 2 MB) are never ghosted:** job files, markers, the chunk indexes and manifests (`frames/NNNN.json`, `manifest.json`) and `info.json`. Read and write them normally.
- **Big blobs (`video.mp4`, `compact.mp4`, the `frames/` and `keyframes/` `.mp4` chunks, the `sscd/` and `clip/` `.f16` chunks) may be ghosted.** Nexis keeps its state in blob index tags: `state` (`active`, `transitioning` or `ghost`), `block_prefix`, `size`, `snapshot`, `last_access`, `last_refresh_time`. Before reading a big blob, a node must:
  1. **Touch it:** set the Nexis tag `last_access` to the current UTC time (Nexis `Timestamp` format), keeping the other tags. Do this again every 5 minutes while the blob is in use. Nexis skips a blob whose `last_access` is newer than its expiry.
  2. **Hydrate it if `state` is `ghost`:** commit its uncommitted blocks back. Reuse Nexis's own logic: `Q:\src\codebox\Nexis.Azure.Utilities` (`DehydrateOperation` with `requireHydrated`, `DriveOperationBase`). Don't reimplement it from memory.
- **Never write Nexis's tags** except `last_access`.
- **Index tags all start with `idx_`,** to stay clear of Nexis's tags. Azure allows at most 10 tags per blob.

## Jobs

One blob per job: `index/jobs/<stage>/<jobId>.json`. The stages are `download`, `process` and `comments`. The job's state is in its index tags:

- `idx_stage`: `download` or `process`
- `idx_state`: `pending`, `done` or `failed`; download jobs also `duplicate` (0.12.0: terminal, see Download pre-check; never claimed, never retried) and `unclassified` (0.9.1: waiting for the classify job; no node claims it, claims and stage batches match `pending` only)
- `idx_added`: the time it was added, in sortable UTC
- `idx_due`: the earliest time it may run, in sortable UTC; for most jobs, the same as `idx_added`
- `idx_priority` (0.8.5, optional): an integer as a plain string, -1000..1000, higher runs first, negative is low priority. A missing, unparsable or out-of-range tag counts as 0, so existing jobs are unchanged; writers leave the tag off for 0 and every rewrite of a job (done, failed, retry, comments refresh, "waits for an earlier step") keeps it. The job body carries the same number as `priority`.
- Holds (0.9.0): `index/holds/<jobId>.json`, one tiny blob per drama a batch is working on (no idx_hold tag). Create with `If-None-Match: *`, then acquire a 60 s blob lease, renewed about every 40 s; the lease is the hold, and an expired lease may be acquired by another node (atomic). Metadata `idx_node`, `idx_batch`, `idx_since`, `idx_until` (last renewed) and tags `idx_hold_node`, `idx_hold_until` are re-sent on every create and renewal (a Put keeps neither otherwise); the body is a JSON copy. Delete under the lease on a clean stop or after the drama's last batch stage. Claimers list `index/holds/` with metadata, skip dramas whose blob is leased by another node, and after taking a step's lease re-check the job body (`finishedAt`) and the hold. Tags are hints only.

**Claim order (0.8.5):** Find Blobs by Tags cannot sort, so a node sorts the due pending jobs of its stage client side: `idx_priority` descending, then `idx_added` ascending, then blob name. Jobs still waiting on an earlier step (`needs`) are skipped and retried later, as before; GPU routing is unchanged. **Medusa** (the Android download node, which claims download jobs with its own Kotlin code) still claims in the old order (`idx_added`, then name) until it is updated; a node that ignores `idx_priority` stays correct, it only ignores the priority.

**Inheritance and sources (0.8.5):** jobs a job creates carry its priority: a download's step jobs and comments job, a legacy process job's step jobs, a watch/classify job's downloads (the source's priority). Everything added is a source: a followed channel or playlist (`sources add|import --priority N`), or a video added directly (`enqueue <url> --priority N`, stored as the download's `ownPriority`). A download records the watch jobs it came from in `sources` (`source` is the first). Effective priority = the highest of the video's own priority and its sources' priorities. `indexnode sources priority <source id|url|video url> N` stores N on the source and re-tags every still-pending job (download, comments, step jobs) of the videos that came from it to their effective priority; leased, done and failed jobs are skipped and reported. Older downloads without `sources` are matched by listing the playlist/channel with yt-dlp `--flat-playlist` (run it on a machine YouTube allows, e.g. a residential one). `indexnode priority set N --job|--from|--channel [--stage S] [--with-steps]` sets a job's priority explicitly (`explicit: true` in its body); that wins until a source priority of the same video is changed again, which re-computes it. `indexnode priority list` shows the pending jobs in claim order; `status` counts the pending jobs with a non-zero priority per stage.

`jobId` is the YouTube video id (11 characters), or a hash of the URL otherwise. `nodeId` is the node's name plus 6 random hex characters, fixed per install.

**Find work:** Find Blobs by Tags on the container (`?restype=container&comp=blobs&where=`), with ``"idx_stage"='download' AND "idx_state"='pending' AND "idx_due" <= '<now>'``. This needs the SAS permission `f`. If the SAS lacks it, fall back to listing `index/jobs/<stage>/` with `include=tags`. Take the oldest `idx_added` first.

**Claim:**
1. Acquire a **blob lease** of 60 s (`x-ms-lease-action: acquire`, `x-ms-lease-duration: 60`). A 409 means another node has the job; move on to the next.
2. Renew it every 30 s while working (`x-ms-lease-action: renew`).
3. If the node dies, the lease simply expires and the job is free again. No reaper is needed.
4. While working, keep a progress note in the blob's metadata, written with the lease id: `node`, `progress`, `heartbeat`.

**Finish:** write the outputs. Then rewrite the job blob with its lease id, adding `finishedAt`, `nodeId` and `elapsedSeconds`, and set `idx_state=done`. Then release the lease.

**Fail:** a node lets go of a job **immediately** when it finds it can't do it.
- **Permanent failures:** the video is removed, private, members-only, age-gated, region-blocked, or the URL isn't supported. Rewrite the job with `lastError` and `permanent: true`, set `idx_state=failed`, and release the lease. Don't retry.
- **Transient failures:** a network or 5xx error, a full disk, an upload error. Increment `attempts`, record `lastError` and release the lease at once. When `attempts` reaches 3, set `idx_state=failed`.
- **Bot blocks and rate limits** ("Sign in to confirm you're not a bot", HTTP 429): release at once, don't count the attempt, and back off as described under Nodes.

Rewriting a blob (Put Blob) drops its tags unless they're sent again in `x-ms-tags`. Always send the full `idx_*` set with each rewrite.

## Job descriptors

`download`:
```json
{ "v": 1, "stage": "download", "jobId": "dQw4w9WgXcQ", "url": "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
  "maxHeight": 480, "format": null, "subs": true, "addedAt": "2026-11-13T19:00:00Z", "attempts": 0 }
```
- `maxHeight` defaults to 480. `format`, when set, is a raw yt-dlp format string that takes priority over `maxHeight`.
- The default format: **resolution first, then codec**. `-S "res:H" -f "bv*+ba[acodec=opus][abr<=80]/bv*+ba/b" --merge-output-format mp4`, with H = `maxHeight`. `res:H` takes the largest resolution ≤ H, where yt-dlp's `res` is the **smaller** dimension, so `maxHeight` 480 gives 854x480 landscape or 480x854 portrait (most of these dramas are portrait); yt-dlp's default codec order then prefers AV1 over VP9 over H.264 at that height, and its default `lang` ordering keeps the original-language audio. (The earlier codec-first selector, `bv*[height<=H][vcodec^=av01]+…`, picked 240p AV1 over 480p VP9 on 2026-11-13; don't filter by codec.) AV1 is roughly 40–60% the size of H.264 at the same height. `downloaded.json` records `vcodec`, `acodec` and the format ids.

`process`:
```json
{ "v": 1, "stage": "process", "jobId": "dQw4w9WgXcQ", "steps": ["frames", "sscd", "clip", "transcribe", "ocrsubs"],
  "compress": { "codec": "av1", "crf": 38, "preset": 8, "audioKbps": 48, "keepOriginal": false },
  "addedAt": "...", "attempts": 0 }
```
- `steps` run in that order. A step is skipped when its output already exists.
- `frames`, `sscd` and `transcribe` work on `video.mp4`, before `compress`.
- **Frame sets per step** (keyframe test, 2026-11-13, on a 2.5 h drama with 2,519 keyframes, one per 3.6 s on average):
  - `sscd` (copy detection) needs about 1 frame per second (~9,100 frames): keyframes alone found the right moment for 13 of 60 edited screenshots, against 53 of 60 for dense frames.
  - `clip` (search) embeds the same frames as `sscd` (already decoded; ~10.7k), and search results collapse to the best frame per shot. Keyframes alone miss short inserts, though they cover 97% of frames at SigLIP similarity 0.80 or more.
  - cast/faces uses keyframes only: all 12 main characters found at about a sixth of the cost.
  - `ocrsubs` decodes every frame (4 fps band).
  - Keyframes only: the AV1 decoder ignores `-skip_frame nokey`; drop non-key packets first (`-c copy -bsf:v noise=drop='not(key)'`), then decode (~15 s per drama).
- **`transcribe`:**
  - Extract the audio: 16 kHz mono via ffmpeg, kept only as a local temp file.
  - Run our own speech recognition, always, even when subtitles exist: it gives the timing, the text where there are no burned-in subtitles, and the only text for dramas without them.
  - **Dubbing:** many uploads are dubbed, usually into English, often badly, and some re-uploads carry only the dub. Record the spoken language the model detects (SenseVoice reports it per segment) in `asr/<model>.zh.json` as `language` (the majority) plus per-segment languages. A video whose speech is mostly not Chinese is marked `dubbed: true` and `speechLanguage` in `processed.json`; its burned-in Chinese subtitles, if any, still give the original text, and copy detection still groups it with the original. The viewer prefers an original-audio upload of the same drama when one exists.
  - Write `asr/<model>.zh.vtt` and `asr/<model>.zh.json`, the JSON holding segments with word or character timings and confidences.
  - The model is chosen per job: `"transcribe": { "model": "<id>" }`. Default: SenseVoice-Small (sherpa-onnx int8, Silero VAD); ~22 core-minutes per hour of drama, punctuation, no invented segments (2026-11-13 comparison with Paraformer and Whisper turbo). A node without the model, or too slow for it (for example Medusa), never claims a job that needs it.
- **`clip`:** general image embeddings for every sampled frame, the same frames as `sscd`, for semantic search ("a wedding in red", "a fight in the rain", "a woman in a silver mask") and for attributes.
  - Model: SigLIP 2 base (Apache-2.0, multilingual text tower, so Chinese and English queries both work), via ONNX, in float16.
  - Output: `clip.f16` (N×768, L2-normalised, where row i matches `frames.json[i]`) and `clip.json` (model id, input size, preprocessing).
  - Face crops get the same embedding when the cast step runs, used for the mask, hair and veil attributes.
  - Tested 2026-11-13 on 120 frames x 3 query types: SigLIP 2 beats CLIP B/32 everywhere and searches Chinese almost as well as English (CLIP can't). Judged by a vision model on 40 queries, SigLIP 2's top result fully fits 35% of the time, at least partly 67%, and 78% of queries have a full fit in the top 8 (CLIP: 15%, 60%, 62%). It finds what a scene looks like, not which of many look-alike scenes it is. Search results collapse to the best frame per shot.
- **`ocrsubs`:** reads subtitles burned into the picture.
  - Find the subtitle band: the region where text appears over and over across frames, usually the bottom fifth, sometimes the top.
  - Sample that band at 4 fps and run Chinese OCR on every sampled frame (no change gating: it lost 5-11% of short cues, and ungated is already ~44 frames/s per core). PP-OCRv5 mobile, which reads simplified and traditional in one model, through ONNX (for example RapidOCR) with detection at the band's native size (`Det.limit_type: max`, `Det.limit_side_len: 480`; RapidOCR's default `min 736` upscales the band ~21x in pixels and was 8x slower).
  - Merge runs of the same line into timed cues, and keep each line's confidence. Keep English lines separate when a video shows both.
  - Write:
    - `ocr/subs.zh.vtt`, exactly as read (often traditional Chinese);
    - `ocr/subs.zh-Hans.vtt`, converted with OpenCC (`tw2sp`/`t2s`; say which);
    - `ocr/lines.json`, with cue times, text as read, simplified text, confidence and boxes;
    - `ocr/subs.en.vtt`, when there are English lines.
  - **Text priority (owner decision, 2026-11-13): burned-in subtitles first.** Where an OCR'd Chinese subtitle line exists, it is the line's text; our transcript (`transcribe`) supplies the timing and the text for speech with no burned-in subtitle (about 13% of speech in the test drama), with its names corrected to the spellings the OCR found. Dramas without burned-in subtitles use the transcript alone. Uploaded subtitles stay supporting evidence.
  - Why: on the test drama the OCR was right on all 40 lines where it and the transcript disagreed most (25 sound-alike errors and 9 wrong words in the transcript, every character name wrong only in the transcript), at a tolerant CER of 12.6% between them. Low-confidence OCR lines can be checked by a vision model reading stacked line strips (3.6% CER vs OCR, catches some OCR misreads); one-minute frame grids read worse.
  - **Audio/video sync (`sync.json`)**, computed after `transcribe` and `ocrsubs`, no extra model: burned-in subtitles are timed to the original audio, so for each OCR cue of 4+ Chinese characters, find the transcript's matching characters within ±4 s and take (transcript time of the cue's first character − cue start). Write per-5-minute windows `{ "t", "offset" (median), "n", "iqr" }` plus `offset`, `drift` (max − min window median) and `suspect` (|offset| > 0.25 s or drift > 0.3 s). The test drama measured +0.04..+0.10 s in every 15-minute window (≈180 cues each, IQR about ±0.1 s), i.e. in sync. Without burned-in subtitles there is no measurement yet (a lip-sync model is a later option). Playback correction is deferred; meanwhile the viewer prefers an in-sync upload of the same drama (copy detection groups them).
- `compress` (optional, not in the default steps now that downloads are already AV1; for videos that came only as H.264) re-encodes to AV1 with SVT-AV1 (`libsvtav1`) at the given CRF and preset, plus Opus audio, into mp4.

`comments`:
```json
{ "v": 1, "stage": "comments", "jobId": "dQw4w9WgXcQ", "url": "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
  "maxComments": 1000, "sort": "top", "round": 0, "addedAt": "...", "attempts": 0 }
```
- yt-dlp `--write-comments --skip-download`, with `--extractor-args "youtube:max_comments=<N>,all,all,all;comment_sort=<sort>"`, no cookies. Each round takes the top comments, then a second pass sorted by `new`.
- Output: `index/videos/<jobId>/comments/<UTC yyyyMMddTHHmmssZ>.json`, a snapshot holding `{ "v": 1, "count", "commentCount" (YouTube's total), "comments": [{ "id", "parent", "author", "authorId", "text", "likes", "timestamp", "pinned", "byUploader" }] }`. Snapshots are never overwritten, so changes over time are kept.
- **No continuous watching.** One round at download, then the job is `done`. At most one follow-up, and only when the name vote leaves a **lead** unconfirmed: the AI step rewrites the job once with `round: 1`, `reason: "lead-names"`, `idx_state=pending` and `idx_due` = download + 7 days. After that round the job is `done` regardless. Supporting-cast names are never a reason to fetch comments (they come from other evidence, e.g. the same face as a named lead in another drama). Next parts and sequels come from the followed channel (watch stage), never from re-fetching comments.
- Comments mention cast names, other parts and sequels, and sentiment; later steps mine them for that.

`watch` (a followed source, polled on a schedule; the job never ends):
```json
{ "v": 1, "stage": "watch", "jobId": "pl-PLxxxx", "kind": "playlist"|"channel", "id": "<playlist id or channel id UC...>", "name": "...",
  "every": "1h", "tabs": ["videos", "shorts"], "followChannels": false, "maxHeight": 480, "addedAt": "...", "lastPolled": null, "attempts": 0 }
```
- Followed sources are the owner's chosen channels and playlists. **Watch Later is never a source**: it was a one-off seed (`index/seeds/`), used only to suggest channels.
- A node claims a due `watch` job like any other (`idx_due` ≤ now), polls, then rewrites it with `idx_state=pending`, `idx_due` = now + `every` (default 1 h) and `lastPolled`.
- **Polling uses yt-dlp's flat listing**, newest first, no cookies: `--flat-playlist --playlist-end 30 --print id` on the playlist URL, or on the channel's `/videos` and `/shorts` tabs (per `tabs`), with a JS runtime. Tested 2026-11-13 from the hexad host: listings work without cookies even while video pages ask it to sign in. **Everything YouTube goes through yt-dlp** (owner rule): never YouTube's official Data API, RSS feeds or other official endpoints, which don't cover what we need and are too restrictive. `backfill` uses the same listing with a larger `--playlist-end`.
- **New videos:** a video id with no `index/jobs/download/<id>.json` and no `index/videos/<id>/` gets a download job (the source's `maxHeight`, `"source": "<watch jobId>"`). Known ids are skipped, so a video in several sources is downloaded once.
- `followChannels: true` (the owner's public "drop" playlist): the channel of every video found is added as a followed `channel` source, if not already followed, with `backfill: 0` (new uploads only). The owner drops videos into that playlist to say "follow this channel".
- `backfill`: on the first poll of a newly added source, enqueue at most this many of its existing videos, newest first (default 0: only videos published after it was added).
- **0.9.1: new videos start `unclassified`.** The rule above creates the download job with `idx_state=unclassified`, not `pending`, and the body records what classification needs from the listing: `title`, `duration`, `channelId`, `channelName`, `availability` (yt-dlp's, when present) and `source`. `indexnode enqueue` does the same (metadata from its listing, or one yt-dlp call for a single video). A channel's first poll hands over its look-back (100 uploads) the same way; there are no per-channel classify jobs any more (old ones still run once).
- Sources are added and removed with `indexnode sources add <url> [--every 1h] [--backfill N] [--follow-channels]`, `sources list`, `sources remove <id>`; a removed source's job is deleted, its downloaded videos stay.

## Classify (0.9.1)

Every new download job is `unclassified` until the singleton `index/jobs/classify/all.json` decides it. Whoever creates an unclassified job also creates the singleton (create-only; a copy that ended `failed` or `done` is made `pending` again). Any node with an AI endpoint claims it under the normal lease (a node without one skips it when the AI would be needed). It is an ordinary job of the `classify` stage, not a step: stage batches (0.9.0) take dramas with pending CPU step jobs only, so they never pick an unclassified download or the classify job, and the classify job takes no hold blob.

**A run** takes the unclassified download jobs (`"idx_stage"='download' AND "idx_state"='unclassified'`), oldest `idx_added` first, at most 400, and decides each by, in this order:
1. a stored decision `index/classify/<id>.json` (never asked twice; it always wins, also over the rules below);
2. the length rule: shorter than 20 min is never a drama (`kind: "short"`, `by: "rule"`);
3. unavailable: the listing says `availability` private/deleted/unavailable, or there is no duration and the title is `[Private video]` / `[Deleted video]` (`kind: "unavailable"`, `by: "rule"`), before any AI call;
4. the AI, 40 per call, the prompt now naming each upload's channel (`by: "ai"`).

Each decision is written to `classify/<id>.json` (`candidate`, `kind`, `reason`, `by`: rule/ai/owner). A candidate's job becomes `pending` (other tags kept, `idx_classified` set); any other becomes `failed`, `permanent: true`, `reason` and `lastError` = `"classify: <kind> <reason>"`, `idx_classified` set. The singleton keeps the UTC day's `classified` / `rejected` counters. It is due again at once when more than 400 remain, else 10 minutes after the run. `requeue` skips rejections (`reason` starting `classify:`).

**Per-channel classify jobs** (`classify/<watchJobId>-<time>`, with `entries`) are the 0.8.x form: they still run once (candidates become `pending` downloads) and are not created any more.

**Commands**
- `indexnode classify set <videoId> drama|not [--reason R]`: writes the decision (`by: "owner"`) and sets the job: `drama` -> `pending` (also overrules a rejection; creates the job if missing), `not` -> `failed` + permanent. A job that is leased, done or failed for another reason is left alone and reported.
- `indexnode classify list --rejected [--since 1d]`: the rejections (by `idx_classified`) with channel, title and reason.
- `indexnode classify requeue --source <id>`: that source's `pending` (not leased) downloads go back to `unclassified`; their stored decisions still apply. Existing pending downloads are otherwise never reclassified.
- `indexnode status` shows `unclassified` in the download queue line and a classify line with classified-today and rejected-today.
- Medusa's "Add to index" for one shared video still writes a `pending` download: a deliberate owner action.

## Download pre-check (0.12.0)

Download nodes with a search index (`index/search/head.yaml`, 0.11.0) and an SSCD model check a video before the full download. Medusa does not (it claims `pending` jobs only and leaves `duplicate` jobs alone).

1. **Metadata** (`yt-dlp --skip-download --write-info-json`), then **one section**: `--download-sections "*start-end"` with `-S res:360 -f "bv*+ba/b"`. The window is 300 s centred at 50% of `duration`, clamped to the video; a video of 300 s or less is sampled whole. (A window at 75% gave a false duplicate locally; the position is a setting.)
2. **Frames**: the node's frames step on the clip (about 230 frames per window), then its int8 SSCD, vectors normalised.
3. **Lookup** per frame: minus the frozen mean, asymmetric bit scan of all centers, top 100, exact cosine over those centers' members, best frame -> (upload, time, cosine). Member blocks are read once per (upload, center) per pre-check.
4. **Share** of an upload = the fraction of sample frames whose best match is in it with cosine >= tau (0.70). **Candidates are uploads**: there is no group lookup in the store (relations.json is per upload), so a drama with several copies splits its share.
5. **Decision**: top share >= 0.80 and |duration - matched duration| <= max(15% of the matched duration, 600 s) -> `duplicate` (the matched duration is that upload's `downloaded.json` `durationSeconds`; unknown means no skip). Top share 0.60-0.80, or >= 0.80 with another duration -> `partial` (another cut of the same drama: download and index as usual, record the match). Below 0.60 -> `new`. No index, no model, a failed sample or analysis -> `skipped` (download as before). Settings: `precheck.enabled|tau|skip-share|partial-share|duration-percent|duration-min|top-centers|window-seconds|window-position|ai-flag|index-recheck-minutes`.
6. **`canonical` decision** (canonical = Chinese audio only: only a zh/yue upload can be a drama's canonical copy, so one always comes through when every other known copy is non-Chinese): a visual duplicate whose speech is zh/yue while the matched upload is a dub (uploads.yaml `speechLanguage`, null = zh) is downloaded and processed fully, with `duplicateOf` set. **`duplicate` state** (the upload exists in the index with a metadata-only `download.zip`: downloaded.json has `duplicateOf`, info.json, description.txt, no video.mp4): the spoken language never changes the skip (a visual duplicate is skipped whatever its audio); it is recorded so the site can later point a user to the YouTube upload in their preferred audio: the job and precheck.json carry `speechLanguage`, `dubbed`, `languageSource`, the metadata hint (`duplicateSpeechLanguage|Dubbed|LanguageSource|MetadataLanguage`, `duplicateUrl` on the job; `speech` and `youtube: {id, url}` in precheck.json). The job is rewritten with `idx_state=duplicate`, `duplicateOf`, `duplicateShare`, `finishedAt`, `nodeId`, no `lastError`, no attempt counted, and the lease is released. Terminal: not `failed`, never retried, never claimed, no comments or step jobs, no video. Status counts it (`queue.download.duplicate`).
7. **Search index cache**: `vN/` is cached on the node; head.yaml is re-checked with a conditional GET at most every 10 minutes.

**Language/dub in the pre-check (0.12.0):** `speech.speechLanguage` and `speech.dubbed` come from SenseVoice language ID on about 60 s of the sample's audio, taken from the middle of the clip: Silero VAD speech segments, each recognised, the majority language by speech time wins (Cantonese counts as zh), dubbed = the majority is not zh/yue. The models are downloaded on first use like the others (per-file lock). `speech.speechSource` is "sensevoice", or "metadata" with `speech.fallbackReason` when the model could not be used (no model, download failed, auto-download off, nothing recognised): then speechLanguage/dubbed are the metadata hint. The YouTube metadata is recorded either way as `speech.metadataLanguage` with `speech.languageSource` (a hint only: too sparse to be the flag, about half of its dub flags were wrong on the corpus), by this rule in order: (1) the audio format whose `format_note` says "original" or "(default)" (`format-original`); (2) else the one language all audio formats share (`format-only`); (3) else the video's `language` (`video`); (4) else null / `none`. Also `speech.segments`, `speech.speechSeconds`, `speech.audioSeconds` and `seconds.speech`.

**`index/videos/<id>/precheck.json`** (loose blob; written for every upload checked, duplicate or not): `{ "v": 1, "id", "at", "decision": "duplicate|partial|new", "reasons": [...], "downloaded": bool, "top": [{ "upload", "share", "bestCosine", "bestTime", "frames" }] (at most 5), "window": { "start", "end", "length" }, "frames", "noHit" (frames below tau), "indexVersion", "settings": {...}, "video": { "duration", "claimedHeight", "title", "channel", "channelId", "uploadDate", "subtitles": [...], "autoCaptions": [...], "audioTracks": [...] }, "speech": { "speechLanguage", "dubbed", "speechSource": "sensevoice|metadata", "fallbackReason", "metadataLanguage", "languageSource", "segments", "speechSeconds", "audioSeconds" }, "ai": { "flag", "score", "model": "ai-frames-v5", "threshold", "flagMax0", "flagMax1", "flagStrict" }, "seconds": { "frames", "sscd", "lookup", "lookupScan", "lookupRead", "lookupScore", "ai", "sampleDownload" }, "node", "version" }`. `downloaded.json` (download.zip's summary) gets `precheck`: `{ "decision", "match", "share", "cosine", "indexVersion", "aiScore", "ai" }`, or `{ "decision": "skipped", "reason" }`.

**Language**: from yt-dlp's fields (chosen audio track language, else `language`); `dubbed` = not Chinese. TODO: SenseVoice language ID on the sample audio.

**AI flag**: logistic regression on each normalised SSCD frame vector, p = sigmoid(((x - mu) / sd) . w + b), model `ai-frames-v5` since 0.13.123: two embedded probes (each 1537 little-endian f32: mu[512], sd[512], w[512], b), the one trained on the verdicts only and v3; the drama score is the higher of the first's mean p over the 60 sample frames and v3's mean p minus 0.09. `ai: true` when the score >= `precheck.ai-flag` (default 0.45, i.e. v5 >= 0.45 or v3 >= 0.54). Since 0.13.120 the flag only nominates the upload for the AI review (`ai review`), which decides; 0.54 (`flagStrict`) is recorded too. Stored copies of earlier defaults (0.479, 0.62 / 0.529, 0.54 / 0.488) follow the v5 defaults. The flag does not stop the download or processing; it lets later steps (e.g. a high-resolution download) exclude AI dramas. `indexnode ai score` writes the same score for processed uploads from their stored sscd.zip into `videos/<id>/ai.json` (`{ v, id, model, score, flag, flagStrict, threshold, frames, sampled, sample, at }`). `describe.json` no longer has `aiGenerated` (describe-8).

## Outputs: `index/videos/<jobId>/`

**Download stage:**
- Files:
  - `video.mp4`: a block blob, uploaded with Put Block and Put Block List in 8 MiB blocks.
  - `info.json`: yt-dlp's `--write-info-json`, without the comments.
  - `description.txt`: the video description, in plain text.
  - `thumb.jpg`.
  - Subtitles:
    - `subs/<lang>.vtt` for uploaded subtitles: the Chinese set (`zh`, `zh-Hans`, `zh-Hant`, `zh-CN`, `zh-TW`, `zh-HK`) and every `en` / `en-*` key listed under `subtitles` in the info JSON. Requested by exact key, never by pattern.
    - `subs/<lang>.auto.vtt` for the original-language automatic captions only (`zh-orig`, `en-orig`), never YouTube's machine translations. `downloaded.json` may carry `subsFailed` (Medusa): tracks that were wanted but could not be fetched; that never fails the job.
    - Missing subtitles are not an error.
- Then, written last, `downloaded.json`: `{ "v": 1, "bytes", "height", "durationSeconds", "vcodec", "acodec", "formatId", "audioLanguage", "audioNote", "audioTracks": [{ "language", "note" }], "subs": ["en", "zh-Hans.auto", ...], "embeddable": true, "nodeId", "at" }`. The audio is the original-language track when YouTube offers several (dubbed tracks are listed in `audioTracks`, not downloaded). `embeddable` comes from yt-dlp's `playable_in_embed`; the viewer plays embeddable videos through YouTube's IFrame player with our own subtitles, and falls back to the stored copy otherwise.
- Then the node creates, for the same `jobId` and only where they don't exist yet:
  - the `process` job, with the default steps;
  - the first `comments` job, due at once.

**Process stage:**
- `frames/`, `keyframes/`, `sscd/`, `clip/` chunk sets (see above); before 0.5.0 `frames.json`, `sscd.f16`, `clip.f16`: `[{ "t": seconds, "kind": "scene"|"tick" }]`, with scene changes at `scene>0.3` plus a tick every 1 s. Extract in parallel segments, one ffmpeg process per physical core. A single ffmpeg uses only about 4 cores; segmenting made it 12.5× faster on a 16-core machine.
- `sscd/NNNN.f16` (was `sscd.f16`): N×512 float16, L2-normalised SSCD (`sscd_disc_mixup`) descriptors, where row i matches frame i.
- `compact.mp4` (from `compress`): its duration must be within 1 s of the original, and it must decode end to end. When `keepOriginal` is false, delete `video.mp4` after `processed.json` is written.
- `asr/<model>.zh.vtt` and `asr/<model>.zh.json`, from `transcribe`.
- Then, written last, `processed.json`: `{ "v": 1, "steps", "frames", "model", "asrModel", "speechLanguage", "dubbed", "ocrCues", "originalBytes", "compactBytes", "nodeId", "seconds", "at" }`.

A stage's marker (`downloaded.json`, `processed.json`) is the only signal that its outputs are complete.

## One zip per stage (IndexNode 0.10.0 / Medusa 1.9.0)

Per drama `index/videos/<id>/` holds `video.mp4` (and `compact.mp4`) as blobs plus one standard zip per stage: `download.zip`, `frames.zip`, `sscd.zip`, `thumbs.zip`, `transcribe.zip`, `ocrsubs.zip`, `cast.zip`, `sync.zip`, `describe.zip`, `translate.zip`, `comments.zip`. About 12 files per drama, not about 430. The per-file paths of "Outputs" above are unchanged: they are the **member names** (`frames/0003.mjpeg`, `cast/clusters.json`, `info.json`). Each file maps to exactly one stage zip:

| zip | members |
|---|---|
| download | info.json, description.txt, thumb.jpg, subs/ (downloaded.json is not a member: it is the zip's `idx_summary`) |
| frames | frames/, keyframes/ |
| sscd | sscd/ (sscd/frames/NNNN.json are the frames indexes as the sscd pass rewrote them; frames.zip is never patched) |
| thumbs | thumbs/ (the 2 MB chunk limit is gone: the zip may be ghosted) |
| transcribe | asr/ |
| ocrsubs | ocr/ |
| cast | cast/ (face crops joined, see below) |
| sync | sync.json |
| describe | describe.json |
| translate | subs/ai/ |
| comments | comments/ |

**Format.** A standard zip: real CRC-32, members **stored** (no compression), zip64 when a size, offset or count needs it; it opens in any zip tool. Written **whole, once, by its own stage**, and never patched: one upload (Put Blob, or Put Block + Put Block List with the metadata in the same call), no appends, no leases, no second writer. A rerun writes a new whole zip over the old one from the node's local copy; the comments rounds and partial redos merge the members they did not rewrite into the new zip. Block ids carry no meaning, so Nexis ghosting costs nothing.

**Completion.** The zip's existence is the completion signal. `downloaded.json` and `processed.json` are no longer written; readers use download.zip and its summary (`downloaded.json` reads as that summary, `processed.json` as a view of the frames and transcribe zips' metadata).

**Needs** are zips: sscd/dino/clip/thumbs need `frames.zip`; cast needs `frames.zip` + `sscd.zip`; sync needs `transcribe.zip` + `ocrsubs.zip`; describe needs `transcribe.zip`, `ocrsubs.zip`, `cast.zip`; translate needs `describe.zip`.

**Blob metadata on every zip** (HTTP headers, so ASCII; under Azure's 8 KB; a Put keeps neither metadata nor tags, so every write sends all of both):
- `idx_v`: the stage's format version (1).
- `idx_sha256`: SHA-256 of the zip.
- `idx_inputs`: SHA-256 of the input zips' `idx_sha256` values (in the order of Needs, "-" for a missing one): a stage is stale when it differs from the inputs' current fingerprint. download has no inputs.
- `idx_node`, `idx_at`: who wrote it and when.
- `idx_summary`: compact JSON, non-ASCII as \uXXXX. download: the former downloaded.json (duration, height, embeddable, audio language and tracks, subtitle tracks, network, origin ...); describe: `titleEn`, `leads`; transcribe: the ASR model. Over the limit it falls back to `{}`.
Listing `index/videos/<id>/` with `include=metadata` returns every stage's summary of a drama in one call.

**Cast crops.** `cast/cand_[hs_]C_K.jpg` are no longer one file each: per 10-minute chunk of the drama `cast/crops/NNNN.jpgs` holds the whole JPEGs back to back, `cast/crops/NNNN.json` is `[[off, len], ...]`, and `cast/crops/map.json` maps `cand_C_K` to `[chunk, index]`. IndexNode's reads keep the old names (the store turns a read of `cast/cand_0_3.jpg` into the slice); the publish step and describe's poster sheets read them the same way.

**Reading.**
- Pipeline nodes download the zips they need into their cache (a zip of at most 64 MB; `WholeZipLimit`) and read members locally.
- Tools and the site range-read one member: Get Blob Properties (size, ETag), the end record, the central directory, the member, each range request with `If-Match: <etag>`. A 412 (the zip was rewritten) restarts the read once from the new ETag.
- Ghosts: both modes go through the Nexis touch and restore first (`Tools/NexisAccess.cs`), as for any big blob.

**Writing.** A stage writes its files into the node's local folder as before; when the stage finishes for the drama the whole zip is built, hashed and uploaded with its metadata, and only then is the step marked done. A failed or released step discards what it staged. Medusa 1.9.0 writes `download.zip` + `video.mp4` the same way (same members, same metadata, same summary): video.mp4 first, download.zip last. For the library store-to-index path download.zip is created with `If-None-Match: *` after video.mp4 is uploaded; a 409/412 means the drama is already in the index and nothing is replaced. A drama with a video and no download.zip is half-written, never complete.

**Switch-over: no live transition, no node reads both layouts.**
1. Stop all nodes (`indexnode control`).
2. Put the **0.10.0 binary** on one node (not the hexad host); `repack` exists only in 0.10.0 and it is a one-shot command, not the node loop, so it runs fine on that machine while every node is stopped (the node's service stays stopped; run it from a shell with the node's config/SAS). Then run `indexnode repack --dry`, then `indexnode repack --delete-loose` (`--videos id,id` for some dramas, `--parallel N`, default 2). Per drama it downloads the loose files of each stage (restoring ghosts), builds the stage zips with their metadata, uploads them, re-reads the uploaded zip by ranges and compares the member list, sizes, CRCs and the stored hash with the loose files, and only then deletes the loose files. The retired `dino/` files, `processed.json` and `downloaded.json` are deleted, not packed. The optional `clip/` files stay loose, outside the zips. A drama with all its zips verified and no loose files is skipped, so an interrupted run resumes; a drama whose zip fails verification keeps its loose files and the command exits 1.
3. Release IndexNode and Medusa with the new layout; `indexnode status` prints `Layout: N repacked, N loose, N mixed`.
4. Resume. A 0.10.0 node **refuses to process a drama that still has loose files** (loose, or mixed: zips and loose files): its jobs stay pending, the log says so once and the status lists it.

## Cue shaping (no "bunching")

Every subtitle track we write or serve: our transcript, OCR, uploaded or automatic YouTube subtitles, and AI translations. Each goes through one shaping pass so the subtitles stay **incremental**: short cues that follow the speech, never one cue that piles up a paragraph over many seconds and then drops away. On the test drama, the transcript had 47 cues over 7 s (the longest 26 s and 85 characters); the burned-in OCR had none.

- **Limits:**
  - Duration: at most 6 s per cue (aim for about 1.5-4 s), at least 0.7 s.
  - Chinese: at most 18 characters per line and 2 lines.
  - English and other Latin scripts: at most 42 characters per line and 2 lines.
  - Cues never overlap.
- **Splitting a long cue:**
  1. Split at sentence punctuation (。！？…), then at clause punctuation (，、；：), then by the per-character or per-word timings (SenseVoice gives them; Whisper gives word times).
  2. Each piece takes the time of its first and last character.
  3. Without timings, share the cue's time out in proportion to the characters.
  4. Never cut inside a name from the drama's glossary.
- **Rolling YouTube auto-captions** (each cue repeats the previous line plus new words): keep only the new words per cue, then shape as above.
- **Gaps:** a cue may be held up to 0.5 s past its end for reading time, but never into the next cue. Silence longer than 1.5 s shows nothing.
- **Check:** every written track records `{ "cues", "over6s", "overChars", "overlaps" }` in its JSON sidecar, all 0 after shaping. A non-zero count is a bug.

## Other subtitle languages (later)

- Subtitles beyond Chinese and English are **AI translations made on demand**, for subscribers only, never ahead of time. The first request for a (drama, language) makes it; later viewers get the cached copy.
- **Translate from the Chinese text**, which is the burned-in OCR or else our transcript, not from the English subtitles, which are already a translation. Give the model the drama's glossary: character names with their chosen spellings, places and titles, so names come out the same in every line and every language.
- **Batches:** a few hundred cues per call with their neighbours for context, never one call per line. Keep cue times, and only change the text.
- **Cache:** `index/videos/<jobId>/subs/ai/<lang>.vtt` plus `<lang>.json` (model, glossary version, when, who asked). Redo it only when the Chinese text or the glossary changes.

## People and names (actors)

Actor names come from noisy evidence, and comments especially misspell them. So a person's name is **voted on**, never taken from one source.

- **A person** is a face identity across dramas: `index/people/<personId>.json` holds:
  - `faces`: a few ArcFace centroids, one per drama cluster, so the same actor in a new drama is matched by face similarity, same-person threshold 0.5;
  - `dramas`: `[{ "jobId", "cluster", "character", "role" }]`;
  - `names`: the candidate names with their votes.
- **Name candidates:** `{ "zh", "pinyin", "en", "votes": { "credits", "description", "title", "comments", "other" }, "examples": [ { "source", "jobId", "text" } ] }`.
  - **Where votes come from:**
    - credits OCR (主演, 饰…), the strongest;
    - the upload's description;
    - other uploads' titles;
    - comments ("the male lead is …", "X's acting…").
  - **Linking a mention to a person:**
    - A mention tied to a role (male lead, female lead, the villain) or a character name counts for the person who plays that role in that drama.
    - A mention tied to nothing counts only when the drama has a single plausible person (e.g. the comment names the lead's character).
- **Merging spellings before counting:** convert to simplified (OpenCC); then treat these as the same name:
  - names with the same pinyin (homophone typos: 张若男 / 张若楠);
  - names one character apart, when the other characters and the person agree;
  - romanisations equal after removing spaces, hyphens and case (Zhang Ruonan / Zhang Ruo Nan);
  - a known stage name or English name the sources pair with the Chinese one.
  
  Keep every spelling seen as an alias with its own count, so a common misspelling is still searchable.
- **Choosing the name:** each source counts with a weight: credits 5, description 3, other titles 2, a comment 1, and at most 1 per comment author per drama. The name with the highest weighted total wins when it has at least 3 points and leads the runner-up by 2× or more. Otherwise the person shows as unconfirmed, with the top two candidates.
  - Votes add up across every drama the person appears in, so a well-known actor converges quickly.
- **Extraction:** the AI step on the desktop node reads each drama's comments in batches, never one call per comment. It outputs `{ comment id, name as written, the role, character or "unknown" it refers to, quote }`, and the votes are counted in code, not by the model.
- Don't guess an actor from a face with a model: names come only from text evidence. Faces only link people across dramas.

## Cover and portrait expression rule

Every cover image (`cover/lead1.jpg`, `cover/lead2.jpg`) and every cast portrait must show a **flattering expression**: eyes open and roughly toward the camera, mouth closed or a slight smile. Reject mid-speech, shocked or startled, crying, grimacing, blinking and closed eyes.

- The batched vision call scores every candidate head shot and every poster-sheet frame 0-10 (`describe.json` `expression`: `{ "<clusterId>": [..], "poster": [..] }`, in sheet order). For a two-shot the score is the weaker of the two faces. The score is the decider; a candidate needs at least 6.
- The pick is the best score inside the allowed window, combined with the existing rules: the start window first, widened to the first half only when nothing there scores 6; never the last 25% of the video; masked faces never; watermarked frames never. Ties go to the model's own pick, then to candidate quality. When no candidate qualifies, a cast portrait keeps the cast stage's portrait and a lead cover or `together.jpg` is left out.
- Cast portraits choose among `cast/cand_hs_<cluster>_<k>.jpg` head-shot candidates the same way.

## Nodes

- **Medusa (Android):** runs `download` only. It can also add followed sources (below), which is a blob write, not processing.
- **Desktop node:** runs any of `download`, `process` and `comments`, chosen per run.
  - Its parallelism is settable: `--workers N` for independent workers (each takes the best waiting job across all the node's stages, with its own lease), and `--threads N` for the CPU budget, split evenly across the workers (or `--worker-threads N` per worker). It also carries the tools: `enqueue` (URLs or a playlist, with `--max-height` and `--format`), `status` (counts per stage and state), and `requeue` (failed back to pending).
- **Desktop node:** runs `watch`, `process` and `comments` (and `download` when told to), and is the only node that uses AI (see AI credentials).
- **Adding sources from either app:** a playlist or channel URL given to Medusa (share it to Medusa, or paste it under Index node → Sources) or to `indexnode sources add <url>` becomes a `watch` job. The node that adds it doesn't have to poll it; whichever node runs `watch` does. `indexnode sources import <channels.json> [--every 1d]` adds many channels at once (used for the Watch Later seed).
- **Run limits** (both apps; set locally, or remotely per node in `control.json` → `nodes.<nodeId>`, which wins):
  - `budget`: how many more jobs (downloads, for Medusa) the node may finish; it counts down, and at 0 the node stops claiming and says so in the registry (`state: "budget spent"`). Unset = no limit. Medusa's existing daily cap stays as a separate limit.
  - `schedule`: a 5-field cron expression in the node's local time plus a `window` (e.g. `"0 1 * * *"`, `"3h"`): the node claims new jobs only inside a window that started at a cron time; jobs already claimed finish. Unset = any time (Medusa still applies its Wi-Fi/charging conditions).
  - Desktop flags: `--budget N`, `--schedule "<cron>" --window 3h` (the existing `--max-jobs` is a per-run limit and stays); `indexnode config set budget|schedule|window`. Medusa: the same three in the Index node settings.
- **AI credentials (desktop node only):** an OpenAI-compatible endpoint: `ai.baseUrl`, `ai.key`, and model names `ai.textModel` and `ai.visionModel`, and `ai.api` (`chat`, `responses` or `auto`, the default: chat, and a model that answers `unsupported_api_for_model` is retried once on the OpenAI Responses API and remembered for the run). Set with `indexnode config set ai.base-url|ai.key|ai.text-model|ai.vision-model|ai.api <value>` (stored in the user-only config file), or per run with `--ai-base-url`, `--ai-key`, `--ai-text-model`, `--ai-vision-model`, `--ai-api`, or the environment (`INDEXNODE_AI_BASE_URL`, `INDEXNODE_AI_KEY`, ...); flag > environment > config. The key is a secret like the SAS: never logged, redacted in output. On the hexad host the endpoint can be hexad's gateway (`http://localhost:5210/v1`, no key). Steps that need AI (later: merging subtitle text and transcript, naming the cast, checking doubtful OCR lines) are skipped, not failed, when no AI is configured, and `processed.json` lists them under `skipped`. AI calls are always batched, never one per line or frame.
- **Rate limits:** wait 20–40 s, random, between YouTube downloads. After a bot block or a 429 a node with no rotate command backs off for an hour (`network.bot-backoff`); with one, it rotates its exit instead:
  - **Rotating the exit on a bot block (0.13.209):** the job line is written as before (pending, no attempt counted), then the node runs `network.rotate-command` (through the shell, stdout and stderr captured, one log line with the last output line, e.g. the new exit). Exit 0 means the exit changed: the sample and download stages both wait `network.bot-retry` (60 s) and run again. A failure or a timeout (`network.rotate-timeout`, 120 s) parks the node `network.bot-park` (15 min). `network.bot-park-after` (3) blocks within `network.bot-park-window` (15 min), rotates included, also park for `network.bot-park` instead of rotating; the log says `N bot blocks in M min: parking P min`. Only one rotate runs at a time per node: a second lane blocked while it runs waits for its result and starts none, and a block from a job that started before the last rotate only waits the retry. A block that arrives while the node is parked leaves the park as it is.
  - Settings (`indexnode config set <key> <value>`; an empty value clears one; the environment variable wins over the config): `network.rotate-command` / `INDEXNODE_ROTATE_COMMAND` [none], `network.rotate-timeout` / `INDEXNODE_ROTATE_TIMEOUT` [120, seconds], `network.bot-retry` / `INDEXNODE_BOT_RETRY` [60, seconds], `network.bot-park-after` / `INDEXNODE_BOT_PARK_AFTER` [3], `network.bot-park-window` / `INDEXNODE_BOT_PARK_WINDOW` [15, minutes], `network.bot-park` / `INDEXNODE_BOT_PARK` [15, minutes], `network.bot-backoff` / `INDEXNODE_BOT_BACKOFF` [60, minutes: the park when no rotate command is set].
  - Counters since the process started, on the node's registry record and in the exit summary line (`bot blocks: N, rotates: N, parks: N`): `botBlocks` (every block seen, a lane that joined a running rotate included), `rotates` (rotate commands that exited 0), `parks` (parks of any cause). They are absent until the first block. The registry state is `backoff` while a retry wait or a park is in the future.
- **The SAS URL is a secret.** Store it in the app's private storage, Android Keystore-backed on the phone, or a user-only config file or environment variable on the desktop. Never log it; redact `sig=` in all output.

## Control and node registry

**Global control:** `index/control.json` is one small blob that every node obeys, downloaders and processors alike.

```json
{ "v": 1, "mode": "run", "stages": { "download": "run", "process": "run", "watch": "run" },
  "nodes": { "<nodeId>": { "budget": 50, "schedule": "0 1 * * *", "window": "3h" } },
  "message": "optional note", "changedAt": "2026-11-13T20:00:00Z", "changedBy": "owner" }
```

The `mode` field applies to all stages; `stages` overrides it per stage. Each takes one of three values:
- `run`: work normally.
- `drain`: finish the jobs already claimed, but claim nothing new.
- `stop`: stop at once. Kill the running yt-dlp and ffmpeg, release every lease **without counting an attempt**, clean up local temp files, and stay idle.

The effective setting for a stage is the stricter of `mode` and `stages.<stage>`. A missing `control.json` means `run`.

Nodes re-read it at least every 30 s, at each lease renewal, with a conditional GET (`If-None-Match` on the ETag). They also re-read it before claiming any job. A change takes effect within 30 s. While stopped or drained, a node keeps polling and resumes on its own when the file says `run` again.

Write it with `indexnode control run|drain|stop [--stage download|process] [--message ...]`.

**Live store-op limits (0.13.155):** `"storageLimits": { "maxPerMin": 1000, "steps": { "actors": 600 } }` at the top level applies to every node; `nodes.<node>.storageLimits` (node id, node name or `prefix*`) to one node and wins per field. A set field replaces the node's config `StorageBreaker` value while it runs; removing it goes back to the config. Set with `indexnode control storage-limit <key> <n>|off [--node ...]`.

**Node registry:** every node keeps `index/nodes/<nodeId>.json` up to date. It writes the file at start, every 60 s, and on any change:

```json
{ "v": 1, "nodeId": "lancecm1-a1b2c3", "name": "lancecm1", "kind": "desktop" | "medusa",
  "version": "0.1.0", "platform": "windows-x64", "stages": ["download", "process"],
  "jobs": { "download": 1, "process": 2 }, "threads": 16, "conditions": "wifi+charging",
  "state": "working" | "idle" | "draining" | "stopped" | "backoff" | "offline",
  "control": "run", "running": [ { "jobId": "...", "stage": "process", "step": "sscd", "progress": "42%", "startedAt": "2026-11-13T20:00:00Z" } ],
  "traffic": { "totals": { "youtubeIn": 0, "storageRead": 0, "storageWrite": 0, "aiOut": 0, "aiIn": 0, "otherIn": 0 },
               "hours": [ { "hour": "2026-11-14T06:00Z", "youtubeIn": 0, "storageRead": 0, "storageWrite": 0, "aiOut": 0, "aiIn": 0, "otherIn": 0 } ] },
  "lastSeen": "2026-11-13T20:00:30Z", "startedAt": "..." }
```

- `traffic` (0.5.1): bytes the node moved since it started, plus the last 48 hourly buckets (UTC hour start). youtubeIn = yt-dlp output files (video, subtitles, info, thumbnail, comments); storageRead/storageWrite = blob request and response bodies; aiOut/aiIn = AI request and response bodies; otherIn = models and tools. `status --json` adds lastHour and last24h sums per node.
- `firstSeen`: when the node first registered. A node's record is never deleted or reset: at start the node loads its previous `traffic` and `firstSeen` and keeps adding, and the record stays after the node stops, so its usage stays visible.
- `placement` (detected at start, refreshed daily): `{ provider: "azure"|"unknown", region, vmSize, zone, source: "imds"|"env", reason (when unknown: timeout, refused, 404), storageRttMs (median TCP connect over 5 tries to the storage host), sameRegionAsStorage, checkedAt }`. IMDS is `GET http://169.254.169.254/metadata/instance?api-version=2021-02-01` with `Metadata: true`, 2 s, no proxy. Container Apps has no IMDS: set `INDEXNODE_REGION`. The storage region is `storage.region` (default westus2); `sameRegionAsStorage` tells the admin page whether this node's storage reads are free or billed egress.
- `instance` is a per-process GUID of the last writer. A name given with `--node-name` / `INDEXNODE_NODE_NAME` is the node id itself. When a record's `lastSeen` is under 2 minutes old and its `instance` differs, a starting node warns, still runs, and `instances` (`{ guid: lastSeen }`) lists every live process.
- Pack covers (0.5.2): `cover/lead1.jpg` (female lead) and `cover/lead2.jpg` (male lead) only; there is no together cover. Separate 9:16 crops at 360x640, no text, no compositing, with `drama.json` `cover: { lead1, lead2 }`, each `{ file, t, window, cast, focus: [x, y] }`, where `focus` is the face centre as fractions of the cover image (0..1). The app shows them side by side as a 16:9 card, each panel an 8:9 crop centred on `focus`, with a thin gutter. A lead without a flattering shot is omitted. Lead shots are unmasked, picked by the vision expression score (see the expression rule); crops centre on the face box. Covers come from before the spoiler cutoff: the start window first, widened to the first half only when needed, never the last 25%.
- A node writes `state: "offline"` when it shuts down cleanly. Any node whose `lastSeen` is more than 5 minutes old counts as offline.
- `indexnode status` lists every node: its kind, the stages it handles, its parallelism, state, running jobs, and last seen. Then come the queue counts and the control state.
- The tag `idx_kind=node` on these blobs lets them be found by tag.

## Step jobs (0.5.0)

Processing is split into one job per step: `jobs/<step>/<jobId>.json` for `sscd`, `clip`, `transcribe`, `ocrsubs`, `cast`, `sync` and `describe`, with the same `idx_stage` (= the step), `idx_state`, `idx_added`, `idx_due` tags and the same leases, attempts and retries as every other job. Steps run in parallel on different workers and nodes, retry independently and show up per step in the status (`queue.<step>`, `--status-out`).

- **Creation:** the `download` stage creates all seven step jobs at once (only where they do not exist). A legacy `process` job still works: a node that claims it creates the missing step jobs and finishes it (compatibility fan-out; a `process` job with `compress` in `steps` still runs as before).
- **`needs`:** a job lists video files (relative to `videos/<id>/`) that must exist first: `sync` waits for `asr/sensevoice.zh.json` and `ocr/lines.json`; `describe` also for `cast/clusters.json`. A node that finds a needed file missing leaves the job `pending`, releases the lease and pushes `idx_due` 2 minutes ahead (no attempt is counted).
- **Frames are decoded once, by the `frames` step, and stored as AV1 chunks** (0.5.0). `sscd`, `clip` and `cast` (and the poster) decode the stored chunks with ffmpeg instead of the video; `sscd` and `clip` wait for `frames/manifest.json`, `cast` also for `keyframes/manifest.json` (`needs`). `ocrsubs` and `transcribe` still read the video; the cast credits OCR too. Every chunk blob is a big blob: touch and hydrate it before reading (Nexis), like `video.mp4`.
- **Frame chunks** (`frames/`): one chunk per 10 minutes of video (`NNNN` = floor(time / 600 s), four digits), 1 fps.
  - `frames/NNNN.mp4`: AV1 (SVT-AV1, preset 8, `-g 10`: a key frame every 10 frames, so one frame needs at most 10 decoded), yuv420p, 360 px short side (360x640 for portrait; the long side is even), CRF 22 by default (setting `frames.crf`; measured on the test drama: median SSCD cosine 0.976 and p1 0.912 against the original, about 6.4 MB per 10 minutes).
  - `frames/NNNN.json`: `{ "v": 1, "chunk", "start", "width", "height", "codec", "encoder", "preset", "crf", "gop", "fps", "frames": [{ "i", "t", "pts", "spans": [[start, end], ...], "rep" }] }`. `i` is the frame's number over the whole video, `pts` its position in the chunk file (seconds, 1 fps), `t` the video time. **Pruned frames are not stored in the first pass; their time goes into the spans of the kept frame they resemble.** A kept frame can stand for several separate moments, so `spans` is a list (touching spans are merged). `rep` is set (to the frame it stands for) on a frame the second, SSCD pass pruned: that frame stays stored (it was already embedded) but `sscd/keep.json` lists the rows to use and its spans moved to the `rep` frame.
  - `frames/manifest.json`: `{ "v": 1, "kind": "frames", "container": "mp4", "codec": "av1", "chunkSeconds": 600, "width", "height", "crf", "count", "chunks": [{ "chunk", "start", "frames", "bytes" }], "extra": { "sampled", "fps", "gop", "pruning": { "grid", "lookback", "kept", "of" } } }`. Written last: its existence means the set is complete. From 0.8.3 it also has `"framesVersion": 2` (absent = 1: bars not cropped), `"crop": { "top", "bottom", "left", "right" }` (pixels cut from the scaled frame, all 0 when none; `width`/`height` are the cropped size) and `"source": { "width", "height", "scaledWidth", "scaledHeight" }` (the video size, and the stored size before the crop: a stored-frame pixel maps to the source as `(x + left) * width / scaledWidth`).
  - **Black bars (0.8.3):** frames are stored whole, bars and all. The `frames` step records the fixed bar box in `frames/manifest.json` (`crop` { top, bottom, left, right } in stored-frame pixels, zeros when none; `cropRule` = `Bars.RuleVersion`, 3; `framesVersion` 2; `source` sizes). Rule (`Bars.Detect`): 24 frames sampled evenly between 5% and 95% of the duration at the stored size; an edge row/column is a bar when its mean luminance is below 20 (0-255) in at least 80% of the samples, where a row is bar in a frame when at least 70% of its pixels are below 20 (subtitle strokes cover a minority of a row, so subtitle rows inside a bar count as bar); a side pair is recorded only if it covers at least 2% of that dimension and at least 20% would remain; the cropped size is kept even. Only `sscd` uses the box: it crops each stored frame by it, then resizes to short side 288 (`Sscd.InputSize`). A job whose manifest has no `cropRule` (or an older one) gets the box computed from its stored frames when `sscd` runs, and the manifest is updated; no `frames` redo. Thumbs, cast, subtitles and `ocrsubs` are unchanged.
  - **Opt-in steps:** `dino` (DINOv2-small vectors) and `clip` are not part of ingest: not in `DefaultSteps`, no step job is created for them on download, and `processed.json` does not wait for their outputs. Duplicate removal uses SSCD (0.88 within an upload, 0.80 across the uploads of a drama group).
- **Pruning (30 s look-back):** (1) before embedding, in the `frames` step: each 1 fps frame gets a colour-grid fingerprint (frame at 36x64 in Lab: an 8x4 grid of mean Lab values, plus a 128-bin hue 8 x chroma 4 x lightness 4 histogram per quadrant); a frame whose fingerprint distance (mean grid L1 in units of 20 Lab, averaged with the mean histogram L1) to a kept frame of the last 30 s is below `prune.grid` (default 0.08, about 19% of the frames on the test drama) is not stored, and its second joins that frame's spans. (2) after embedding, in the `sscd` step: a row whose SSCD cosine to a kept row of the last 30 s is at least `prune.sscd` (default 0.9) is marked pruned (`sscd/keep.json`: `{ "keep": [rows], "rep": [row each stands for] }`). Settings: `frames.crf`, `prune.grid`, `prune.sscd`, `prune.lookback` (`indexnode config set <key> <value>`).
- **Keyframe chunks** (`keyframes/NNNN.mp4`, `.json`, `manifest.json`): the decoded key frames of the video, in time order, at full size (480x854 for the test drama), **AV1 all-intra** (SVT-AV1 `-svtav1-params keyint=1`; `-g 1` is ignored by SVT-AV1 and writes a 161-frame GOP), so any one can be decoded on its own. The step checks with ffprobe that every packet is a key packet and fails otherwise. The index has `i`, `t` (video time) and `pts`, no spans.
- **Vector chunks:** `sscd/NNNN.f16` and `clip/NNNN.f16`: float16 rows, L2-normalised, row i matching `frames[i]` of `frames/NNNN.json` with the same chunk name (every stored frame has a row). `sscd/manifest.json` and `clip/manifest.json`: `{ "v": 1, "step", "dim", "dtype": "float16", "normalised": true, "frames", "info": { "model", "inputSize" ... }, "chunks": [{ "chunk", "start", "rows" }] }` (the clip manifest's `info` is the old `clip.json`); written last. The `sscd` model is the static QDQ int8 one (`sscd_disc_mixup_int8_static.onnx`, per-channel, calibrated at 288x512) when it is in the tools folder, else fp32; never dynamic quantization (11x slower on CPU). Re-embedding with a new model reads the frame chunks and writes new vector chunks; no video decode.
- **Publish** joins the vector chunks (and the frame times) into the site pack's `sscd.f16`, `clip.f16`, `frames.json` as before; jobs made by 0.4 (top-level `frames.json`, `sscd.f16`, `clip.f16`) are still read.
- **Storage measured** on the 2.5 h test drama (9,080 s): frames 7,059 of 9,080 sampled kept, **81.0 MB** (CRF 22, 16 chunks); keyframes 2,519, **42.3 MB** all-intra. The `frames` step took 220 s with 4 threads. The SSCD cosine of a stored frame against the original is median 0.978, p1 0.939 (300 frames, int8 model).
- **`processed.json`** is written by whichever node finishes the last step (every step's output exists; `describe.json` is not required on a node without an AI endpoint).
- **Node stages:** `--stages sscd,clip,transcribe,ocrsubs,cast,sync,describe`, or `--stages process` for all of them (and legacy `process` jobs). `--workers N` sets the independent workers that serve all of them; `--threads` is split evenly across the workers. Control (`drain`/`stop`) of a step falls back to the `process` setting unless the step is set itself.
- A node's `steps` list (registry) also decides which step jobs it claims (a model step it lacks is never claimed).

## Picture sources (`stills`)

Every picture in a site pack (`cover/lead1.jpg`, `cover/lead2.jpg`, the cast portrait `cast/<id>.jpg`, each still in `cast[].stills[]`) records where it came from in a `source` object in drama.json, so it can be re-cut from a full-HD copy at the same moment and crop without re-choosing:

`{ "upload": "<video id>", "t": seconds, "crop": [x, y, w, h], "focus": [x, y] }`

- `crop` is the rectangle cut from the source frame, as fractions of the frame (0-1). A still is the whole frame: `[0, 0, 1, 1]`. A cover is its 9:16 window, a portrait its 4:5 head-and-shoulders window, as actually cut.
- `focus` is the face centre as fractions of the finished picture.
- `upload` is the upload the frame was taken from. When the drama group's HD copy is another upload, map `t` through `relations.json` (the offset between the two uploads) before cutting.
- Portraits where the stage's own `portrait_<id>.jpg` is the fallback have no `source` yet.


## GPU markers (0.6.0)

`index/gpu-ready/<step>.<jobId>` (step: sscd, clip or cast) is written by the node that finishes a video's `frames` step, for each of those step jobs that is still pending, **only while GPU routing is on** (0.8.6: `control.json` `gpu.hold` set, or that node's `--gpu-fallback`); by default none is written. GPU routing is off by default (0.8.6): CPU nodes claim sscd/clip/cast at once and no gpu-ready markers are written, so nothing wakes the GPU job. Turn it on for every CPU node at once, with no restart, by `indexnode control gpu-hold 30m` (`index/control.json` gets `"gpu": {"hold": "30m"}`); turn it off with `indexnode control gpu-hold off`. While it is on, a finished `frames` step writes the markers and a CPU node takes a marker-stage job only after it has been ready for the hold. A node's `--gpu-fallback <duration>` overrides the control file for that node (`--gpu-fallback off` forces no hold); a GPU node (`--gpu`) always claims its stages at once. Jobs that finished `frames` while routing was off have no marker: after switching it on, run `indexnode gpu markers` to write them. Body: `{"v":1,"step","jobId","readyAt"}` (first writer wins). A GPU node (`run --gpu`) deletes the marker when the job is done or has failed for good. A CPU node claims a marker-stage job only once `readyAt` (no marker: the later of `idx_added`, `idx_due`) is more than 30 minutes old. The marker count drives the Azure Container Apps event job (KEDA `azure-blob` scaler, prefix `index/gpu-ready/`).

## Public network (0.8.8 / Medusa 1.8.5)

Each node record in `index/nodes/<nodeId>.json` has an optional `network` object: `ipv4`, `ipv6`, `ipv6Prefix` (the /64, e.g. `2001:db8:1:2::/64`), `country`, `colo`, `checkedAt`, `since` (when this ipv4/ipv6 pair was first seen). IndexNode leaves `transport` and `vpn` out. Addresses come from Cloudflare's `/cdn-cgi/trace`, looked up per family (5 s each, one fallback endpoint). A node checks at start, every 30 minutes, and before claiming a download when the last check is older than 10 minutes.

A download job's attempt records `network` (`ipv4`, `ipv6Prefix`, `vpn`, `transport`) on success and on failure, and `videos/<jobId>/downloaded.json` carries the same object.

Optional cap: `control.json` `"downloads": { "maxPerIp": N }`. Absent, null or 0 means unlimited. Before claiming a download a node counts running downloads on OTHER nodes (lastSeen under 3 minutes old, not offline) with the same IPv4 or the same IPv6 /64, plus its own; at or over N it waits (no attempt counted, no back-off). Best effort: two nodes can race past the cap, and a storage read failure permits the download. `indexnode control --max-per-ip N|off` sets it; `indexnode status --json` shows each node's network.
