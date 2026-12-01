using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RaidPlanner.Core;

/// <summary>
/// PvP is never recorded, uploaded or sent (0.11.3), whatever the settings: Crystalline Conflict, Frontline, Rival Wings,
/// the Wolves' Den. In the game it's told from Dalamud's <c>IClientState.IsPvP</c>, the TerritoryType sheet's
/// <c>IsPvpZone</c> and the duty's ContentType (6, PvP; <see cref="Here"/>, <c>GameData.IsPvp</c>); a pull already kept
/// from PvP by an older version is told from its file's duty (<see cref="InRecording"/>: its territory and duty ids against
/// the lists below and those the game's sheets name, <see cref="Learn"/>, else its English name) and never goes. The site's
/// rule is the same (kokos-tools' <c>src/features/raid-codex/model/pvp.ts</c>: the logs' Worker refuses an upload of one
/// with the hint <c>pvp</c>, and the site shows none): change both together. Game-free, so it's tested.
/// </summary>
public static class Pvp
{
    /// <summary>The ContentType sheet's row for PvP duties.</summary>
    public const uint ContentType = 6;

    /// <summary>What the window says of a pull in PvP (Home's Not kept).</summary>
    public const string NotRecorded = "PvP is never recorded.";

    /// <summary>Why a kept pull from PvP isn't uploaded or sent (its mark, the Send's answer).</summary>
    public const string NotUploaded = "PvP isn't uploaded: the site doesn't take PvP matches.";

    /// <summary>
    /// The PvP territories (TerritoryType <c>IsPvpZone</c>, read from the game's sheets on 1 December 2026): the Feasting
    /// Grounds, the Wolves' Den Pier, Frontline's, Rival Wings', Crystalline Conflict's and its custom matches'.
    /// </summary>
    public static readonly IReadOnlySet<uint> Territories = new HashSet<uint>
    {
        149, 250, 376, 431, 554, 729, 791, 888, 1032, 1033, 1034, 1058, 1059, 1060, 1116, 1117, 1138, 1139, 1273, 1293, 1294,
        1313, 1357, 1358,
    };

    /// <summary>The PvP duties (ContentFinderCondition rows of ContentType 6, read on 1 December 2026).</summary>
    public static readonly IReadOnlySet<uint> Duties = new HashSet<uint>
    {
        127, 130, 180, 277, 599, 701, 835, 836, 837, 838, 839, 840, 841, 842, 843, 847, 848, 849, 850, 851, 852, 853, 854, 855,
        856, 857, 858, 859, 860, 861, 862, 863, 864, 887, 888, 889, 890, 891, 892, 893, 894, 895, 912, 913, 914, 915, 916, 917,
        918, 919, 920, 921, 922, 923, 967, 968, 969, 970, 971, 972, 973, 974, 975, 976, 977, 978, 1046, 1047, 1048, 1049, 1050,
        1051, 1052, 1053, 1054, 1055, 1056, 1057, 1080, 1102, 1103, 1104, 1105, 1106, 1107, 1108, 1109, 1110, 1111, 1112, 1113,
    };

    /// <summary>Their English names, "the" left off (the duties' and the territories' place names): for a file that says no id.</summary>
    private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "archeia harmonias", "astragalos", "bayside battleground", "borderland ruins (secure)", "carteneau flats: borderland ruins",
        "clockwork castletown", "cloud nine", "feasting grounds", "fields of glory", "fields of glory (shatter)", "hidden gorge",
        "onsal hakair", "onsal hakair (danshig naadam)", "palaistra", "red sands", "seal rock", "seal rock (seize)", "volcanic heart",
        "wolves' den pier", "worqor chirteh", "worqor chirteh (triumph)",
    };

    private sealed record Known(HashSet<uint> Territories, HashSet<uint> Duties);

    /// <summary>What the game's own sheets name PvP (<see cref="Learn"/>): a new map is caught though the lists above don't have it.</summary>
    private static volatile Known learned = new(new HashSet<uint>(), new HashSet<uint>());

    /// <summary>The PvP territories and duties the game's sheets name (read once as the plugin loads); any thread may ask after.</summary>
    public static void Learn(IEnumerable<uint> territories, IEnumerable<uint> duties) =>
        learned = new Known(new HashSet<uint>(territories), new HashSet<uint>(duties));

    /// <summary>
    /// Is the game in PvP now: Dalamud says so (<paramref name="clientPvp"/>, <c>IClientState.IsPvP</c>: the Wolves' Den
    /// too), the zone is a PvP one (<paramref name="zonePvp"/>, its <c>IsPvpZone</c>), or its duty's ContentType is PvP's.
    /// </summary>
    public static bool Here(bool clientPvp, bool zonePvp, uint contentType) => clientPvp || zonePvp || contentType == ContentType;

    /// <summary>
    /// Is a duty PvP: its territory or its duty (ContentFinderCondition) id is a PvP one's (the lists, or the game's), else
    /// (only as well) its name is a PvP one's in English.
    /// </summary>
    public static bool IsDuty(uint territory, uint content, string? name = null)
    {
        var known = learned;
        if (territory != 0 && (Territories.Contains(territory) || known.Territories.Contains(territory))) return true;
        if (content != 0 && (Duties.Contains(content) || known.Duties.Contains(content))) return true;
        return IsName(name);
    }

    /// <summary>Is a duty's name (as the plugin writes it: "The Palaistra") a PvP one's, in English?</summary>
    public static bool IsName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = Regex.Replace(name.Replace('’', '\'').Replace('‘', '\''), @"\s+", " ").Trim().ToLowerInvariant();
        // Crystalline Conflict's custom matches: "Crystalline Conflict (Custom Match - The Palaistra)".
        if (n.StartsWith("crystalline conflict", StringComparison.Ordinal)) return true;
        if (n.StartsWith("the ", StringComparison.Ordinal)) n = n[4..];
        return Names.Contains(n);
    }

    /// <summary>
    /// Is a kept pull's file (the recording's JSON) of a PvP duty: its <c>duty</c>'s territory, duty id and name, read without
    /// reading the rest into memory. False for one that can't be read (the upload says what's wrong with it).
    /// </summary>
    public static bool InRecording(string recordingJson)
    {
        if (string.IsNullOrEmpty(recordingJson)) return false;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(recordingJson), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var duty = reader.ValueTextEquals("duty"u8);
                if (!reader.Read()) return false;
                if (!duty || reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }
                uint territory = 0, content = 0;
                string? name = null;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var key = reader.GetString();
                    if (!reader.Read()) return false;
                    switch (key)
                    {
                        case "territory" when reader.TokenType == JsonTokenType.Number && reader.TryGetUInt32(out var t):
                            territory = t;
                            break;
                        case "content" when reader.TokenType == JsonTokenType.Number && reader.TryGetUInt32(out var c):
                            content = c;
                            break;
                        case "name" when reader.TokenType == JsonTokenType.String:
                            name = reader.GetString();
                            break;
                        default:
                            reader.Skip();
                            break;
                    }
                }
                return IsDuty(territory, content, name);
            }
        }
        catch (JsonException)
        {
            // Not JSON: not ours to say.
        }
        return false;
    }
}
