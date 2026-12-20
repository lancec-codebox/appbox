# The media table: every field, who writes it, who reads it

Azure Table `media` on nexisdrivewus2 (SAS: `config set-media-table-sas`, or `INDEXNODE_MEDIA_TABLE_SAS_URL`; hexad variable `NEXIS_MEDIA_TABLE_SAS_URL`).
This file is the registry: a release that adds, renames or stops writing a field updates it in the same commit (`MediaTableDocTests` fails when a
field the code writes as a query field is missing here).

## Partitions

| PartitionKey | RowKey | What a row is |
|---|---|---|
| `upload` | the upload id | one upload: its record sections, the query fields, the stage outputs, the drama number |
| `stage-<stage>` | the upload id | the latest run of one stage on one upload (the stage marks) |
| `member-<sourceId>` | the video id | one video a source (playlist or channel) listed: first seen, misses, gone (0.13.117) |
| `source` | the source id | one followed source: the counts of its last full listing (0.13.117) |
| `selftest-<id>` | test rows | `media selftest` scratch; the only partition anything deletes |

## `upload` rows

### Record sections (`s_<section>`, a JSON string each)

Every top-level section of the upload's `video.json` is one property. The writer is whoever writes `video.json` through `VideoJson.UpdateAsync`
(the row follows the blob in the same call: every section, plus `docRev`); the check service also merges `s_precheck` on each check (`PreCheckServer.RecordRowAsync`, 0.13.113).

| Property | Written by | Notes |
|---|---|---|
| `s_youtube` | download, sample (info.json, curated) | description also a flat field |
| `s_download` | download | |
| `s_<other>` | any other top-level section a writer puts in `video.json` | same rule, no query fields |
| `s_precheck` | sample check, check service, processing's fresh check | |
| `s_grouping` | group step | without `stretches` (those stay in `videos/<id>/stretches.json`) |
| `s_ai` | AI probe, `ai release-below`, `ai set` / the app's review pane (`POST /v1/ai/verdict`) | the verdict lives here |
| `s_speech` | transcribe | |

A section over 32,000 characters is not written; its name goes into `inBlob` and readers take that section from the blob.

### Query fields (flat; written with their section, `MediaRecords.Flat`)

