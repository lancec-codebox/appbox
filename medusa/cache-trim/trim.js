// Medusa's R2 cache trim (owner, 2026-11-30): once a day, when the bucket holds more than the limit, delete whole items,
// oldest upload first, until it is under the limit. R2 keeps no last-access time, so "oldest" is the upload time.
// An item is everything under cache/<mediaId>/ (the video and its subtitle files go together); its time is its newest upload.
// Items younger than the minimum age are never deleted (Nexis may still be pulling them). The run log (_log/) is never deleted here;
// the bucket's 30-day lifecycle rule is the backstop for everything.

/** Group listed objects into items: cache/<id>/... by id, anything else by its own key. */
export function itemsOf(objects) {
  const items = new Map();
  for (const o of objects) {
    if (o.key.startsWith("_log/")) continue;
    const parts = o.key.split("/");
    const id = parts[0] === "cache" && parts.length > 2 ? "cache/" + parts[1] + "/" : o.key;
    const it = items.get(id) ?? { id, keys: [], size: 0, uploaded: 0 };
    it.keys.push(o.key); it.size += o.size; it.uploaded = Math.max(it.uploaded, o.uploaded);
    items.set(id, it);
  }
  return [...items.values()];
}

/** What to delete: oldest items first until the total is at or under the limit, never an item younger than minAgeMs. */
export function plan(objects, limitBytes, minAgeMs, nowMs) {
  const total = objects.reduce((s, o) => s + o.size, 0);
  const items = itemsOf(objects).sort((a, b) => a.uploaded - b.uploaded || (a.id < b.id ? -1 : 1));
  const del = []; let after = total; let blockedByAge = false;
  for (const it of items) {
    if (after <= limitBytes) break;
    if (nowMs - it.uploaded < minAgeMs) { blockedByAge = true; break; }
    del.push(it); after -= it.size;
  }
  return { total, after, items: items.length, deleteItems: del.length, deleteKeys: del.flatMap(i => i.keys), freed: total - after, blockedByAge };
}
