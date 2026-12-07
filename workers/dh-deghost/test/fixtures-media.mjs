// Azurite only. A ghosted frames.zip laid out as IndexNode writes it (stored zip: frames/manifest.json, frames/NNNN.json, frames/NNNN.mjpeg),
// plus cast.zip (cast/faces.json) and the units file, for the frame and shot tests. Prints { frames: [{ t, sha }], ... } as JSON.
import crypto from 'node:crypto';
import { BlobServiceClient, StorageSharedKeyCredential } from '@azure/storage-blob';

const key = 'Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==';
const svc = new BlobServiceClient(process.env.AZURITE ?? 'http://127.0.0.1:10000/devstoreaccount1', new StorageSharedKeyCredential('devstoreaccount1', key));
const container = svc.getContainerClient(process.env.CONTAINER ?? 'media'); await container.createIfNotExists();
const now = new Date(Date.now() - 3600e3).toISOString();

/** A small valid-looking baseline JPEG: SOI, SOF0 360x640, a payload unique to (id, t), EOI. Enough for the byte checks and the size parse. */
export function fakeJpeg(id, t, w = 360, h = 640) {
  const pay = crypto.createHash('sha512').update(`${id}@${t}`).digest(); const body = Buffer.concat(Array.from({ length: 40 }, () => pay));
  const sof = Buffer.from([0xff, 0xc0, 0, 17, 8, h >> 8, h & 255, w >> 8, w & 255, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
  return Buffer.concat([Buffer.from([0xff, 0xd8]), sof, Buffer.from([0xff, 0xda, 0, 2]), body, Buffer.from([0xff, 0xd9])]);
}

/** A stored (method 0) zip of [name, Buffer] entries; a filler member makes it big enough to need several ranged reads. */
function storedZip(entries) {
  const parts = [], cd = []; let off = 0;
  const crc = b => { let c, t = crc.t ??= Array.from({ length: 256 }, (_, n) => { c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ c >>> 1 : c >>> 1; return c >>> 0; }); c = 0xffffffff; for (const x of b) c = t[(c ^ x) & 255] ^ c >>> 8; return (c ^ 0xffffffff) >>> 0; };
  for (const [name, data] of entries) {
    const n = Buffer.from(name), x = Buffer.from([0xfe, 0xca, 3, 0, 1, 2, 3]);   // an extra field in the local header only: the data offset must come from the LOCAL header
    const h = Buffer.alloc(30); h.writeUInt32LE(0x04034b50, 0); h.writeUInt16LE(20, 4); h.writeUInt32LE(crc(data), 14); h.writeUInt32LE(data.length, 18); h.writeUInt32LE(data.length, 22); h.writeUInt16LE(n.length, 26); h.writeUInt16LE(x.length, 28);
    const c = Buffer.alloc(46); c.writeUInt32LE(0x02014b50, 0); c.writeUInt16LE(20, 4); c.writeUInt16LE(20, 6); c.writeUInt32LE(crc(data), 16); c.writeUInt32LE(data.length, 20); c.writeUInt32LE(data.length, 24); c.writeUInt16LE(n.length, 28); c.writeUInt32LE(off, 42);
    parts.push(h, n, x, data); cd.push(c, n); off += 30 + n.length + x.length + data.length;
  }
  const cdb = Buffer.concat(cd); const e = Buffer.alloc(22); e.writeUInt32LE(0x06054b50, 0); e.writeUInt16LE(entries.length, 8); e.writeUInt16LE(entries.length, 10); e.writeUInt32LE(cdb.length, 12); e.writeUInt32LE(off, 16);
  return Buffer.concat([...parts, cdb, e]);
}

async function putGhost(name, data) {
  const b = container.getBlockBlobClient(name); try { await b.deleteIfExists({ deleteSnapshots: 'include' }); } catch {}
  const prefix = `gh${Date.now().toString(36)}`; const ids = []; const step = 1024 * 1024;
  await b.commitBlockList([], { tags: { ghostd_state: 'ghost', ghostd_size: String(data.length), ghostd_last_access: now, archive_version: '1' } });
  for (let i = 0, off = 0; off < data.length; i++, off += step) { const id = Buffer.from(`${prefix}-${String(i).padStart(6, '0')}`).toString('base64'); ids.push(id); await b.stageBlock(id, data.subarray(off, Math.min(data.length, off + step)), Math.min(data.length, off + step) - off); }
  let common = ids[0]; for (const id of ids) while (!id.startsWith(common)) common = common.slice(0, -1);
  await b.setTags({ ghostd_state: 'ghost', ghostd_size: String(data.length), ghostd_last_access: now, ghostd_block_prefix: common, archive_version: '1' });
}

export async function makeUpload(id, { ghost = true } = {}) {
  // two 10-minute chunks, one frame per kept second with gaps (pruned stretches), as FrameChunks writes them
  const chunkTimes = [[], []]; for (let t = 0; t < 600; t += 1) if (t % 17 !== 5) chunkTimes[0].push(t); for (let t = 600; t < 900; t += 1) if (!(t > 700 && t < 720)) chunkTimes[1].push(t);
  const entries = []; const man = { v: 1, kind: 'frames', container: 'mjpeg', codec: 'jpeg', chunkSeconds: 600, width: 360, height: 640, chunks: [] }; const want = {};
  entries.push(['frames/manifest.json', null]);
  chunkTimes.forEach((ts, ci) => {
    const ch = String(ci).padStart(4, '0'); let off = 0; const fr = [], bufs = [];
    ts.forEach((t, i) => { const j = fakeJpeg(id, t); fr.push({ i, t, pts: t * 1000, spans: [[t, t + 1]], rep: t, off, len: j.length }); bufs.push(j); off += j.length; want[t] = crypto.createHash('sha256').update(j).digest('hex'); });
    man.chunks.push({ chunk: ch, start: ci * 600, frames: ts.length, bytes: off });
    entries.push([`frames/${ch}.json`, Buffer.from(JSON.stringify({ v: 1, chunk: ch, start: ci * 600, codec: 'jpeg', encoder: 'ffmpeg-mjpeg', q: 4, fps: 1, frames: fr }))]);
    entries.push([`frames/${ch}.mjpeg`, Buffer.concat(bufs)]);
  });
  entries[0][1] = Buffer.from(JSON.stringify(man));
  const zip = storedZip(entries);
  const fname = `index/videos/${id}/frames.zip`;
  if (ghost) await putGhost(fname, zip); else { const b = container.getBlockBlobClient(fname); await b.upload(zip, zip.length, { tags: { ghostd_state: 'active', ghostd_size: String(zip.length), ghostd_last_access: now } }); }
  // cast.zip with cast/faces.json (boxes in stored-frame pixels), and the units file (AUF1 + header JSON + no rows)
  const faces = [{ t: 30, box: [36, 64, 72, 128] }, { t: 30, box: [0, 0, 10, 10] }, { t: 125, box: [90, 160, 36, 64] }, { t: 610, box: [180, 320, 90, 160] }, { t: 710, box: [1, 1, 5, 5] }];
  const cast = storedZip([['cast/faces.json', Buffer.from(JSON.stringify({ v: 1, faces }))]]);
  await container.getBlockBlobClient(`index/videos/${id}/cast.zip`).upload(cast, cast.length);
  const head = Buffer.from(JSON.stringify({ v: 1, id, dim: 0, units: [{ key: 'u1', n: 4, first: 30, last: 610, actor: 'A000007', rows: 0, faces: [0, 1, 2, 3, 4], rep: [], pick: [] }] }));
  const ub = Buffer.concat([Buffer.from('AUF1'), Buffer.alloc(4), head]); ub.writeInt32LE(head.length, 4);
  await container.getBlockBlobClient(`index/actors/units/${id}.bin`).upload(ub, ub.length);
  return { id, zipSize: zip.length, want, times: Object.keys(want).map(Number) };
}

if (import.meta.url === `file://${process.argv[1]}`) console.log(JSON.stringify(await makeUpload(process.argv[2] ?? 'fixtureAAA1', { ghost: process.argv[3] !== 'active' })));
