// Renders Host/Assets/web/index.html in headless Edge/Chrome like page-test.mjs, but the plugin ops go to the REAL dh-table / dh-search Workers and GitHub (live-bridge.mjs).
// Host-only ops (store SAS, Medusa, device flow, D1 writes) keep the mock's shapes. The only write is a fleet-two-step DRY RUN (dry_run=true, count=1, round=phonecheck).
//   LIVE_TABLE_KEY=... LIVE_GH_TOKEN=... node indexnode-android/Tests/PageTest/page-live.mjs [outDir]
// Prints one "ok/FAIL" line per check (numbers compared included) and writes <outDir>/live-report.json. Keys are never printed (live-bridge redacts).
import { spawn, execFileSync } from 'node:child_process';
import { readFileSync, mkdirSync, writeFileSync, existsSync } from 'node:fs';
import { createServer } from 'node:http';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { tmpdir } from 'node:os';
import { createLiveBridge, HOST_ONLY } from './live-bridge.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const out = process.argv[2] || join(tmpdir(), 'page-live-shots'); mkdirSync(out, { recursive: true });
const html = readFileSync(join(here, '..', '..', 'Host', 'Assets', 'web', 'index.html'), 'utf8');
const mock = readFileSync(join(here, 'mock-bridge.js'), 'utf8');
const live = createLiveBridge();
const browsers = [process.env.BROWSER, 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', 'C:/Program Files/Microsoft/Edge/Application/msedge.exe', '/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].filter(Boolean);
const exe = browsers.find(existsSync); if (!exe) { console.error('no Edge/Chrome found (set BROWSER)'); process.exit(2); }

const srv = createServer((q, r) => { r.setHeader('content-type', 'text/html'); r.end(html); }).listen(0, '127.0.0.1'); await new Promise(r => srv.once('listening', r));
const port = srv.address().port, dbg = 9300 + Math.floor(Math.random() * 500), ud = join(tmpdir(), 'page-live-' + Date.now());
const br = spawn(exe, ['--headless=new', '--disable-gpu', '--no-sandbox', '--remote-debugging-port=' + dbg, '--user-data-dir=' + ud, '--window-size=390,844', 'about:blank'], { stdio: 'ignore' });
let target; for (let i = 0; i < 100 && !target; i++) { try { target = (await (await fetch('http://127.0.0.1:' + dbg + '/json')).json()).find(x => x.type === 'page'); } catch { } if (!target) await new Promise(r => setTimeout(r, 200)); }
if (!target) { console.error('browser did not start'); br.kill(); process.exit(2); }
const ws = new WebSocket(target.webSocketDebuggerUrl); await new Promise(r => ws.onopen = r);
let id = 0; const pend = new Map(), errors = [];
ws.onmessage = async e => {
  const m = JSON.parse(e.data);
  if (m.id && pend.has(m.id)) { pend.get(m.id)(m); pend.delete(m.id); }
  else if (m.method === 'Runtime.bindingCalled' && m.params.name === '__liveCall') { const reply = await live.handle(m.params.payload); send('Runtime.evaluate', { expression: '__liveReply(' + JSON.stringify(reply) + ')' }); }
  else if (m.method === 'Runtime.exceptionThrown') errors.push(m.params.exceptionDetails.exception?.description || m.params.exceptionDetails.text);
  else if (m.method === 'Runtime.consoleAPICalled' && m.params.type === 'error') errors.push(m.params.args.map(a => a.value ?? a.description).join(' '));
};
const send = (method, params = {}) => new Promise(r => { const i = ++id; pend.set(i, r); ws.send(JSON.stringify({ id: i, method, params })); });
const ev = async expr => { const r = await send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true }); if (r.result.exceptionDetails) throw new Error(r.result.exceptionDetails.exception?.description || 'eval failed'); return r.result.result.value; };
const sleep = ms => new Promise(r => setTimeout(r, ms));
const until = async (fn, ms, what) => { const t0 = Date.now(); for (;;) { const v = await fn(); if (v) return v; if (Date.now() - t0 > ms) return null; await sleep(1000); } };
const shot = async name => { const r = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false }); const p = join(out, name + '.png'); writeFileSync(p, Buffer.from(r.result.data, 'base64')); return p; };
const rows = []; const fails = [];
const check = (tab, what, ok, detail) => { console.log((ok ? 'ok   ' : 'FAIL ') + tab + ': ' + what + (detail ? ' [' + live.redact(detail) + ']' : '')); rows.push({ tab, what, ok, detail: live.redact(detail || '') }); if (!ok) fails.push(tab + ': ' + what); };
const tab = async t => { await ev("show('" + t + "')"); await sleep(600); };
const txt = sel => ev("document.querySelector(" + JSON.stringify(sel) + ")?.innerText ?? ''");
const setv = (i, v) => ev("(()=>{const e=document.getElementById('" + i + "');if(e.type==='checkbox')e.checked=" + JSON.stringify(v) + ";else e.value=" + JSON.stringify(String(v)) + ";e.dispatchEvent(new Event('input',{bubbles:true}));})()");
const click = i => ev("document.getElementById('" + i + "').click()");
const nums = s => Object.fromEntries([...String(s).matchAll(/([A-Za-z][A-Za-z ]*?)\s+([\d,]+)(?=\s|$)/g)].map(m => [m[1].trim(), +m[2].replace(/,/g, '')]));
const gh = args => JSON.parse(execFileSync('gh', args, { env: { ...process.env, GH_TOKEN: process.env.LIVE_GH_TOKEN }, encoding: 'utf8' }));
const shots = {};

