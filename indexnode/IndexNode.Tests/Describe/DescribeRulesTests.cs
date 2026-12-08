namespace IndexNode.Tests;

/// <summary>
/// 0.13.170: the C# tags prompt equals tags_prompt.py's byte for byte. Golden files in Describe/golden, made from today's tropes.yaml/wakes.yaml; to regenerate (in drama-index):
/// python -I scripts/describe_rules_golden.py &lt;this folder&gt; then python -I scripts/describe_rules.py build &lt;this folder&gt;/rules.json
/// </summary>
public class DescribeRulesTests
{
    static string G(string n) => Path.Combine(AppContext.BaseDirectory, "Describe", "golden", n);
    static byte[] Utf8(string s) => new System.Text.UTF8Encoding(false).GetBytes(s);

    [Fact]
    public void TagsTaskAndWakesAsMatchThePythonOutputByteForByte()
    {
        var r = DescribeRules.Load(G("rules.json"));
        Assert.Equal(File.ReadAllBytes(G("tags.task.md")), Utf8(r.TagsTask));
        Assert.Equal(File.ReadAllBytes(G("wakes.md")), Utf8(r.WakesText));
        Assert.Matches("^[0-9a-f]{12}$", r.Hash);
    }

    [Fact]
    public void TheWrittenTagsPromptGivesBlockKItsRules()
    {
        var r = DescribeRules.Load(G("rules.json"));
        var dir = Path.Combine(Path.GetTempPath(), "indexnode-rules-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            r.WriteTagsPrompt(dir, "## The characters\n- c1 | x");
            var k = Windowed.K(dir);
            Assert.Contains("# K. Tag rules", k);
            Assert.Contains("WAKES AS", k);
            Assert.DoesNotContain(Windowed.TagsAbove, k);
        }
        finally { Directory.Delete(dir, true); }
    }
}
