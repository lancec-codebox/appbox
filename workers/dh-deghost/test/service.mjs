// The Azurite suite through the service binding: caller Worker (test/caller) -> env.DEGHOST (dh-deghost, RPC) -> Azurite.
// Needs Azurite on 127.0.0.1:10000. Starts `wrangler dev` with both configs itself; writes ../.dev.vars (Azurite SAS, local only).
import fs from 'node:fs';
import crypto from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';
import { BlobServiceClient, StorageSharedKeyCredential } from '@azure/storage-blob';
import { content } from './fixtures-lib.mjs';
import { makeUpload } from './fixtures-media.mjs';
import { Deghost } from '../src/deghost.mjs';

const here = new URL('.', import.meta.url).pathname, root = new URL('..', import.meta.url).pathname;
const setup = what => JSON.parse(execFileSync('node', [here + 'fixtures.mjs', what]).toString());
const cred = new StorageSharedKeyCredential('devstoreaccount1', 'Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==');
const container = new BlobServiceClient('http://127.0.0.1:10000/devstoreaccount1', cred).getContainerClient('media');

const { sasUrl } = setup('none');
fs.writeFileSync(root + '.dev.vars', `SAS_URL=${sasUrl}\nADMIN_KEY=test-admin-key\nPREFIXES=index/,v/\n`);
const PORT = 8799, T = `http://127.0.0.1:${PORT}`;
const dev = spawn('npx', ['wrangler', 'dev', '-c', here + 'caller/wrangler.jsonc', '-c', root + 'wrangler.jsonc', '--port', String(PORT), '--ip', '127.0.0.1'], { cwd: root, stdio: ['ignore', 'pipe', 'pipe'] });
let devLog = ''; dev.stdout.on('data', d => devLog += d); dev.stderr.on('data', d => devLog += d);
for (let i = 0; ; i++) { try { if ((await fetch(T + '/nothing')).status) break; } catch {} if (i > 120) { console.error(devLog.slice(-3000)); process.exit(2); } await new Promise(r => setTimeout(r, 500)); }

const results = []; let failed = 0;
async function scenario(title, fn) { const t0 = performance.now(); try { const d = await fn(); results.push({ title, ok: true, ms: Math.round(performance.now() - t0), ...d }); } catch (e) { failed++; results.push({ title, ok: false, error: String(e?.stack ?? e).split('\n').slice(0, 3).join(' | ') }); } }
const assert = (c, m) => { if (!c) throw new Error(m); };
const same = (got, want, m) => assert(got.length === want.length && got.equals(want), `${m}: ${got.length} bytes, want ${want.length}`);
const state = async name => { const b = container.getBlockBlobClient(name); const p = await b.getProperties(); const t = (await b.getTags()).tags; return { length: p.contentLength, state: t.ghostd_state, lastAccess: t.ghostd_last_access, uncommitted: (await b.getBlockList('uncommitted')).uncommittedBlocks?.length ?? 0 }; };
const read = async (blob, off, len) => { const r = await fetch(`${T}/read?blob=${encodeURIComponent(blob)}${off != null ? `&off=${off}` : ''}${len != null ? `&len=${len}` : ''}`); const b = Buffer.from(await r.arrayBuffer()); return { status: r.status, body: b, json: () => JSON.parse(b.toString()) }; };
const ready = async blob => (await fetch(`${T}/ready?blob=${encodeURIComponent(blob)}`)).json();
// the storage server's clock: the Date of an Azurite answer at the time of the touch
const serverDate = async () => new Date((await fetch('http://127.0.0.1:10000/devstoreaccount1/media?restype=container')).headers.get('date'));

