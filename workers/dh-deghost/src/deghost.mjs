// Drives IndexNode's ghost-read code (compiled to wasm32 with NativeAOT-LLVM, see REPORT.md) from JS.
// The module never blocks: it hands each HTTP request to host.fetch_start, JS runs fetch() and calls dg_fetch_done,
// whose C# continuation runs inline until the next request or the end of the operation (host.op_done).
const enc = new TextEncoder(), dec = new TextDecoder();

export class Deghost {
  constructor(module, { fetch: fetchFn = globalThis.fetch.bind(globalThis), log = () => {} } = {}) {
    this.fetch = fetchFn; this.log = log; this.ops = new Map(); this.inflight = 0;
    const self = this;
    const mem = () => new Uint8Array(self.x.memory.buffer);
    const view = () => new DataView(self.x.memory.buffer);
    const bytes = (p, n) => mem().slice(p, p + n);
    const notUsed = (name) => () => { throw new Error(`wasm import ${name} is not provided (not used by the ghost-read path)`); };
    const ENOSYS = 52, EBADF = 8;
    const wasi = {
      clock_time_get(id, prec, out) { const ns = BigInt(Math.round((id === 0 ? Date.now() : performance.now()) * 1e6)); view().setBigUint64(out, ns, true); return 0; },
      random_get(p, n) { crypto.getRandomValues(new Uint8Array(self.x.memory.buffer, p, n)); return 0; },
      environ_sizes_get(c, s) { view().setUint32(c, 0, true); view().setUint32(s, 0, true); return 0; },
      environ_get() { return 0; },
      fd_write(fd, iovs, n, out) {
        let total = 0, text = '';
        for (let i = 0; i < n; i++) { const p = view().getUint32(iovs + i * 8, true), l = view().getUint32(iovs + i * 8 + 4, true); text += dec.decode(bytes(p, l)); total += l; }
        self.log(`[wasm fd${fd}] ${text.trimEnd()}`); view().setUint32(out, total, true); return 0;
      },
      proc_exit(c) { throw new Error('wasm proc_exit ' + c); },
      sched_yield() { return 0; },
      fd_prestat_get() { return EBADF; },
      fd_fdstat_get() { return EBADF; },
      fd_close() { return 0; },
    };
    const imports = { host: {
      fetch_start: (id, hp, hl, bp, bl) => self.#startFetch(id, dec.decode(bytes(hp, hl)), bl ? bytes(bp, bl) : null),
      op_done: (id, status, mp, ml, bp, bl) => { const op = self.ops.get(id); self.ops.delete(id); const res = ({ status, meta: Object.fromEntries(dec.decode(bytes(mp, ml)).split('\n').filter(Boolean).map(l => [l.slice(0, l.indexOf(':')), l.slice(l.indexOf(':') + 1)])), body: bytes(bp, bl) }); if (op) op.resolve(res); else self.early = { id, r: res }; },
      log: (p, n) => self.log(dec.decode(bytes(p, n))),
    } };
    for (const imp of WebAssembly.Module.imports(module)) {
      if (imp.kind !== 'function') continue;
      imports[imp.module] ??= {};
      if (imp.module === 'wasi_snapshot_preview1') imports[imp.module][imp.name] ??= wasi[imp.name] ?? (() => ENOSYS);
      else imports[imp.module][imp.name] ??= notUsed(`${imp.module}.${imp.name}`);
    }
    this.instance = new WebAssembly.Instance(module, imports);
    this.x = this.instance.exports;
    this.x._initialize?.();
  }

  #put(b) { const p = this.x.dg_alloc(b.length); new Uint8Array(this.x.memory.buffer).set(b, p); return p; }

  #startFetch(id, head, body) {
    const [method, url, ...hl] = head.split('\n');
    const headers = new Headers();
    for (const l of hl) { const i = l.indexOf(':'); if (i > 0 && !/^(host|content-length)$/i.test(l.slice(0, i))) headers.append(l.slice(0, i), l.slice(i + 1)); }
    this.inflight++;
    // never call back into the module from inside an import: complete on a later microtask
    Promise.resolve().then(() => this.fetch(url, { method, headers, cache: 'no-store', body: body && method !== 'GET' && method !== 'HEAD' ? body : undefined }))
      .then(async r => ({ status: r.status, headers: [...r.headers].map(([k, v]) => `${k}:${v}`).join('\n'), body: new Uint8Array(await r.arrayBuffer()) }),
            e => ({ status: 0, headers: '', body: enc.encode(String(e?.message ?? e)) }))
      .then(r => { this.inflight--; this.#done(id, r); });
  }

  #done(id, r) {
    const h = enc.encode(r.headers), hp = this.#put(h), bp = this.#put(r.body);
    try { this.x.dg_fetch_done(id, r.status, hp, h.length, bp, r.body.length); }
    finally { this.x.dg_free(hp); this.x.dg_free(bp); }
  }

  /** IndexNode's server-Date touch + make-readable of one blob (RestStore.ReadyAsync), no bytes. Resolves to { status, meta: { where, snapshot, size, etag }, body (error text) }. */
    ready(sasUrl, name) {
      return new Promise(resolve => {
        const s = enc.encode(sasUrl), n = enc.encode(name), sp = this.#put(s), np = this.#put(n);
        let id;
        try { id = this.x.dg_ready(sp, s.length, np, n.length); }
        finally { this.x.dg_free(sp); this.x.dg_free(np); }
        // op_done may already have fired synchronously (no request needed): it then found no entry
        if (this.early?.id === id) { resolve(this.early.r); this.early = null; } else this.ops.set(id, { resolve });
      });
    }

    /** Bytes of wasm linear memory (the memory risk of the spike: it must stay flat now that reads never enter the module). */
    get memoryBytes() { return this.x.memory.buffer.byteLength; }
  }