await send('Page.enable'); await send('Runtime.enable'); await send('Runtime.addBinding', { name: '__liveCall' });
await send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 2, mobile: true });
await send('Page.addScriptToEvaluateOnNewDocument', { source: mock });
await send('Page.addScriptToEvaluateOnNewDocument', { source: live.shim });
await send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/' }); await sleep(1500);

// ---- Setup / keys: the page fetches the keys with the GitHub token (the phone's fallback route) ----
await tab('setup'); await click('wrefresh');
const keysOk = await until(async () => (await txt('#wmsg')).includes('Keys received'), 15000);
check('Setup', 'Refresh keys (GitHub route, GET /config) fills table/stage/search keys without typing', !!keysOk, await txt('#wmsg'));
check('Setup', 'the three key lines show "Key set"', /Key set[\s\S]*Key set[\s\S]*Key set/.test(await txt('#s-workers')), (await txt('#s-workers')).replace(/\s+/g, ' ').slice(0, 160));
shots.setup = await shot('live-2-setup');

// ---- Status: queue card vs GET /status ----
const getStatus = async () => { const r = await fetch('https://dh-table.ref12cf.workers.dev/status', { headers: { 'x-table-key': process.env.LIVE_TABLE_KEY } }); return r.ok ? r.json() : { httpError: r.status }; };
const st = await getStatus();
await tab('status'); await click('qload');
await until(async () => /videos in/.test(await txt('#qsum')) || ((await txt('#qmsg')).length > 0 && !/Loading/.test(await txt('#qmsg'))), 30000);
await sleep(500);
shots.status = await shot('live-1-status');
if (st.httpError) {
  // dh-table /status itself is failing (Worker side): the card must say so in one line, and the Status comparison is BLOCKED, not failed.
  check('Status', 'BLOCKED: GET /status is HTTP ' + st.httpError + ' on dh-table (Worker bug, not the page); the card shows a one-line error', (await txt('#qmsg')).length > 0 && !/undefined|NaN/.test(await txt('#qsum')), 'qmsg=' + (await txt('#qmsg')));
} else {
// Totals move while nodes work: refetch the Worker right after the card drew, and accept a small drift (reported).
let st2 = await getStatus(); if (st2.httpError) st2 = st; // flapping Worker: compare with the first read only
const sum = await txt('#qsum'), card = nums(await txt('#qrows'));
const tt = st.totals, tt2 = st2.totals, nf = n => Number(n).toLocaleString('en-US');
const m = sum.match(/([\d,]+) videos in ([\d,]+) sources . ([\d,]+) waiting . ([\d,]+) reserved/); const shown = m ? m.slice(1).map(x => +x.replace(/,/g, '')) : [];
const want = [tt.total, st.sources.length, tt.waiting, tt.reserved];
check('Status', 'summary line equals GET /status totals (videos, sources, waiting, reserved)', JSON.stringify(shown) === JSON.stringify(want) || JSON.stringify(shown) === JSON.stringify([tt2.total, st2.sources.length, tt2.waiting, tt2.reserved]), 'card=' + shown + ' status=' + want + ' status-after=' + [tt2.total, st2.sources.length, tt2.waiting, tt2.reserved]);
const cols = [['Waiting', 'waiting'], ['Reserved by a node', 'reserved'], ['Done', 'done'], ['Duplicates', 'duplicate'], ['Unavailable', 'unavailable'], ['Failed', 'failed']];
const rowTxt = await txt('#qrows');
check('Status', 'queue rows (waiting/reserved/done/duplicates/unavailable/failed) equal GET /status totals', cols.every(([l, k]) => new RegExp(l + '\\s+(' + [tt[k], tt2[k]].map(nf).join('|') + ')\\b').test(rowTxt)), cols.map(([l, k]) => l + ' card=' + (rowTxt.match(new RegExp(l + '\\s+([\\d,]+)')) || [])[1] + ' status=' + tt[k]).join('; '));
check('Status', 'Nodes holding work equals GET /status nodes', (await txt('#qrows')).includes('Nodes holding work') === (new Set((st.nodes || []).map(n => n.node)).size > 0), 'status nodes rows=' + (st.nodes || []).length);
}
check('Status', 'newest-indexed list (Recent card) is on the page', !!(await ev("!!document.getElementById('rccard')")), 'the 0.2.x page has no Recent card (removed in 0.2.0; see briefs/phone-status-restore.md)');
check('Status', 'Describe card (host-only: reads the store with the SAS) shows the host-only shape', /No data|reason|no store|host-only/i.test(await txt('#dsum')), await txt('#dsum'));