// ---- the spike's 8 cases, now through the binding (ready = touch + make readable; read = ready + JS ranged fetch) ----
await scenario('1 active: whole read (under the cap), touched with the server time', async () => {
  const { size } = setup('active'); const before = await state('v/active.bin'); const d0 = await serverDate();
  const r = await read('v/active.bin'); assert(r.status === 206, `status ${r.status} ${r.body.slice(0, 200)}`);
  same(r.body, content('v/active.bin', size), 'bytes'); const after = await state('v/active.bin');
  assert(after.state === 'active' && after.lastAccess > before.lastAccess, 'not touched');
  const la = new Date(after.lastAccess); assert(Math.abs(la - d0) < 5000, `last access ${after.lastAccess} vs server ${d0.toISOString()}`);
  assert(/\.0000000Z$/.test(after.lastAccess) || /:\d\d(\.0+)?Z$/.test(after.lastAccess), 'last access is not a server Date (second precision): ' + after.lastAccess);
  return { bytes: r.body.length, lastAccess: after.lastAccess };
});
await scenario('2 active: range 1000-200999', async () => {
  const { size } = setup('active'); const r = await read('v/active.bin', 1000, 200000); assert(r.status === 206, 'status ' + r.status);
  same(r.body, content('v/active.bin', size).subarray(1000, 201000), 'range'); return { bytes: r.body.length };
});
await scenario('3 ghost: ready hydrates (prefix blocks only), then whole read', async () => {
  const { size } = setup('ghost'); const before = await state('v/ghost.bin'); assert(before.length === 0 && before.state === 'ghost', 'setup');
  const rd = await ready('v/ghost.bin'); assert(rd.ok && rd.where === 'base' && rd.size === size, JSON.stringify(rd));
  const r = await read('v/ghost.bin'); same(r.body, content('v/ghost.bin', size), 'bytes');
  const after = await state('v/ghost.bin'); assert(after.length === size && after.state === 'active' && after.uncommitted === 0, JSON.stringify(after));
  return { ready: rd, after };
});
await scenario('4 ghost: a range read hydrates too', async () => {
  const { size } = setup('ghost'); const r = await read('v/ghost.bin', size - 5000, 5000); assert(r.status === 206, 'status ' + r.status);
  same(r.body, content('v/ghost.bin', size).subarray(size - 5000), 'range'); return { after: await state('v/ghost.bin') };
});
await scenario('5 transitioning: read from the snapshot, base blob not written', async () => {
  const { size, snapshot } = setup('trans');
  const rd = await ready('v/trans.bin'); assert(rd.ok && rd.where === 'snapshot' && rd.snapshot === snapshot, JSON.stringify(rd));
  const r = await read('v/trans.bin'); same(r.body, content('v/trans.bin', size), 'bytes');
  const after = await state('v/trans.bin'); assert(after.length === 0 && after.state === 'transitioning', 'base changed ' + JSON.stringify(after));
  return { where: rd.where, after };
});
await scenario('6 race: two reads of one ghost at once', async () => {
  const { size } = setup('race'); const want = content('v/race.bin', size);
  const [a, b] = await Promise.all([read('v/race.bin'), read('v/race.bin')]);
  same(a.body, want, 'first'); same(b.body, want, 'second'); const after = await state('v/race.bin');
  assert(after.length === size && after.state === 'active', JSON.stringify(after)); return { after };
});
await scenario('7 untagged blob: read as it is', async () => {
  setup('plain'); const r = await read('v/plain.bin'); same(r.body, content('v/plain.bin', 100000), 'bytes'); return {};
});
await scenario('8 missing blob: 404', async () => {
  const r = await read('v/nope.bin'); assert(r.status === 404, 'status ' + r.status); const rd = await ready('v/nope.bin'); assert(!rd.ok && rd.status === 404, JSON.stringify(rd)); return {};
});
// ---- the new rules ----
await scenario('9 refusals: range over the cap, a whole read of a big blob, a name outside the prefixes, a bad name', async () => {
  const big = Buffer.alloc(5 * 1024 * 1024, 7); await container.getBlockBlobClient('v/big.bin').upload(big, big.length);
  const a = await read('v/big.bin', 0, 4 * 1024 * 1024 + 1); assert(a.status === 413 && a.json().code === 'RangeTooBig', 'cap ' + a.status);
  const b = await read('v/big.bin'); assert(b.status === 413 && b.json().code === 'WholeRead', 'whole ' + b.status);
  const c = await read('other/x.bin', 0, 10); assert(c.status === 403, 'prefix ' + c.status);
  const d = await read('v/../x', 0, 10); assert(d.status === 400, 'name ' + d.status);
  return { codes: [a.json().code, b.json().code, c.json().code, d.json().code] };
});
await scenario('10 transitioning with no snapshot: a clear retryable error', async () => {
  const b = container.getBlockBlobClient('v/stuck.bin'); await b.commitBlockList([], { tags: { ghostd_state: 'transitioning', ghostd_size: '1000', ghostd_last_access: new Date(0).toISOString() } });
  const t0 = Date.now(); const rd = await ready('v/stuck.bin'); const r = await read('v/stuck.bin', 0, 10);
  assert(!rd.ok && rd.status === 503 && rd.retryable && rd.code === 'Transitioning', JSON.stringify(rd)); assert(r.status === 503 && r.json().retryable, 'read ' + r.status);
  return { ready: rd, ms: Date.now() - t0 };
});

