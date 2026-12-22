// Renders Host/Assets/web/index.html in headless Edge/Chrome with Tests/PageTest/mock-bridge.js as the WebView bridge, screenshots every tab at phone width,
// and checks what the Fleet, Setup, Sources and Search tabs send to the plugin. No Android, no network.
//   node indexnode-android/Tests/PageTest/page-test.mjs [outDir]
import { spawn } from 'node:child_process';
import { readFileSync, mkdirSync, writeFileSync, existsSync } from 'node:fs';
import { createServer } from 'node:http';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { tmpdir } from 'node:os';

const here = dirname(fileURLToPath(import.meta.url));
const out = process.argv[2] || join(tmpdir(), 'page-shots'); mkdirSync(out, { recursive: true });
const html = readFileSync(join(here, '..', '..', 'Host', 'Assets', 'web', 'index.html'), 'utf8');
const mock = readFileSync(join(here, 'mock-bridge.js'), 'utf8');
const browsers = [process.env.BROWSER, 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', 'C:/Program Files/Microsoft/Edge/Application/msedge.exe', '/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].filter(Boolean);
const exe = browsers.find(existsSync); if (!exe) { console.error('no Edge/Chrome found (set BROWSER)'); process.exit(2); }

const srv = createServer((q, r) => { r.setHeader('content-type', 'text/html'); r.end(html); }).listen(0, '127.0.0.1'); await new Promise(r => srv.once('listening', r));
const port = srv.address().port, dbg = 9300 + Math.floor(Math.random() * 500);
const ud = join(tmpdir(), 'page-test-' + Date.now());
const br = spawn(exe, ['--headless=new', '--disable-gpu', '--no-sandbox', '--remote-debugging-port=' + dbg, '--user-data-dir=' + ud, '--window-size=390,844', 'about:blank'], { stdio: 'ignore' });
let target; for (let i = 0; i < 100 && !target; i++) { try { const l = await (await fetch('http://127.0.0.1:' + dbg + '/json')).json(); target = l.find(x => x.type === 'page'); } catch { } if (!target) await new Promise(r => setTimeout(r, 200)); }
if (!target) { console.error('browser did not start'); br.kill(); process.exit(2); }
const ws = new WebSocket(target.webSocketDebuggerUrl); await new Promise(r => ws.onopen = r);
let id = 0; const pend = new Map(), errors = [];
ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id && pend.has(m.id)) { pend.get(m.id)(m); pend.delete(m.id); } else if (m.method === 'Runtime.exceptionThrown') errors.push(m.params.exceptionDetails.exception?.description || m.params.exceptionDetails.text); else if (m.method === 'Runtime.consoleAPICalled' && m.params.type === 'error') errors.push(m.params.args.map(a => a.value ?? a.description).join(' ')); };
const send = (method, params = {}) => new Promise(r => { const i = ++id; pend.set(i, r); ws.send(JSON.stringify({ id: i, method, params })); });
const ev = async expr => { const r = await send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true }); if (r.result.exceptionDetails) throw new Error(r.result.exceptionDetails.exception?.description || 'eval failed'); return r.result.result.value; };
const sleep = ms => new Promise(r => setTimeout(r, ms));
const shot = async name => { const r = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false }); writeFileSync(join(out, name + '.png'), Buffer.from(r.result.data, 'base64')); };
const fails = []; const check = (ok, what) => { console.log((ok ? 'ok   ' : 'FAIL ') + what); if (!ok) fails.push(what); };
const canon = x => JSON.stringify(x, (k, v) => v && typeof v === 'object' && !Array.isArray(v) ? Object.fromEntries(Object.entries(v).sort(([p], [q]) => p < q ? -1 : 1)) : v);
const eq = (a, b, what) => check(canon(a) === canon(b), what + (canon(a) === canon(b) ? '' : ' (got ' + JSON.stringify(a) + ', want ' + JSON.stringify(b) + ')'));
const plugin = async () => (await ev('window.__calls.filter(c=>c.m==="plugin").map(c=>c.a)'));
const clear = () => ev('window.__calls.length=0');
const tab = async t => { await ev("show('" + t + "')"); await sleep(400); };
const setv = (id, v) => ev("(()=>{const e=document.getElementById('" + id + "');if(e.type==='checkbox')e.checked=" + JSON.stringify(v) + ";else e.value=" + JSON.stringify(String(v)) + ";e.dispatchEvent(new Event('input',{bubbles:true}));})()");
const click = id => ev("document.getElementById('" + id + "').click()");

