// Frames and shots read straight from storage through dh-deghost (service binding env.DEGHOST), no check server.
// Drop-in for workers/site/src (dramahound/dramahound, branch search-site). Answers the same JSON as the check server's
// /v1/frames and /v1/actors/shots (IndexNode Centers/LookService.cs), with one difference: the JPEGs are the stored frames
// (360 px wide) as they are, not re-encoded to the requested width (a Worker has no JPEG encoder; the page scales them).
//
// Layout (IndexNode Stages/FrameChunks.cs, SheetCommand.FramesSource): index/videos/<id>/frames.zip, a stored (method 0) zip with
//   frames/manifest.json  { container: "mjpeg", chunks: [{ chunk: "0000", start, frames, bytes }] }
//   frames/NNNN.json      { frames: [{ i, t, pts, spans, rep, off, len }] }   off/len = the JPEG inside frames/NNNN.mjpeg
// One frame = one ranged read at (member data offset + off, len). The zip directory and the indexes are cached by the blob's ETag
// (an un-ghost keeps the ETag's content; a new upload is a new ETag); JPEGs by blob, ETag and offset in the Cache API (immutable).

const PREFIX = 'index/';
const ID = /^[A-Za-z0-9_-]{6,40}$/;
const enc = new TextEncoder(), dec = new TextDecoder();
const mem = new Map();   // small per-isolate cache: key -> value (directories, indexes, manifests)
const MEM_MAX = 200;
const remember = (k, v) => { if (mem.size >= MEM_MAX) mem.delete(mem.keys().next().value); mem.set(k, v); return v; };

export class MediaError extends Error { constructor(status, message, retryable = false) { super(message); this.status = status; this.retryable = retryable; } }

// ---- dh-deghost calls ----
async function ready(env, blob) {
  const r = await env.DEGHOST.ready(blob);
  if (!r.ok) throw new MediaError(r.status === 404 ? 404 : r.status === 503 ? 503 : 502, r.error, r.retryable);
  return r;
}
async function readBytes(env, blob, offset, length) {
  const max = Number(env.DEGHOST_MAX_RANGE || 4 * 1024 * 1024); const out = new Uint8Array(length);
  for (let done = 0; done < length;) {
    const n = Math.min(max, length - done);
    const res = await env.DEGHOST.read(blob, { offset: offset + done, length: n });
    if (res.status !== 206) { let j = {}; try { j = await res.json(); } catch {} throw new MediaError(res.status === 404 ? 404 : res.status === 503 ? 503 : 502, j.error || 'deghost ' + res.status, !!j.retryable); }
    const b = new Uint8Array(await res.arrayBuffer()); if (b.length !== n) throw new MediaError(502, `short read ${b.length}/${n}`, true);
    out.set(b, done); done += n;
  }
  return out;
}

// ---- the zip directory (EOCD, zip64 too) ----
const u16 = (b, o) => b[o] | b[o + 1] << 8, u32 = (b, o) => (b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24) >>> 0;
const u64 = (b, o) => u32(b, o) + u32(b, o + 4) * 2 ** 32;

