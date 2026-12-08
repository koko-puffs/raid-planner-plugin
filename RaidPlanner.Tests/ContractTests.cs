using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RaidPlanner.Core;
using RaidPlanner.Core.Meter;
using Xunit;

namespace RaidPlanner.Tests;

/// <summary>
/// The two tests the plugin and the site share (since 0.11.8), through one file: <c>Contract/recording.contract.json</c>, a copy of
/// the site's <c>src/features/raid-codex/model/__fixtures__/recording.contract.json</c>, the two kept the same (each side's test
/// checks its copy's SHA-256, <see cref="ContractSha256"/>; the site's <c>recordingContract.spec.ts</c> has the same number).
/// <list type="bullet">
/// <item>The format: its <c>fields</c> are every key the recording's file has (a path, its type, whether every one of its kind has
/// it, since which plugin, and whether the logs' Worker adds it rather than the plugin). The sample's file (<see cref="RecordingTests.Sample"/>,
/// the site's test fixture) has only those, of those types, the required ones everywhere, and every one the plugin writes but
/// those marked <c>"sample": false</c>. The site checks its reader keeps exactly those.</item>
/// <item>The numbers: <c>sample</c> is the sample's file's SHA-256 and length (so the site's fixture is the file this writes, to the
/// byte) and <c>totals</c> the summary's numbers for it (<see cref="PullSummary.Build"/>: each spot's damage, healing that landed on
/// the party, overheal, damage taken, crit and direct hit rates, active time and deaths; the limit break, the fight's length, the
/// boss's HP left and the phases). The site's <c>pullStats</c> must give the same for the fixture.</item>
/// </list>
/// With <c>RP_CONTRACT_OUT</c> set to a path, this writes the file there with this code's <c>sample</c> and <c>totals</c> (the
/// fields as the copy has them); with <c>RP_FIXTURE_OUT</c> (<see cref="FixtureTests"/>) the fixture. Copy both to the site, the
/// contract here too, and set the new SHA-256 on both sides.
/// </summary>
public class ContractTests
{
    /// <summary>The contract's SHA-256 (its text, line ends as \n): the site's spec has the same.</summary>
    public const string ContractSha256 = "d1beac4528bb56bb8777ab164ce7580567e2ee3daeb70c8de2f6ad4f9d50cd2b";

    private sealed record Field(string Path, string Type, bool Required, string? Since, bool ByWorker, bool InSample);