// ---- Sources ----
await tab('sources'); await until(async () => /sources/.test(await txt('#srsum')) && !/Loading/.test(await txt('#srsum')), 30000);
const srs = await txt('#srsum'); shots.sources = await shot('live-3-sources');
const q = await (await fetch('https://dh-table.ref12cf.workers.dev/media()?$filter=' + encodeURIComponent("PartitionKey eq 'source'") + '&$select=PartitionKey,RowKey,priority,halted,trusted', { headers: { 'x-table-key': process.env.LIVE_TABLE_KEY, Accept: 'application/json;odata=nometadata', 'x-ms-version': '2019-02-02' } })).json();
const tRows = q.value, tHalted = tRows.filter(r => r.halted === true || r.halted === 'true').length, tTrusted = tRows.filter(r => r.trusted === true || r.trusted === 'true').length;
const sm = srs.match(/([\d,]+) sources . ([\d,]+) trusted . ([\d,]+) halted . ([\d,]+) videos waiting/);
check('Sources', 'list loads and the count equals the table\'s source rows', !!sm && +sm[1].replace(/,/g, '') === tRows.length, 'page=' + (sm && sm[1]) + ' table=' + tRows.length);
check('Sources', 'trusted / halted counts equal the table', !!sm && +sm[2] === tTrusted && +sm[3] === tHalted, 'page trusted=' + (sm && sm[2]) + ' halted=' + (sm && sm[3]) + ' table trusted=' + tTrusted + ' halted=' + tHalted);
const waitSum = st.sources.reduce((a, x) => a + x.waiting, 0);
check('Sources', '"videos waiting" equals the sum of waiting in GET /status', !!sm && +sm[4].replace(/,/g, '') === waitSum, 'page=' + (sm && sm[4]) + ' status sum=' + waitSum);
const pris = await ev("[...document.querySelectorAll('#srlist .src')].slice(0,10).map(e=>e.innerText.replace(/\\s+/g,' '))");
const top = Math.max(...tRows.filter(r => !(r.halted === true || r.halted === 'true')).map(r => +r.priority || 0));
check('Sources', 'priorities are shown, the first card carries the table\'s top priority', pris.length > 0 && /priority\s*:?\s*\d+|prio|P\d+|\b\d+\b/i.test(pris[0]) && new RegExp('(priority|prio)\\D{0,3}' + top + '\\b', 'i').test(pris[0]), 'first card: ' + (pris[0] || '').slice(0, 140) + ' | table top priority=' + top);