export async function zipDir(env, blob) {
  const r = await ready(env, blob);
  const key = `dir:${blob}:${r.etag}`; if (mem.has(key)) return mem.get(key);
  const tailLen = Math.min(r.size, 65557 + 20); const tail = await readBytes(env, blob, r.size - tailLen, tailLen);
  let e = -1; for (let i = tail.length - 22; i >= 0; i--) if (u32(tail, i) === 0x06054b50) { e = i; break; }
  if (e < 0) throw new MediaError(502, blob + ': no zip directory');
  let count = u16(tail, e + 10), cdSize = u32(tail, e + 12), cdOff = u32(tail, e + 16);
  if (cdOff === 0xffffffff || count === 0xffff || cdSize === 0xffffffff) {   // zip64: locator just before the EOCD
    const l = e - 20; if (l < 0 || u32(tail, l) !== 0x07064b50) throw new MediaError(502, blob + ': zip64 locator missing');
    const z = u64(tail, l + 8); const rec = z >= r.size - tailLen ? tail.subarray(z - (r.size - tailLen)) : await readBytes(env, blob, z, 56);
    count = u64(rec, 32); cdSize = u64(rec, 40); cdOff = u64(rec, 48);
  }
  const cd = cdOff >= r.size - tailLen ? tail.subarray(cdOff - (r.size - tailLen), cdOff - (r.size - tailLen) + cdSize) : await readBytes(env, blob, cdOff, cdSize);
  const members = {};
  for (let p = 0, i = 0; i < count; i++) {
    if (u32(cd, p) !== 0x02014b50) throw new MediaError(502, blob + ': bad directory entry');
    const method = u16(cd, p + 10); let csize = u32(cd, p + 20), usize = u32(cd, p + 24); const nl = u16(cd, p + 28), xl = u16(cd, p + 30), cl = u16(cd, p + 32);
    let lho = u32(cd, p + 42); const name = dec.decode(cd.subarray(p + 46, p + 46 + nl));
    for (let x = p + 46 + nl; x < p + 46 + nl + xl;) {   // zip64 extra: the 0xffffffff fields in order usize, csize, offset
      const id = u16(cd, x), sz = u16(cd, x + 2); let q = x + 4;
      if (id === 1) { if (usize === 0xffffffff) { usize = u64(cd, q); q += 8; } if (csize === 0xffffffff) { csize = u64(cd, q); q += 8; } if (lho === 0xffffffff) { lho = u64(cd, q); q += 8; } }
      x += 4 + sz;
    }
    members[name] = { method, csize, usize, lho };
    p += 46 + nl + xl + cl;
  }
  return remember(key, { blob, etag: r.etag, size: r.size, members });
}

/** Where a member's data starts (its local header has its own name/extra lengths). Remembered with the directory. */
async function dataOffset(env, dir, name) {
  const m = dir.members[name]; if (!m) return null;
  if (m.data == null) { const h = await readBytes(env, dir.blob, m.lho, 30); if (u32(h, 0) !== 0x04034b50) throw new MediaError(502, `${dir.blob}: bad local header for ${name}`); m.data = m.lho + 30 + u16(h, 26) + u16(h, 28); }
  return m;
}

/** A whole member (stored, or deflated: inflated with DecompressionStream). Capped: these are the small JSON members. */
export async function member(env, dir, name, cap = 32 * 1024 * 1024) {
  const key = `m:${dir.blob}:${dir.etag}:${name}`; if (mem.has(key)) return mem.get(key);
  const m = await dataOffset(env, dir, name); if (!m) return null;
  if (m.csize > cap) throw new MediaError(502, `${name} is ${m.csize} bytes: too big to read whole`);
  let b = await readBytes(env, dir.blob, m.data, m.csize);
  if (m.method === 8) b = new Uint8Array(await new Response(new Blob([b]).stream().pipeThrough(new DecompressionStream('deflate-raw'))).arrayBuffer());
  else if (m.method !== 0) throw new MediaError(502, `${name}: compression method ${m.method}`);
  return b;
}
const memberJson = async (env, dir, name) => { const key = `j:${dir.blob}:${dir.etag}:${name}`; if (mem.has(key)) return mem.get(key); const b = await member(env, dir, name); return b == null ? null : remember(key, JSON.parse(dec.decode(b))); };

// ---- frames ----
const zipOf = (id, stage) => `${PREFIX}videos/${id}/${stage}.zip`;

export async function openFrames(env, id) {
  const dir = await zipDir(env, zipOf(id, 'frames'));
  const man = await memberJson(env, dir, 'frames/manifest.json'); if (!man) throw new MediaError(404, id + ' has no stored frames');
  if ((man.container || 'mp4') !== 'mjpeg') throw new MediaError(501, id + ': frames are video chunks (needs ffmpeg: check server only)');
  const chunks = (man.chunks || []).filter(c => c.frames == null || c.frames > 0).map(c => ({ chunk: c.chunk, start: c.start })).sort((a, b) => a.start - b.start);
  if (!chunks.length) throw new MediaError(404, id + ' has no stored frames');
  const info = async ch => (await memberJson(env, dir, `frames/${ch}.json`))?.frames ?? (() => { throw new MediaError(502, `${id}: frames/${ch}.json is missing`); })();
  const last = await info(chunks[chunks.length - 1].chunk);
  const duration = last.length ? Math.max(...last.map(f => f.t)) : chunks[chunks.length - 1].start;
  return { id, dir, chunks, info, duration };
}

