# video.json readers (2026-12-10)

Owner, 2026-12-09: video.json stays; a reader keeps the blob only where it is definitely needed. Paths over many uploads read the table: one paged query ($select), never a blob per upload.

How the read helpers behave now (`IndexNode.Core/Stages/VideoJson.cs`):
- `ReadAsync(id)`: one row read; the blob only when the row is not full (no docRev, or inBlob). After the 2026-12-10 backfill every row with a blob is full; 722 rows have no blob and no section (no document).
- `ReadManyAsync(ids | all)`: one paged table query, $select when given. With `all`, rows that are not full and have no section are left out (no blob per upload). With named ids, a row that is not full is read from its blob, as before. The aggregate blob is read only when the store has no table.
- `ReadViaAsync(view, id)`: the table view (one query); an id it lacks is one row read; the blob only for inBlob or a gap row.
- `UpdateAsync`: the per-upload read-modify-write of the blob, then a merge of the row.
- A view's carry key is `rev:<docRev>` (`VideoAggregate.RowEtag`), not a blob ETag.

## Moved to the table (this branch)

| file:line | what it reads | before | now |
|---|---|---|---|
| IndexNode/Centers/SearchIndex.cs:417 (update), 442 | speech, grouping of every upload; carry-forward key | `ListVideoEtagsAsync`: a listing of every video.json (ETag) | the table view's `rev:<docRev>`; the listing only with no table |
| IndexNode/Centers/SearchIndex.cs:394 ReadSpeechEtagAsync | speech of one upload | view, else ReadAsync (blob fallback) | view, else a row read (`ReadViaAsync`) |
| IndexNode/Centers/Catalog.cs:~105 | candidate uploads and their carry keys | listing of every video.json | one query, $select docRev |
| IndexNode/Centers/GroupBuild.cs ApplyAsync | candidate uploads for the group index | listing of every video.json | the table view's rows |
| IndexNode/Stages/GroupDedup.cs (group step, per candidate) | grouping of each candidate | ReadAsync per candidate (on 0.13.175 blob get + get!304, ~300 a step) | row read, $select s_grouping; blob only if grouping is inBlob |
| IndexNode/Centers/PreCheckService.cs:123 (check server title) | youtube of the checked upload | ReadBlobAsync always | the row's s_youtube first; the blob only when the row lacks it |
| IndexNode/Cast/ActorsCommand.cs:100, 128 (people-index, actors-index) | AI verdict of every upload | aggregate query, then ReadAsync per id the query lacked | one query $select s_ai; no per-id read with a table |
| IndexNode.Core/Stages/VideoJson.cs ReadManyAsync | (all scan callers) | blob per id the query lacked | see above |

Callers already on one table query (ReadManyAsync / ReadViaAsync with a table view), now without per-upload fallbacks: AiHold.cs:74, 131; AvailabilityStage.cs:56; DownloadService.cs:378; Program.cs:861 (ai rule-holds); QueueCommand.cs:16 (import done group); SeqCommand.cs:24, 48, 81, 172; SeqBlobs.cs:103; ActorsStage.cs:203 (predecessors' AI flags and grouping).

## Kept on the blob, with the reason

| file:line | why |
|---|---|
| VideoJson.cs UpdateAsync (callers: DownloadStage.cs:191, SampleStage.cs:123, AiHold.cs:46/95, InlineCheck.cs:51, Program.cs:778) | the per-upload writer: read-modify-write under the upload's lease, conditional on the blob ETag. The blob is the document; the row follows |
| QueueEngine.cs:434, 450, 567; ActorsCommand.cs:24, 36, 77; ActorsBuild.cs:89; AiHold.cs:30; Program.cs:779, 798 | one upload on its own path, through ReadAsync: a row read, the blob only if the row is not full (none are after the backfill, except 722 rows with no document) |
| VideoJson.ReadStretchesAsync | stretches.json first; video.json grouping only for uploads written before the split |
| MediaBackfill.cs, MediaVerify.cs, MediaImport.cs, VideosAggregateCommand.cs, VideosBackfill.cs, DescribeGather.cs:30, SiteCommands.cs:381, MediaCommand.cs:119 | repair, compare and one-off tools whose job is the blob itself (backfill, verify, rebuild the aggregate, a file download for one upload) |
| inBlob | a section over 32,000 characters stays in the blob; every helper above reads the blob for that row only. No row has inBlob today |
| PreCheckService.cs:123 fallback | a runner's sample node writes youtube to the blob without the table (no table credential); until those writers write the row (step 2 of the brief, not done), the title comes from the blob when the row lacks it |

## Proof (local shadow runs, nothing written to the store)

- group step MSQPw7JQOjQ --dry-run: before (a11e5cd) 17 ops, after 22 ops; 0 video.json gets in both. The 5 extra ops are table point reads of candidates' grouping (each one replaces a ReadAsync).
- search-index update --shadow: before 11,068 ops (508 s), after 11,097 ops; 0 video.json gets in both; listings 171 -> 115 (the video.json ETag listings are gone). The after run built everything (groups, catalog) and stopped at publish: the live node had published the next version during the run.
- Most of either run is the frames download (~2,000 head+get per 100 new uploads), unchanged.

## Writers (0.13.179)

Every stage still writes video.json first (`VideoJson.UpdateAsync`, conditional on the blob's ETag): it stays the source of truth, and the runners keep writing it. The table copy then goes either straight to the table (nodes with the SAS: T4, the check server) or, for the runner downloaders with no table key, through the check server's `POST /v1/records` (see media-table.md). Blob only, never in the table: the downloaded media, `info.json` / raw yt-dlp metadata, sample files, frames, thumbnails, and any section over the property limit (named in `inBlob`).