// ---- frames from a ghosted frames.zip ----
const up = await makeUpload('fixtureAAA1');
const sha = b => crypto.createHash('sha256').update(b).digest('hex');
await scenario('11 frames: the right JPEG bytes for 3 times from a ghosted frames.zip', async () => {
  const before = await state('index/videos/fixtureAAA1/frames.zip'); assert(before.state === 'ghost' && before.length === 0, 'setup ' + JSON.stringify(before));
  const out = [];
  for (const [ask, t] of [[42.2, 42], [5, 4], [655.4, 655]]) {   // 5 is pruned (t % 17 == 5): the nearest kept frame is 4 (first) or 6
    const r = await fetch(`${T}/frame?u=fixtureAAA1&t=${ask}`); const b = Buffer.from(await r.arrayBuffer());
    assert(r.status === 200, `t=${ask}: ${r.status} ${b.slice(0, 200)}`); const got = Number(r.headers.get('x-t'));
    assert(got === t, `t=${ask}: frame ${got}, want ${t}`); assert(sha(b) === up.want[t], `t=${ask}: bytes differ`);
    out.push({ ask, t: got, bytes: b.length });
  }
  const after = await state('index/videos/fixtureAAA1/frames.zip'); assert(after.state === 'active' && after.length === up.zipSize, 'after ' + JSON.stringify(after));
  return { out, zipSize: up.zipSize, after };
});
await scenario('12 frames: two concurrent frame reads of one ghost', async () => {
  const u = await makeUpload('fixtureBBB2');
  const [a, b] = await Promise.all([fetch(`${T}/frame?u=fixtureBBB2&t=100`), fetch(`${T}/frame?u=fixtureBBB2&t=800`)]);
  const ab = Buffer.from(await a.arrayBuffer()), bb = Buffer.from(await b.arrayBuffer());
  assert(a.status === 200 && b.status === 200, `status ${a.status} ${b.status} ${ab.slice(0, 200)} ${bb.slice(0, 200)}`);
  assert(sha(ab) === u.want[100] && sha(bb) === u.want[800], 'bytes differ');
  const after = await state('index/videos/fixtureBBB2/frames.zip'); assert(after.state === 'active' && after.length === u.zipSize && after.uncommitted === 0, JSON.stringify(after));
  return { after };
});
await scenario('13 /v1/frames shape: at=600 around=2 step=3 (hit flags, neighbours, base64 JPEGs)', async () => {
  const j = await (await fetch(`${T}/frames?u=fixtureAAA1&t=600&around=2`)).json();
  const ts = j.frames.map(f => f.t); assert(JSON.stringify(ts) === JSON.stringify([594, 597, 600, 603, 606]), 'times ' + ts);
  assert(j.frames.filter(f => f.hit).length === 1 && j.frames[2].hit && j.frames[2].timestamp === '0:10:00', 'hit');
  assert(sha(Buffer.from(j.frames[2].jpeg, 'base64')) === up.want[600], 'jpeg'); return { times: ts };
});
await scenario('14 /v1/actors/shots shape: units file + cast/faces.json + frames', async () => {
  const j = await (await fetch(`${T}/shots?u=fixtureAAA1&unit=u1&count=6`)).json();
  assert(j.unit === 'u1' && j.actor === 'A000007' && j.faces === 4, JSON.stringify(j).slice(0, 300));
  const ts = j.shots.map(s => s.t); assert(JSON.stringify(ts) === JSON.stringify([30, 125, 610]), 'shot times ' + ts);   // 710 is pruned: the nearest kept frame is > 1.5 s away
  assert(JSON.stringify(j.shots[0].box) === JSON.stringify([0.1, 0.1, 0.2, 0.2]), 'box ' + j.shots[0].box);   // the bigger of the two faces at t=30
  assert(sha(Buffer.from(j.shots[2].jpeg, 'base64')) === up.want[610], 'jpeg'); return { times: ts };
});

