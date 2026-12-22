using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>One credited person: the Chinese name, the name in Latin letters, and the other forms of the same name (traditional or simplified variant, a name in brackets, a romanization written twice).</summary>
public sealed class CreditPerson
{
    readonly List<string> order = [];
    string? zh, latin;
    public string? Zh { get => zh; set { zh = value; if (value != null) order.Add(value); } }
    public string? Latin { get => latin; set { latin = value; if (value != null) order.Add(value); } }
    public List<string> Aliases = [];
    /// <summary>Every form, in the order the credit gave them.</summary>
    public IEnumerable<string> Names => order.Concat(Aliases).Distinct();
    /// <summary>The name an actor field carries: the Chinese one when there is one.</summary>
    public string Primary => Zh ?? Latin ?? "";
    public override string ToString() => string.Join(" / ", Names);
}

/// <summary>
/// 2026-12-21 (owner, g-EwGZwSrAjTo: "ML：张庭睿 / Zhang Ting Rui   蓝博 / Lan Bo" was read as ONE actor): a credit slot split into persons. A person is one Chinese name with its optional variant,
/// bracketed stage name and romanization; a second Chinese name, or a second Latin name that is not a respelling of the first, starts a NEW person. The slashes and commas between names carry no meaning here:
/// "涂蕊 / 塗蕊", "Yang Peng Cheng / Yang Pengcheng (杨鹏丞)", "邢航銘(銘汐)" stay one person; "Jiang Yao / Chu Wu" and "杨伊璐&杨咩咩" are two.
/// </summary>
public static class CreditNames
{
    static readonly Regex Tok = new(@"\((?<p>[^)]*)\)|(?<c>[\p{IsCJKUnifiedIdeographs}·]+)|(?<l>[A-Za-z][A-Za-z .'\-]*)", RegexOptions.Compiled);
    static readonly Regex AndWord = new(@"\s+and\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<CreditPerson> Persons(string? slot)
    {
        var res = new List<CreditPerson>(); CreditPerson? cur = null;
        void Add(string kind, string text, bool bracket)
        {
            text = text.Trim(' ', '.', '-', '\''); if (text.Length < (kind == "c" ? 1 : 2)) return;
            if (kind == "c")
            {
                if (cur == null) { cur = new(); res.Add(cur); cur.Zh = text; return; }
                if (cur.Zh == null) { cur.Zh = text; return; }
                if (bracket || SameZh(cur.Zh, text)) { if (text != cur.Zh && !cur.Aliases.Contains(text)) cur.Aliases.Add(text); return; }
                cur = new(); res.Add(cur); cur.Zh = text;
            }
            else
            {
                if (cur == null) { cur = new(); res.Add(cur); cur.Latin = text; return; }
                if (cur.Latin == null) { cur.Latin = text; return; }
                if (Squash(cur.Latin) == Squash(text)) { if (text != cur.Latin && !cur.Aliases.Contains(text)) cur.Aliases.Add(text); return; }
                if (bracket) { if (!cur.Aliases.Contains(text)) cur.Aliases.Add(text); return; }
                cur = new(); res.Add(cur); cur.Latin = text;
            }
        }
        void Walk(string s, bool bracket)
        {
            foreach (Match m in Tok.Matches(s))
            {
                if (m.Groups["p"].Success) Walk(m.Groups["p"].Value, true);
                else if (m.Groups["c"].Success) foreach (var part in Regex.Split(m.Value, "[和及]")) Add("c", part, bracket);
                else foreach (var part in AndWord.Split(m.Value)) Add("l", part, bracket);
            }
        }
        // the fullwidth brackets and separators are mapped here, not left to Normalize (the CLI can run with invariant globalization, where FormKC leaves them)
        Walk(Entry.Fold(slot ?? "").Replace('（', '(').Replace('）', ')').Replace('／', '/').Replace('＆', '&').Replace('，', ',').Replace("原名", ""), false);   // "王小橙(原名王学敏)": the label "original name" is no part of the name
        return res;
    }


    static string Squash(string s) => new string(s.Where(char.IsLetter).ToArray()).ToLowerInvariant();

    /// <summary>The same Chinese name written twice: equal, one inside the other ("羽翎" in "陳羽翎"), or of equal length with at least half the characters shared (a traditional / simplified pair: "涂蕊" / "塗蕊"). "王思瑾" and "王蔼玲" share one of three: two people.</summary>
    public static bool SameZh(string a, string b)
    {
        if (a == b) return true;
        if (a.Length >= 2 && b.Contains(a) || b.Length >= 2 && a.Contains(b)) return true;
        return a.Length == b.Length && a.Length >= 2 && a.Zip(b).Count(z => z.First == z.Second) * 2 >= a.Length;
    }
}