// ---- Search: a still of 8FIX2oCdyEY ----
await tab('search');
const stillPath = process.env.LIVE_STILL || join(here, 'fixtures', '8FIX2oCdyEY-maxres.jpg');
let stillB64 = null; if (existsSync(stillPath)) stillB64 = readFileSync(stillPath).toString('base64'); else { const r = await fetch('https://i.ytimg.com/vi/8FIX2oCdyEY/maxresdefault.jpg'); stillB64 = Buffer.from(await r.arrayBuffer()).toString('base64'); }
await ev("pic={b64:" + JSON.stringify(stillB64) + ",url:'',w:1280,h:720,name:'8FIX2oCdyEY'};document.getElementById('findactors').disabled=false;");
await click('findactors'); const found = await until(async () => (await ev("document.querySelectorAll('#results .cand').length")) > 0 || /No one|failed|error/i.test(await txt('#searchmsg')), 60000);
shots.search = await shot('live-4-search');
const cands = await ev("[...document.querySelectorAll('#results .cand')].map(b=>b.dataset.actor)");
let hit = null; const seen = [];
for (const a of cands) { await ev("document.querySelector('#results .cand[data-actor=\"" + a + "\"]').click()"); await until(async () => !/Loading/.test(await ev("document.querySelector('#results .cand[data-actor=\"" + a + "\"]').closest('.face').querySelector('.fbox').innerText")), 30000);
  const links = await ev("[...document.querySelector('#results .cand[data-actor=\"" + a + "\"]').closest('.face').querySelectorAll('.fbox a')].map(x=>x.href)"); seen.push(a + ':' + links.length);
  if (!hit && links.some(l => l.includes('8FIX2oCdyEY'))) { hit = a; shots.searchActor = await shot('live-4b-search-actor'); } }
check('Search', 'a still of 8FIX2oCdyEY: the actors search answers with faces and candidates (search key came from /config)', cands.length > 0, cands.length + ' candidates: ' + seen.join(' '));
check('Search', 'a candidate actor\'s dramas include 8FIX2oCdyEY (the drama is returned)', !!hit, hit ? 'via ' + hit : 'none of ' + cands.length + ' candidates lists it');

