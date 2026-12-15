using System.Text;

namespace IndexNode;

/// <summary>Text files IndexNode writes: always UTF-8 without a BOM, and never an exception for text. File.WriteAllText(path, text) uses a strict UTF-8 encoder, so one lone surrogate in a string (an emoji cut in half) fails the whole write with "Unable to translate Unicode character ... to specified code page"; here a lone surrogate becomes U+FFFD and everything valid (emoji, CJK extension B, symbols) is written as it is.</summary>
public static class TextFile
{
    /// <summary>UTF-8, no BOM, replacement fallback (the one encoding for text IndexNode writes).</summary>
    public static readonly UTF8Encoding Utf8 = new(false, false);

    public static void WriteAllText(string path, string? contents) => File.WriteAllText(path, contents, Utf8);

    public static Task WriteAllTextAsync(string path, string? contents, CancellationToken ct = default) => File.WriteAllTextAsync(path, contents, Utf8, ct);

    public static void AppendAllText(string path, string? contents) => File.AppendAllText(path, contents, Utf8);

    public static string ReadAllText(string path) => File.ReadAllText(path, Utf8);
}
