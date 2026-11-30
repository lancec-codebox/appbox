# The media table: every field, who writes it, who reads it

Azure Table `media` on nexisdrivewus2 (SAS: `config set-media-table-sas`, or `INDEXNODE_MEDIA_TABLE_SAS_URL`; hexad variable `NEXIS_MEDIA_TABLE_SAS_URL`).
This file is the registry: a release that adds, renames or stops writing a field updates it in the same commit (`MediaTableDocTests` fails when a
field the code writes as a query field is missing here).

## Partitions

| PartitionKey | RowKey | What a row is |
|---|---|---|
| `upload` | the upload id | one upload: its record sections, the query fields, the stage outputs, the drama number |
| `stage-<stage>` | the upload id | the latest run of one stage on one upload (the stage marks) |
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
| `aiFlag`, `aiScore` | ai | 0.13.37 |
| `aiVerdict`, `aiVerdictBy`, `aiVerdictAt` | ai | 0.13.115 |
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

## `stage-<stage>` rows (stage marks, 0.13.37)

`run_s` (running, done, failed, transient, released), `run_v`, `run_mode`, `run_at`, `run_node`, `run_ep` at every start and stop; on done also `v`, `mode`, `node`, `at`.
Times are the server's (the queue append's Date). Written by every node with the table; read by nothing in the node yet.

## Who reads the table today (2026-11-30)

- Control `media-table-read` is **off** (unset): `VideoJson.ReadAsync`, `ReadManyAsync` and the aggregate view still read `video.json` and `data/videos.agg`. The table is written, not yet read, for the record itself.
- Read now: `SeqBlobs` (numbering), `seq renumber`, `media verify`, `media reflat`.
- A process with no table SAS writes `video.json` and the aggregate only, and the row falls behind (`docRev` below the blob's rev; `media verify` lists it). Every writer needs the SAS before reads are switched on.

## Limits and overflow

Azure Table: 1 MiB per entity, 64 KiB per string property (32K UTF-16 characters), 255 properties including the three system ones.
Today a section over the property limit stays in the blob (`inBlob`). If a row nears 1 MiB or the property count, the plan is an extension row
(same RowKey in partition `upload-x`, written by the same writer, its property names listed in the main row's `ext`), not a bigger main row. Not built: no row is near either limit yet.
