using System.Text.Json.Nodes;
using RaidPlanner.Core;
using RaidPlanner.Core.Meter;
using Xunit;

namespace RaidPlanner.Tests;

/// <summary>
/// 0.11.6: the meter, the summary (<see cref="PullStats.Totals(Recording, Func{uint, bool}?)"/>) and the site count healing by one
/// rule. Healing is what landed on the party: a heal or a HoT's tick on another alliance's player or an NPC ally isn't counted
/// (the meter counted both, the summary the heal, the site neither on an NPC). Overheal is measured against the max HP the one
/// healed had then: a Warrior under Thrill of Battle (100,000 → 120,000) at 105,000 healed for 20,000 took 15,000 of it (the
/// meter said so; the summary and the site, measuring against the party list's 100,000, called all of it overheal). A weaponskill's
/// lifesteal is healing but not a heal cast. The site's <c>pullStats.spec.ts</c> ("healing parity") checks the same case.
/// </summary>
public class HealingParityTests
{
    private const uint War = 1, Whm = 2, Blm = 3, Boss = 900, NpcAlly = 950, OtherAlliance = 77;
    private const uint CureII = 135, StormsPath = 42, Fire = 141, Regen = 158;

    private static RawEffect Dmg(long amount) =>
        CombatParserTests.E(3, value: (ushort)(amount & 0xFFFF), p3: (byte)(amount >> 16), p4: (byte)(amount > 0xFFFF ? 0x40 : 0));

    private static RawEffect HealOf(long amount) => CombatParserTests.E(4, value: (ushort)amount);

    /// <summary>A heal to the caster (the "to the source" bit): lifesteal.</summary>
    private static RawEffect Lifesteal(long amount) => CombatParserTests.E(4, p4: 0x80, value: (ushort)amount);

    private static PartyState[] Party(long warMax) => new[]
    {
        new PartyState(War, "War", "WAR", 1, 100_000, warMax, true, false),
        new PartyState(Whm, "Whm", "WHM", 4, 100_000, 100_000, true, true),
        new PartyState(Blm, "Blm", "BLM", 3, 100_000, 100_000, true, false),
    };

    [Fact]
    public void The_meter_counts_healing_on_the_party_against_its_max_hp_then_and_lifesteal_isnt_a_heal_cast()
    {
        var kinds = CombatKinds.FromNames(_ => null, _ => null, a => a is CureII or StormsPath or Fire);
        var s = new MeterSession(a => $"A{a}", st => $"S{st}", kinds: kinds) { EndAfter = 4 };
        var p = CombatParserTests.Parser(out _);
        p.Add(s);
        s.Place(1, 77, "Test Arena");
        s.Frame(0, Party(100_000), true);
        p.Action(CombatParserTests.Batch(9, Blm, Fire, 0, (Boss, new[] { Dmg(5_000) }, -1, -1, true)));
        // Thrill of Battle: the Warrior's max HP is 120,000. Cure II for 20,000 at 105,000: 15,000 landed, 5,000 over.
        s.Frame(9.5, Party(120_000), true);
        p.Action(CombatParserTests.Batch(10, Whm, CureII, 0, (War, new[] { HealOf(20_000) }, 105_000, 120_000, false)));
        // On an NPC ally and on another alliance's player: not the party's healing; nor a Regen's tick on that player.
        p.Action(CombatParserTests.Batch(11, Whm, CureII, 0, (NpcAlly, new[] { HealOf(10_000) }, 50_000, 100_000, false)));
        p.Action(CombatParserTests.Batch(12, Whm, CureII, 0, (OtherAlliance, new[] { HealOf(8_000) }, 50_000, 100_000, false)));
        p.Tick(13, OtherAlliance, Regen, true, 2_000, Whm, 0, 50_000, 100_000);
        // Storm's Path: damage, and 3,000 back to the Warrior (at 115,000 of 120,000): healing and self-healing, not a heal cast.
        var storm = CombatParserTests.Batch(14, War, StormsPath, 0, (Boss, new[] { Dmg(10_000), Lifesteal(3_000) }, -1, -1, true));
        storm.CasterHp = 115_000;
        storm.CasterMaxHp = 120_000;
        p.Action(storm);
        s.Frame(15, Party(120_000), true);

        var e = s.Current!;
        var whm = e.Rows.Single(r => r.Job == "WHM");
        Assert.Equal(15_000, whm.Healing);
        Assert.Equal(5_000, whm.Overheal);
        var war = e.Rows.Single(r => r.Job == "WAR");
        Assert.Equal(3_000, war.Healing);
        var prot = s.Protection(e.Id, war.PartyId)!;
        Assert.Equal(3_000, prot.SelfHealing);
        Assert.Equal(0, prot.GcdHeals);
        Assert.Equal(0, prot.OgcdHeals);
        // The healer's own Cure II is still a cast (one: the ones on others weren't the party's).
        Assert.Equal(1, s.Protection(e.Id, whm.PartyId)!.GcdHeals);
    }