    private static string ContractPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RaidPlanner.Tests", "Contract", "recording.contract.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "RaidPlanner.Tests", "Contract", "recording.contract.json");
    }

    private static string ContractText() => File.ReadAllText(ContractPath()).Replace("\r\n", "\n");

    private static JsonObject Contract() => JsonNode.Parse(ContractText())!.AsObject();

    private static List<Field> Fields(JsonObject contract) => contract["fields"]!.AsArray().Select(n =>
    {
        var o = n!.AsObject();
        return new Field(o["path"]!.GetValue<string>(), o["type"]!.GetValue<string>(), o["required"]?.GetValue<bool>() ?? false,
            o["since"]?.GetValue<string>(), o["by"]?.GetValue<string>() == "worker", o["sample"]?.GetValue<bool>() ?? true);
    }).ToList();

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>A path's parent and its last name ("events[cast].t": "events[cast]", "t"; "format": "", "format").</summary>
    private static (string Parent, string Name) Split(string path)
    {
        var i = path.LastIndexOf('.');
        return i < 0 ? ("", path) : (path[..i], path[(i + 1)..]);
    }

    private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    private static bool IsInt(JsonNode? n) => IsNumber(n) && n!.GetValue<double>() is var d && d == Math.Floor(d) && double.IsFinite(d);

    /// <summary>Is the value of the table's type? (A <c>number</c> may be whole; a <c>number?[]</c> may hold nulls.)</summary>
    private static bool OfType(JsonNode? n, string type) => type switch
    {
        "string" => n is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "bool" => n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "int" => IsInt(n),
        "number" => IsNumber(n),
        "object" or "map" => n is JsonObject,
        "list" => n is JsonArray a && a.All(x => x is JsonObject),
        "int[]" => n is JsonArray a && a.All(IsInt),
        "number[]" => n is JsonArray a && a.All(IsNumber),
        "number?[]" => n is JsonArray a && a.All(x => x == null || IsNumber(x)),
        "string[]" => n is JsonArray a && a.All(x => x is JsonValue v && v.GetValueKind() == JsonValueKind.String),
        _ => false,
    };

    /// <summary>
    /// Walks a recording's file against the table: each key's path (an event's by its kind, <c>events[cast].t</c>; a list's items
    /// <c>party[].id</c>; a map's values <c>actions.*.name</c>), noting the paths seen and what's wrong.
    /// </summary>
    private static (HashSet<string> Seen, List<string> Wrong) Walk(JsonNode root, List<Field> fields)
    {
        var byPath = fields.ToDictionary(f => f.Path);
        var required = fields.Where(f => f.Required && Split(f.Path).Name != "*").ToLookup(f => Split(f.Path).Parent, f => Split(f.Path).Name);
        var seen = new HashSet<string>();
        var wrong = new List<string>();

        void Value(JsonNode? n, string path)
        {
            if (!byPath.TryGetValue(path, out var f))
            {
                wrong.Add($"{path}: not in the table");
                return;
            }
            seen.Add(path);
            if (!OfType(n, f.Type))
            {
                wrong.Add($"{path}: not a {f.Type} ({n?.ToJsonString()})");
                return;
            }
            if (f.Type == "map")
                foreach (var (_, v) in n!.AsObject()) Value(v, path + ".*");
            else if (f.Type == "object") Members(n!.AsObject(), path);
            else if (f.Type == "list")
                foreach (var item in n!.AsArray())
                {
                    if (path == "events") Value(item, $"events[{item!["k"]?.GetValue<string>()}]");
                    else Members(item!.AsObject(), path + "[]");
                }
        }

        void Members(JsonObject o, string path)
        {
            foreach (var name in required[path])
                if (!o.ContainsKey(name))
                    wrong.Add($"{(path.Length == 0 ? "" : path + ".")}{name}: missing");
            foreach (var (k, v) in o) Value(v, path.Length == 0 ? k : $"{path}.{k}");
        }

        Members(root.AsObject(), "");
        return (seen, wrong);
    }

    private static Recording Sample(out int phase) => RecordingTests.SampleBuilder(true, out phase);

    /// <summary>A DoT's status, as the game side finds them (by their English names), for the summary's shared ticks.</summary>
    private static bool IsDot(uint id) => RecordingTests.StatusData.TryGetValue(id, out var s) && CombatLists.DotNames.Contains(s.Name);

    /// <summary>The summary's numbers for the sample, as the contract keeps them.</summary>
    private static JsonObject Totals()
    {
        var r = Sample(out var phase);
        var summary = PullSummary.Build(r, phase, isDot: IsDot);
        var stats = summary["stats"]!.AsObject();
        var slots = new JsonArray();
        foreach (var s in stats["slots"]!.AsArray())
        {
            var o = new JsonObject();
            foreach (var key in new[] { "slot", "job", "dmg", "heal", "over", "taken", "crit", "dh", "active", "deaths" }) o[key] = s![key]!.DeepClone();
            slots.Add(o);
        }
        return new JsonObject
        {
            ["len"] = stats["len"]!.DeepClone(),
            ["lb"] = stats["lb"]!.DeepClone(),
            ["bossHp"] = summary["boss_hp"]?.DeepClone(),
            ["phases"] = summary["phases"]!.DeepClone(),
            ["slots"] = slots,
        };
    }

    [Fact]
    public void The_copy_is_the_sites()
    {
        var text = ContractText();
        Assert.True(text.All(c => c == '\n' || (c >= ' ' && c < 127)), "The contract is plain ASCII (its two copies hash alike).");
        Assert.True(Sha256(text) == ContractSha256,
            $"Contract/recording.contract.json changed (SHA-256 {Sha256(text)}): it's a copy of the site's (src/features/raid-codex/model/__fixtures__/recording.contract.json). Make the two the same and set the new SHA-256 here and in the site's recordingContract.spec.ts.");
    }

    [Fact]
    public void The_table_is_well_formed()
    {
        var fields = Fields(Contract());
        Assert.Equal(fields.Count, fields.Select(f => f.Path).Distinct().Count());
        var types = new[] { "string", "bool", "int", "number", "object", "map", "list", "int[]", "number[]", "number?[]", "string[]" };
        var kinds = fields.ToDictionary(x => x.Path, x => x.Type);
        foreach (var f in fields)
        {
            Assert.Contains(f.Type, types);
            if (!f.ByWorker) Assert.Matches(new Regex(@"^\d+\.\d+\.\d+$"), f.Since ?? "");
            // Every key's parent is in the table: an event's kind's the events, a list's items' the list, the rest an object or a map.
            var parent = Regex.IsMatch(f.Path, @"^events\[\w+\]$") ? "events" : Split(f.Path).Parent;
            if (parent.Length == 0) continue;
            var list = parent.EndsWith("[]", StringComparison.Ordinal);
            if (list) parent = parent[..^2];
            Assert.True(kinds.TryGetValue(parent, out var of) && (list || parent == "events" ? of == "list" : of is "object" or "map"),
                $"{f.Path}: its parent isn't in the table");
        }
    }

    [Fact]
    public void The_sample_has_exactly_the_tables_fields()
    {
        var fields = Fields(Contract());
        var (seen, wrong) = Walk(JsonNode.Parse(RecordingTests.Sample().ToJson())!, fields);
        Assert.Empty(wrong);
        // Every key the plugin writes is in the sample, but those the table says aren't; nothing the Worker adds is.
        Assert.Empty(fields.Where(f => !f.ByWorker && f.InSample && !seen.Contains(f.Path)).Select(f => $"{f.Path}: not in the sample"));
        Assert.Empty(fields.Where(f => !f.ByWorker && !f.InSample && seen.Contains(f.Path)).Select(f => $"{f.Path}: in the sample (drop its \"sample\": false)"));
        Assert.Empty(fields.Where(f => f.ByWorker && seen.Contains(f.Path)).Select(f => $"{f.Path}: the Worker's, but the plugin wrote it"));
    }

    [Fact]
    public void A_thinned_pull_and_a_field_zones_have_only_the_tables_fields()
    {
        // What the sample can't have: a combat block thinned to fit the site's limit (`thinned`), a field operation's zone (`duty.field`).
        var fields = Fields(Contract());
        var r = RecordingTests.Sample();
        var thinned = r.With(r.Frames, r.PartyPositions, r.Combat!.Without("hate", "tick"));
        var (seen, wrong) = Walk(JsonNode.Parse(thinned.ToJson())!, fields);
        Assert.Empty(wrong);
        Assert.Contains("combat.thinned", seen);
        var b = new RecordingBuilder(new DutyInfo("The Occult Crescent", 1252, 0, true), 1, DateTimeOffset.Now, true, "0", _ => null);
        b.Cast(1, b.Actor(900, "Mob", 1, 1), 5, 1, 0, 0, 0, 0, null, null);
        (seen, wrong) = Walk(JsonNode.Parse(b.Finish(20, Outcome.Ended).ToJson())!, fields);
        Assert.Empty(wrong);
        Assert.Contains("duty.field", seen);
    }

    [Fact]
    public void The_sites_fixture_is_this_sample_to_the_byte()
    {
        var json = RecordingTests.Sample().ToJson();
        var sample = Contract()["sample"]!.AsObject();
        Assert.True(Sha256(json) == sample["sha256"]!.GetValue<string>() && Encoding.UTF8.GetByteCount(json) == sample["bytes"]!.GetValue<int>(),
            $"The sample's file changed (SHA-256 {Sha256(json)}, {Encoding.UTF8.GetByteCount(json)} bytes): write the site's fixture and the contract again (RP_FIXTURE_OUT, RP_CONTRACT_OUT).");
    }

    [Fact]
    public void The_summarys_totals_are_the_contracts()
    {
        var expected = Contract()["totals"]!.ToJsonString();
        var actual = Totals().ToJsonString();
        Assert.True(expected == actual, $"The summary's totals for the sample changed: {actual} (the contract has {expected}). The site's pullStats must give the same: write the contract again (RP_CONTRACT_OUT) and run the site's recordingContract.spec.ts.");
    }

    [Fact]
    public void Writes_the_contract_when_asked()
    {
        var path = Environment.GetEnvironmentVariable("RP_CONTRACT_OUT");
        if (string.IsNullOrWhiteSpace(path)) return;
        var contract = Contract();
        var json = RecordingTests.Sample().ToJson();
        contract["sample"] = new JsonObject { ["sha256"] = Sha256(json), ["bytes"] = Encoding.UTF8.GetByteCount(json) };
        contract["totals"] = Totals();
        File.WriteAllText(path, Format(contract));
    }

    /// <summary>
    /// The contract as the site's Prettier writes it (so both copies are the same text): two spaces a level; each field on one line
    /// (<c>{ "path": …, "type": … }</c>) where it fits in 100 columns; every other object a key a line; a list of numbers on one line.
    /// </summary>
    internal static string Format(JsonObject contract)
    {
        var sb = new StringBuilder();
        static string Scalar(JsonNode? n) => n switch
        {
            null => "null",
            JsonValue v when v.GetValueKind() == JsonValueKind.String => "\"" + v.GetValue<string>().Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
            _ => n.ToJsonString(),
        };
        string Inline(JsonObject o) => "{ " + string.Join(", ", o.Select(kv => $"\"{kv.Key}\": {Scalar(kv.Value)}")) + " }";
        void Node(JsonNode? n, int depth, bool oneLineObjects)
        {
            var pad = new string(' ', 2 * (depth + 1));
            var end = new string(' ', 2 * depth);
            switch (n)
            {
                case JsonObject o when o.Count == 0:
                    sb.Append("{}");
                    break;
                case JsonObject o:
                    sb.Append("{\n");
                    var i = 0;
                    foreach (var (k, v) in o)
                    {
                        sb.Append(pad).Append('"').Append(k).Append("\": ");
                        Node(v, depth + 1, k == "fields");
                        sb.Append(++i < o.Count ? ",\n" : "\n");
                    }
                    sb.Append(end).Append('}');
                    break;
                case JsonArray a when a.All(x => x is not JsonObject && x is not JsonArray):
                    sb.Append('[').Append(string.Join(", ", a.Select(Scalar))).Append(']');
                    break;
                case JsonArray a:
                    sb.Append("[\n");
                    for (var j = 0; j < a.Count; j++)
                    {
                        sb.Append(pad);
                        if (oneLineObjects && a[j] is JsonObject row && pad.Length + Inline(row).Length + 1 <= 100) sb.Append(Inline(row));
                        else Node(a[j], depth + 1, false);
                        sb.Append(j + 1 < a.Count ? ",\n" : "\n");
                    }
                    sb.Append(end).Append(']');
                    break;
                default:
                    sb.Append(Scalar(n));
                    break;
            }
        }
        Node(contract, 0, false);
        return sb.Append('\n').ToString();
    }
}
