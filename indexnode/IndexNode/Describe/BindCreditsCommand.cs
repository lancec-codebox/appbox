using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode describe bind-credits --links <dir> [--ids file | ids...] [--dry-run] [--export dir]` (owner, 2026-12-21). Binds the credited persons of an upload's description to the cast rows that have no actor yet (the
/// rows `repair-credits` left unassigned), by face identity: <dir> is a mirror of the site's R2 `people/` folder (links/<dramaId>.json = { "<face k>": { id, name, nameZh } }, actors/<P>.json = the identity's name and aliases).
/// For each unassigned credited person, the identity among this drama's linked faces whose names (folded like the site's foldName: case, spacing, punctuation, simplified/traditional) match the person's Chinese or Latin name
/// gives the cast row that owns that face: that row takes the person (actor = the Chinese name, actorEn = the Latin one). A person that matches no identity, or several rows, stays unassigned; a row that already has an actor is never touched.
/// </summary>
public static class BindCreditsCommand
{
    public const string Source = "credits:bound";
    const string S2T = "张張 刘劉 陈陳 杨楊 赵趙 黄黃 吴吳 孙孫 马馬 罗羅 郑鄭 谢謝 许許 韩韓 冯馮 邓鄧 萧蕭 于於 蒋蔣 余餘 叶葉 苏蘇 吕呂 卢盧 钟鍾 谭譚 范範 陆陸 贾賈 韦韋 邹鄒 阎閻 龙龍 贺賀 顾顧 龚龔 万萬 钱錢 严嚴 赖賴 汤湯 温溫 齐齊 乔喬 庞龐 颜顏 庄莊 聂聶 鲁魯 岳嶽 欧歐 关關 兰蘭 丽麗 伟偉 静靜 艳艷 军軍 杰傑 涛濤 刚剛 华華 红紅 阳陽 凤鳳 云雲 东東 国國 强強 诗詩 书書 泽澤 轩軒 钰鈺 颖穎 瑶瑤 悦悅 梦夢 凯凱 帅帥 飞飛 荣榮 铭銘 灿燦 兴興 达達 业業 乐樂";
    static readonly Dictionary<char, char> Map = S2T.Split(' ').ToDictionary(p => p[0], p => p[1]);

    /// <summary>The site's foldName: NFKC, lower case, no spaces or punctuation, simplified characters as traditional.</summary>
    public static string FoldName(string? n)
    {
        var sb = new StringBuilder();
        foreach (var ch in (n ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch) || ".-_'’·・•,()（）".Contains(ch)) continue;
            sb.Append(Map.TryGetValue(ch, out var t) ? t : ch);
        }
        return sb.ToString();
    }

    /// <summary>The cast with each unassigned credited person bound by identity; the changes. <paramref name="links"/>: face -> identity ({ id, name, nameZh }); <paramref name="namesOf"/>: the identity's further names (people/actors/&lt;P&gt;.json).</summary>
    public static (string Text, List<string> Changes) Bind(string castJson, string? description, JsonObject? links, Func<string, IEnumerable<string>>? namesOf = null)
    {
        var changes = new List<string>();
        if (JsonNode.Parse(castJson) is not JsonArray cast || links == null) return (castJson, changes);
        var rows = cast.OfType<JsonObject>().ToList();
        var assigned = rows.Select(r => (string?)r["actor"]).Where(a => !string.IsNullOrWhiteSpace(a)).SelectMany(a => CreditNames.Persons(a).SelectMany(p => p.Names)).Select(FoldName).ToHashSet();
        foreach (var person in Entry.CreditPersons(description))
        {
            var keys = person.Names.Select(FoldName).Where(k => k.Length > 0).ToHashSet();
            if (keys.Overlaps(assigned)) continue;   // already a row's actor
            var hits = new HashSet<JsonObject>();
            foreach (var row in rows)
            {
                if (!string.IsNullOrWhiteSpace((string?)row["actor"])) continue;
                foreach (var f in (row["faces"] as JsonArray ?? []).Select(x => x?.ToString() ?? ""))
                {
                    if (links[f] is not JsonObject idn) continue;
                    var names = new[] { (string?)idn["name"], (string?)idn["nameZh"] }.Concat(namesOf?.Invoke((string?)idn["id"] ?? "") ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => FoldName(x)).ToHashSet();
                    if (keys.Overlaps(names)) hits.Add(row);
                }
            }
            if (hits.Count != 1) { if (hits.Count > 1) changes.Add($"{person}: matches {hits.Count} cast rows: left unassigned"); continue; }
            var r = hits.First(); var who = (string?)r["character"]?["en"] ?? (string?)r["c"] ?? "?";
            r["actor"] = person.Primary; if (person.Latin != null) r["actorEn"] = person.Latin;
            changes.Add($"{who}: unassigned -> {person}"); foreach (var k in keys) assigned.Add(k);
        }
        return (changes.Count(c => c.Contains("-> ")) == 0 ? castJson : cast.ToJsonString(), changes);
    }

    public static async Task<int> RunAsync(Args a)
    {
        bool dry = a.Has("dry-run") || a.Has("dry");
        var prefix = a.Get("links-prefix") is { } lp && lp != "true" ? lp.Trim('/') : null;   // R2 (read-only, DH_SEARCH_R2_*): <prefix>/<dramaId>.json; the actors' files from --actors-prefix (default: actors/ beside the links folder)
        var dir = a.Get("links") is { } lv && lv != "true" ? lv : prefix != null ? "" : throw new ArgumentException("describe bind-credits --links <dir> | --links-prefix <r2 prefix, e.g. people-p70/links>   (links/<dramaId>.json, actors/<P>.json)");
        var actorsPrefix = a.Get("actors-prefix") is { } ap && ap != "true" ? ap.Trim('/') : prefix != null ? (prefix.Contains('/') ? prefix[..prefix.LastIndexOf('/')] : "") + "/actors" : "";
        IBlobSource? r2 = null;
        if (prefix != null)
        {
            string Env(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{n} is not set (the R2 read credentials: DH_SEARCH_R2_ENDPOINT, DH_SEARCH_R2_ACCESS_KEY_ID, DH_SEARCH_R2_SECRET_ACCESS_KEY)");
            r2 = new R2Source(Commands.NewHttp(), Env("DH_SEARCH_R2_ENDPOINT"), a.Get("bucket") ?? "dramahound-search", Env("DH_SEARCH_R2_ACCESS_KEY_ID"), Env("DH_SEARCH_R2_SECRET_ACCESS_KEY"), 5);
        }
        var ids = new List<string>(); var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        if (a.Get("limit") is { } lim) ids = ids.Take(int.Parse(lim)).ToList();
        if (ids.Count == 0) throw new ArgumentException("describe bind-credits --links <dir> <id>|--ids <file> [--dry-run] [--limit N]");
        var cfg = NodeConfig.Load();
        if (!cfg.HasTable) throw new InvalidOperationException("bind-credits needs the media table (INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        IMediaTable table = cfg.OpenCommandTable(Commands.NewHttp(), dry);
        string[] cols = ["entryCast", "entryVersion", "entryProblems", "description"];
        var cache = new Dictionary<string, string[]>();
        IEnumerable<string> NamesOf(string p)
        {
            if (cache.TryGetValue(p, out var c)) return c; var f = Path.Combine(dir, "actors", p + ".json"); string[] r = [];
            if (File.Exists(f) && JsonNode.Parse(File.ReadAllText(f)) is JsonObject o) r = new[] { (string?)o["name"], (string?)o["nameZh"] }.Concat((o["aliases"] as JsonArray ?? []).Select(x => (string?)x)).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToArray();
            return cache[p] = r;
        }
        int seen = 0, changed = 0, applied = 0, failed = 0;
        foreach (var raw in ids)
        {
            var id = RepairFacesCommand.Resolve(raw, a.Get("export")); seen++;
            try
            {
                JsonObject? links;
                if (r2 != null)
                {
                    var key = raw.StartsWith("g-") ? raw : "g-" + raw;
                    var lb = await r2.GetAsync($"{prefix}/{key}.json", default);
                    if (lb == null) { Console.WriteLine($"{raw}: no links file ({prefix}/{key}.json)"); continue; }
                    links = JsonNode.Parse(lb) as JsonObject;
                    foreach (var pid in (links ?? []).Select(kv => kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : (string?)kv.Value?["id"]).Where(p => !string.IsNullOrEmpty(p)).Distinct())
                        if (!cache.ContainsKey(pid!))
                        {
                            string[] names = [];
                            if (await r2.GetAsync($"{actorsPrefix}/{pid}.json", default) is { } ab && JsonNode.Parse(ab) is JsonObject ao)
                                names = new[] { (string?)ao["name"], (string?)ao["nameZh"] }.Concat((ao["aliases"] as JsonArray ?? []).Select(x => (string?)x)).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToArray();
                            cache[pid!] = names;
                            if (a.Has("verbose")) Console.WriteLine($"  {pid}: {names.Length} name(s) from {actorsPrefix}/{pid}.json");
                        }
                    if (a.Has("verbose")) Console.WriteLine($"{raw}: {(links ?? []).Count} link(s) in {prefix}/{key}.json: {links?.ToJsonString().Head(300)}");
                }
                else
                {
                    var lf = new[] { raw, raw.StartsWith("g-") ? raw : "g-" + raw }.Select(n => Path.Combine(dir, "links", n + ".json")).FirstOrDefault(File.Exists);
                    if (lf == null) { Console.WriteLine($"{raw}: no links file"); continue; }
                    links = JsonNode.Parse(File.ReadAllText(lf)) as JsonObject;
                }
                if (await table.GetAsync(MediaTables.Upload, id, cols, default) is not { } row) { Console.WriteLine($"{raw}: no upload row ({id})"); continue; }
                var cast = row.Str("entryCast"); if (row.Num("entryVersion") is not { } v || v < 1 || string.IsNullOrEmpty(cast)) continue;
                if (a.Has("after-repair"))
                {   // read-only preview: repair-credits' clearing of multi-actor credits in memory first, then the binding (never with a live write)
                    if (!dry) throw new InvalidOperationException("--after-repair previews repair-credits + bind-credits together: dry run only");
                    var (rtext, rch) = RepairCreditsCommand.Repair(cast); cast = rtext;
                    foreach (var c in rch) Console.WriteLine($"{raw}: (repair-credits first) {c}");
                }
                var (text, ch) = Bind(cast, row.Str("description"), links, NamesOf);
                foreach (var c in ch.Where(c => !c.Contains("-> "))) Console.WriteLine($"{raw}: {c}");
                if (!ch.Any(c => c.Contains("-> "))) { Console.WriteLine($"{raw} ({id}): nothing to bind"); continue; }
                changed++;
                Console.WriteLine($"{raw} ({id}): entryVersion {v} -> {v + 1}{(dry ? " (dry run)" : "")}");
                foreach (var c in ch) Console.WriteLine("  " + c);
                if (!dry)
                {
                    var props = RepairRecord.Props(row, new JsonObject { ["entryCast"] = text }, Source, "cast", "cast.actor", "credited persons bound to cast rows by face identity (owner 2026-12-21): " + string.Join(" | ", ch));
                    await table.MergeAsync(MediaTables.Upload, id, props, default); applied++;
                    Console.WriteLine($"  applied (entryVersion {v} -> {props["entryVersion"]})");
                }
            }
            catch (Exception e) { failed++; Console.WriteLine($"{raw}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
        }
        Console.WriteLine($"totals: {seen} id(s), {changed} with persons to bind, {applied} applied, {failed} failed{(dry ? "; dry run: nothing written" : "")}");
        return failed == 0 ? 0 : 1;
    }
}
