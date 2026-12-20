# The listing step of the node run

Design: drama-index/designs/serverless-processing-flow.md, section 2. There is no scheduled job, no listing workflow and no Azure compute: **listing is the first step of every download node run**, behind the node's VPN exit.

## What a node does first

`indexnode node listing [--dry-run] [--source ID] [--max-sources N] [--node NAME] [--round ID] [--summary FILE]`

1. **Round row.** The round is the workflow run: round id = `r<GITHUB_RUN_ID>` (or `--round`). The first node writes row `round/<id>` (`startedAt`, `state=started`, `firstNode`, `runId`) with a create-only Insert Entity (`IReservableTable.InsertIfAbsentAsync`; 409 = another node was first). Exactly one node creates it.
2. **Stale sources.** One query of the `source` partition. A source is stale when `listedAt` is missing or older than the freshness setting; a source row may carry its own `listFreshHours`. Order = the walk's (`TableWalk.Order`: priority, halted skipped). No stale source = the step ends after that one query.
3. **Claim.** Before listing, the node merges `listNode` + `listUntil` (now + 15 min) onto the source row with If-Match on the row's ETag (`MergeIfAsync`). A lost race (412) or a live claim by another node skips the source; an expired claim is taken over.
4. **List and write**, reusing the walk's code and not duplicating it: `RefreshStage.ListAboutAsync` (yt-dlp flat listing), `SourceTable.ReadMembersAsync`, `SourceTable.Compute`, `SourceTable.ApplyAsync` (member rows in batches of 100 through the table client, then one source merge), `SourceTable.MarkUploadsAsync`. New members are inserted; members that are private/deleted/unavailable in the listing, or missing from two full listings in a row, are marked `unavailable` with the time (and `goneAt` for the latter); members that come back are cleared. The source merge also sets `listedAt` and clears the claim.
5. **Budget.** No new source is started once the budget is spent; a source in flight finishes.
6. A failing source is reported (and its claim released, `lastResult` says why); it never fails the node, so downloads go on. It stays stale for the next node.

| Setting | Default |
|---|---|
| `INDEXNODE_LISTING_FRESH_HOURS` | 24 |
| `INDEXNODE_LISTING_BUDGET_MIN` | 10 |

`--dry-run` lists but claims nothing and writes nothing (the round row too): it prints, per source, the counts and the member rows and batches it would write. The first real listing run is one channel (`--source`), counts only, with the Work Manager's go.

## Per-node status

`indexnode job status --node NAME [--round ID] [--listing FILE] [--done N] [--released N] [--dry-run]` at the end of the run (the only `job` command). `--listing` is the `--summary` file of the listing step. It PUTs `status/nodes/<node>.json` through the stage Worker (`INDEXNODE_STAGE_URL`, `NODE_KEY`; path `/stage/status/nodes/<node>`; the Worker route is not implemented here). Shape:

```json
{ "schema": 1, "node": "n1", "round": "r123", "at": "2026-12-20T18:30:00Z", "version": "0.13.224",
  "listing": { "node": "n1", "stale": 3, "listed": 3, "held": 0, "lostClaim": 0, "failed": 0, "budgetStop": false, "new": 250, "returned": 0, "unavailable": 2, "gone": 0, "rows": 252, "seconds": 41.2, "roundRow": "created" },
  "work": { "done": 7, "released": 2 } }
```

A cron trigger on a Worker (dh-table or dh-stage) rolls the node files and the D1 counts into `status/latest.json`; that rollup is not part of this change.

## Fleet workflow (not in this repo)

The fleet workflow in webbox-fleet (`fleet-two-step.yml`) needs a daily `schedule:` cron trigger beside dispatch, and a `node listing` call before `node compute` (then `job status` at the end): the fleet session or the Work Manager adds it.

## Tests

`IndexNode.Tests/ListingStepTests.cs`: fake table and fake yt-dlp (staleness, override, priority, budget, 250 members = 3 batches, claims held/lost/expired, dry run, failure, unavailable/gone/returned, round-row race, status shape).
