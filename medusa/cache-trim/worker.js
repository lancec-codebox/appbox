// Cloudflare Worker "medusa-cache-trim": a daily cron over the R2 bucket bound as CACHE (medusa-cache). No fetch handler, no route.
// Vars: LIMIT_BYTES (default 100 GB = 100e9), MIN_AGE_HOURS (default 24). Writes one log object per run: _log/trim-<date>.json.
import { plan } from "./trim.js";

export default {
  async scheduled(event, env, ctx) { ctx.waitUntil(run(env, event.scheduledTime)); },
};

async function run(env, scheduledTime) {
  const limit = Number(env.LIMIT_BYTES ?? 100e9), minAgeMs = Number(env.MIN_AGE_HOURS ?? 24) * 3600e3, now = Date.now();
  const objects = []; let cursor, lists = 0;
  do {
    const r = await env.CACHE.list({ cursor, limit: 1000 }); lists++;
    for (const o of r.objects) objects.push({ key: o.key, size: o.size, uploaded: o.uploaded.getTime() });
    cursor = r.truncated ? r.cursor : undefined;
  } while (cursor);
  const p = plan(objects, limit, minAgeMs, now);
  for (let i = 0; i < p.deleteKeys.length; i += 1000) await env.CACHE.delete(p.deleteKeys.slice(i, i + 1000));
  const log = { at: new Date(now).toISOString(), scheduled: new Date(scheduledTime).toISOString(), limitBytes: limit, objects: objects.length, items: p.items,
    totalBytes: p.total, afterBytes: p.after, deletedItems: p.deleteItems, deletedObjects: p.deleteKeys.length, blockedByAge: p.blockedByAge, lists };
  console.log(JSON.stringify(log));
  await env.CACHE.put("_log/trim-" + log.at.slice(0, 19).replace(/:/g, "") + "Z.json", JSON.stringify(log), { httpMetadata: { contentType: "application/json" } });
}
