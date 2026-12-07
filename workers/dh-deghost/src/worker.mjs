// dh-deghost: the one place that holds the media container SAS (secret SAS_URL). Callers reach it over a service binding (RPC: ready, read);
// it has no public route. The HTTP fetch handler is for tests only and answers nothing without the admin key (secret ADMIN_KEY, header x-admin-key).
// ready: IndexNode's own touch (storage server's Date) + make-readable (Nexis hydrate / snapshot), compiled to wasm. read: ready, then a plain ranged fetch
// whose bytes never enter wasm (the module's memory stays flat). See README.md.
import { WorkerEntrypoint } from 'cloudflare:workers';
import wasm from './deghost.wasm';
import { Deghost as WasmHost } from './deghost.mjs';

let dg;   // one module instance per isolate
const inflight = new Map();   // blob -> pending ready: concurrent callers in one isolate share one touch + hydrate
const memo = new Map();       // blob -> { at, r }: a base-blob ready is reused for READY_MEMO_SECONDS (the touch it did is that fresh)

export class DeghostError extends Error {
  constructor(status, code, message, retryable = false) { super(message); this.status = status; this.code = code; this.retryable = retryable; }
}
const fail = (status, code, message, retryable) => { throw new DeghostError(status, code, message, retryable); };

const cfg = env => ({
  prefixes: String(env.PREFIXES || 'index/').split(',').map(s => s.trim()).filter(Boolean),
  maxRange: Number(env.MAX_RANGE_BYTES || 4 * 1024 * 1024),
  memoMs: Number(env.READY_MEMO_SECONDS ?? 60) * 1000,
});

function checkName(env, blob) {
  if (typeof blob !== 'string' || !blob || blob.length > 512 || blob.includes('..') || blob.includes('?') || blob.includes('#') || blob.startsWith('/') || /[\x00-\x1f]/.test(blob))
    fail(400, 'BadName', 'not a blob name');
  if (!cfg(env).prefixes.some(p => blob.startsWith(p))) fail(403, 'Prefix', 'blob name outside the allowed prefixes');
}

function blobUrl(env, blob, snapshot) {
  const base = new URL(env.SAS_URL);
  const u = new URL(base.origin + base.pathname.replace(/\/$/, '') + '/' + blob.split('/').map(encodeURIComponent).join('/'));
  u.search = base.search; if (snapshot) u.searchParams.set('snapshot', snapshot);
  return u.toString();
}

async function ready(env, blob, { fresh = false } = {}) {
  checkName(env, blob);
  if (!env.SAS_URL) fail(500, 'NoSas', 'SAS_URL is not set');
  const m = memo.get(blob);
  if (!fresh && m && Date.now() - m.at < cfg(env).memoMs) return m.r;
  let p = inflight.get(blob);
  if (!p) {
    dg ??= new WasmHost(wasm, { log: x => console.log(JSON.stringify({ wasm: String(x).slice(0, 300) })) });
    p = dg.ready(env.SAS_URL, blob).finally(() => inflight.delete(blob));
    inflight.set(blob, p);
  }
  const t0 = Date.now(); const x = await p;
  if (x.status === 404) fail(404, 'NotFound', 'no such blob');
  if (x.status === 503) fail(503, 'Transitioning', 'the blob is being ghosted or hydrated; retry in a few seconds', true);
  if (x.status !== 200) fail(x.status === 409 ? 409 : 502, 'Ready', new TextDecoder().decode(x.body).replace(/sig=[^&\s]+/g, 'sig=REDACTED').slice(0, 300), x.status >= 500);
  const r = { where: x.meta.where, snapshot: x.meta.snapshot || null, size: Number(x.meta.size), etag: x.meta.etag, ms: Date.now() - t0 };
  if (r.where === 'base') memo.set(blob, { at: Date.now(), r }); else memo.delete(blob);
  return r;
}