await send('Page.enable'); await send('Runtime.enable');
await send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 2, mobile: true });
await send('Page.addScriptToEvaluateOnNewDocument', { source: mock });
await send('Page.navigate', { url: 'http://127.0.0.1:' + port + '/' }); await sleep(1500);

// ---- Status ----
await shot('1-status');
check((await ev("document.getElementById('qsum').textContent")).includes('389 videos'), 'Status: the queue card shows the dh-table totals');
check((await ev("document.getElementById('dsum').textContent")).includes('1,520 written'), 'Status: the Describe card shows the progress record');
check(!(await ev("document.body.innerText")).match(/check server/i), 'Status: no mention of the check server');
const calls0 = await ev('window.__calls.map(c=>c.m==="plugin"?"plugin:"+c.a.op:c.m)');
check(calls0.includes('plugin:status') && calls0.includes('plugin:describe'), 'Status: asks the plugin for status and describe');
check(!calls0.some(c => /^(service)$/.test(c)), 'Status: no call to the old service bridge');

// ---- Status: Pipeline graph + Recent card (0.2.2, the dh-table event log) ----
check(calls0.includes('plugin:stats') && calls0.includes('plugin:recent'), 'Status: asks the plugin for stats and recent');
check((await ev("document.getElementById('plsum').textContent")).includes('418,125 waiting'), 'Pipeline: the summary line shows the /status counts');
check((await ev("document.querySelectorAll('#plchart svg path.ln').length")) === 1 && (await ev("document.querySelectorAll('#pltable .plrow').length")) >= 6, 'Pipeline: the chart is drawn and the table lists the steps');
check((await ev("document.getElementById('pltitle').textContent")).includes('Downloaded'), 'Pipeline: the chart starts on Downloaded');
await ev("document.querySelector('#pltable .plrow[data-k=\"describe:completed\"]').click()"); await sleep(300);
check((await ev("document.getElementById('pltitle').textContent")).includes('Described'), 'Pipeline: tapping a row charts that step');
await ev("document.querySelector('#plcard .seg button[data-h=\"168\"]').click()"); await sleep(500);
check((await ev("window.__calls.filter(c=>c.m==='plugin'&&c.a.op==='stats').pop().a.hours")) === 168, 'Pipeline: 7 days asks for 168 hours');
check((await ev("document.querySelectorAll('#rclist .l').length")) === 50 && (await ev("document.getElementById('rcmore').style.display")) === '', 'Recent: 50 lines and Show more');
check((await ev("document.querySelector('#rclist .l .m b').textContent")).startsWith('Drama episode'), 'Recent: a line shows the title');
await click('rcby'); await sleep(400);
check((await ev("document.querySelectorAll('#rclist .l').length")) === 2, 'Recent: By source groups into the two sources');
await ev("document.getElementById('plcard').scrollIntoView()"); await sleep(200); await shot('1b-status-pipeline');
await ev("document.getElementById('rccard').scrollIntoView()"); await sleep(200); await shot('1c-status-recent');
await ev("window.scrollTo(0,0)");

