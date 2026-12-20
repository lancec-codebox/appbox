// Read-only parity test: the same OData queries on the Azure table (SAS) and the dh-table Worker (x-table-key).
// Usage: node table-parity.mjs <env.json {key, tsas, url?}> [out.json]; secrets come only from that file and are never printed.
import fs from "node:fs";
const env = JSON.parse(fs.readFileSync(process.argv[2], "utf8"));
const out = process.argv[3] || "parity-report.json";
const WURL = (env.url || "https://dh-table.ref12cf.workers.dev").replace(/\/$/, "");
const [azBase, azSas] = env.tsas.split("?");
const redact = (s) => String(s).replaceAll(env.key, "REDACTED").replace(/sig=[^&\s"']+/g, "sig=REDACTED").replace(/(key=)[^&\s"']+/gi, "$1REDACTED");
const PAGE_CAP = 3, SAMPLE = 20;
let reqs = { az: 0, w: 0 };

async function page(side, filter, select, top, np, nr, extra) {
  const qs = []; if (filter) qs.push("$filter=" + encodeURIComponent(filter));
  if (select) qs.push("$select=" + encodeURIComponent(["PartitionKey", "RowKey", "Timestamp", ...select].join(",")));
  if (top) qs.push("$top=" + top);
  if (np != null) { qs.push("NextPartitionKey=" + encodeURIComponent(np)); if (nr != null) qs.push("NextRowKey=" + encodeURIComponent(nr)); }
  let url, headers = { Accept: "application/json;odata=nometadata" };
  if (side === "az") { url = azBase + "()?" + qs.concat(azSas).join("&"); headers["x-ms-version"] = "2020-12-06"; reqs.az++; }
  else { url = WURL + "/media()" + (qs.length ? "?" + qs.join("&") : ""); headers["x-table-key"] = env.key; reqs.w++; }
  for (let a = 0; ; a++) {
    const r = await fetch(url, { headers });
    if (r.status >= 500 && a < 3) { await new Promise((z) => setTimeout(z, 500 * (a + 1))); continue; }
    if (!r.ok) throw new Error(side + " HTTP " + r.status + " " + redact((await r.text()).slice(0, 300)));
    const j = await r.json();
    return { rows: j.value || [], np: r.headers.get("x-ms-continuation-NextPartitionKey"), nr: r.headers.get("x-ms-continuation-NextRowKey") };
  }
}
// up to PAGE_CAP pages (<= 1000 rows per page); complete=false when a continuation was still pending
async function run(side, filter, select, cap = PAGE_CAP) {
  let rows = [], np = null, nr = null, pages = 0;
  do { const p = await page(side, filter, select, 1000, np, nr); rows.push(...p.rows); np = p.np; nr = p.nr; pages++; } while (np != null && pages < cap);
  return { rows, complete: np == null, pages };
}
const key = (r) => r.PartitionKey + "\u0000" + r.RowKey;
const strip = (r) => { const o = {}; for (const [k, v] of Object.entries(r)) if (k !== "Timestamp" && !k.includes("@") && k !== "odata.etag") o[k] = v; return o; };
const norm = (v) => v === null ? undefined : v;
function same(a, b) {
  const ka = Object.keys(a).filter((k) => norm(a[k]) !== undefined).sort(), kb = Object.keys(b).filter((k) => norm(b[k]) !== undefined).sort();
  if (ka.join() !== kb.join()) return "props " + ka.filter((k) => !kb.includes(k)).join("+") + " only-az / " + kb.filter((k) => !ka.includes(k)).join("+") + " only-d1";
  for (const k of ka) if (JSON.stringify(a[k]) !== JSON.stringify(b[k])) return "value of " + k + ": az " + JSON.stringify(a[k]).slice(0, 40) + " vs d1 " + JSON.stringify(b[k]).slice(0, 40);
  return null;
}
function compare(A, B) {
  // a side that stopped at the page cap only covers keys up to its last row: compare over the common covered range
  let la = A.rows.length ? key(A.rows[A.rows.length - 1]) : null, lb = B.rows.length ? key(B.rows[B.rows.length - 1]) : null;
  let limit = null; if (!A.complete && !B.complete) limit = [la, lb].filter(Boolean).sort()[0] ?? ""; else if (!A.complete) limit = la ?? ""; else if (!B.complete) limit = lb ?? "";
  const cut = (x) => limit == null ? x.rows : x.rows.filter((r) => key(r) <= limit);
  const a = cut(A), b = cut(B), mb = new Map(b.map((r) => [key(r), r])), ma = new Map(a.map((r) => [key(r), r]));
  const onlyAz = a.filter((r) => !mb.has(key(r))).map((r) => r.PartitionKey + "/" + r.RowKey), onlyD1 = b.filter((r) => !ma.has(key(r))).map((r) => r.PartitionKey + "/" + r.RowKey);
  const diffs = []; let tsEq = 0, tsNe = 0;
  for (const r of a) { const o = mb.get(key(r)); if (!o) continue; const d = same(strip(r), strip(o)); if (d) diffs.push(r.PartitionKey + "/" + r.RowKey + ": " + d); if (r.Timestamp && o.Timestamp) (r.Timestamp === o.Timestamp ? tsEq++ : tsNe++); }
  const ordered = b.every((r, i) => i === 0 || key(b[i - 1]) < key(r));
  return { az: a.length, d1: b.length, onlyAz: onlyAz.length, onlyD1: onlyD1.length, propDiffs: diffs.length, orderOk: ordered, ts: tsEq + "=/" + tsNe + "!=", azComplete: A.complete, d1Complete: B.complete, samples: [...onlyAz.slice(0, 3).map((x) => "az-only " + x), ...onlyD1.slice(0, 3).map((x) => "d1-only " + x), ...diffs.slice(0, 3)] };
}
const Q = (s) => s.replace(/'/g, "''");

// ---- sample: <= 20 member partitions, from the source rows (one query of the source partition on Azure, 1 page cap 2)
const src = await run("az", "PartitionKey eq 'source'", ["present"], 2);
const ids = src.rows.map((r) => r.RowKey).sort();
const step = Math.max(1, Math.floor(ids.length / SAMPLE)); const members = []; for (let i = 0; i < ids.length && members.length < SAMPLE; i += step) members.push("member-" + ids[i]);
console.log("source rows read:", ids.length, " member partitions sampled:", members.length);

const R = "PartitionKey ge 'member-' and PartitionKey lt 'member.'";
const shapes = []; // [name, [filters...]]
const eachP = (fn, ps = members) => ps.map(fn);
shapes.push(["1 PartitionKey eq", eachP((p) => "PartitionKey eq '" + Q(p) + "'")]);
shapes.push(["2 pk eq and RowKey ge", eachP((p) => "PartitionKey eq '" + Q(p) + "' and RowKey ge 'm'")]);
shapes.push(["3 pk range", [R]]);
shapes.push(["4 range and entryVersion ge 1", [R + " and entryVersion ge 1", "PartitionKey eq 'upload' and entryVersion ge 1"]]);
shapes.push(["5 range and (entryVersion ge 1 or dupAt ne '')", [R + " and (entryVersion ge 1 or dupAt ne '')", "PartitionKey eq 'upload' and (entryVersion ge 1 or dupAt ne '')"]]);
shapes.push(["6 pk eq and data eq 'full'", eachP((p) => "PartitionKey eq '" + Q(p) + "' and data eq 'full'", [...members, "upload"])]);
shapes.push(["7 range and goneAt ne ''", [R + " and goneAt ne ''"]]);
shapes.push(["8 pk eq and i ge 0", eachP((p) => "PartitionKey eq '" + Q(p) + "' and i ge 0", [...members, "upload"])]);
shapes.push(["9 pk eq and even eq true", eachP((p) => "PartitionKey eq '" + Q(p) + "' and even eq true", [...members, "upload"])]);
shapes.push(["10 pk eq and even eq false", eachP((p) => "PartitionKey eq '" + Q(p) + "' and even eq false", [...members, "upload"])]);
shapes.push(["11 pk eq or pk eq", ["PartitionKey eq 'source' or PartitionKey eq 'upload'"]]);
shapes.push(["12 RowKey lt/le + entryVersion gt + title ne", eachP((p) => "PartitionKey eq '" + Q(p) + "' and RowKey lt 'v' and RowKey le 'v' and entryVersion gt 0 and title ne 'zz'", [...members, "upload"])]);
shapes.push(["13 pk eq and Timestamp ge datetime", "TS"]);
shapes.push(["14 whole table, no filter", [null]]);
shapes.push(["15 parentheses + nested or/and", ["(PartitionKey eq 'upload' or PartitionKey eq 'source') and (entryVersion ge 2 or prio eq 1)"]]);

const report = []; 
async function doShape(name, filters, select) {
  const tot = { filters: 0, az: 0, d1: 0, onlyAz: 0, onlyD1: 0, propDiffs: 0, orderBad: 0, incomplete: 0, nonEmpty: 0, tsEq: 0, tsNe: 0 }; const samples = [];
  for (const f of filters) {
    const [A, B] = [await run("az", f, select), await run("w", f, select)];
    const c = compare(A, B); tot.filters++; tot.az += c.az; tot.d1 += c.d1; tot.onlyAz += c.onlyAz; tot.onlyD1 += c.onlyD1; tot.propDiffs += c.propDiffs; if (!c.orderOk) tot.orderBad++; if (!c.azComplete || !c.d1Complete) tot.incomplete++; if (c.az || c.d1) tot.nonEmpty++;
    const [e, n] = c.ts.split("/"); tot.tsEq += parseInt(e); tot.tsNe += parseInt(n);
    for (const s of c.samples) if (samples.length < 5) samples.push(redact(s));
  }
  const ok = tot.onlyAz === 0 && tot.onlyD1 === 0 && tot.propDiffs === 0 && tot.orderBad === 0;
  const row = { shape: name, select: select ? select.join(",") : "-", ...tot, verdict: ok ? "MATCH" : "DIFF", samples };
  report.push(row); console.log(row.verdict.padEnd(5), name.padEnd(48), "filters", tot.filters, "rows az/d1", tot.az + "/" + tot.d1, "onlyAz", tot.onlyAz, "onlyD1", tot.onlyD1, "propDiffs", tot.propDiffs, "nonEmpty", tot.nonEmpty, "capped", tot.incomplete, "ts", tot.tsEq + "=" + tot.tsNe + "!=");
}
const ONLY = process.env.PARITY_ONLY ? process.env.PARITY_ONLY.split(",") : null;   // e.g. PARITY_ONLY=4,5: just those shapes (no $select / Get sections)
for (const [name, filters] of shapes) {
  if (ONLY && !ONLY.includes(name.split(" ")[0])) continue;
  if (filters === "TS") {
    // a Timestamp taken from an Azure row of each sampled partition (the median row), compared against D1's own Timestamp column
    const fs_ = [];
    for (const p of members.slice(0, SAMPLE)) { const a = await run("az", "PartitionKey eq '" + Q(p) + "'", [], 1); if (a.rows.length) fs_.push("PartitionKey eq '" + Q(p) + "' and Timestamp ge datetime'" + a.rows[Math.floor(a.rows.length / 2)].Timestamp + "'"); }
    await doShape(name, fs_, null); continue;
  }
  await doShape(name, filters, null);
}
if (ONLY) { fs.writeFileSync(out, JSON.stringify({ members, reqs, report }, null, 1)); console.log("requests: azure", reqs.az, "worker", reqs.w); process.exit(0); }
// $select shapes (the property subsets the node asks for), one run each over the sampled partitions
const selects = [["goneAt"], ["goneAt", "goneFrom"], ["firstSeen"], ["entryVersion", "dupAt"], ["present", "unavailable", "countsAt"], ["lastResult"], ["listed"], ["lastFullAt"], ["nonexistentProp"]];
for (const sel of selects) await doShape("1 + $select", members.slice(0, 5).map((p) => "PartitionKey eq '" + Q(p) + "'"), sel);
await doShape("source partition + $select", ["PartitionKey eq 'source'"], ["lastFullAt", "present", "listed", "lastResult"]);

// ---- point reads (Get, with and without $select) over sampled keys: 5 rows from each of 4 partitions
async function get(side, p, r, select) {
  const e = "(PartitionKey='" + encodeURIComponent(Q(p)) + "',RowKey='" + encodeURIComponent(Q(r)) + "')"; const qs = select ? "$select=" + encodeURIComponent(select.join(",")) : "";
  let url, headers = { Accept: "application/json;odata=nometadata" };
  if (side === "az") { url = azBase + e + "?" + [qs, azSas].filter(Boolean).join("&"); headers["x-ms-version"] = "2020-12-06"; reqs.az++; } else { url = WURL + "/media" + e + (qs ? "?" + qs : ""); headers["x-table-key"] = env.key; reqs.w++; }
  const resp = await fetch(url, { headers }); if (resp.status === 404) return null; if (!resp.ok) throw new Error(side + " get HTTP " + resp.status); return await resp.json();
}
const getRows = []; for (const p of members.slice(0, 4)) { const a = await run("az", "PartitionKey eq '" + Q(p) + "'", [], 1); a.rows.slice(0, 5).forEach((r) => getRows.push([p, r.RowKey])); }
getRows.push(["upload", "__definitely_missing__"], [members[0], "__missing__"]);
for (const sel of [null, ["goneAt"], ["goneAt", "goneFrom"], ["listed"], ["lastResult"], ["entryVersion", "dupAt"], ["doesNotExist"]]) {
  let n = 0, diff = 0, miss = 0; const samples = [];
  for (const [p, r] of getRows) {
    const a = await get("az", p, r, sel), b = await get("w", p, r, sel); n++;
    if (!a || !b) { if (!!a !== !!b) { diff++; samples.push(p + "/" + r + ": 404 on " + (a ? "d1" : "az")); } else miss++; continue; }
    const d = same(strip(a), strip(b)); if (d) { diff++; if (samples.length < 4) samples.push(redact(p + "/" + r + ": " + d)); }
  }
  const row = { shape: "Get" + (sel ? " $select=" + sel.join(",") : " (all props)"), filters: n, verdict: diff ? "DIFF" : "MATCH", propDiffs: diff, bothMissing: miss, samples }; report.push(row);
  console.log(row.verdict.padEnd(5), row.shape.padEnd(48), "gets", n, "diffs", diff, "both404", miss);
}
console.log("requests: azure", reqs.az, "worker", reqs.w);
fs.writeFileSync(out, JSON.stringify({ members, reqs, report }, null, 1));