/** ready, then the bytes [offset, offset+length) by a plain fetch (never through wasm). length omitted: the whole blob, only when it is at most MAX_RANGE_BYTES. */
async function read(env, blob, { offset = 0, length } = {}) {
  const { maxRange } = cfg(env);
  for (let attempt = 0; ; attempt++) {
    const r = await ready(env, blob, { fresh: attempt > 0 });
    let off = Number(offset), len = length == null ? r.size - off : Number(length);
    if (!Number.isSafeInteger(off) || !Number.isSafeInteger(len) || off < 0 || len <= 0) fail(416, 'BadRange', 'bad range');
    if (len > maxRange) fail(413, length == null ? 'WholeRead' : 'RangeTooBig', `at most ${maxRange} bytes per read (blob is ${r.size})`);
    if (off >= r.size) fail(416, 'BadRange', `offset past the end (size ${r.size})`);
    len = Math.min(len, r.size - off);
    const headers = { 'x-ms-version': '2021-12-02', range: `bytes=${off}-${off + len - 1}` };
    if (!r.snapshot && r.etag) headers['if-match'] = r.etag;   // the content we made readable, not a newer write (a snapshot never changes)
    const res = await fetch(blobUrl(env, blob, r.snapshot), { headers, cache: 'no-store' });   // no-store: Cloudflare caches subrequests ending in .zip (stale ETags, block lists)
    if ((res.status === 412 || res.status === 404 || (res.status === 200 || res.status === 206) && Number(res.headers.get('content-length')) !== len) && attempt < 2) {
      await res.body?.cancel(); memo.delete(blob); continue;   // moved under us (re-ghosted, snapshot gone, rewritten): ready again
    }
    if (res.status !== 206 && res.status !== 200) { await res.body?.cancel(); fail(res.status === 404 ? 404 : 502, 'Read', 'storage answered ' + res.status, res.status >= 500); }
    return { body: res.body, offset: off, length: len, size: r.size, etag: r.etag, where: r.where, snapshot: r.snapshot };
  }
}

const errJson = e => ({ error: e.message, code: e.code || 'Error', retryable: !!e.retryable });

/** The service-binding API. ready(blob) -> { where, snapshot, size, etag, ms }; read(blob, {offset, length}) -> Response (206, body streamed). Errors: DeghostError-shaped { status, code, retryable }. */
export class Deghost extends WorkerEntrypoint {
  async ready(blob) {
    try { return { ok: true, ...(await ready(this.env, blob)) }; }
    catch (e) { return { ok: false, status: e.status || 500, ...errJson(e) }; }
  }
  async read(blob, range = {}) {
    return await respond(this.env, blob, range);
  }
}

async function respond(env, blob, range) {
  try {
    const r = await read(env, blob, range);
    return new Response(r.body, { status: 206, headers: {
      'content-type': 'application/octet-stream', 'content-length': String(r.length), 'content-range': `bytes ${r.offset}-${r.offset + r.length - 1}/${r.size}`,
      etag: r.etag || '', 'x-deghost-where': r.where } });
  } catch (e) {
    const status = e.status || 500;
    return new Response(JSON.stringify(errJson(e)), { status, headers: { 'content-type': 'application/json', ...(e.retryable ? { 'retry-after': '3' } : {}) } });
  }
}

// Tests only: GET /ready?blob=..., GET /read?blob=... (Range: bytes=a-b), GET /stats; every request needs x-admin-key = ADMIN_KEY.
export default {
  async fetch(req, env) {
    if (!env.ADMIN_KEY || req.headers.get('x-admin-key') !== env.ADMIN_KEY) return new Response('not found\n', { status: 404 });
    const url = new URL(req.url); const blob = url.searchParams.get('blob') || '';
    if (url.pathname === '/ready') {
      try { return Response.json(await ready(env, blob, { fresh: url.searchParams.has('fresh') })); }
      catch (e) { return Response.json(errJson(e), { status: e.status || 500 }); }
    }
    if (url.pathname === '/read') {
      const m = /^bytes=(\d+)-(\d+)$/.exec(req.headers.get('range') || '');
      return respond(env, blob, m ? { offset: Number(m[1]), length: Number(m[2]) - Number(m[1]) + 1 } : {});
    }
    if (url.pathname === '/stats') return Response.json({ wasmMemory: dg?.memoryBytes ?? 0, memo: memo.size });
    return new Response('not found\n', { status: 404 });
  },
};