// ---- Setup: sign in with GitHub, the keys arrive; Refresh keys; manual fallback ----
await tab('setup'); await shot('2-setup');
check((await ev("document.getElementById('s-workers').innerText")).includes('No key'), 'Setup: shows that no key is set yet');
check((await ev("document.getElementById('ghstate').textContent")).includes('Not signed in'), 'Setup: the GitHub sign-in is on step 3 (signed out)');
await clear(); await click('wrefresh'); await sleep(400);
check((await ev("document.getElementById('wmsg').textContent")).includes('Not signed in') && (await ev("document.getElementById('wmsg').className")).includes('bad'), 'Setup: Refresh keys while signed out says so in one line');
eq((await plugin()).map(x => x.op), ['refreshKeys'], 'Setup: the button calls refreshKeys');
await clear(); await click('ghin'); await sleep(600);
check((await ev("document.getElementById('ghcode').innerText")).includes('ABCD-1234'), 'Setup: shows the GitHub user code');
await shot('2a-setup-code'); await sleep(7000);
check((await ev("document.getElementById('ghstate').textContent")).includes('Signed in as ljcollins25'), 'Setup: signed in after the poll');
check((await ev("document.getElementById('wmsg').textContent")).includes('Keys received') && (await ev("document.getElementById('s-workers').innerText")).includes('Key set'), 'Setup: the keys arrived with the sign-in (no typing)');
await shot('2b-setup-signed-in');
await ev("window.__keysMode='notowner'"); await clear(); await click('wrefresh'); await sleep(400);
check((await ev("document.getElementById('wmsg').textContent")).includes('not the owner'), 'Setup: a refused account gets the one-line "not the owner"');
await ev("window.__keysMode='owner'"); await click('wrefresh'); await sleep(400);
check((await ev("document.getElementById('wmsg').textContent")).includes('Keys received'), 'Setup: Refresh keys succeeds again');
await clear(); await setv('wtk', 'typed-table-key-12'); await click('wsave'); await sleep(400);
const sc = await plugin(); eq(sc.map(x => x.op), ['setConfig'], 'Setup: the fields stay editable: Save sends one setConfig');
eq(sc[0].tableKey, 'typed-table-key-12', 'Setup: the typed key is sent');
check(!('tableUrl' in sc[0]), 'Setup: an untouched address is not sent');
check(!(await ev('document.documentElement.outerHTML')).includes('typed-table-key-12'), 'Setup: a key is not left in the page');
check(!(await ev("document.body.innerText")).match(/check server/i), 'Setup: no mention of the check server');

// ---- Sources ----
await clear(); await tab('sources'); await shot('3-sources');
check((await ev("document.querySelectorAll('#srlist .src').length")) === 3, 'Sources: three cards from the Worker rows');
check((await ev("document.getElementById('srsum').textContent")).includes('3 sources'), 'Sources: summary line');
await clear(); await ev("document.querySelector('#sr_pl-PLbbbbbbbbbbbb [data-a=trust]').click()"); await sleep(300);
eq(await plugin(), [{ op: 'sourceSet', id: 'pl-PLbbbbbbbbbbbb', trusted: true, by: 'pixel7' }], 'Sources: Trust sends sourceSet {trusted:true}');
await clear(); await setv('sraurl', 'https://www.youtube.com/@newchannel'); await setv('srapri', '7'); await click('sradd'); await sleep(500);
const ad = await plugin(); eq(ad[0], { op: 'addSource', url: 'https://www.youtube.com/@newchannel', priority: 7 }, 'Sources: Add sends addSource with the address and priority');
await ev("document.getElementById('srq').value='';document.getElementById('srq').dispatchEvent(new Event('input'))");
await clear(); await ev("document.querySelector('#sr_ch-UCaaaaaaaaaaaaaaaaaaaaaa [data-a=listhere]').click()"); await sleep(500);
eq((await plugin())[0], { op: 'listSource', id: 'ch-UCaaaaaaaaaaaaaaaaaaaaaa' }, 'Sources: List on this phone sends listSource');

// ---- Search ----
await tab('search'); await shot('4-search');
check((await ev("document.getElementById('svc').innerText")).includes('Key set'), 'Search: the search Worker line shows the key as set');
await ev("pic={b64:'/9j/AAAA',url:'',w:1,h:1,name:'x'};document.getElementById('findactors').disabled=false"); await clear(); await click('findactors'); await sleep(500);
eq((await plugin())[0], { op: 'actorSearch', image: '/9j/AAAA', top: 5 }, 'Search: Find the actors sends actorSearch with the picture');
await shot('4b-search-results');
check((await ev("document.getElementById('results').innerText")).includes('Actor One'), 'Search: the actors are listed');

