// LIVE (owner-approved SAS): dh-deghost + the test caller under local workerd (wrangler dev), real nexisdrivewus2/media.
// 10 frames from ghosted uploads (cold = ghost, then warm), 5 shots, each compared with the check server's answer for the same request.
// Records: ms cold/warm, bytes committed by the un-ghost (the whole zip, ghostd_size), tags before/after. Reads tags only; changes no ghosting.
// Env: CHECK_TOKEN (the check server's token). The SAS comes from ../.dev.vars (never printed).
import fs from 'node:fs';
import { spawn } from 'node:child_process';
const here = new URL('.', import.meta.url).pathname, root = new URL('..', import.meta.url).pathname;
const sas = fs.readFileSync(root + '.dev.vars', 'utf8').match(/SAS_URL=(.*)/)[1].trim(); const base = new URL(sas);
const CHECK = 'https://ddindex-check-westus2.greenriver-79c5437e.westus2.azurecontainerapps.io';
const tags = async blob => { const u = new URL(base.origin + base.pathname + '/' + blob + base.search + '&comp=tags'); const r = await fetch(u, { headers: { 'x-ms-version': '2021-12-02' }, cache: 'no-store' }); const x = await r.text(); const t = { status: r.status, date: r.headers.get('date') }; for (const m of x.matchAll(/<Key>(.*?)<\/Key><Value>(.*?)<\/Value>/g)) t[m[1]] = m[2]; return t; };
const PORT = 8798, T = `http://127.0.0.1:${PORT}`;
const dev = spawn('npx', ['wrangler', 'dev', '-c', here + 'caller/wrangler.jsonc', '-c', root + 'wrangler.jsonc', '--port', String(PORT), '--ip', '127.0.0.1'], { cwd: root, stdio: ['ignore', 'pipe', 'pipe'] });
let log = ''; dev.stdout.on('data', d => log += d); dev.stderr.on('data', d => log += d);
for (let i = 0; ; i++) { try { if ((await fetch(T + '/x')).status) break; } catch {} if (i > 120) { console.error(log.replace(/sig=[^&\s"]+/g, 'sig=X').slice(-2000)); process.exit(2); } await new Promise(r => setTimeout(r, 500)); }
const timed = async (url, init) => { const t0 = performance.now(); const r = await fetch(url, init); const b = Buffer.from(await r.arrayBuffer()); return { status: r.status, ms: Math.round(performance.now() - t0), body: b, headers: r.headers }; };
const check = (p) => timed(CHECK + p, { headers: { authorization: 'Bearer ' + process.env.CHECK_TOKEN } });

const FRAMES = JSON.parse(process.env.FRAME_IDS), SHOTS = JSON.parse(process.env.SHOT_UNITS);
const out = { at: new Date().toISOString(), frames: [], shots: [] };
for (const id of FRAMES) {
  const blob = `index/videos/${id}/frames.zip`; const before = await tags(blob); const t = 120;
  const cold = await timed(`${T}/frame?u=${id}&t=${t}`); const after = await tags(blob);
  const warm = await timed(`${T}/frame?u=${id}&t=${t + 33}`);
  const warmJson = await timed(`${T}/frames?u=${id}&t=${t}&around=2`);
  const ck = await check(`/v1/frames?upload=${id}&at=${t}&around=2&step=3&width=360`);
  let cmp = null;
  if (warmJson.status === 200 && ck.status === 200) { const a = JSON.parse(warmJson.body), b = JSON.parse(ck.body); cmp = { ours: a.frames.map(f => f.t), check: b.frames.map(f => f.t), sameTimes: JSON.stringify(a.frames.map(f => [f.t, f.hit])) === JSON.stringify(b.frames.map(f => [f.t, f.hit])), oursKB: Math.round(warmJson.body.length / 1024), checkKB: Math.round(ck.body.length / 1024) }; }
  out.frames.push({ id, before: { state: before.ghostd_state, size: +before.ghostd_size, last: before.ghostd_last_access }, after: { state: after.ghostd_state, last: after.ghostd_last_access, serverDate: after.date },
    coldMs: cold.ms, coldStatus: cold.status, frameT: cold.headers.get('x-t'), jpegBytes: cold.body.length, warmMs: warm.ms, warmStatus: warm.status, frames5WarmMs: warmJson.ms, checkMs: ck.ms, checkStatus: ck.status, cmp,
    committedBytes: before.ghostd_state === 'ghost' && after.ghostd_state === 'active' ? +before.ghostd_size : 0, err: cold.status !== 200 ? cold.body.toString().slice(0, 200) : undefined });
  console.error(JSON.stringify(out.frames.at(-1)));
}
for (const [id, unit] of SHOTS) {
  const ours = await timed(`${T}/shots?u=${id}&unit=${encodeURIComponent(unit)}&count=6`);
  const again = await timed(`${T}/shots?u=${id}&unit=${encodeURIComponent(unit)}&count=6`);
  const ck = await check(`/v1/actors/shots?upload=${id}&unit=${encodeURIComponent(unit)}&count=6&width=360`);
  let cmp = null;
  if (ours.status === 200 && ck.status === 200) { const a = JSON.parse(ours.body), b = JSON.parse(ck.body); cmp = { ours: a.shots.map(s => s.t), check: b.shots.map(s => s.t), sameTimes: JSON.stringify(a.shots.map(s => s.t)) === JSON.stringify(b.shots.map(s => s.t)), boxesClose: a.shots.every((s, i) => b.shots[i] && s.box.every((v, k) => Math.abs(v - b.shots[i].box[k]) < 0.02)), faces: [a.faces, b.faces], actor: [a.actor, b.actor] }; }
  out.shots.push({ id, unit, ms: ours.ms, warmMs: again.ms, status: ours.status, checkMs: ck.ms, checkStatus: ck.status, cmp, err: ours.status !== 200 ? ours.body.toString().slice(0, 200) : undefined });
  console.error(JSON.stringify(out.shots.at(-1)));
}
dev.kill('SIGTERM');
console.log(JSON.stringify(out, null, 1));