    /// <summary>The same case as the recording keeps it (party ids: WAR 1, WHM 2, BLM 3; the boss 101, the NPC ally an actor, 102).</summary>
    internal static Recording Pull()
    {
        var b = new RecordingBuilder(new DutyInfo("X", 1, 1), 1, DateTimeOffset.Now, true, "0", _ => new ActionInfo("Hit", 1, 3, 0, "", 0));
        b.SetParty(new[] { new Partier(1, "WAR", 1, 100_000), new Partier(2, "WHM", 4, 100_000), new Partier(3, "BLM", 3, 100_000) });
        b.Actor(900, "Boss", 5, 1);
        b.CombatFx(9, Fire, 3, 101, 5_000, (int)FxKind.Damage, -1);
        // The max HP read beside the heal: 120,000, not the party list's 100,000, so it's kept.
        b.CombatFx(10, CureII, 2, 1, 20_000, (int)FxKind.Heal, 105_000, 0, 120_000);
        // A file from an older plugin: heals on an NPC ally (an actor) and on someone not in the recording (0).
        b.CombatFx(11, CureII, 2, 102, 10_000, (int)FxKind.Heal, 50_000);
        b.CombatFx(12, CureII, 2, 0, 8_000, (int)FxKind.Heal, 50_000);
        b.CombatFx(14, StormsPath, 1, 101, 10_000, (int)FxKind.Damage, -1);
        b.CombatFx(14, StormsPath, 1, 1, 3_000, (int)FxKind.Heal | (int)FxFlags.Self, 115_000, 0, 120_000);
        // The same max HP as the party list's isn't kept.
        b.CombatFx(16, CureII, 2, 3, 4_000, (int)FxKind.Heal, 99_000, 0, 100_000);
        return b.Finish(20, Outcome.Ended);
    }

    [Fact]
    public void The_summary_counts_healing_on_the_party_against_the_max_hp_the_recording_kept()
    {
        var r = Pull();
        Assert.Equal(new long[] { -1, 120_000, -1, -1, -1, 120_000, -1 }, r.Combat!.Fx.OrderBy(f => f.T).Select(f => f.MaxHp));
        var whm = PullStats.Totals(r).Of(2);
        // 15,000 on the Warrior, and 1,000 of the 4,000 on the BLM (3,000 over); the NPC's and the outsider's not at all.
        Assert.Equal(16_000, whm.Healing);
        Assert.Equal(8_000, whm.Overheal);
        Assert.Equal(3_000, PullStats.Totals(r).Of(1).Healing);
        // Through the file and back: the column `m`, only where kept.
        var json = r.ToJson();
        var node = JsonNode.Parse(json)!.AsObject();
        Assert.IsType<JsonArray>(node["combat"]!["fx"]!["m"]);
        var back = Recording.Parse(json);
        Assert.Equal(r.Combat.Fx.OrderBy(f => f.T).Select(f => f.MaxHp), back.Combat!.Fx.Select(f => f.MaxHp));
        Assert.Equal(16_000, PullStats.Totals(back).Of(2).Healing);
        // A file without it (an older plugin's, or a pull where no one's max HP moved) measures against the party list's.
        node["combat"]!["fx"]!.AsObject().Remove("m");
        Assert.All(Recording.Parse(node.ToJsonString()).Combat!.Fx, f => Assert.Equal(-1, f.MaxHp));
        // (The Warrior at 105,000 and 115,000 of a 100,000 max: the 20,000 and the lifesteal all overheal; the BLM's 1,000 as before.)
        Assert.Equal(1_000, PullStats.Totals(Recording.Parse(node.ToJsonString())).Of(2).Healing);
        Assert.Equal(0, PullStats.Totals(Recording.Parse(node.ToJsonString())).Of(1).Healing);
    }
}