/** The stored frame nearest t (SheetCommand.FramesSource.AtAsync: the chunk holding t and its neighbours). */
export async function frameAt(env, src, t) {
  let k = -1; for (let i = 0; i < src.chunks.length; i++) if (src.chunks[i].start <= t) k = i; if (k < 0) k = 0;
  let best = null, bestD = Infinity;
  for (const kk of [k, k - 1, k + 1]) {
    if (kk < 0 || kk >= src.chunks.length) continue; if (kk !== k && bestD <= 30) continue;
    const ch = src.chunks[kk].chunk; const fr = await src.info(ch);
    for (const f of fr) { const d = Math.abs(f.t - t); if (d < bestD) { bestD = d; best = { ch, f }; } }
  }
  if (!best) return null;
  const { ch, f } = best; if (!(f.off >= 0 && f.len > 0)) throw new MediaError(501, `${src.id}: frame index without off/len (old frames: check server only)`);
  return { t: f.t, jpeg: await jpeg(env, src, ch, f.off, f.len) };
}

async function jpeg(env, src, ch, off, len) {
  const m = await dataOffset(env, src.dir, `frames/${ch}.mjpeg`); if (!m) throw new MediaError(502, `${src.id}: frames/${ch}.mjpeg is missing`);
  if (m.method !== 0) throw new MediaError(502, `${src.id}: frames/${ch}.mjpeg is compressed`);
  const at = m.data + off;
  const key = new Request(`https://deghost.cache/jpeg/${encodeURIComponent(src.dir.blob)}/${encodeURIComponent(src.dir.etag)}/${at}/${len}`);
  const c = globalThis.caches?.default; const hit = c && await c.match(key);
  if (hit) return new Uint8Array(await hit.arrayBuffer());
  const b = await readBytes(env, src.dir.blob, at, len);
  if (b[0] !== 0xff || b[1] !== 0xd8) throw new MediaError(502, `${src.id}: not a JPEG at ${ch}+${off}`);
  if (c) await c.put(key, new Response(b, { headers: { 'content-type': 'image/jpeg', 'cache-control': 'public, max-age=31536000, immutable' } }));
  return b;
}

const b64 = b => { let s = ''; for (let i = 0; i < b.length; i += 0x8000) s += String.fromCharCode.apply(null, b.subarray(i, i + 0x8000)); return btoa(s); };
const clock = t => { const s = Math.max(0, Math.round(t)); return `${Math.floor(s / 3600)}:${String(Math.floor(s / 60) % 60).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`; };
const r2 = x => Math.round(x * 100) / 100;

/** /v1/frames: the moment and `around` neighbours each side, `step` seconds apart (LookServer.FramesAsync). info: from the caller (the site's catalog). */
export async function framesJson(env, id, at, around = 2, step = 3, info = null) {
  if (!ID.test(id)) throw new MediaError(400, 'not a video id');
  around = Math.min(6, Math.max(0, around)); step = Math.min(600, Math.max(1, step));
  const src = await openFrames(env, id); const got = new Map();
  for (let i = 0; i < 2 * around + 1; i++) {
    const k = i === 0 ? 0 : Math.floor((i + 1) / 2) * (i % 2 === 1 ? -1 : 1);
    const want = at + k * step; if (want < 0 || (k > 0 && src.duration > 0 && want > src.duration + step)) continue;
    const s = await frameAt(env, src, want); if (s && !got.has(s.t)) got.set(s.t, { ...s, hit: k === 0 });
  }
  const frames = [...got.values()].sort((a, b) => a.t - b.t).map(x => ({ t: r2(x.t), timestamp: clock(x.t), hit: x.hit, jpeg: b64(x.jpeg) }));
  return { info, at: r2(at), frames };
}

