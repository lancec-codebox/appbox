// Live test of the dh-table queue routes against the deployed Worker, on the test source "_queue-test" only (5 synthetic member rows it inserts and deletes itself).
// node queue-live-test.mjs <env.json {key, url?}> <indexnode.dll> phase1|phase2     (phase 2 runs after the 60 s reservations have expired)
// The IndexNode CLI does the claim and the release (INDEXNODE_TABLE_URL / _KEY in the child's environment); /complete, /status, /list go straight to the Worker. Secrets are never printed.
import fs from "node:fs"; import os from "node:os"; import path from "node:path"; import { spawnSync } from "node:child_process";
const env = JSON.parse(fs.readFileSync(process.argv[2], "utf8")); const dll = process.argv[3]; const phase = process.argv[4];
const URL_ = (env.url || "https://dh-table.ref12cf.workers.dev").replace(/\/$/, "");
const SRC = "_queue-test", PK = "member-" + SRC, IDS = [1, 2, 3, 4, 5].map((i) => SRC + "-m" + i);
const work = path.join(os.tmpdir(), "queue-live-test"); fs.mkdirSync(work, { recursive: true });
const red = (s) => String(s).replaceAll(env.key, "REDACTED");
const H = (x = {}) => ({ "x-table-key": env.key, Accept: "application/json;odata=nometadata", ...x });
const guard = (pk, rk) => { if (!(pk === "source" ? rk === SRC : pk === PK) || (pk !== "source" && !rk.startsWith(SRC))) throw new Error("refusing to touch " + pk + "/" + rk); };
const ent = (p, r) => "/media(PartitionKey='" + encodeURIComponent(p) + "',RowKey='" + encodeURIComponent(r) + "')";
async function put(pk, rk, props) { guard(pk, rk); const r = await fetch(URL_ + ent(pk, rk), { method: "PATCH", headers: H({ "Content-Type": "application/json" }), body: JSON.stringify(props) }); if (r.status !== 204) throw new Error("put " + r.status); }
async function del(pk, rk) { guard(pk, rk); const r = await fetch(URL_ + ent(pk, rk), { method: "DELETE", headers: H({ "If-Match": "*" }) }); return r.status; }
async function rows() { const f = "PartitionKey eq '" + PK + "'"; return (await (await fetch(URL_ + "/media()?$filter=" + encodeURIComponent(f), { headers: H() })).json()).value; }
async function post(p, b) { const r = await fetch(URL_ + p, { method: "POST", headers: H({ "Content-Type": "application/json" }), body: JSON.stringify(b) }); return { status: r.status, j: await r.json() }; }
async function get(p) { for (let a = 0; ; a++) { const r = await fetch(URL_ + p, { headers: H() }); const j = await r.json().catch(() => ({})); if (r.status < 500 || a >= 5) return { status: r.status, j }; await new Promise((z) => setTimeout(z, 2000 * (a + 1))); } }
const short = (o) => JSON.stringify(o);
async function show(label) {
  const stR = await get("/status?source=" + SRC); if (!stR.j.sources) console.log("  status answered " + stR.status + " " + short(stR.j).slice(0, 300)); const st = stR.j, s = (st.sources || [])[0] || {}, l = (await get("/list?source=" + SRC + "&limit=50")).j;
  console.log("  [" + label + "] status: waiting=" + s.waiting + " reserved=" + s.reserved + " done=" + s.done + " failed=" + s.failed + " total=" + s.total + " nodes=" + short((st.nodes || []).map((n) => n.node + ":" + n.reserved)));
  console.log("  [" + label + "] list:   " + l.items.map((i) => i.id.slice(SRC.length + 1) + (i.props.state ? "=" + i.props.state : i.props.resNode ? "@" + i.props.resNode + "(" + (i.props.resUntil || "").slice(11, 19) + ")" : "")).join(" "));
}
function cli(args) {
  const r = spawnSync("dotnet", [dll, ...args, "--local", path.join(work, "store")], { env: { ...process.env, INDEXNODE_TABLE_URL: URL_, INDEXNODE_TABLE_KEY: env.key }, encoding: "utf8" });
  console.log("  $ indexnode " + args.join(" ") + "  -> exit " + r.status + "\n    " + red((r.stdout + r.stderr).trim()).split("\n").join("\n    ")); return r.status;
}
const now = () => new Date().toISOString();

