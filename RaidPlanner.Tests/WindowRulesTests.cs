using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace RaidPlanner.Tests;

/// <summary>
/// The windows' rules, kept by a test (0.11.8; the windows can't be made in a test, so it reads their code, its comments
/// and strings left out):
/// - the plugin reads no keys (CLAUDE.md: no hotkeys, no Escape-to-close of its own, no key checks);
/// - Escape closes no window (0.11.7: Dalamud closes a focused window on Escape unless it sets RespectCloseHotkey to false);
/// - nothing drawn while you fight uses LINQ or copies a list each frame (the meter, the overlays, the plan, the party's
///   cooldowns, the kit they draw with, and the main window's recording card): work done every frame in the game's
///   process is plain loops, or is made once and kept. A method that runs only on a change or from a menu is allowed by
///   name, with why.
/// </summary>
public class WindowRulesTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RaidPlanner.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("No RaidPlanner.sln above the tests"), "RaidPlanner");
    }

    /// <summary>The plugin's code files (not what a build leaves), by their path under RaidPlanner/ ("UI/MeterWindow.cs").</summary>
    private static IEnumerable<(string Path, string Code)> Sources()
    {
        var root = Root();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.StartsWith("obj/", StringComparison.Ordinal) || rel.StartsWith("bin/", StringComparison.Ordinal)) continue;
            yield return (rel, Code(File.ReadAllText(file)));
        }
    }

    // ---------------------------------------------------------------------------------------------
    // No key reads.

    /// <summary>What reading a key takes: ImGui's key calls and enum, Dalamud's key state, a shortcut, the IO's key fields.</summary>
    private static readonly Regex KeyRead = new(
        @"\b(IsKeyPressed|IsKeyDown|IsKeyReleased|IsKeyChordPressed|GetKeyPressedAmount|GetKeyIndex|GetKeyName|Shortcut|SetNextItemShortcut|SetItemKeyOwner|ImGuiKey|ImGuiKeyChord|ImGuiMod|IKeyState|KeyState|VirtualKey|KeysDown|KeysData|KeyCtrl|KeyShift|KeyAlt|KeySuper|KeyMods|AddKeyEvent)\b|ClientState\.Keys\b");

    [Fact]
    public void Nothing_reads_a_key()
    {
        var found = new List<string>();
        foreach (var (path, code) in Sources())
            foreach (Match m in KeyRead.Matches(code))
                found.Add($"{path}:{LineOf(code, m.Index)}: {m.Value}");
        Assert.Empty(found);
    }

    [Fact]
    public void The_key_check_finds_a_key_read() =>
        Assert.Matches(KeyRead, Code("if (ImGui.IsKeyPressed(ImGuiKey.Escape)) Close(); // Escape"));

    // ---------------------------------------------------------------------------------------------
    // Escape closes no window.

    [Fact]
    public void Every_window_turns_off_the_close_hotkey()
    {
        var missing = new List<string>();
        var windows = 0;
        foreach (var (path, code) in Sources())
        {
            // Each class declared ": Window" (Dalamud's) sets it once in its constructor, so a file has as many as it has windows.
            var declared = Regex.Matches(code, @"\bclass\s+(\w+)[^{;]*?:\s*Window\b");
            if (declared.Count == 0) continue;
            windows += declared.Count;
            var off = Regex.Matches(code, @"\bRespectCloseHotkey\s*=\s*false\s*;").Count;
            if (off < declared.Count) missing.Add($"{path}: {declared.Count} windows, {off} with RespectCloseHotkey = false");
        }
        Assert.True(windows >= 8, $"found only {windows} windows");
        Assert.Empty(missing);
    }

    // ---------------------------------------------------------------------------------------------
    // No LINQ while you fight.

    /// <summary>
    /// What's drawn while you fight: every window and part in UI/ and the kit (UI/Kit/), less the windows not used in a
    /// fight (the main window's own file and screens, Arrange and the profile notice); and of the main window, Home's
    /// recording card and what it calls.
    /// </summary>
    private static readonly string[] NotInAFight = { "UI/MainWindow.cs", "UI/ArrangeWindow.cs", "UI/ArrangeMode.cs", "UI/ProfileNotice.cs" };

    private static readonly Dictionary<string, string[]> FightMembers = new()
    {
        ["UI/Views/Home.cs"] = new[] { "DrawHome", "DrawLive", "DrawLatestQuiet", "LongestHere", "PullNoAt", "KeptPulls" },
    };

    /// <summary>Methods allowed LINQ in what's drawn while you fight, each with why: none of them runs every frame.</summary>
    private static readonly Dictionary<(string Path, string Member), string> Allowed = new()
    {
        [("UI/MeterWindow.Plate.cs", "WantFonts")] = "only when the theme picked changes (it returns at once otherwise)",
        [("UI/MeterDetailWindow.cs", "ColumnWidths")] = "once a table, theme, scale or font build (kept in columnWidths)",
        [("UI/MeterDetailWindow.cs", "GuardOf")] = "once a protection, row or Jobs only (kept in guardView)",
        [("UI/MeterDetailWindow.cs", "DrawPicker")] = "the pull menu, open only when you open it",
        [("UI/PlanBoard.cs", "Prepare")] = "once a step (PlanWindow.Refresh keeps its view)",
        [("UI/PlanWindow.cs", "CooldownsTip")] = "once a step, on pointing at it (kept in the step's view)",
        [("UI/PlanWindow.cs", "DrawPlansMenu")] = "the plans menu, open only when you open it",
        [("UI/Kit/Fonts.cs", "Theme")] = "only when a theme's faces are asked for (a theme picked)",
        [("UI/Kit/Fonts.cs", "Handle")] = "only the first time a face not loaded is asked for (kept in nearest)",
        [("UI/Kit/Fonts.cs", "Read")] = "once a font file (kept in Files)",
    };

    /// <summary>LINQ's methods (and List's ToArray, a copy too); Contains and Reverse are left out, being List's and string's own as well.</summary>
    private static readonly Regex LinqCall = new(
        @"(?<recv>\w+)?\s*\.\s*(?<name>Select|SelectMany|Where|OrderBy|OrderByDescending|ThenBy|ThenByDescending|Order|OrderDescending|GroupBy|GroupJoin|ToList|ToArray|ToHashSet|ToDictionary|ToLookup|Any|All|First|FirstOrDefault|Last|LastOrDefault|Single|SingleOrDefault|Count|LongCount|Sum|Max|Min|MaxBy|MinBy|Average|Aggregate|Take|TakeLast|TakeWhile|Skip|SkipLast|SkipWhile|Distinct|DistinctBy|Concat|Zip|DefaultIfEmpty|Cast|OfType|Except|Intersect|Union|SequenceEqual|ElementAt|ElementAtOrDefault|Append|Prepend|Chunk|AsEnumerable)\s*(<[^<>()]*>)?\s*\(|\bEnumerable\s*\.\s*\w+|\bfrom\s+\w+\s+in\b");

    /// <summary>Classes with methods of LINQ's names that aren't LINQ (Math.Max, Words.Count, MeterView.Where, Kit.Cast, string.Concat).</summary>
    private static readonly HashSet<string> NotLinq = new(StringComparer.Ordinal)
    {
        "Math", "MathF", "Vector2", "Vector3", "Vector4", "Kit", "Words", "MeterText", "MeterView", "PlateRows", "string", "String", "Array",
    };

    /// <summary>Where a file uses LINQ (or copies a list), by the member it's in. Without System.Linq, a call by those names isn't LINQ.</summary>
    private static IEnumerable<(int Line, string Member, string Call)> LinqIn(string code)
    {
        if (!code.Contains("System.Linq", StringComparison.Ordinal))
        {
            // Without LINQ's namespace only List's own ToArray is left to look for.
            foreach (Match m in Regex.Matches(code, @"\.\s*ToArray\s*\("))
                yield return (LineOf(code, m.Index), MemberAt(code, m.Index), "ToArray");
            yield break;
        }
        foreach (Match m in LinqCall.Matches(code))
        {
            if (m.Groups["recv"].Success && NotLinq.Contains(m.Groups["recv"].Value)) continue;
            yield return (LineOf(code, m.Index), MemberAt(code, m.Index), m.Groups["name"].Success ? m.Groups["name"].Value : m.Value.Trim());
        }
    }

    [Fact]
    public void Nothing_drawn_in_a_fight_uses_LINQ_each_frame()
    {
        var found = new List<string>();
        var used = new HashSet<(string, string)>();
        var files = 0;
        foreach (var (path, code) in Sources())
        {
            var whole = (path.StartsWith("UI/", StringComparison.Ordinal) && path.Count(c => c == '/') == 1 || path.StartsWith("UI/Kit/", StringComparison.Ordinal))
                && !NotInAFight.Contains(path);
            FightMembers.TryGetValue(path, out var members);
            if (!whole && members == null) continue;
            files++;
            foreach (var (line, member, call) in LinqIn(code))
            {
                if (!whole && !members!.Contains(member)) continue;
                if (Allowed.ContainsKey((path, member)))
                {
                    used.Add((path, member));
                    continue;
                }
                found.Add($"{path}:{line} in {member}: {call}");
            }
        }
        Assert.True(files >= 20, $"read only {files} files");
        Assert.Empty(found);
        // An allowance nothing needs any more goes.
        Assert.Empty(Allowed.Keys.Where(k => !used.Contains(k)).Select(k => $"{k.Path} {k.Member}: allowed, but uses no LINQ"));
    }

    [Fact]
    public void Every_fight_member_named_is_there()
    {
        foreach (var (path, members) in FightMembers)
        {
            var code = Code(File.ReadAllText(Path.Combine(Root(), path)));
            foreach (var member in members)
                Assert.Matches(new Regex($@"^    [^\n]*\b{member}\s*\(", RegexOptions.Multiline), code);
        }
    }

    [Fact]
    public void The_LINQ_check_finds_LINQ_and_its_member()
    {
        var code = Code("""
            using System.Linq;

            public sealed class Sample
            {
                private (int A, string B) Pair(int[] xs) => (xs.Length, "x.Count()");

                private void DrawRows(List<int> rows)
                {
                    var n = Math.Max(1, rows.Count);
                    // rows.Where(r => r > 0) in a comment isn't code.
                    var shown = rows.Where(r => r > n).ToList();
                    var label = $"{rows.Count} {(n > 1 ? "rows" : "row")} {rows.Sum()}";
                }
            }
            """);
        var found = LinqIn(code).ToList();
        Assert.Equal(new[] { ("DrawRows", "Where"), ("DrawRows", "ToList"), ("DrawRows", "Sum") }, found.Select(f => (f.Member, f.Call)).ToArray());
        Assert.Equal(11, found[0].Line);
    }

    // ---------------------------------------------------------------------------------------------
    // Reading the code.

    private static int LineOf(string code, int index)
    {
        var line = 1;
        for (var i = 0; i < index; i++)
            if (code[i] == '\n') line++;
        return line;
    }

    /// <summary>
    /// The member <paramref name="index"/> is in (its name): the nearest declaration above indented four spaces (the file's
    /// namespace being file-scoped), or eight (a nested class's).
    /// </summary>
    private static string MemberAt(string code, int index)
    {
        // From the line it's on (an expression-bodied member is one line), up.
        var start = code.IndexOf('\n', index);
        if (start < 0) start = code.Length;
        while (start > 0)
        {
            var from = code.LastIndexOf('\n', start - 1) + 1;
            var line = code[from..start];
            if (Regex.Match(line, @"^    (?:    )?(?:(?:public|private|internal|protected|static|sealed|override|abstract|virtual|async|unsafe|readonly|partial|extern)\s+)+(?<rest>.*)$") is { Success: true } d)
            {
                var rest = d.Groups["rest"].Value;
                if (Regex.Match(rest, @"\b(?:class|struct|record|interface|enum)\s+(?<name>\w+)") is { Success: true } t) return t.Groups["name"].Value;
                // A field: the word before its "=" (before any parenthesis).
                var paren = rest.IndexOf('(');
                if (Regex.Match(rest, @"(?<![<>=!])=(?![>=])") is { Success: true } eq && (paren < 0 || eq.Index < paren)
                    && Regex.Match(rest[..eq.Index], @"(?<name>\w+)\s*$") is { Success: true } f)
                    return f.Groups["name"].Value;
                // The member's name: the first word that opens its parameters (a tuple's own parenthesis has none before it).
                if (Regex.Match(rest, @"(?<name>\w+)\s*(?:<[^()]*?>)?\s*\(") is { Success: true } n) return n.Groups["name"].Value;
                if (Regex.Match(rest, @"(?<name>\w+)\s*(?:=>|\{|=|;|$)") is { Success: true } p) return p.Groups["name"].Value;
            }
            start = from - 1;
        }
        return "(none)";
    }

    /// <summary>
    /// The code without its comments and the text of its strings and characters (each left as spaces, so lines and places
    /// hold); an interpolated string's holes stay, being code.
    /// </summary>
    internal static string Code(string source)
    {
        var o = new StringBuilder(source.Length);
        // The interpolated strings whose hole the code is in: verbatim or not, and the braces opened in the hole.
        var holes = new List<(bool Verbatim, int Depth)>();
        var inString = false;
        var verbatim = false;
        var interpolated = false;
        var i = 0;
        char At(int k) => k < source.Length ? source[k] : '\0';
        void Blank(int n)
        {
            for (var k = 0; k < n && i < source.Length; k++, i++) o.Append(source[i] == '\n' ? '\n' : ' ');
        }

        while (i < source.Length)
        {
            var c = source[i];
            if (inString)
            {
                if (verbatim && c == '"' && At(i + 1) == '"') Blank(2);
                else if (!verbatim && c == '\\') Blank(2);
                else if (c == '"')
                {
                    o.Append('"');
                    i++;
                    inString = false;
                }
                else if (interpolated && (c == '{' || c == '}') && At(i + 1) == c) Blank(2);
                else if (interpolated && c == '{')
                {
                    o.Append('{');
                    i++;
                    holes.Add((verbatim, 0));
                    inString = false;
                }
                else Blank(1);
                continue;
            }
            if (holes.Count > 0 && (c == '{' || c == '}'))
            {
                var (v, depth) = holes[^1];
                if (c == '{') holes[^1] = (v, depth + 1);
                else if (depth > 0) holes[^1] = (v, depth - 1);
                else
                {
                    // The hole ends: back in its string.
                    holes.RemoveAt(holes.Count - 1);
                    inString = true;
                    verbatim = v;
                    interpolated = true;
                }
                o.Append(c);
                i++;
                continue;
            }
            if (c == '/' && At(i + 1) == '/')
            {
                while (i < source.Length && source[i] != '\n') Blank(1);
                continue;
            }
            if (c == '/' && At(i + 1) == '*')
            {
                Blank(2);
                while (i < source.Length && !(source[i] == '*' && At(i + 1) == '/')) Blank(1);
                Blank(2);
                continue;
            }
            if (c == '\'')
            {
                Blank(1);
                while (i < source.Length && source[i] != '\'')
                    if (source[i] == '\\') Blank(2);
                    else Blank(1);
                Blank(1);
                continue;
            }
            if (c == '"' && At(i + 1) == '"' && At(i + 2) == '"')
            {
                // A raw string ("""): its text to the closing quotes (the plugin's code has none with holes).
                Blank(3);
                while (i < source.Length && !(source[i] == '"' && At(i + 1) == '"' && At(i + 2) == '"')) Blank(1);
                Blank(3);
                continue;
            }
            var prefix = c is '$' or '@' ? (At(i + 1) is '$' or '@' ? 2 : 1) : 0;
            if (At(i + prefix) == '"' && (prefix == 0 || c is '$' or '@'))
            {
                var p = source.Substring(i, prefix);
                o.Append(p).Append('"');
                i += prefix + 1;
                inString = true;
                verbatim = p.Contains('@');
                interpolated = p.Contains('$');
                continue;
            }
            o.Append(c);
            i++;
        }
        return o.ToString();
    }
}
