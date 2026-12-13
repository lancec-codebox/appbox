using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>What a node computed from a sample's segments: the file bytes (vectors.bin: float16 rows of the SSCD descriptors, frame order across the segments) and the description (vectors.json).</summary>
public sealed record SampleVectorsOutput(byte[] Bin, JsonObject Meta, Dictionary<string, double> Seconds);

/// <summary>
/// 2026-12-13 (owner): the download node computes the sample's vectors itself. The host (the desktop node; the Android host has none) supplies this; the sample stage uploads the result as
/// <see cref="SampleVectorsFile.BinName"/> + <see cref="SampleVectorsFile.JsonName"/> under videos/&lt;id&gt;/sample/ before sample.json. A null answer or an exception leaves the sample without the files (the check server then does the work, as before).
/// </summary>
public interface ISampleVectors
{
    Task<SampleVectorsOutput?> ComputeAsync(IReadOnlyList<SampleSegment> segments, PreCheckSettings settings, int threads, Action<string> progress, CancellationToken ct);
}

public static class SampleVectorsFile
{
    public const string BinName = "vectors.bin";
    public const string JsonName = "vectors.json";
    public const int Version = 1;
}
