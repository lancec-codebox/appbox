# medusa-cache-trim

A Cloudflare Worker that keeps Medusa's R2 cache bucket (`medusa-cache`) under a size limit (owner, 2026-11-30).

- **When:** once a day, cron `23 10 * * *` (UTC; 2:23 AM PT). No fetch handler, no route, `workers.dev` off.
- **What:** lists the bucket; if it holds more than `LIMIT_BYTES` (100 GB = 100,000,000,000 bytes), deletes whole items (everything under `cache/<mediaId>/`), oldest upload first, until it is under the limit. Items younger than `MIN_AGE_HOURS` (24) are never deleted. R2 keeps no last-access time, so age is the upload time.
- **Log:** one object per run, `_log/trim-<UTC time>.json` (totals before and after, items and objects deleted, whether young items stopped it). The trim never deletes `_log/`.
- **Backstop:** the bucket's lifecycle rule `cache-30-days-backstop` deletes everything 30 days after upload (and abandons unfinished multipart uploads after 7 days), so a Worker that stops running cannot let the bucket grow without bound.
- **Safe:** Medusa clears its local copy only after Nexis has the file, so an R2 delete never loses data; at worst Medusa uploads that file to Nexis directly.

Files: `trim.js` (the pure plan, tested with `node --test trim.test.mjs`), `worker.js` (the scheduled handler, binding `CACHE`).

Deploy (account token with Workers Scripts edit): upload both modules with metadata `main_module: worker.js`, bindings `CACHE` (r2_bucket `medusa-cache`), `LIMIT_BYTES`, `MIN_AGE_HOURS`; set the schedule; turn the `workers.dev` subdomain off. First deployed 2026-11-30 through the Cloudflare API.