if (phase === "phase1") {
  console.log("== phase 1 " + now());
  if ((await rows()).length) throw new Error("test partition not empty: refusing");
  console.log("preflight: " + PK + " is empty; inserting source row + 5 member rows");
  await put("source", SRC, { prio: 5, maxHeight: 480, halted: false, name: "queue live test" });
  for (const [i, id] of IDS.entries()) await put(PK, id, { title: "synthetic " + i, seq: i + 1 });
  await show("seeded");
  console.log("claim 3, ttl 60 s (CLI, node live-n1)");
  fs.writeFileSync(path.join(work, "claim.json"), "[]");
  if (cli(["queue", "claim", "--no-queue", "--source", SRC, "--n", "3", "--ttl-seconds", "60", "--node", "live-n1", "--round", "live-1", "--out", path.join(work, "claim.json")]) !== 0) throw new Error("claim failed");
  const claimed = JSON.parse(fs.readFileSync(path.join(work, "claim.json"), "utf8")); console.log("  claim list: " + claimed.map((c) => c.id + "/" + c.source + "/h" + c.maxHeight).join(", "));
  await show("claimed 3"); const r0 = (await rows()).find((r) => r.RowKey === claimed[0].id); console.log("  row fields: resNode=" + r0.resNode + " resRound=" + r0.resRound + " resAt=" + r0.resAt + " resUntil=" + r0.resUntil);
  console.log("complete 1 (" + claimed[0].id + ", done, uploadId live-u1) via /complete");
  console.log("  " + short((await post("/complete", { node: "live-n1", items: [{ source: SRC, id: claimed[0].id, state: "done", uploadId: "live-u1" }] })).j));
  await show("completed 1");
  console.log("release 1 (" + claimed[1].id + ") via CLI --ids");
  fs.writeFileSync(path.join(work, "rel.json"), JSON.stringify([{ id: claimed[1].id, source: SRC }])); cli(["queue", "release", "--ids", path.join(work, "rel.json"), "--node", "live-n1"]);
  await show("released 1");
  console.log("a second node cannot take the live one: claim n=5 by live-n2 gets only the 2 never-claimed + the released one:");
  const c2 = await post("/claim", { source: SRC, n: 5, node: "live-n2", ttl: 600 }); console.log("  live-n2 got " + c2.j.items.map((i) => i.id.slice(SRC.length + 1)).join(",") + " (n=" + c2.j.n + ")");
  console.log("  (releasing live-n2's rows again)"); console.log("  " + short((await post("/release", { node: "live-n2", all: true })).j));
  fs.writeFileSync(path.join(work, "expiring.txt"), claimed[2].id + "\n" + claimed[0].id);
  await show("end of phase 1 (waiting for " + claimed[2].id.slice(SRC.length + 1) + "'s 60 s ttl to run out)");
} else if (phase === "cleanup") {
  for (const r of await rows()) console.log("  delete " + r.RowKey + " -> " + await del(PK, r.RowKey)); console.log("  delete source/" + SRC + " -> " + await del("source", SRC));
} else if (phase === "phase2") {
  console.log("== phase 2 " + now()); const [expiring, done] = fs.readFileSync(path.join(work, "expiring.txt"), "utf8").split("\n");
  await show("after expiry");
  console.log("expired reservation is claimable again: live-n3 claims the expired row by candidate id");
  const c = await post("/claim", { source: SRC, ids: [expiring], n: 1, node: "live-n3", ttl: 600 }); console.log("  live-n3 got " + c.j.items.map((i) => i.id.slice(SRC.length + 1) + " (resNode " + i.props.resNode + ")").join(",") + " n=" + c.j.n);
  console.log("old holder live-n1 completes the taken-over row -> " + short((await post("/complete", { node: "live-n1", items: [{ source: SRC, id: expiring, state: "done" }] })).j.items));
  console.log("live-n1 completes the already-done row again -> " + short((await post("/complete", { node: "live-n1", items: [{ source: SRC, id: done, state: "done" }] })).j.items));
  await show("after takeover"); console.log("  node counts: " + short((await get("/status?source=" + SRC)).j.nodes));
  console.log("cleanup: deleting the 5 member rows and the source row");
  for (const id of IDS) console.log("  delete " + id + " -> " + await del(PK, id)); console.log("  delete source/" + SRC + " -> " + await del("source", SRC));
  const left = await rows(); const src = await fetch(URL_ + ent("source", SRC), { headers: H() }); console.log("  left: " + left.length + " member rows, source row GET " + src.status);
  if (left.length || src.status !== 404) throw new Error("cleanup incomplete");
}