// ---- shots: the units file (index/actors/units/<id>.bin, AUF1 header JSON) + cast/faces.json (cast.zip) + frames ----
async function unitDoc(env, id) {
  const blob = `${PREFIX}actors/units/${id}.bin`;
  const h = await readBytes(env, blob, 0, 8);
  if (h[0] !== 0x41 || h[1] !== 0x55 || h[2] !== 0x46 || h[3] !== 0x31) throw new MediaError(502, blob + ': not an actors file');
  const n = u32(h, 4); return JSON.parse(dec.decode(await readBytes(env, blob, 8, n)));
}

/** /v1/actors/shots (LookServer.ShotsAsync): `count` frames spread over the unit's faces, each with the face box (relative). actor: the unit file's (the check server may name it from its actor index). */
export async function shotsJson(env, id, unitKey, count = 6, info = null) {
  if (!ID.test(id)) throw new MediaError(400, 'not a video id');
  count = Math.min(12, Math.max(1, count));
  let doc; try { doc = await unitDoc(env, id); } catch (e) { if (e.status === 404) throw new MediaError(404, id + ' has no units file'); throw e; }
  const unit = (doc.units || []).find(u => u.key === unitKey); if (!unit) throw new MediaError(404, `${id} has no unit ${unitKey}`);
  const castDir = await zipDir(env, zipOf(id, 'cast'));
  const fj = await memberJson(env, castDir, 'cast/faces.json'); if (!fj) throw new MediaError(404, id + ' has no stored faces');
  const all = fj.faces || [];
  let mine = (unit.faces || []).filter(i => i >= 0 && i < all.length).map(i => all[i]).filter(f => f && f.t != null && Array.isArray(f.box) && f.box.length === 4)
    .map(f => ({ t: f.t, box: f.box })).sort((a, b) => a.t - b.t);
  const byT = new Map(); for (const f of mine) { const o = byT.get(f.t); if (!o || f.box[2] * f.box[3] > o.box[2] * o.box[3]) byT.set(f.t, f); }
  mine = [...byT.values()].sort((a, b) => a.t - b.t);
  const pick = mine.length <= count ? mine : [...new Set(Array.from({ length: count }, (_, i) => mine[Math.round(i * (mine.length - 1) / (count - 1))]))];
  const shots = [];
  if (pick.length) {
    const src = await openFrames(env, id);
    for (const f of pick) {
      const s = await frameAt(env, src, f.t); if (!s || Math.abs(s.t - f.t) > 1.5) continue;
      const { w, h } = jpegSize(s.jpeg); const rel = (v, of) => Math.round(Math.min(1, Math.max(0, v / Math.max(1, of))) * 1e4) / 1e4;
      shots.push({ t: r2(s.t), timestamp: clock(s.t), box: [rel(f.box[0], w), rel(f.box[1], h), rel(f.box[2], w), rel(f.box[3], h)], jpeg: b64(s.jpeg) });
    }
  }
  return { info, unit: unitKey, actor: unit.actor || null, faces: unit.n, first: r2(unit.first), last: r2(unit.last), shots };
}

/** Width and height from a JPEG's SOFn marker (the box is relative to the stored frame). */
export function jpegSize(b) {
  for (let p = 2; p + 9 < b.length;) {
    if (b[p] !== 0xff) { p++; continue; }
    const m = b[p + 1]; if (m === 0xd8 || m === 0x01 || (m >= 0xd0 && m <= 0xd7) || m === 0xff) { p += m === 0xff ? 1 : 2; continue; }
    const L = b[p + 2] << 8 | b[p + 3];
    if (m >= 0xc0 && m <= 0xcf && m !== 0xc4 && m !== 0xc8 && m !== 0xcc) return { h: b[p + 5] << 8 | b[p + 6], w: b[p + 7] << 8 | b[p + 8] };
    p += 2 + L;
  }
  return { w: 360, h: 640 };
}
