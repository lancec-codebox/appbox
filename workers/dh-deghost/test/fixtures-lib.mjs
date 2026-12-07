import crypto from 'node:crypto';
/** Deterministic test content of a blob: a SHA-256 chain seeded by its name. */
export const content = (name, n) => { const b = Buffer.alloc(n); let x = crypto.createHash('sha256').update(name).digest(); for (let i = 0; i < n; i += 32) { x = crypto.createHash('sha256').update(x).digest(); x.copy(b, i); } return b; };