| Field | Section | Since |
|---|---|---|
| `title`, `description` (cut at 32,000 chars), `channel`, `uploader`, `channelId`, `uploadDate`, `durationSeconds`, `duration`, `viewCount`, `likeCount`, `availability`, `playableInEmbed`, `subtitleLanguages`, `autoCaptionLanguages`, `subtitleFormats`, `audioLanguages`, `audioLanguage` | youtube | 0.13.37 |
| `seq`, `kind`, `joinUpload` | grouping | 0.13.37 |
| `groupedAt` | grouping | 0.13.111 |
| `checkDecision`, `checkMatch`, `checkGroup`, `checkAt` | precheck | 0.13.111 |
| `dupAt`, `dupOf`, `dupFoundAt` | precheck, grouping | 0.13.177: where a duplicate was caught (`sample`: a check of the sample, record `source` = `sample`; `preprocess`: processing's precheck on the downloaded video, record `source` = `stored-video`; records without a source: node `serve`/`precheck-service` = sample, else preprocess; `group`: the group step joined it to a drama), the upload it matched (`dupOf`), and when (`dupFoundAt`). Only on duplicates. |
| `aiFlag`, `aiScore` | ai | 0.13.37 |
| `aiVerdict`, `aiVerdictBy`, `aiVerdictAt` | ai | 0.13.115 |
| `aiVerdictReason` | ai | 0.13.116 |
| `aiReview` (`unsure` or `no-pictures`: the AI review left it for the owner; written by `ai review`) | ai | 0.13.120 |
| `speechLanguage` | speech (else youtube's language) | 0.13.37 |

Rows written before a field existed get it with `media reflat --section <section>` (from the row's own `s_<section>`; no blob read).

### Other properties

| Property | Written by | Read by |
|---|---|---|
| `docRev` | every `video.json` writer with the table | readers: a row with `docRev` and no `inBlob` mirrors the whole document |
| `inBlob` | same | readers (sections to take from the blob) |
| `<stage>` (`download`, `process`, `cast`, `group`, `actors`, ...: one per stage the queue engine runs) | stage marks on done (`StageMarks.DoneAsync`): the stored output `{v, mode, at, node}` | nothing in the node yet (the queue log is still the record of a stage) |
| `seq`, `seqBlob`, `seqPos`, `seqOff` | group step numbering (`SeqBlobs`): the position in the `data/seq/seq.N` append blob | `SeqBlobs` (skips a second append), `seq renumber` |
| `data` (`full` / `precheck`), `eligible` | `media import` only | `seq renumber` |

## `member-<sourceId>` rows (0.13.117)

Written only by the download service when it folds a refresh result (`DownloadService.FoldRefreshAsync`) and by the one-off `indexnode sources import-members`. A refresh makes the downloader list the whole source and hand the listing back; the
service reads this partition once (pages of 1000), compares in memory, and writes only the rows that change (batches of 100, one partition). Times are the storage server's (the queue append's Date), not a node clock.

| Property | Meaning |
|---|---|
| `firstSeen` | server time of the full listing (or the import) that first had the video; never rewritten |
| `lastSeen` | server time the video was last listed; written with a new row or a reset (a miss cleared), never on its own for every row of every listing |
| `misses` | 0, or 1 after one full listing without it; a second one sets `goneAt` (the value stays 1); listed again: back to 0 |
| `goneAt` | server time it was missing from two full listings in a row; the empty string when it is back (a merge cannot drop a property) |
| `unavailableAt` | 0.13.156: server time the upload was found no longer available (listing, sample or download failure, availability sweep, or gone from two full listings); the empty string when it is back |
| `unavailableReason` | yt-dlp's line or the listing's availability ("listed as private"); empty when back |
| `unavailableFrom` | where it was found: `listing`, `sample`, `download`, `sweep` or `gone-from-listing` |
| `availableAgainAt` | server time a later listing or sweep saw it available again (the marks above are then cleared) |
| `title`, `duration`, `channelId` | what the listing said |
| `pub`, `pubSource` | the publish time and where it came from (`listing`, `estimate`, `info`) |

Rules (owner, 2026-11-30): only a FULL listing can mark a member missing; a listing with fewer than 80% of the members now present is suspect (`shortListing`): nothing is marked missing from it; a result from a node older than 0.13.117
(the new videos only) adds members and never marks one missing. Leaving a playlist is not a takedown; a member gone from a channel source also sets `goneAt` and `goneFrom` on its `upload` row (when it exists).

## `stats-yyyyMM` rows (0.13.126)

One row per quarter hour (row key: the quarter's UTC start, `yyyy-MM-ddTHH:mm:ssZ`), written by the download service with one Insert Or Merge (`QueueStats.RecordAsync`), read by `GET /v1/stats` for the phone's graph. Flat integers only: `at` and the counts named in `QueueStats.Keys` (`unclassified`, `sampleWaiting`, `sampling`, `checkWaiting`, `downloadReady`, `downloading`, `heldAi`, `downloaded`, `duplicates`, `rejected`, `halted`, `failed`, `processWaiting`, `processing`, `processed`, `processHeldAi`, `describeWaiting`, `actorsWaiting`, `processFailed`, `sources`, `sourcesTrusted`, `sourcesHalted`, `listingsDue`). About 2,900 rows a month.

## `source` rows (0.13.117)

0.13.134: **every source has a row**, listed or not. The download service writes the settings (`priority` ... `maxHeight`) from the source's queue entry whenever they change (one read of the partition at its start, then batches of the changed rows only) and reads the walk's order from them; a row without `lastFullAt` is a source never listed in full.

One merge per full listing (the import writes `kind`, `name`, `present` and `lastResult`; a row that already has `lastFullAt` keeps its counts). `sources list` shows `present`, `added` and `gone`.

| Property | Meaning |
|---|---|
| `kind`, `name` | playlist or channel; its name |
| `lastFullAt` | server time of the last full listing folded |
| `listed` | videos in that listing |
| `present` | members not gone after it |
| `added` | new members in it |
| `missed` | members that got their first miss in it |
| `gone` | members gone in total (`goneAt` set) after it |
| `returned` | members that were gone and came back in it |
| `unavailable` | members not gone but marked unavailable after it (the source's count estimate subtracts them from `present`; as fresh as the listing) |
| `cWaiting`, `cUnknown`, `cShort` | the last exact tally of the source's members that have no subject in any queue: waiting, unknown length, under the length floor (written with a listing, and after the walk reads the members; the count shown reads these when the members are not in memory) |
| `countsAt` | when that tally was made |
| `shortListing` | true when the listing was suspect (under 80% of the present members) and nothing was marked missing |
| `lastResult` | one short line saying what the last fold did |
| `priority` | 0.13.134 the source's priority (the walk takes higher first) |
| `url`, `ytId`, `tabs` | its YouTube address, id and the channel tabs a listing reads (comma-separated; empty = videos) |
| `schedule` | once, off, dynamic, an interval or daily@hh:mm; empty = dynamic |
| `trusted` | true: its uploads skip the AI classify (the rules still apply) |
| `halted`, `haltReason` | true while the source is halted, and why |
| `verdict`, `verdictAt`, `verdictReason`, `verdictModel`, `verdictSample`, `verdictCap`, `verdictBy`, `verdictAiHeld`, `verdictAiProbed` | 0.13.220: the AI's verdict on the whole source (drama: rules only, as trusted; not-drama: halted; mixed: per-upload classify), when, why in one line, by which model, and how many titles were judged. Trusted and halted set by the owner win over it `verdictCap` names the evidence rule that capped the model's verdict: `accepted` (a source with an accepted upload is at most mixed, never not-drama); empty when none applied. `verdictBy` is `model` or `operator` (`sources verdict set`, never overwritten by the model). `verdictAiHeld` / `verdictAiProbed` are the AI probe counts of the source's uploads, information only. |
| `subscribers` | a channel's subscriber count, written by the listing that reported it |
| `lookBack` | how many of a channel's newest members the walk takes (0 = all: a playlist) |
| `maxHeight` | the height its downloads ask for |

### Catalogue entry (`describe ingest --write`, 0.13.138)

Written only by `indexnode describe ingest --job <id> --from <answer.json> --write` (one merge), from an answer to `describe export` (a person or any model). Read by nothing in the node yet; the site pack will.

| Property | Meaning |
|---|---|
| `entryTitle`, `entryTitleZh` | our title for the entry, English and Chinese (accurate: nothing the drama does not have) |
| `entryName`, `entryNameZh` | the drama's own name when the video or description gives one (Chinese as given, English translated); empty when none |
| `entryDescription` | the short description for the entry page (2-4 sentences, no twist, no ending) |
| `entryPlotOutline` | the whole plot in order, ending included (empty when it is over 32,000 characters: see `entryPlotBlob`) |
| `entryPlotBlob` | `entry/plot.en.txt` (under the upload's folder) when the plot outline was too long for the table, else empty |
| `entryCast` | JSON array, the cast: `{role, cluster, character {en, zh}, actor, who, speaks, face, portrait}`; roles female lead, male lead, main; `cluster` matched from `speaks` (the times the character speaks) against the face times, with the evidence in `face` and the cast step's portrait |
| `entryCuesBlob` | `entry/cues.en.json` when the answer carried English cues (`[{start, end, en}]`) |
| `entryClaimsBlob` | `entry/claims.en.json`: the story step's claims (`{v, claims: [{claim, times}]}`), entries written from the pipeline (`--export`) |
| `entryCover` | 0.13.174: `entry/cover.jpg` (under the upload's folder): the cover, one or two 359x405 panels side by side (2 px gap, JPEG ~86), each cut around the detected face from the still the person's portrait was taken from; empty when there is no cover (see `entryCoverWhy`) |
| `entryCoverCast` | 0.13.174: JSON array of the cast ids on the cover, left to right: the cast with a lead role (female lead, male lead) in cast order, up to 2; fewer: filled from second female/male lead by screen time; one: a one-panel cover; `[]` with no cover |
| `entryCoverWhy` | 0.13.174: why there is no cover (no lead or second lead in the cast; none with a matched face; no usable still); empty when there is one |
| (blobs) `entry/portraits/<face>.jpg` | 0.13.174: one portrait per cast face, about 180 px wide: the faces call's pick (`cast/cand_hs_<face>_<k>.jpg`), else `cast/portrait_<face>.jpg` |
| `entrySource`, `entryAt`, `entryVersion` | who wrote
 the answer (e.g. "haiku subagent", "owner"; for the pipeline "pipeline: " and the five prompt versions), when it was ingested (server time), the format: 1 (one answer), 2 (the pipeline: `entryCast` items carry `role`, `villain`, `actor`, `character {en, zh, alt}`, `who`, `cluster`, `faces` and no `portrait`: the picture is the cast stage's `cast/portrait_<face>.jpg`; roles also second female/male lead, supporting, minor), 3 (v3 fields: tags, faces, verdict), 4 (0.13.174: v3 plus the cover and portraits). A writer (`describe import`, the describe stage) reads `entryVersion` and `entrySource` first (one get) and skips an upload that already has both; only a drama group's canonical upload gets an entry (keyed by the group in the `drama` partition), its duplicates none |

## `upload` row: takedowns (0.13.117)

| Property | Meaning |
|---|---|
| `goneAt` | server time the video was found gone from its uploader's channel (two full listings in a row); the empty string when it is back |
| `unavailableAt` | 0.13.156: server time the upload was found no longer available (listing, sample or download failure, availability sweep, or gone from two full listings); the empty string when it is back |
| `unavailableReason` | yt-dlp's line or the listing's availability ("listed as private"); empty when back |
| `unavailableFrom` | where it was found: `listing`, `sample`, `download`, `sweep` or `gone-from-listing` |
| `availableAgainAt` | server time a later listing or sweep saw it available again (the marks above are then cleared) |
| `goneFrom` | the channel source id that no longer lists it |

## `stage-<stage>` rows (stage marks, 0.13.37)

`run_s` (running, done, failed, transient, released), `run_v`, `run_mode`, `run_at`, `run_node`, `run_ep` at every start and stop; on done also `v`, `mode`, `node`, `at`.
Times are the server's (the queue append's Date). Written by every node with the table; read by nothing in the node yet.

## Who reads the table today (2026-11-30)

- Control `media-table-read` is **off** (unset): `VideoJson.ReadAsync`, `ReadManyAsync` and the aggregate view still read `video.json` and `data/videos.agg`. The table is written, not yet read, for the record itself.
- Read now: `SeqBlobs` (numbering), `seq renumber`, `media verify`, `media reflat`.
- A process with neither the table SAS nor a check server (URL + token) is refused at start for a record stage; before 0.13.179 such a process wrote `video.json` and the aggregate only, and the row fell behind (`docRev` below the blob's rev; `media verify` lists it).

## Size: nothing unbounded goes in the table

Azure Table: 1 MiB per entity, 64 KiB per string property (32K UTF-16 characters), 255 properties including the three system ones.
Measured 2026-11-30 over all 11,779 upload records: the whole record is at most 11,399 characters (median 5,812); the largest section is `youtube`
at 7,273 (its description is at most 5,000 by YouTube's own limit); no section comes near 32,000. So there is no overflow design: **a value that can
grow without a bound never goes in the table at all.** That is why the grouping stretches stay in `stretches.json`, a source's member list is not a
property, and yt-dlp's full info (format lists, 0.8 MB) is not kept in a row. The `inBlob` mechanism stays only as a guard that should never fire;
a row with `inBlob` set is a bug to fix by taking that data out of the record.

## JSON string or flat properties

**The rule (owner, 2026-11-30): a JSON property is set whole.** Its writer already has all of it and puts it there; nobody reads it in order to edit it
and write it back (reading it for a yes/no check is fine). Query fields are flat and are set in the same merge as the JSON they come from.
A section that several writers edit in place is split: each writer gets its own property or its own flat fields.

Check of today's sections against the rule:

| Section | Writers | Whole? |
|---|---|---|
| `s_grouping` | group step | yes |
| `s_download` | download | yes |
| `s_sample` | sample | yes |
| `s_precheck` | sample check, inline check, processing's pre-check | yes: each replaces it (the latest check) |
| `s_speech` | pre-check, transcribe | yes: replaced |
| `s_youtube` | download (replaces); sample (only when absent: a yes/no read) | yes |
| `s_ai` | probe (score, flag, source; carries the verdict over), `ai release-below` (sets flag false inside), `ai set` / review pane (adds the verdict) | **no** |

Split planned for `ai` (with the move to table-first writes): `s_ai` holds only the probe's result, written whole by the probe; the verdict lives only in
the flat `aiVerdict`, `aiVerdictBy`, `aiVerdictAt`, `aiVerdictReason`; `release-below` writes its own flat fields (`aiReleasedBelow` = the threshold, `aiReleasedAt`)
instead of editing the probe's flag. Readers decide "AI?" as: verdict if any, else not when released, else the probe's flag. While `video.json` is still the
record, the table row already gets the verdict as flat fields (0.13.115); the split itself comes when writers merge their own properties without reading the document.

- **Flat property**: a scalar someone filters, sorts or counts on (a decision, a verdict, a time, a channel, a duration). It is typed and queryable with `$filter`.
- **JSON string**: a structure only read whole by the one stage that owns it (the check's per-segment details, `membersChecked`, audio track lists, the grouping proposal). Flattening it would add properties nobody queries and spend the 255.
- Today the `s_<section>` strings carry the whole section and the query fields are copies of a few of its scalars. A new query field is added by naming it in `MediaRecords.Flat` and here, then `media reflat`.
- A list that grows with the data (members of a source: the `member-<sourceId>` rows, matches of a check over time) is neither: it gets its own rows (a partition keyed by the owner), or stays a blob.

## Reads and writes after 2026-12-10 (video.json is kept; the table is what scans read)

- **Backfill (done 2026-12-10, `indexnode media backfill --dry-run | --confirm`):** 3,106 upload rows got their missing sections from video.json and docRev; a section the row already had was kept as the table had it (the check service and refresh merge into the row without the blob). After it every row with a video.json is full. Re-run the dry run any time: it reads only the rows that are not full.
- **Rows with no document (722 on 2026-12-10, `indexnode media partial`):** no section, no docRev, no inBlob, no video.json. All carry only `unavailableAt/From/Reason` (one also `goneAt/goneFrom`): uploads the download (523) or sample (198) stage, or a listing (1), found private or removed before anything was written; 378 are the owner's pass of 2026-11-17 ("dead: [Private video]"). Written 2026-12-06 (718) and since. They are not gaps: readers treat them as having no document.
- **Readers:** see `docs/video-json-readers.md`. Scans (search index, catalog, group build and step, actors and people indexes, AI holds, availability, seq) read one paged query with $select, or a row read; never a blob per upload or a video.json listing. Carry-forward keys are `rev:<docRev>`. The blob is read for a row only when it keeps a section there (`inBlob`), or, for a named upload, when its row is not full.
- **Writers:** every record writer (`VideoJson.UpdateAsync`) merges the row after the blob. `indexnode run` with a record stage (sample, check, download, process, group) needs the media table SAS **or** the check server (`check.url` + `check.token`); with neither it exits at start (code 2) instead of writing the blob alone.
- **Runners (0.13.179): no table key.** The runner downloaders (deploy/fleet-downloaders.yml) hold the store SAS and `INDEXNODE_CHECK_TOKEN` only. Their table writes (video.json sections with `docRev`, and the `stage-<name>` marks with the upload row's stage field) go to the check server's `POST /v1/records` (bearer token; `{node, records:[{partition, id, sections?, fields?, docRev?}]}`, at most 100 per call, `upload` and `stage-<name>` only, all or nothing), and the server writes them with its own SAS through the same `MediaRecords.Props`. So the row is the same as a key-holding node writes: no new field, derived fields (`dupAt`, `title`, `checkDecision`, ...) computed server-side, sections over the limit in `inBlob`. Insert Or Merge; a `docRev` older than the row's is skipped; a server with no table answers 503 and the node's step fails (no silent blob-only write). One sample step: 4 calls, the server 4 writes + 1 read (the docRev check), the same 4 writes as a key-holder. Table reads stay on the blob for such a node (the client is write-only). `serve --shadow` writes the rows under `<out-local>/table/`, and `run --shadow --shadow-records-to-check` sends a shadow node's records to it: the local proof.
- **Check server title (PreCheckService):** the row's `s_youtube` first; video.json only for rows still missing it (written by a runner before 0.13.178).