// ---- Fleet ----
await tab('fleet'); await until(async () => (await ev("document.querySelectorAll('#tsruns .res').length")) > 0, 20000); await sleep(500);
const want2 = gh(['run', 'list', '-R', 'ref12labs/webbox', '--workflow', 'fleet-two-step.yml', '--limit', '10', '--json', 'databaseId,status,conclusion,displayTitle']);
const wantD = gh(['run', 'list', '-R', 'ref12labs/webbox', '--workflow', 'fleet-downloaders.yml', '--limit', '10', '--json', 'databaseId,status,conclusion,displayTitle']);
const pageRuns = async sel => ev("[...document.querySelectorAll('" + sel + " .res')].map(r=>({url:r.querySelector('a')?.href||'',chip:r.querySelector('.chip')?.innerText||'',title:r.querySelector('.t')?.innerText||''}))");
const idOf = u => +(u.match(/runs\/(\d+)/) || [])[1];
const p2 = await pageRuns('#tsruns'), pD = await pageRuns('#dlruns'); shots.fleet = await shot('live-5-fleet');
check('Fleet', 'two-step: the page\'s last-10 list = gh run list (ids, in order)', JSON.stringify(p2.map(r => idOf(r.url))) === JSON.stringify(want2.map(r => r.databaseId)), 'page=' + p2.length + ' gh=' + want2.length + ' first page=' + idOf((p2[0] || {}).url) + ' first gh=' + (want2[0] || {}).databaseId);
check('Fleet', 'downloaders: the page\'s last-10 list = gh run list (ids, in order)', JSON.stringify(pD.map(r => idOf(r.url))) === JSON.stringify(wantD.map(r => r.databaseId)), 'page=' + pD.length + ' gh=' + wantD.length);
const stateOk = (pr, w) => pr.every((r, i) => w[i] && r.title === w[i].displayTitle);
check('Fleet', 'run titles (the inputs) equal gh display titles', stateOk(p2, want2) && stateOk(pD, wantD), 'two-step first: ' + (p2[0] || {}).title);
const before = new Set(p2.map(r => idOf(r.url)));
await setv('tsround', 'phonecheck'); await setv('tscount', 1); await setv('tsdry', true);
await click('tsgo'); await sleep(200); const conf = await txt('#tsconf'); await click('tsgo');
check('Fleet', 'the page asks to confirm and says dry_run=true before dispatching', conf.includes('dry_run=true'), conf);
const sent = await ev("window.__calls.filter(c=>c.m==='plugin'&&c.a.op==='fleetStart').map(c=>c.a)");
check('Fleet', 'the page built the dispatch (two-step, count 1, dry_run true, round phonecheck)', sent.length === 1 && sent[0].workflow === 'two-step' && sent[0].count === 1 && sent[0].dry_run === true && sent[0].round === 'phonecheck', JSON.stringify(sent));
const started = await until(async () => /Started/.test(await txt('#tsmsg')), 20000);
check('Fleet', 'the bridge sent it with the token and GitHub accepted it (204)', !!started, await txt('#tsmsg'));
let mine = null;
for (let i = 0; i < 40 && !mine; i++) { await click('flrefresh'); await sleep(3000); mine = (await pageRuns('#tsruns')).find(r => !before.has(idOf(r.url)) && /phonecheck/.test(r.title)); }
check('Fleet', 'the new run (round phonecheck) appears in the page\'s list', !!mine, mine ? mine.title + ' ' + mine.url : 'not seen in 2 min');
let fin = null;
for (let i = 0; i < 100 && mine && !fin; i++) { await click('flrefresh'); await sleep(5000); const r = (await pageRuns('#tsruns')).find(x => x.url === mine.url); if (r && !/^(queued|in_progress|waiting|pending|requested)$/.test(r.chip.trim())) fin = r; }
shots.fleetAfter = await shot('live-5b-fleet-after');
check('Fleet', 'the dry run succeeds', !!fin && fin.chip.trim() === 'success', fin ? fin.chip + ' ' + fin.url : 'not finished in ~8 min');

// ---- Keys: what the plugin reads vs GET /config ----
const cfgNow = await (await fetch('https://dh-table.ref12cf.workers.dev/config', { headers: { Authorization: 'Bearer ' + process.env.LIVE_GH_TOKEN, 'User-Agent': 'x' } })).json();
check('Keys', 'GET /config keys: tableUrl,tableKey,stageUrl,stageNodeKey,searchUrl,searchKey (what PhoneConfig.Fill reads)', JSON.stringify(Object.keys(cfgNow).sort()) === JSON.stringify(['searchKey', 'searchUrl', 'stageNodeKey', 'stageUrl', 'tableKey', 'tableUrl']), Object.keys(cfgNow).join(','));
await tab('settings'); shots.settings = await shot('live-6-settings');
check('page', 'no script errors', errors.length === 0, errors.slice(0, 3).join(' | '));
check('host-only', 'not verifiable here: ' + Object.entries(HOST_ONLY).map(([k, v]) => k + ' (' + v + ')').join('; ') + '; refreshKeys via phone-config.json in the store (SAS)', true, '');
writeFileSync(join(out, 'live-report.json'), JSON.stringify({ rows, shots, ops: live.calls }, null, 1));
ws.close(); br.kill(); srv.close();
console.log(fails.length ? '\n' + fails.length + ' check(s) failed' : '\nall live checks passed; report + screenshots in ' + out);
process.exit(fails.length ? 1 : 0);