// ---- Fleet ----
await clear(); await tab('fleet'); await sleep(600); await shot('5c-fleet');
check((await ev("document.getElementById('ghhint').style.display")) === 'none', 'Fleet: signed in, so no sign-in hint');
check(!(await ev("document.getElementById('t-fleet').innerText")).includes('Sign in with GitHub'), 'Fleet: the sign-in button is not on the Fleet tab');
eq([await ev("document.getElementById('tscount').value"), await ev("document.getElementById('tsitems').value"), await ev("document.getElementById('tsdry').checked"), await ev("document.getElementById('tstag').value")], ['1', '25', true, 'latest'], 'Fleet: two-step defaults (count 1, items 25, dry run ON, latest)');
eq([await ev("document.getElementById('dlnodes').value"), await ev("document.getElementById('dllisting').value"), await ev("document.getElementById('dlallow').value"), await ev("document.getElementById('dlhours').value"), await ev("document.getElementById('dlreg').value"), await ev("document.getElementById('dlrot').checked")], ['4', 'on', '0', '5.4', 'na', false], 'Fleet: downloader defaults (4 nodes, listing on, allowance 0, 5.4 h, na)');
check(!(await ev("document.getElementById('t-fleet').innerHTML")).includes('check_url'), 'Fleet: no check_url field');
check((await ev("document.querySelectorAll('#tsruns .res').length")) === 2 && (await ev("document.querySelectorAll('#dlruns .res').length")) === 1, 'Fleet: the run lists are drawn');
check((await ev("document.getElementById('tsruns').innerText")).includes('dry run') && (await ev("document.querySelector('#tsruns a').href")).includes('/actions/runs/'), 'Fleet: a run shows its title (inputs) and a link');
await clear(); await setv('tsround', 'r9'); await click('tsgo'); await sleep(200);
eq(await plugin(), [], 'Fleet: the first tap on Start only asks to confirm (nothing sent)');
await shot('5d-fleet-confirm');
check((await ev("document.getElementById('tsconf').textContent")).includes('dry_run=true'), 'Fleet: the confirm line says what will be sent');
await click('tsgo'); await sleep(400);
eq((await plugin())[0], { op: 'fleetStart', workflow: 'two-step', count: 1, items: 25, round: 'r9', dry_run: true, release_tag: 'latest' }, 'Fleet: the second tap sends the two-step payload (dry_run true)');
await clear(); await setv('dlrun', 'x1'); await setv('dlnodes', '1'); await setv('dlrot', true); await setv('dlhours', '9'); await click('dlgo'); await click('dlgo'); await sleep(400);
const dl = (await plugin()).find(x => x.op === 'fleetStart');
eq(dl, { op: 'fleetStart', workflow: 'downloaders', run: 'x1', nodes: 1, listing: 'on', list_allowance: 0, hours: 5.4, version: 'latest', regions: 'na', rotate_test: true }, 'Fleet: the downloaders payload (hours capped to 5.4, no check_url, rotate_test true)');
await sleep(4500);
check((await ev("document.getElementById('tsmsg').textContent")).includes('Started'), 'Fleet: says it started the workflow');
await clear(); await click('flrefresh'); await sleep(500);
eq((await plugin()).map(x => x.workflow), ['two-step', 'downloaders'], 'Fleet: Refresh reads the runs of both workflows');
await shot('5e-fleet-after');

// ---- Settings ----
await tab('settings'); await shot('6-settings');

check(errors.length === 0, 'no script errors in the page' + (errors.length ? ': ' + errors.slice(0, 3).join(' | ') : ''));
ws.close(); br.kill(); srv.close();
console.log(fails.length ? '\n' + fails.length + ' check(s) failed' : '\nall page checks passed; screenshots in ' + out);
process.exit(fails.length ? 1 : 0);
