using System.Diagnostics;
using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>The codes piece fed through the CONSUMER's own reader: `head()` and `partsOf()` below are copied verbatim from dramahound-search (branch search-canary) workers/search/src/index.mjs (head) and sync.mjs (partsOf),
/// and the scan layout is the one its merge/scan code uses (codes at dataOff, 64 bytes a frame; times at dataOff + count*68, little-endian float32; first/total from the header). Run under node; skipped when node is not installed.</summary>
public class PieceConsumerTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "piececons-" + Guid.NewGuid().ToString("N")[..8]);
    public PieceConsumerTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch { } }

    const string Reader = """
const fs = require('fs'); const dec = new TextDecoder();
// ---- verbatim from workers/search/src/index.mjs ----
function head(h) {
  const dv = new DataView(h.buffer, h.byteOffset, h.byteLength);
  if (h[0] !== 0x49 || h[1] !== 0x58 || h[2] !== 0x46 || h[3] !== 0x43) throw new Error('bad part magic');
  const il = dv.getUint16(28, true), bl = dv.getUint16(30, true), sl = dv.getUint16(32, true);
  return { length: dv.getUint32(4, true), first: dv.getUint32(16, true), count: dv.getUint32(20, true), total: dv.getUint32(24, true), il, bl, sl, dataOff: 40 + ((il + bl + sl + 7) & ~7) };
}
// ---- verbatim from workers/search/src/sync.mjs ----
function partsOf(b) {
  const out = []; let p = 0; const dv = new DataView(b.buffer, b.byteOffset, b.byteLength);
  while (p < b.length) {
    if (b.length - p < 40 || b[p] !== 0x49 || b[p + 1] !== 0x58 || b[p + 2] !== 0x46 || b[p + 3] !== 0x43) throw new Error('codes run not on a part boundary at ' + p);
    const len = dv.getUint32(p + 4, true), il = dv.getUint16(p + 28, true);
    if (!len || p + len > b.length) throw new Error('codes run ends inside a part');
    out.push({ id: dec.decode(b.subarray(p + 40, p + 40 + il)), offset: p, bytes: len, frames: dv.getUint32(p + 24, true) });
    p += len;
  }
  return out;
}
// ---- what merge() does with the first chunk, and scan() with the rest of a part ----
const b = new Uint8Array(fs.readFileSync(process.argv[2]));
const parts = partsOf(b); const res = [];
for (const p of parts) {
  const part = b.subarray(p.offset, p.offset + p.bytes); const h = head(part.subarray(0, 40));
  const id = dec.decode(part.subarray(40, 40 + h.il)); const blob = dec.decode(part.subarray(40 + h.il, 40 + h.il + h.bl));
  const tdv = new DataView(part.buffer, part.byteOffset + h.dataOff + h.count * 68, h.count * 4);
  const odv = new DataView(part.buffer, part.byteOffset + h.dataOff + h.count * 64, h.count * 4);
  const times = [], offs = []; for (let i = 0; i < h.count; i++) { times.push(tdv.getFloat32(i * 4, true)); offs.push(odv.getUint32(i * 4, true)); }
  res.push({ id, blob, offset: p.offset, bytes: p.bytes, frames: p.frames, head: h, codes0: Buffer.from(part.subarray(h.dataOff, h.dataOff + 64)).toString('hex'), codesN: Buffer.from(part.subarray(h.dataOff + (h.count - 1) * 64, h.dataOff + h.count * 64)).toString('hex'), times, offs, lastByte: part[part.length - 1] });
}
console.log(JSON.stringify(res));
""";

    static bool HasNode() { try { using var p = Process.Start(new ProcessStartInfo("node", "--version") { RedirectStandardOutput = true, UseShellExecute = false })!; p.WaitForExit(5000); return p.ExitCode == 0; } catch { return false; } }

    [Fact]
    public async Task The_workers_own_reader_finds_the_same_ids_offsets_codes_and_times_in_two_pieces_back_to_back()
    {
        if (!HasNode()) return;   // no node on this machine: the C# byte-exact test in TwoStepTests still holds
        const int D = CentersFile.Dim; var mean = new float[D]; var rng = new Random(11); for (int d = 0; d < D; d++) mean[d] = (float)(rng.NextDouble() * 0.02 - 0.01);
        var pieces = new List<(string Id, byte[] Piece, byte[] Frames)>();
        foreach (var (id, n, seed) in new[] { ("up-one", 300, 9), ("u2", 41, 4) })
        {
            var x = FramesFileTests.Make(n, 12, seed); var (fs, wr) = await FramesFileTests.Drama(id, FramesFileTests.F16(x), n, Path.Combine(root, "cache-" + id)); await FramesFileTests.Centers(wr, id);
            var ff = (await fs.GetAsync(new Paths("index/").FramesFile(id), default))!.Data;
            pieces.Add((id, Pieces.CodesPiece(id, "index/search/frames/" + id + ".bin", ff, mean, 1), ff));
        }
        var run = Path.Combine(root, "run.bin"); await File.WriteAllBytesAsync(run, pieces.SelectMany(p => p.Piece).ToArray());   // a codes run: the parts one after another, as the consolidation reads them
        var js = Path.Combine(root, "reader.cjs"); await File.WriteAllTextAsync(js, Reader);
        var psi = new ProcessStartInfo("node", $"\"{js}\" \"{run}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var proc = Process.Start(psi)!; var outp = await proc.StandardOutput.ReadToEndAsync(); var err = await proc.StandardError.ReadToEndAsync(); await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, "the Worker's reader rejected the piece: " + err);
        var got = JsonNode.Parse(outp)!.AsArray(); Assert.Equal(2, got.Count);
        long at = 0;
        for (int k = 0; k < 2; k++)
        {
            var (id, piece, ff) = pieces[k]; var g = got[k]!;
            Assert.Equal(id, (string?)g["id"]); Assert.Equal("index/search/frames/" + id + ".bin", (string?)g["blob"]);
            Assert.Equal(at, (long)g["offset"]!); Assert.Equal(piece.Length, (int)g["bytes"]!); Assert.Equal((byte)'\n', (int)g["lastByte"]!);
            var h = g["head"]!; int count = (int)h["count"]!; Assert.Equal(piece.Length, (int)h["length"]!); Assert.Equal(count, (int)h["total"]!); Assert.Equal(0, (int)h["first"]!); Assert.Equal(count, (int)g["frames"]!);
            int dataOff = (int)h["dataOff"]!;
            // the same numbers from the C# side: the 64-byte codes, the byte offsets into the frames file, the frame times
            Assert.Equal(Convert.ToHexString(piece.AsSpan(dataOff, 64)).ToLowerInvariant(), (string?)g["codes0"]);
            Assert.Equal(Convert.ToHexString(piece.AsSpan(dataOff + (count - 1) * 64, 64)).ToLowerInvariant(), (string?)g["codesN"]);
            var hd = CentersFile.ParseHeader(ff.AsSpan(0, CentersFile.HeaderSize)); var table = CentersFile.ParseTable(ff.AsSpan((int)hd.TableOff, hd.K * CentersFile.TableEntry), hd.K);
            var wantOffs = new List<long>(); var wantTimes = new List<float>();
            foreach (var b in table) for (int r = 0; r < b.Count; r++) { wantOffs.Add(b.Offset + (long)r * CentersFile.Dim * 2); wantTimes.Add(System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(ff.AsSpan((int)(b.Offset + (long)b.Count * CentersFile.Dim * 2 + r * 4)))); }
            Assert.Equal(wantOffs, g["offs"]!.AsArray().Select(v => (long)v!).ToList());
            Assert.Equal(wantTimes, g["times"]!.AsArray().Select(v => (float)v!).ToList());
            at += piece.Length;
        }
    }
}
