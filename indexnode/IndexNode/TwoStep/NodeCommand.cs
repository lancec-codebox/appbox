namespace IndexNode;

/// <summary>`indexnode node listing|compute|upload`: the two-step runner node (designs/r2-staging.md). See <see cref="NodeListing"/>, <see cref="NodeCompute"/> and <see cref="NodeUpload"/>.</summary>
public static class NodeCommand
{
    public static async Task<int> RunAsync(Args a) => a.Positional.FirstOrDefault() switch
    {
        "listing" => await NodeListing.RunAsync(a),
        "compute" => await NodeCompute.RunAsync(a),
        "upload" => await NodeUpload.RunAsync(a),
        "fake-stage" => await FakeStage.RunAsync(a),
        _ => throw new ArgumentException("node listing [--dry-run] [--source ID] [--max-sources N] [--round ID] [--summary FILE]\nnode compute --work <list.json> --out <dir> [--drain-at <utc>] [--stage-url <base> --node-key-env NODE_KEY] [--download-only | --video stage] [--mean-file f --mean-version n]\nnode upload --from <dir> --stage-url <base> --node-key-env NODE_KEY [--consolidate --threshold-mb 10 --segment-cap-mb 100]\nconsolidate --stage-url <base> [--threshold-mb 10] [--segment-cap-mb 100] [--dry-run]"),
    };
}