// ---- the memory fix: wasm linear memory in Node over the ghost hydrate of a 3 MB blob, ready only ----
await scenario('15 wasm memory does not grow with the blob: ready() of a 3 MB and a 30 MB ghost, then 20 more', async () => {
  setup('ghost'); const dg = new Deghost(new WebAssembly.Module(fs.readFileSync(root + 'src/deghost.wasm')));
  const m0 = dg.memoryBytes; assert((await dg.ready(sasUrl, 'v/ghost.bin')).status === 200, 'ready 3 MB'); const m1 = dg.memoryBytes;
  const SIZE = 30 * 1024 * 1024, b = container.getBlockBlobClient('v/big-ghost.bin'), pre = 'bg' + Date.now().toString(36), ids = [];
  await b.commitBlockList([], { tags: { ghostd_state: 'ghost', ghostd_size: String(SIZE) } });
  for (let i = 0; i < 30; i++) { const id = Buffer.from(`${pre}-${String(i).padStart(6, '0')}`).toString('base64'); ids.push(id); await b.stageBlock(id, Buffer.alloc(1 << 20, i), 1 << 20); }
  let common = ids[0]; for (const id of ids) while (!id.startsWith(common)) common = common.slice(0, -1);
  await b.setTags({ ghostd_state: 'ghost', ghostd_size: String(SIZE), ghostd_last_access: new Date(0).toISOString(), ghostd_block_prefix: common });
  const r = await dg.ready(sasUrl, 'v/big-ghost.bin'); assert(r.status === 200 && Number(r.meta.size) === SIZE, 'ready 30 MB ' + r.status);
  for (let i = 0; i < 20; i++) await dg.ready(sasUrl, 'v/big-ghost.bin');
  const m2 = dg.memoryBytes; assert(m2 - m1 < 4 * 1024 * 1024, `memory grew with the blob: ${m1} -> ${m2}`);
  const MB = x => +(x / 2 ** 20).toFixed(1); return { startMB: MB(m0), after3MBghostMB: MB(m1), after30MBghostAnd20MoreMB: MB(m2) };
});

await scenario('16 no breaker: 250 ready calls on 250 distinct blobs inside a minute all succeed', async () => {
  const names = Array.from({ length: 250 }, (_, i) => `v/many-${i}.bin`);
  for (let i = 0; i < names.length; i += 25) await Promise.all(names.slice(i, i + 25).map(n => container.getBlockBlobClient(n).upload(Buffer.from('x' + n), 1 + n.length)));
  const t0 = Date.now(); const out = [];
  for (const n of names) out.push(await ready(n));
  const bad = out.filter(o => !o.ok || /breaker/i.test(JSON.stringify(o)));
  assert(bad.length === 0, `${bad.length} of 250 failed, first: ${JSON.stringify(bad[0])}`);
  assert(Date.now() - t0 < 60000, 'took over a minute: not a valid breaker test');
  return { calls: out.length, ms: Date.now() - t0 };
});
dev.kill('SIGTERM');

console.log(JSON.stringify({ failed, results }, null, 1));
process.exit(failed ? 1 : 0);
