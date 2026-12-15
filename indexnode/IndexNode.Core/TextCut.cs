namespace IndexNode;

/// <summary>Cutting text by UTF-16 length without splitting a surrogate pair. A cut that lands between the two halves of an emoji (or any character above U+FFFF) leaves a lone surrogate, which no UTF-8 encoder can write: File.WriteAllText throws "Unable to translate Unicode character ... to specified code page" (describe failed wCQid7q1C_o and HJOnYFiIPCw that way).</summary>
public static class TextCut
{
    /// <summary>The first <paramref name="n"/> chars of <paramref name="s"/>, or one fewer when the cut would split a surrogate pair (so the character is kept whole or left out whole, never broken).</summary>
    public static string Head(this string s, int n)
    {
        if (n >= s.Length) return s;
        if (n <= 0) return "";
        if (char.IsHighSurrogate(s[n - 1]) && char.IsLowSurrogate(s[n])) n--;
        return s[..n];
    }

    /// <summary>The last <paramref name="n"/> chars of <paramref name="s"/>, or one fewer when the cut would split a surrogate pair.</summary>
    public static string Tail(this string s, int n)
    {
        if (n >= s.Length) return s;
        if (n <= 0) return "";
        int at = s.Length - n;
        if (char.IsLowSurrogate(s[at]) && char.IsHighSurrogate(s[at - 1])) at++;
        return s[at..];
    }
}
