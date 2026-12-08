using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.170: the describe rules file (drama-index scripts/describe_rules.py, from tropes.yaml and wakes.yaml; the node parses no YAML): the tags prompt's text (tags_prompt.py HEAD and TASK), the trope/genre list and the wakes-as rules.
/// Read from a local file (setting describeRun.rulesFile / INDEXNODE_DESCRIBE_RULES / --rules) or, on a node, once at stage start from the store at <see cref="StorePath"/> (never on a timer).
/// <see cref="TagsTask"/> is byte-identical to tags_prompt.py's filled TASK (golden test), so the D prefix and its cache do not change.
/// </summary>
public sealed class DescribeRules
{
    public const string StorePath = "data/describe/rules.json";   // under the prefix: index/data/describe/rules.json
    public string Hash { get; }
    public string TagsHead { get; }
    readonly string task, tropes, genres, wakesRules, wakesLabels;

    DescribeRules(JsonObject o)
    {
        Hash = (string?)o["hash"] ?? throw new InvalidDataException("rules file: no hash");
        TagsHead = (string?)o["tagsHead"] ?? throw new InvalidDataException("rules file: no tagsHead");
        task = (string?)o["tagsTask"] ?? throw new InvalidDataException("rules file: no tagsTask");
        var tro = ((JsonArray?)o["tropes"] ?? throw new InvalidDataException("rules file: no tropes")).OfType<JsonObject>().ToList();
        static string Line(JsonObject t) => $"- {t["id"]} | {t["name"]}: {Ws((string?)t["description"])}" + (t["parents"] is JsonArray { Count: > 0 } p ? $" (a case of: {string.Join(", ", p.Select(x => (string?)x))})" : "");
        tropes = string.Join("\n", tro.Where(t => (string?)t["section"] != "genre").Select(Line));
        genres = string.Join("\n", tro.Where(t => (string?)t["section"] == "genre").Select(Line));
        var w = o["wakes"] as JsonObject ?? throw new InvalidDataException("rules file: no wakes");
        wakesRules = Ws((string?)w["rules"]);
        wakesLabels = string.Join("\n", ((JsonArray?)w["labels"] ?? []).OfType<JsonObject>().Select(x => $"- {x["role"]}: {Ws((string?)x["description"])}"));
        Count = tro.Count;
    }
    public int Count { get; }

    /// <summary>Python's ' '.join(s.split()).</summary>
    static string Ws(string? s) => string.Join(" ", Regex.Split((s ?? "").Trim(), @"\s+").Where(x => x.Length > 0));

    public static DescribeRules Parse(string json) => new(JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("rules file is not a JSON object"));
    public static DescribeRules Load(string file) => Parse(File.ReadAllText(file));

    /// <summary>tags_prompt.py TASK with {tropes}, {genres}, {wakes_rules}, {wakes} filled, in that order of replacement.</summary>
    public string TagsTask => task.Replace("{tropes}", tropes).Replace("{genres}", genres).Replace("{wakes_rules}", wakesRules).Replace("{wakes}", wakesLabels);
    public string WakesText => wakesRules + "\n---\n" + wakesLabels;

    /// <summary>Writes src/tags/prompt.md as tags_prompt.py does (HEAD, the data, then the task); the windowed flow reads only its part from "# The task" (block K).</summary>
    public void WriteTagsPrompt(string src, string data)
    {
        var d = Path.Combine(src, "tags"); Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "prompt.md"), TagsHead + data + "\n\n" + TagsTask, new System.Text.UTF8Encoding(false));
    }
}
