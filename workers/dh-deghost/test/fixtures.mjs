// Sets up the test blobs in Azurite (never a real account). Prints the container SAS URL on stdout.
// Blobs: active.bin, ghost.bin (0 committed bytes, uncommitted blocks with the prefix), race.bin (a ghost read twice at once),
// trans.bin (transitioning: empty, content only in the snapshot named by ghostd_snapshot), plain.bin (untagged).
import { BlobServiceClient, StorageSharedKeyCredential, ContainerSASPermissions, generateBlobSASQueryParameters } from '@azure/storage-blob';

const account = 'devstoreaccount1';
const key = 'Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==';   // Azurite's well-known dev key
const endpoint = process.env.AZURITE ?? 'http://127.0.0.1:10000/devstoreaccount1';
const cred = new StorageSharedKeyCredential(account, key);
const svc = new BlobServiceClient(endpoint, cred);
const container = svc.getContainerClient(process.env.CONTAINER ?? 'media');
await container.createIfNotExists();

import { content } from './fixtures-lib.mjs';
import { accountSas } from './acct-sas.mjs';
const SIZE = 3 * 1024 * 1024 + 12345;
const blockId = (p, i) => Buffer.from(`${p}-${String(i).padStart(6, '0')}`).toString('base64');
const now = new Date(Date.now() - 3600e3).toISOString();

async function active(name) {
  const b = container.getBlockBlobClient(name); const data = content(name, SIZE);
  await b.upload(data, data.length, { tags: { ghostd_state: 'active', ghostd_size: String(SIZE), ghostd_last_access: now, archive_version: '1' }, metadata: { idx_sha256: 'x' } });
}
async function ghost(name) {
  const b = container.getBlockBlobClient(name); const data = content(name, SIZE);
  const prefix = `gh${Date.now().toString(36)}`;   // ids are base64 of "<prefix>-000000": same length, so prefix-equal before base64 means... use the base64 of the prefix's 3-byte-aligned part
  const ids = []; const step = 1024 * 1024;
  // commit an empty list first (the ghost), with Nexis's tags, then stage the content as uncommitted blocks (as Nexis's dehydrate leaves it)
  const p0 = Buffer.from(`${prefix}-`).toString('base64');
  await b.commitBlockList([], { tags: { ghostd_state: 'ghost', ghostd_size: String(SIZE), ghostd_last_access: now, ghostd_block_prefix: 'PREFIX', archive_version: '1' }, metadata: { idx_sha256: 'x' } });
  for (let i = 0, off = 0; off < SIZE; i++, off += step) { const id = blockId(prefix, i); ids.push(id); await b.stageBlock(id, data.subarray(off, Math.min(SIZE, off + step)), Math.min(SIZE, off + step) - off); }
  // a block of another prefix, which must NOT be committed
  await b.stageBlock(blockId('z'.repeat(prefix.length), 0), Buffer.from('junk'), 4);   // ids of one blob must all have the same length
  let common = ids[0]; for (const id of ids) while (!id.startsWith(common)) common = common.slice(0, -1);
  await b.setTags({ ghostd_state: 'ghost', ghostd_size: String(SIZE), ghostd_last_access: now, ghostd_block_prefix: common, archive_version: '1' });
  return common;
}
async function transitioning(name) {
  const b = container.getBlockBlobClient(name); const data = content(name, SIZE);
  await b.upload(data, data.length, { metadata: { idx_sha256: 'x' } });
  const snap = (await b.createSnapshot()).snapshot;
  await b.commitBlockList([], { tags: { ghostd_state: 'transitioning', ghostd_size: String(SIZE), ghostd_last_access: now, ghostd_snapshot: snap, archive_version: '1' }, metadata: { idx_sha256: 'x' } });
  return snap;
}
async function plain(name) { const b = container.getBlockBlobClient(name); const data = content(name, 100000); await b.upload(data, data.length); }

const what = process.argv[2] ?? 'all';
const out = {};
if (what === 'all' || what === 'active') await active('v/active.bin');
if (what === 'all' || what === 'ghost') out.ghostPrefix = await ghost('v/ghost.bin');
if (what === 'all' || what === 'race') await ghost('v/race.bin');
if (what === 'all' || what === 'trans') out.snapshot = await transitioning('v/trans.bin');
if (what === 'all' || what === 'plain') await plain('v/plain.bin');

// An account SAS, not a container SAS: Azurite 3.38 answers 403 to a container (sr=c) SAS on a ?snapshot= read (real Azure allows it). acct-sas.mjs says more.
const sas = accountSas();
out.sasUrl = `${container.url}?${sas}`;
out.size = SIZE;
console.log(JSON.stringify(out));
