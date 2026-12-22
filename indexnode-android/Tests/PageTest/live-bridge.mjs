// The "live" WebView bridge for Tests/PageTest/page-live.mjs: the plugin ops (Plugin/NewFlowOps.cs, FleetOps.cs, PhoneConfig.cs) implemented in Node against the REAL
// dh-table / dh-search Workers and GitHub. Keys come from the environment and are never logged:
//   LIVE_TABLE_KEY (x-table-key of dh-table), LIVE_GH_TOKEN (a GitHub token with repo+workflow; the device flow's token on the phone)
// The other keys (stage, search) arrive the way the phone's GitHub route gets them: refreshKeys = GET {table}/config with the GitHub token.
// Everything that needs the Android host is "host-only": same shapes as mock-bridge.js (marked in HOST_ONLY), nothing is written to the Workers.
// The page still talks to window.hostBridge; mock-bridge.js answers everything that is not a plugin op below (getState, getLog, ...).
const TABLE = 'https://dh-table.ref12cf.workers.dev', VERSION = '0.2.1';
const REPO = 'ref12labs/webbox', REF = 'main', TWO = 'fleet-two-step.yml', DL = 'fleet-downloaders.yml';
export const LIVE_OPS = ['config', 'setConfig', 'status', 'sources', 'refreshKeys', 'ghWho', 'ghOut', 'actorSearch', 'actor', 'fleetStart', 'fleetRuns', 'describe', 'sourceSet', 'addSource', 'listSource', 'ghStart', 'ghPoll'];
export const HOST_ONLY = { describe: 'reads the store (SAS) on the phone', sourceSet: 'a D1 write: not done live (read-only check)', addSource: 'needs Medusa on the phone + a D1 write', listSource: 'needs Medusa on the phone + a D1 write', ghStart: 'device flow needs a human at github.com/login/device', ghPoll: 'device flow' };

