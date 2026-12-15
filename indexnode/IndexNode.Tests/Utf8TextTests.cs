using System.Text;
using Xunit;

namespace IndexNode.Tests;

/// <summary>Describe failed two dramas (wCQid7q1C_o, HJOnYFiIPCw) with "Unable to translate Unicode character \uD83D at index 299 to specified code page": a comment cut at 300 chars between the halves of an emoji, then written with the strict UTF-8 of File.WriteAllText. Text must be cut on character boundaries and written as UTF-8 without a BOM, whatever it holds.</summary>
public class Utf8TextTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("utf8-").FullName;
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    // an emoji (U+1F600), a CJK extension-B character (U+20000), a lone symbol (U+2603)
    public static TheoryData<string> Samples => new() { "\U0001F600", "\U00020000", "\u2603", "a\U0001F600b\U00020000c\u2603 \u4e2d\u6587" };

    [Theory, MemberData(nameof(Samples))]
    public void TextFile_writes_UTF8_without_BOM_and_reads_back_identical(string text)
    {
        var p = Path.Combine(dir, "t.txt"); TextFile.WriteAllText(p, text);
        var bytes = File.ReadAllBytes(p);
        Assert.Equal(Encoding.UTF8.GetBytes(text), bytes);   // no BOM, plain UTF-8
        Assert.Equal(text, TextFile.ReadAllText(p));
        Assert.Equal(text, File.ReadAllText(p, new UTF8Encoding(false, true)));   // and a strict reader accepts it
    }

    [Fact]
    public void TextFile_never_throws_for_a_lone_surrogate_it_writes_the_replacement_character()
    {
        var p = Path.Combine(dir, "lone.txt"); TextFile.WriteAllText(p, "ab\uD83Dcd");
        Assert.Equal("ab\uFFFDcd", TextFile.ReadAllText(p));
        Assert.Throws<EncoderFallbackException>(() => File.WriteAllText(Path.Combine(dir, "strict.txt"), "ab\uD83Dcd"));   // what failed the describes
    }

    [Theory, MemberData(nameof(Samples))]
    public void Head_and_Tail_never_split_a_pair_at_any_cut(string sample)
    {
        var s = string.Concat(Enumerable.Repeat(sample, 5));
        for (int n = 0; n <= s.Length + 1; n++)
        {
            var h = s.Head(n); var t = s.Tail(n);
            Assert.True(h.Length <= Math.Max(0, n) && h.Length >= Math.Min(s.Length, n) - 1);
            Assert.StartsWith(h, s, StringComparison.Ordinal); Assert.EndsWith(t, s, StringComparison.Ordinal);
            Assert.Equal(h, new UTF8Encoding(false, true).GetString(new UTF8Encoding(false, true).GetBytes(h)));   // strict encode + decode: valid text
            Assert.Equal(t, new UTF8Encoding(false, true).GetString(new UTF8Encoding(false, true).GetBytes(t)));
        }
    }

    [Fact]
    public void A_comment_cut_at_300_between_the_halves_of_an_emoji_is_written_whole_or_left_out_whole()
    {
        var lead = "ML: Bo Bai Cheng Jun "; var text = lead + new string('a', 299 - lead.Length) + "\U0001F600" + " tail";   // the emoji starts at index 299
        var naming = Entry.CommentsNamingActors([text]);
        Assert.Single(naming);
        var p = Path.Combine(dir, "comments.txt");
        File.WriteAllText(p, string.Join("\n", naming) + "\n");   // the strict writer that threw before the fix
        Assert.EndsWith("a...", naming[0]);                       // the emoji is left out whole, not cut in half
        var sample = new string('x', 298) + "\U00020000" + "yz"; // CJK ext-B straddling the same cut
        Assert.All(Entry.CommentsNamingActors(["ML: Bo Bai Cheng Jun " + sample]), n => Assert.DoesNotContain(n, c => char.IsSurrogate(c)));
        Assert.All(Entry.CommentsNamingActors(["ML: Bo " + sample]), n => File.WriteAllText(Path.Combine(dir, "x.txt"), n));
    }

    [Fact]
    public void The_text_helpers_used_by_describe_keep_an_emoji_whole_when_it_is_under_the_limit()
    {
        var s = "ML: Bo Bai Cheng Jun \U0001F600\u2603\U00020000";
        Assert.Equal(s, Entry.CommentsNamingActors([s]).Single());   // short text passes through unchanged
        TextFile.WriteAllText(Path.Combine(dir, "c.txt"), string.Join("\n", Entry.CommentsNamingActors([s])) + "\n");
        Assert.Equal(s + "\n", TextFile.ReadAllText(Path.Combine(dir, "c.txt")));
    }
}
