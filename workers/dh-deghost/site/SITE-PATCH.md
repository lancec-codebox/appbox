# Site wiring (dramahound/dramahound, branch search-site, workers/site) — to apply after pulling

Owen41 is editing `workers/site/src/index.mjs`. My change is a new file plus a small switch:

1. Copy `media-direct.mjs` to `workers/site/src/media-direct.mjs` (new file).
2. `wrangler.jsonc`: add to `services`: `{ "binding": "DEGHOST", "service": "dh-deghost", "entrypoint": "Deghost" }`; add var `"MEDIA_SOURCE": "check"` (or `"direct"`).
3. `index.mjs`, at the top: `import { framesJson, shotsJson } from './media-direct.mjs';`
4. In `frames()` and `shots()`, before the `cachedGet(...)` line:

```js
// frames()
if (env.MEDIA_SOURCE === 'direct' && env.DEGHOST) { try { return await directGet(ctx, url, 'frames', () => framesJson(env, u, at, around, 3, null), TTL.frames); } catch (e) { console.log(JSON.stringify({ direct: 'frames', fallback: true, error: String(e.message || e).slice(0, 200) })); } }
// shots()
if (env.MEDIA_SOURCE === 'direct' && env.DEGHOST) { try { return await directGet(ctx, url, 'shots', () => shotsJson(env, u, unit, 6, null), TTL.shots); } catch (e) { console.log(JSON.stringify({ direct: 'shots', fallback: true, error: String(e.message || e).slice(0, 200) })); } }
```

and one helper next to `cachedGet` (same cache rules: hostname + route + query, 200s only):

```js
async function directGet(ctx, url, what, make, ttl) {
  const key = new Request('https://' + url.hostname + '/_direct/' + what + url.search);
  const c = caches.default; const hit = await c.match(key);
  if (hit) { const h = new Response(hit.body, hit); h.headers.set('x-media', 'direct-hit'); return h; }
  const t0 = Date.now(); const j = await make();
  console.log(JSON.stringify({ direct: what, ms: Date.now() - t0 }));
  const out = new Response(JSON.stringify(j), { headers: { 'content-type': 'application/json', 'cache-control': 'public, max-age=' + ttl } });
  ctx.waitUntil(c.put(key, out.clone()));
  const res = new Response(out.body, out); res.headers.set('cache-control', 'private, max-age=' + ttl); res.headers.set('x-media', 'direct'); return res;
}
```

Any error in direct mode (including a retryable 503 from a transitioning blob) falls back to the check server, so `MEDIA_SOURCE=direct` never answers worse than `check`.
`info` is null in direct answers: the page already gets titles from `/api/info` (catalog). `actor` in shots is the units file's (empty for people-mode uploads); the check server names it from its people index.
`/api/actor/<id>` and `/api/actors/search` stay on the check server (see README).