export function redact(s, secrets) { let t = String(s); for (const k of secrets) if (k && k.length > 6) t = t.split(k).join('<redacted>'); return t.replace(/(key|token|sig)=[^&\s"]+/gi, '$1=<redacted>'); }

export function createLiveBridge(env = process.env) {
  const tableKey = env.LIVE_TABLE_KEY, gh = env.LIVE_GH_TOKEN;
  if (!tableKey || !gh) throw new Error('set LIVE_TABLE_KEY and LIVE_GH_TOKEN');
  const cfg = { tableUrl: TABLE, tableKey: null, searchUrl: 'https://search-canary.dramahound.com', searchKey: null, stageUrl: 'https://dh-stage.ref12cf.workers.dev', stageKey: null };
  const secrets = [tableKey, gh]; const calls = [];
  const pub = () => ({ tableUrl: cfg.tableUrl, tableKey: cfg.tableKey ? 'set' : null, searchUrl: cfg.searchUrl, searchKey: cfg.searchKey ? 'set' : null, stageUrl: cfg.stageUrl, stageKey: cfg.stageKey ? 'set' : null, github: gh ? 'signed in' : null, version: VERSION });
  const needTable = () => { if (!cfg.tableKey) throw new Error('The table key is not set: open Setup and enter the table address and key.'); };
  // The table key is "held by the phone" only after refreshKeys, like on the phone; the live check seeds it from the env at the same moment.
  const tget = async (path, accept = 'application/json', extra = {}) => { const r = await fetch(TABLE + path, { headers: { 'x-table-key': tableKey, Accept: accept, ...extra } }); return r; };
  // dh-table /status 500s intermittently while the D1 binding bug is open: retried up to 4 times, every retry is counted in calls (the report says so).
  const status = async () => { let r; for (let i = 0; i < 4; i++) { r = await tget('/status'); if (r.ok) return r.json(); calls.push({ op: 'status-retry', ok: false, httpStatus: r.status }); await new Promise(x => setTimeout(x, 1500)); } throw new Error('dh-table /status: HTTP ' + r.status); };
  const num = v => v == null || v === '' ? null : Number(v), bool = v => v === true || v === 'true' ? true : v === false || v === 'false' ? false : null;
  const SEL = ['kind', 'name', 'url', 'ytId', 'priority', 'halted', 'haltReason', 'trusted', 'schedule', 'subscribers', 'lookBack', 'listed', 'present', 'lastFullAt', 'listedAt', 'lastResult', 'verdict', 'listNode', 'listUntil', 'added', 'gone'];
  async function sourceRows() {
    const rows = []; let np = null, nr = null;
    do {
      const qs = ['$filter=' + encodeURIComponent("PartitionKey eq 'source'"), '$select=' + encodeURIComponent(['PartitionKey', 'RowKey', 'Timestamp', ...SEL].join(','))];
      if (np) { qs.push('NextPartitionKey=' + encodeURIComponent(np)); if (nr) qs.push('NextRowKey=' + encodeURIComponent(nr)); }
      let r; for (let i = 0; i < 4; i++) { r = await tget('/media()?' + qs.join('&'), 'application/json;odata=nometadata', { 'x-ms-version': '2019-02-02' }); if (r.ok) break; calls.push({ op: 'query-retry', ok: false, httpStatus: r.status }); await new Promise(x => setTimeout(x, 1500)); }
      if (!r.ok) throw new Error('dh-table query: HTTP ' + r.status);
      for (const e of (await r.json()).value || []) rows.push(e);
      np = r.headers.get('x-ms-continuation-NextPartitionKey'); nr = r.headers.get('x-ms-continuation-NextRowKey');
    } while (np);
    return rows;
  }
  const searchCall = async (method, path, body, type) => {
    if (!cfg.searchKey) throw new Error('The search key is not set: open Setup and enter the search key.');
    const r = await fetch(cfg.searchUrl.replace(/\/$/, '') + path, { method, headers: { 'x-search-key': cfg.searchKey, Accept: 'application/json', ...(body ? { 'content-type': type } : {}) }, body });
    const t = await r.text(); let j = null; try { j = t ? JSON.parse(t) : null; } catch { }
    if (r.status === 404 && !j) throw new Error('The search Worker refused the key (or has no such route): check the search key in Setup.');
    if (!r.ok) throw new Error(j?.error || 'the search Worker answered ' + r.status);
    return j;
  };
  const ghApi = (method, path, body) => fetch('https://api.github.com' + path, { method, headers: { Authorization: 'Bearer ' + gh, Accept: 'application/vnd.github+json', 'User-Agent': 'indexnode-android', 'X-GitHub-Api-Version': '2022-11-28' }, body: body ? JSON.stringify(body) : undefined });
  const NAME = /^[a-z0-9]{1,20}$/, TAG = /^(latest|[0-9]+\.[0-9]+\.[0-9]+)$/;
  const str = (a, k) => a[k] == null ? null : String(a[k]).trim();
  const int = (a, k, d, min, max) => { const s = str(a, k); if (!s) return d; const n = Number(s); if (!Number.isInteger(n)) throw new Error(k + ': a whole number is expected'); if (n < min || n > max) throw new Error(k + ': ' + min + ' to ' + max); return n; };
  const bl = (a, k, d) => str(a, k) == null ? d : str(a, k).toLowerCase() === 'true';
  function twoStep(a) { // FleetOps.TwoStepInputs
    const round = str(a, 'round') || ''; if (!NAME.test(round)) throw new Error('round: lowercase letters and digits, at most 20');
    const tag = str(a, 'release_tag') || 'latest'; if (!TAG.test(tag)) throw new Error('release_tag: latest or x.y.z');
    return { count: String(int(a, 'count', 1, 1, 8)), items: String(int(a, 'items', 25, 1, 999)), round, dry_run: bl(a, 'dry_run', true) ? 'true' : 'false', release_tag: tag };
  }
  const ops = {
    config: () => pub(),
    setConfig: a => { const ch = []; for (const k of ['tableUrl', 'tableKey', 'searchUrl', 'searchKey', 'stageUrl', 'stageKey']) if (k in a) { cfg[k] = a[k] || null; ch.push(k); } return { changed: ch, config: pub() }; },
    status: async () => {
      needTable(); const s = await status(); const by = new Map();
      for (const n of s.nodes || []) { const g = by.get(n.node || '?') || { node: n.node || '?', reserved: 0, until: null }; g.reserved += n.reserved || 0; if (n.earliestUntil && (!g.until || n.earliestUntil < g.until)) g.until = n.earliestUntil; by.set(g.node, g); }
      return { now: s.now, totals: s.totals, sources: (s.sources || []).length, nodes: [...by.values()] };
    },
    sources: async () => { // NewFlowOps.SourcesAsync
      needTable(); const st = await status(); const counts = new Map((st.sources || []).map(x => [x.source, x]));
      const rows = await sourceRows();
      rows.sort((p, q) => (bool(p.halted) ? 1 : 0) - (bool(q.halted) ? 1 : 0) || (num(q.priority) || 0) - (num(p.priority) || 0) || (num(q.subscribers) || 0) - (num(p.subscribers) || 0) || (p.RowKey < q.RowKey ? -1 : p.RowKey > q.RowKey ? 1 : 0));
      const list = rows.map(r => { const c = counts.get(r.RowKey), N = k => c?.[k] ?? 0; return { id: r.RowKey, name: r.name ?? r.RowKey, kind: r.kind ?? null, url: r.url ?? null, priority: Math.trunc(num(r.priority) || 0), halted: bool(r.halted) === true, haltReason: r.haltReason ?? null, trusted: bool(r.trusted) === true, schedule: r.schedule ?? null, subscribers: num(r.subscribers), members: num(r.listed), present: num(r.present), lastListed: r.listedAt ?? r.lastFullAt ?? null, lastResult: r.lastResult ?? null, verdict: r.verdict ?? null, waiting: N('waiting'), reserved: N('reserved'), done: N('done'), duplicate: N('duplicate'), unavailable: N('unavailable'), failed: N('failed'), total: N('total'), listingQueued: !r.listedAt && !!r.lastFullAt }; });
      return { sources: list, totals: st.totals };
    },
    refreshKeys: async () => { // PhoneConfig.RefreshKeysAsync, the GitHub route (the store route is host-only)
      const r = await fetch(TABLE + '/config', { headers: { Authorization: 'Bearer ' + gh, Accept: 'application/json', 'User-Agent': 'indexnode-android' } });
      if (r.status === 403) throw new Error('This GitHub account is not the owner: the keys were not given.');
      if (r.status !== 200) throw new Error('The key service is unreachable (HTTP ' + r.status + ').');
      const j = await r.json(), changed = [];
      for (const [src, dst] of [['tableUrl', 'tableUrl'], ['stageUrl', 'stageUrl'], ['searchUrl', 'searchUrl'], ['tableKey', 'tableKey'], ['stageNodeKey', 'stageKey'], ['searchKey', 'searchKey']]) {
        let v = typeof j[src] === 'string' ? j[src].trim() : ''; if (!v) continue;
        if (dst.endsWith('Url')) { v = v.replace(/\/$/, ''); if (!/^https:\/\/[^?]+$/.test(v)) continue; } else { if (v.length < 8 || /\s/.test(v)) continue; secrets.push(v); }
        cfg[dst] = v; changed.push(dst);
      }
      if (!changed.length) throw new Error('The key service answered something unexpected.');
      if (cfg.tableKey !== tableKey) throw new Error('LIVE_TABLE_KEY is not the table key the key service hands out: the live check would test a key the phone would not have.');
      return { refreshed: changed, via: 'github', config: pub() };
    },
    ghWho: async () => { const r = await ghApi('GET', '/user'); if (r.status !== 200) return { signedIn: false }; return { signedIn: true, login: (await r.json()).login }; },
    ghOut: () => ({ signedIn: true }), // the live check keeps its token
    ghStart: () => { throw new Error('host-only: the device flow needs a person at github.com/login/device'); },
    ghPoll: () => ({ state: 'none' }),
    actorSearch: a => { const img = Buffer.from(String(a.image || ''), 'base64'); if (!img.length || img.length > 8 << 20) throw new Error('the picture is empty or over 8 MB'); return searchCall('POST', '/actors?top=' + Math.min(20, Math.max(1, a.top || 5)), img, 'image/jpeg'); },
    actor: a => { const id = String(a.actor || ''); if (!id || id.length > 64 || /[^A-Za-z0-9_\-#.:]/.test(id)) throw new Error('actor: not an id'); return searchCall('GET', '/actor/' + encodeURIComponent(id)); },
    fleetRuns: async a => {
      const file = a.workflow === 'two-step' ? TWO : a.workflow === 'downloaders' ? DL : (() => { throw new Error('workflow: two-step or downloaders'); })();
      const r = await ghApi('GET', '/repos/' + REPO + '/actions/workflows/' + file + '/runs?per_page=10'); if (r.status !== 200) throw new Error('GitHub did not list the runs of ' + file + ': HTTP ' + r.status);
      return { workflow: file, runs: ((await r.json()).workflow_runs || []).slice(0, 10).map(x => ({ id: x.id, status: x.status, conclusion: x.conclusion, started: x.run_started_at ?? x.created_at, title: x.display_title ?? x.name, event: x.event, actor: x.actor?.login, url: x.html_url, attempt: x.run_attempt })) };
    },
    fleetStart: async a => {
      if (a.workflow !== 'two-step') throw new Error('live check: only the two-step dry run is allowed');
      const inputs = twoStep(a); if (inputs.dry_run !== 'true') throw new Error('live check: refusing a real (dry_run=false) dispatch');
      const r = await ghApi('POST', '/repos/' + REPO + '/actions/workflows/' + TWO + '/dispatches', { ref: REF, inputs });
      if (r.status !== 204) throw new Error('GitHub did not start ' + TWO + ': HTTP ' + r.status + ' ' + (await r.text()).slice(0, 200));
      return { started: true, workflow: TWO, inputs };
    },
    // ---- host-only: same shapes as mock-bridge.js, nothing written ----
    describe: () => ({ source: 'none', reason: 'host-only: no store on this machine', hostOnly: true }),
    sourceSet: a => ({ id: a.id, changes: ['host-only: not written'] }),
    addSource: a => ({ id: 'host-only', kind: 'channel', name: 'host-only', added: false, priority: a.priority }),
    listSource: a => ({ id: a.id, outcome: 'listed', listed: 0, new: 0, result: 'host-only' }),
  };
  return {
    cfg: pub, calls, ops,
    /** The page-side half: plugin ops in LIVE_OPS go to Node through the CDP binding __liveCall; everything else stays with mock-bridge.js (load it first). */
    shim: '(()=>{const orig=window.hostBridge.postMessage.bind(window.hostBridge);const LIVE=new Set(' + JSON.stringify(LIVE_OPS) + ');' +
      'window.hostBridge.postMessage=function(s){const m=JSON.parse(s);let o=null;if(m.m==="plugin"){try{o=JSON.parse(m.a)}catch{}}' +
      'if(o&&LIVE.has(o.op)){window.__calls.push({m:"plugin",a:o});window.__liveCall(JSON.stringify({id:m.id,a:o}));return;}orig(s);};' +
      'window.__liveReply=r=>window.hostBridge.onmessage({data:r});})();',
    /** Answers one __liveCall payload with the JSON the page's bridge expects ({id, ok, result|error}). */
    async handle(payload) {
      const { id, a } = JSON.parse(payload); const t0 = Date.now();
      try { const r = await ops[a.op](a); const res = r && typeof r === 'object' && !Array.isArray(r) ? { ...r, version: VERSION } : r; calls.push({ op: a.op, ok: true, ms: Date.now() - t0, hostOnly: a.op in HOST_ONLY }); return JSON.stringify({ id, ok: true, result: res }); }
      catch (e) { calls.push({ op: a.op, ok: false, ms: Date.now() - t0, error: redact(e.message, secrets) }); return JSON.stringify({ id, ok: false, error: 'InvalidOperationException: ' + redact(e.message, secrets) }); }
    },
    redact: s => redact(s, secrets),
  };
}
