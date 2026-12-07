// Test caller: GET /ready?blob=, GET /read?blob=&off=&len=, GET /frames?u=&t=&around=, GET /shots?u=&unit=, GET /frame?u=&t= (raw JPEG).
// Everything goes through env.DEGHOST (service binding RPC), exactly as the site's code does.
import { framesJson, shotsJson, openFrames, frameAt, MediaError } from '../../site/media-direct.mjs';

export default {
  async fetch(req, env) {
    const url = new URL(req.url); const q = k => url.searchParams.get(k);
    try {
      if (url.pathname === '/ready') return Response.json(await env.DEGHOST.ready(q('blob')));
      if (url.pathname === '/read') {
        const r = await env.DEGHOST.read(q('blob'), q('off') == null ? {} : { offset: Number(q('off')), length: q('len') == null ? undefined : Number(q('len')) });
        return new Response(r.body, { status: r.status, headers: r.headers });
      }
      if (url.pathname === '/frames') return Response.json(await framesJson(env, q('u'), Number(q('t') || 0), Number(q('around') ?? 2), 3));
      if (url.pathname === '/shots') return Response.json(await shotsJson(env, q('u'), q('unit'), Number(q('count') || 6)));
      if (url.pathname === '/frame') { const s = await frameAt(env, await openFrames(env, q('u')), Number(q('t'))); return new Response(s.jpeg, { headers: { 'content-type': 'image/jpeg', 'x-t': String(s.t) } }); }
      return new Response('?', { status: 404 });
    } catch (e) {
      return Response.json({ error: String(e.message || e), retryable: !!e.retryable }, { status: e instanceof MediaError ? e.status : 500 });
    }
  },
};
