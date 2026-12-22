// A mock of the app's WebView bridge for rendering Host/Assets/web/index.html without a phone.
// hostBridge.postMessage({id, m, a}) is answered with {id, ok, result|error} like Loader/Bridge.cs; every call is recorded in window.__calls.
(() => {
  window.__calls = [];
  const state = {
    state: 'idle', job: null, progress: null, running: false, hostVersion: '0.1.11', pluginVersion: '0.2.2', pluginSource: 'downloaded', pluginError: null,
    nodeId: 'android-pixel-7-a1b2c3', nodeName: 'pixel7', storeUrl: 'https://acct.blob.core.windows.net/index', configured: true, doneToday: 3, lastResult: JSON.stringify({ jobsStarted: 2, done: 2, failed: 0, released: 0, listed: 1, flow: 'd1' }), lastError: null,
    device: { transport: 'wifi', vpn: false, via: null, activeTransport: 'wifi', validated: true, metered: false, charging: true, battery: 81, freeMb: 20480, model: 'Pixel 7' }, whyNot: null,
    settings: { wifiOnly: true, chargingOnly: true, dailyCap: 20, budget: null, runMax: 5, maxHeight: 480, uiUrl: null, v1Fallback: false, noRefresh: false, medusaApi: 'auto', pluginUrl: 'https://example/manifest.json', periodic: true, periodMinutes: 60 },
    medusa: { mode: 'v2', paired: true, pending: false, running: '2.1' }, medusaMode: 'v2', search: { waiting: null, shared: false }, ui: { version: '0.2.2', source: 'bundled', bundled: '0.2.2', error: null }, appUpdate: { state: 'current' },
  };
  const cfg = { tableUrl: 'https://dh-table.ref12cf.workers.dev', tableKey: null, searchUrl: 'https://search-canary.dramahound.com', searchKey: null, stageUrl: 'https://dh-stage.ref12cf.workers.dev', stageKey: null, github: null, version: '0.2.2' };
  let gh = { signedIn: false }, polls = 0; window.__keysMode = 'owner';
  const run = (title, status, conclusion, h) => ({ id: 1000 + h, status, conclusion, started: new Date(Date.now() - h * 3600e3).toISOString(), title, event: 'workflow_dispatch', actor: 'ljcollins25', url: 'https://github.com/ref12labs/webbox/actions/runs/' + (1000 + h), attempt: 1 });
  const sources = [
    { id: 'ch-UCaaaaaaaaaaaaaaaaaaaaaa', name: 'Drama Channel A', kind: 'channel', url: 'https://www.youtube.com/channel/UCaaaaaaaaaaaaaaaaaaaaaa', priority: 50, halted: false, trusted: true, schedule: 'dynamic', subscribers: 120000, members: 340, lastListed: new Date(Date.now() - 5 * 3600e3).toISOString(), lastResult: '340 listed: 3 new, 0 missed, 0 gone, 0 back', waiting: 12, reserved: 2, done: 300, duplicate: 20, unavailable: 4, failed: 2, total: 340 },
    { id: 'pl-PLbbbbbbbbbbbb', name: 'Playlist B', kind: 'playlist', url: 'https://www.youtube.com/playlist?list=PLbbbbbbbbbbbb', priority: 5, halted: false, trusted: false, schedule: 'dynamic', members: 40, lastListed: null, waiting: 40, reserved: 0, done: 0, duplicate: 0, unavailable: 0, failed: 0, total: 40 },
    { id: 'ch-UCcccccccccccccccccccccc', name: 'Halted Channel C', kind: 'channel', priority: 90, halted: true, haltReason: 'not drama', trusted: false, waiting: 0, reserved: 0, done: 9, duplicate: 0, unavailable: 0, failed: 0, total: 9 },
  ];
  const ops = {
    config: () => cfg,
    setConfig: a => { const ch = []; for (const k of ['tableUrl', 'tableKey', 'searchUrl', 'searchKey', 'stageUrl', 'stageKey']) if (k in a) { cfg[k] = k.endsWith('Key') ? (a[k] ? 'set' : null) : a[k]; ch.push(k); } return { changed: ch, config: cfg }; },
    status: () => ({ now: new Date().toISOString(), sources: 3, totals: { waiting: 52, reserved: 2, done: 309, duplicate: 20, unavailable: 4, failed: 2, total: 389 }, nodes: [{ node: 'gh-123-1', reserved: 2, until: new Date(Date.now() + 3 * 3600e3).toISOString() }] }),
    describe: () => ({ source: 'progress', written: 1520, writtenLastHour: 40, writtenLast24h: 900, failedLast24h: 3, left: 480, ratePerHour: 38.4, etaHours: 12.5, nodes: [{ node: 'desc-1', version: '0.13.226', at: new Date().toISOString(), active: true }] }),
    stats: a => { const n = Math.min(a.hours || 24, 720), bucket = a.bucket || 'h', buckets = [], now = Date.now(); const step = bucket === 'd' ? 864e5 : 36e5; const cnt = Math.round(n * 36e5 / step);
      for (let i = cnt - 1; i >= 0; i--) buckets.push(new Date(Math.floor((now - i * step) / step) * step).toISOString().replace('.000Z', 'Z'));
      const wave = (amp, ph) => buckets.map((_, i) => Math.max(0, Math.round(amp * (1 + Math.sin(i / 3 + ph)) * (i > cnt * 0.2 ? 1 : 0.2))));
      const series = { 'discover:completed': wave(30, 0), 'sample:completed': wave(60, 1), 'precheck:completed': wave(40, 2), 'download:completed': wave(25, 3), 'clip:completed': wave(18, 4), 'describe:completed': wave(9, 5), 'queue:started': wave(12, 6), 'queue:completed': wave(11, 6.2), 'queue:failed': wave(1, 7) };
      const totals = Object.fromEntries(Object.entries(series).map(([k, v]) => [k, v.reduce((x, y) => x + y, 0)]));
      return { hours: n, bucket, since: buckets[0], until: new Date(now).toISOString(), buckets, series, totals, events: 5000, now: { waiting: 418125, reserved: 0, done: 5, duplicate: 0, unavailable: 3, failed: 0, total: 418280 } }; },
    recent: a => { const mk = (i) => ({ at: new Date(Date.now() - i * 17 * 60e3).toISOString().replace('.000Z', '.0000000Z'), upload: 'vid' + String(1000 + i), step: 'describe', state: 'completed', node: 'desc-1', groupId: 'g-' + i, title: 'Drama episode ' + (i + 1) + ' (Eng sub)', channel: i % 3 ? 'Drama Channel A' : 'Playlist B', source: i % 3 ? 'ch-UCaaaaaaaaaaaaaaaaaaaaaa' : 'pl-PLbbbbbbbbbbbb' });
      const items = Array.from({ length: Math.min(a.limit || 50, a.since ? 12 : 60) }, (_, i) => mk(i));
      if (a.group === 'source') { const by = {}; for (const r of items) { const g = by[r.source] ||= { source: r.source, count: 0, latest: r.at, items: [], name: r.channel }; g.count++; if (g.items.length < 5) g.items.push(r); } return { groups: Object.values(by), n: Object.keys(by).length }; }
      return { items, n: items.length }; },
    sources: () => ({ sources, totals: {} }),
    sourceSet: a => { const x = sources.find(s => s.id === a.id); const ch = []; if ('trusted' in a) { x.trusted = a.trusted; ch.push(a.trusted ? 'trusted' : 'trust removed'); } if ('priority' in a) { x.priority = a.priority; ch.push('priority ' + a.priority); } if ('halted' in a) { x.halted = a.halted; ch.push(a.halted ? 'halted' : 'resumed'); } if (a.listNow) ch.push('listing due now'); return { id: a.id, changes: ch }; },
    listSource: a => ({ id: a.id, outcome: 'listed', listed: 41, new: 1, result: '41 listed: 1 new, 0 missed, 0 gone, 0 back' }),
    addSource: a => ({ id: 'ch-UCnew', kind: 'channel', name: 'New Channel', added: true, priority: a.priority, listed: 12, result: '12 listed: 12 new' }),
    actorSearch: () => ({ faces: [{ actors: [{ actor: 'P000123', name: 'Actor One', cosine: 0.71, dramas: 4 }, { actor: 'P000456', name: null, cosine: 0.52, dramas: 2 }] }] }),
    actor: a => ({ actor: a.actor, person: { name: 'Actor One' }, dramas: [{ title: 'Some Drama', uploads: [{ upload: 'abcdefghijk', title: 'Some Drama ep 1', t: 61 }] }] }),
    refreshKeys: () => { if (!gh.signedIn) throw new Error('Not signed in: sign in with GitHub first.'); if (window.__keysMode === 'notowner') throw new Error('This GitHub account is not the owner: the keys were not given.'); Object.assign(cfg, { tableKey: 'set', searchKey: 'set', stageKey: 'set', github: 'signed in' }); return { refreshed: ['tableUrl', 'tableKey', 'stageUrl', 'stageKey', 'searchUrl', 'searchKey'], config: cfg }; },
    ghWho: () => gh,
    ghStart: () => { polls = 0; return { userCode: 'ABCD-1234', verificationUri: 'https://github.com/login/device', interval: 1, expiresIn: 900 }; },
    ghPoll: () => { if (++polls < 2) return { state: 'pending', interval: 1 }; gh = { signedIn: true, login: 'ljcollins25' }; if (window.__keysMode === 'owner') Object.assign(cfg, { tableKey: 'set', searchKey: 'set', stageKey: 'set', github: 'signed in' }); return window.__keysMode === 'owner' ? { state: 'ok', keys: { ok: true, message: 'Keys received.' }, config: cfg } : { state: 'ok', keys: { ok: false, message: 'This GitHub account is not the owner: the keys were not given.' } }; },
    ghOut: () => { gh = { signedIn: false }; return gh; },
    fleetStart: a => ({ started: true, workflow: a.workflow === 'two-step' ? 'fleet-two-step.yml' : 'fleet-downloaders.yml' }),
    fleetRuns: a => ({ workflow: a.workflow, runs: a.workflow === 'two-step'
      ? [run('two-step round r3 (1 node(s), latest, dry run)', 'completed', 'success', 2), run('two-step round r2 (2 node(s), latest, REAL)', 'in_progress', null, 1)]
      : [run('fleet dl1 (4 nodes, latest)', 'completed', 'failure', 6)] }),
  };
  const methods = {
    getState: () => state, getLog: () => ['12-21 09:00:01 claim: 2 item(s) reserved for pixel7 (round p202612210900)', '12-21 09:02:10 listing ch-UCa: 340 listed, 3 new'], clearLog: () => true, getDiagnostics: () => ({ lastCrash: null, log: [], report: 'report' }),
    saveSettings: () => true, runNow: () => true, stopRun: () => true, takeShared: () => null, checkUiUpdate: () => ({ outcome: 'current', version: '0.2.2', detail: '' }), checkPluginUpdate: () => ({ outcome: 'current', version: '0.2.2', detail: '' }), checkAppUpdate: () => ({ state: 'current' }), pairMedusa: () => ({ state: 'approved' }), pairStatus: () => ({ state: 'approved' }),
    plugin: a => { const o = JSON.parse(a); if (!(o.op in ops)) throw new Error('unknown plugin operation ' + o.op); return ops[o.op](o); },
  };
  window.hostBridge = {
    onmessage: null,
    postMessage(s) {
      const m = JSON.parse(s); window.__calls.push({ m: m.m, a: m.a === '' ? null : (() => { try { return JSON.parse(m.a); } catch { return m.a; } })() });
      setTimeout(() => { let r; try { r = { id: m.id, ok: true, result: (methods[m.m] || (() => null))(m.a) }; } catch (e) { r = { id: m.id, ok: false, error: 'InvalidOperationException: ' + e.message }; } window.hostBridge.onmessage({ data: JSON.stringify(r) }); }, 5);
    },
  };
})();
