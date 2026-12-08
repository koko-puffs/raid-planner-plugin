using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using RaidPlanner.Core.Meter;

namespace RaidPlanner.Core;

/// <summary>
/// What the progress summary adds in round three (the site's contract §3), worked out from a kept
/// recording: the main boss's HP left at the end (<see cref="BossHp"/>), when the phases began
/// (<see cref="PhaseStarts"/>), and each spot's numbers with the enemies' hits and the failure
/// debuffs (<see cref="Stats"/>). The numbers are the meter's sums (<see cref="Tally"/>) over the
/// recording's combat block, so the summary and the meter agree.
/// </summary>
public static class PullStats
{
    /// <summary>
    /// The most bytes the summary's <c>stats</c> may take, as the server measures it (<see cref="Size"/>: Postgres's jsonb text,
    /// a space after each <c>:</c> and <c>,</c>), so its 8,192-byte check can't be passed: 7 KB, a kilobyte to spare.
    /// </summary>
    public const int MaxBytes = 7 * 1024;

    public const int MaxHits = 400;
    public const int MaxDebuffs = 200;

    /// <summary>The most spots in <c>slots</c> (a slot mask is a whole number).</summary>
    public const int MaxSlots = 30;

    /// <summary>A wiped pull's deaths within this of its last are the wipe, not anyone's (the site's rule).</summary>
    public const double WipeWindow = 6.0;

    /// <summary>
    /// When each phase began, in seconds (the first at 0): every enemy that had been targetable gone
    /// for 8 seconds or more, then one targetable (the site's <c>phaseStarts</c>, 50 at most after the first).
    /// Since 0.9.0, as the site's: an enemy not in the party's fight that mostly stood far from it (<see cref="Strays"/>:
    /// a mob someone else fought in a field zone, a far trash pack) going and coming isn't a phase.
    /// </summary>
    public static List<double> PhaseStarts(Recording r)
    {
        var up = new HashSet<int>();
        var seen = new HashSet<int>();
        var strays = Strays(r);
        var targets = r.Events.OfType<TargetEvent>().Where(e => !strays.Contains(e.Actor)).OrderBy(e => e.T).ToList();
        // An enemy's first event says what it was before: going untargetable means it was targetable.
        foreach (var e in targets)
            if (seen.Add(e.Actor) && !e.On)
                up.Add(e.Actor);
        var starts = new List<double> { 0 };
        var downAt = -1.0;
        foreach (var e in targets)
        {
            if (e.On)
            {
                if (up.Count == 0 && downAt >= 0 && e.T - downAt >= RecordingBuilder.PhaseGap && starts.Count < PhaseClock.MostPhases) starts.Add(e.T);
                up.Add(e.Actor);
                downAt = -1;
            }
            else
            {
                up.Remove(e.Actor);
                if (up.Count == 0 && downAt < 0) downAt = e.T;
            }
        }
        return starts;
    }

    /// <summary>A boss further than this from the nearest of the party (yalms, most of the pull) isn't in their fight (the site's <c>BOSS_NEAR</c>).</summary>
    public const double BossNear = 40;

    /// <summary>Further than this from the fight's middle (yalms, most of the pull), an enemy not in the fight is someone else's (the site's <c>FIGHT_REACH</c>).</summary>
    public const double FightReach = 60;

    /// <summary>
    /// The enemies that weren't in the party's fight and mostly stood further than <see cref="FightReach"/> from its middle (the
    /// site's <c>fightOf(rec).strays</c>, the same rule): an enemy is in the fight when it hit one of the party, cast at one, put
    /// a status on one, killed one or was tethered to one; a boss also when it mostly stood within <see cref="BossNear"/> of the
    /// party (always, when the party's places weren't kept); with none, every enemy is. The middle is where the party mostly stood
    /// (each axis's median), else the fight's enemies; none (no frames) has no strays. Since 0.9.0.
    /// </summary>
    public static HashSet<int> Strays(Recording r)
    {
        var party = r.Party.Select(p => p.Id).ToHashSet();
        var known = r.Actors.Select(a => a.Id).ToHashSet();
        bool Enemy(int id) => known.Contains(id) && !party.Contains(id);
        var actors = new HashSet<int>();
        foreach (var e in r.Events)
        {
            switch (e)
            {
                case HitEvent h when Enemy(h.Source) && h.Targets.Any(party.Contains):
                    actors.Add(h.Source);
                    break;
                case CastEvent c when Enemy(c.Source) && party.Contains(c.Target):
                    actors.Add(c.Source);
                    break;
                case TetherEvent { On: true } t:
                    if (party.Contains(t.From) && Enemy(t.To)) actors.Add(t.To);
                    if (party.Contains(t.To) && Enemy(t.From)) actors.Add(t.From);
                    break;
                case StatusEvent s when Enemy(s.Source) && party.Contains(s.On):
                    actors.Add(s.Source);
                    break;
                case DeathEvent d when Enemy(d.From):
                    actors.Add(d.From);
                    break;
            }
        }
        // The party's places are in the frames (the site's hasPartyPositions).
        var placed = r.PartyPositions && r.Frames.Any(f => f.At.Keys.Any(k => k < 100));
        foreach (var a in r.Actors)
        {
            if (a.Kind != ActorKind.Boss || actors.Contains(a.Id) || party.Contains(a.Id)) continue;
            if (!placed)
            {
                actors.Add(a.Id);
                continue;
            }
            var apart = new List<double>();
            foreach (var f in r.Frames)
            {
                if (!f.At.TryGetValue(a.Id, out var b)) continue;
                var nearest = double.PositiveInfinity;
                foreach (var m in r.Party)
                    if (f.At.TryGetValue(m.Id, out var q))
                        nearest = Math.Min(nearest, Distance(q.X - b.X, q.Z - b.Z));
                if (nearest < double.PositiveInfinity) apart.Add(nearest);
            }
            if (apart.Count == 0 || Median(apart) <= BossNear) actors.Add(a.Id);
        }
        if (actors.Count == 0)
            foreach (var a in r.Actors)
                if (!party.Contains(a.Id)) actors.Add(a.Id);
        var xs = new List<double>();
        var zs = new List<double>();
        foreach (var f in r.Frames)
            foreach (var (id, p) in f.At)
                if (placed ? party.Contains(id) : actors.Contains(id))
                {
                    xs.Add(p.X);
                    zs.Add(p.Z);
                }
        var strays = new HashSet<int>();
        if (xs.Count == 0) return strays;
        var (cx, cz) = (Median(xs), Median(zs));
        var far = new Dictionary<int, List<double>>();
        foreach (var f in r.Frames)
            foreach (var (id, p) in f.At)
            {
                if (party.Contains(id) || actors.Contains(id)) continue;
                if (!far.TryGetValue(id, out var list)) far[id] = list = new List<double>();
                list.Add(Distance(p.X - cx, p.Z - cz));
            }
        foreach (var (id, list) in far)
            if (Median(list) > FightReach) strays.Add(id);
        return strays;
    }

    /// <summary>The middle of a list (the upper of the two for an even count), as the site's <c>median</c>.</summary>
    private static double Median(List<double> list)
    {
        if (list.Count == 0) return 0;
        list.Sort();
        return list[list.Count / 2];
    }

    /// <summary>A distance on the ground (the site's <c>Math.hypot</c>).</summary>
    private static double Distance(double dx, double dz) => Math.Sqrt(dx * dx + dz * dz);

    /// <summary>
    /// The HP % left (0–100, two decimals) of the fight's main boss at the pull's end: of the bosses,
    /// the one targetable last (the one with the most max HP among those), read from the last frame
    /// with its HP. 0 on a clear; null when it isn't known (no HP in the frames, no boss).
    /// </summary>
    public static double? BossHp(Recording r)
    {
        if (r.Outcome == Outcome.Clear) return 0;
        var bosses = r.Actors.Where(a => a.Kind == ActorKind.Boss).ToList();
        if (bosses.Count == 0) return null;
        var since = new Dictionary<int, double>();
        var last = new Dictionary<int, double>();
        foreach (var e in r.Events.OfType<TargetEvent>().OrderBy(e => e.T))
        {
            if (e.On) since.TryAdd(e.Actor, e.T);
            else if (since.Remove(e.Actor)) last[e.Actor] = e.T;
        }
        foreach (var actor in since.Keys) last[actor] = r.Duration;
        var main = bosses.OrderByDescending(a => last.TryGetValue(a.Id, out var t) ? t : -1).ThenByDescending(a => a.MaxHp).First();
        long? hp = null;
        for (var i = r.Frames.Count - 1; i >= 0 && hp == null; i--)
            if (r.Frames[i].Hp is { } h && h.TryGetValue(main.Id, out var v))
                hp = v;
        if (hp is not { } now || main.MaxHp <= 0) return null;
        return Math.Round(Math.Clamp(100.0 * now / main.MaxHp, 0, 100), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>The deaths that were the wipe: a wiped pull's, within <see cref="WipeWindow"/> of its last.</summary>
    public static HashSet<DeathEvent> WipeDeaths(Recording r)
    {
        var deaths = r.Events.OfType<DeathEvent>().ToList();
        if (r.Outcome != Outcome.Wipe || deaths.Count == 0) return new HashSet<DeathEvent>();
        var last = deaths.Max(d => d.T);
        return deaths.Where(d => d.T >= last - WipeWindow).ToHashSet();
    }

    /// <summary>
    /// The party's numbers for the pull, as the meter adds them up: each member's damage (their pets'
    /// and their DoTs' included; the limit break apart), healing that landed on the party and overheal, damage
    /// taken (enemy hits and bleeds), crits and direct hits, and active time. The game's one damage tick for all the DoTs
    /// on an enemy (no status, whoever it names) is split between the party's DoTs on it then (<paramref name="isDot"/>) by
    /// their weights (<see cref="CombatLists.DotWeight"/>, <see cref="CombatLists.Split"/>), as the site's numbers split it.
    /// </summary>
    public static Tally Totals(Recording r, Func<uint, bool>? isDot = null) => Totals(r, isDot, out _);

    /// <summary>
    /// <see cref="Totals(Recording, Func{uint, bool}?)"/>, with when the damage between the party and the
    /// enemies began and last went on (<paramref name="fought"/>, seconds from the pull; NaN without any): the
    /// party's hits on an enemy (the limit break's too), an enemy's hit that did damage to one of them or
    /// killed them outright, and (for the last only: a tick never starts it) a damage tick on one of them
    /// or one credited to one of them, a tick shared out included (one nobody had a DoT for isn't).
    /// </summary>
    public static Tally Totals(Recording r, Func<uint, bool>? isDot, out (double First, double Last) fought) => Totals(r, isDot, out fought, null);

    /// <summary>
    /// <see cref="Totals(Recording, Func{uint, bool}?, out (double First, double Last))"/>, telling <paramref name="onDamage"/> of
    /// each share of damage credited to a member (party id, time, amount; the limit break's not): what the summary's
    /// damage by phase (<c>ph</c>) is made of, so it adds up to the same totals.
    /// </summary>
    public static Tally Totals(Recording r, Func<uint, bool>? isDot, out (double First, double Last) fought, Action<int, double, long>? onDamage,
        Func<uint, string?>? dotName = null)
    {
        var tally = new Tally();
        void Dealt(int member, double t, uint action, long amount, FxFlags flags, bool tick = false, uint status = 0, bool estimated = false)
        {
            tally.Damage(member, t, action, amount, flags, tick, status, estimated);
            if ((flags & FxFlags.LimitBreak) == 0 && amount > 0) onDamage?.Invoke(member, t, amount);
        }
        double first = double.NaN, last = double.NaN;
        void Fought(double t, bool tick)
        {
            if (!tick && (double.IsNaN(first) || t < first)) first = t;
            if (double.IsNaN(last) || t > last) last = t;
        }
        var party = r.Party.Select(p => p.Id).ToHashSet();
        var tanks = r.Party.Where(p => p.Role == "tank").Select(p => p.Id).ToHashSet();
        var maxHp = r.Party.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().MaxHp);
        var hpAt = PartyHp(r);
        if (r.Combat is { } c)
        {
            foreach (var f in c.Fx)
            {
                if (!party.Contains(f.Origin)) continue;
                var flags = (FxFlags)(f.Kind & ~7);
                switch ((FxKind)(f.Kind & 7))
                {
                    case FxKind.Damage:
                        // On the party (a cost of one's own) it isn't the party's damage (the parser doesn't keep it).
                        if (party.Contains(f.Recipient)) break;
                        Dealt(f.Origin, f.T, f.Action, f.Amount, flags);
                        Fought(f.T, false);
                        break;
                    case FxKind.Heal:
                        // Healing is what landed on the party (since 0.11.6, as the meter and the site count it: a heal on
                        // another alliance's player or an NPC ally isn't), its overheal against the max HP they had then
                        // (the row's, where it wasn't the party list's).
                        if (!party.Contains(f.Recipient)) break;
                        var max = f.MaxHp > 0 ? f.MaxHp : maxHp.TryGetValue(f.Recipient, out var m) ? m : 0;
                        tally.Heal(f.Origin, f.Action, f.Amount, PartyEffect.Over(f.Amount, f.HpBefore, max), flags);
                        break;
                    case FxKind.Shield:
                        tally.Shield(f.Origin);
                        break;
                }
            }
            // The party's DoTs on each enemy, as the statuses came and went, for ticks that named no one.
            var dots = new Dictionary<int, Dictionary<(uint Status, int Source), double>>();
            var st = c.Statuses.Where(s => isDot != null && isDot(s.Status) && !party.Contains(s.On)).OrderBy(s => s.T).ToList();
            var next = 0;
            // A tick split between the party's DoTs on `on` (`status` 0: all but the ground ones; else those with that
            // status), by their sources' and statuses' numbers, each by its weight (CombatLists.DotWeight): how many.
            var splitBy = new List<(int Source, uint Status)>();
            var splitWeights = new List<long>();
            var splitAmounts = new long[64];
            string? NameOf(uint status) => dotName?.Invoke(status) ?? (r.Statuses.TryGetValue(status, out var info) ? info.Name : null);
            int SplitTick(int on, uint status, long amount)
            {
                splitBy.Clear();
                splitWeights.Clear();
                if (!dots.TryGetValue(on, out var have)) return 0;
                foreach (var k in have.Keys.Where(k => party.Contains(k.Source)).OrderBy(k => k.Source).ThenBy(k => k.Status))
                {
                    if (status != 0 ? k.Status != status : CombatLists.IsGroundDot(NameOf(k.Status))) continue;
                    if (splitBy.Count >= splitAmounts.Length) break;
                    splitBy.Add((k.Source, k.Status));
                    splitWeights.Add(CombatLists.DotWeight(NameOf(k.Status), tanks.Contains(k.Source)));
                }
                CombatLists.Split(amount, splitWeights.ToArray(), splitAmounts);
                return splitBy.Count;
            }
            foreach (var tick in c.Ticks.OrderBy(x => x.T))
            {
                for (; next < st.Count && st[next].T <= tick.T; next++)
                {
                    var s = st[next];
                    if (!dots.TryGetValue(s.On, out var on)) dots[s.On] = on = new();
                    if (s.Gain) on[(s.Status, s.Source)] = s.T;
                    else on.Remove((s.Status, s.Source));
                }
                if (party.Contains(tick.On))
                {
                    if (!tick.Heal)
                    {
                        tally.Taken(tick.On, tick.Status, true, tick.Amount);
                        Fought(tick.T, true);
                    }
                    else if (party.Contains(tick.Source))
                    {
                        // A HoT's overheal against the HP the game side read as it ticked (as the meter does); a file
                        // from before that was kept has only the frames' (the last before it).
                        var max = tick.MaxHp > 0 ? tick.MaxHp : maxHp.TryGetValue(tick.On, out var m) ? m : 0;
                        var before = tick.HpBefore >= 0 ? tick.HpBefore : hpAt(tick.On, tick.T);
                        tally.Heal(tick.Source, 0, tick.Amount, PartyEffect.Over(tick.Amount, before, max), FxFlags.None, true, tick.Status);
                    }
                    continue;
                }
                if (tick.Heal) continue;
                // The game's one tick for all the DoTs on an enemy (no status; whoever it names) is split between the party's
                // DoTs on it then by their weights; one naming its status (a ground DoT's, Wildfire's) is the one it names, or,
                // naming no one, split between those with that status on it. None known: the one it names, else nobody's.
                var named = party.Contains(tick.Source);
                var n = tick.Status == 0 || !named ? SplitTick(tick.On, tick.Status, tick.Amount) : 0;
                if (n > 0)
                {
                    var estimated = n > 1 || splitBy[0].Source != tick.Source;
                    for (var i = 0; i < n; i++)
                        Dealt(splitBy[i].Source, tick.T, 0, splitAmounts[i], FxFlags.None, true, splitBy[i].Status, estimated);
                    Fought(tick.T, true);
                }
                else if (named)
                {
                    Dealt(tick.Source, tick.T, 0, tick.Amount, FxFlags.None, true, tick.Status);
                    Fought(tick.T, true);
                }
            }
        }
        foreach (var h in r.Events.OfType<HitEvent>())
        {
            if (h.Damage == null || party.Contains(h.Source)) continue;
            for (var i = 0; i < h.Targets.Count; i++)
            {
                if (!party.Contains(h.Targets[i])) continue;
                if (h.Damage[i] > 0) tally.Taken(h.Targets[i], h.Action, false, h.Damage[i]);
                if (h.Damage[i] > 0 || (h.Fx != null && (h.Fx[i] & Effects.FxInstantDeath) != 0)) Fought(h.T, false);
            }
        }
        fought = (first, last);
        return tally;
    }

    /// <summary>
    /// The fight's length, seconds (two decimals, from the times as the file has them): what ENCDPS, HPS
    /// and damage taken a second are over, the meter's rule (<see cref="MeterSession"/>): from the first
    /// damage between the party and an enemy (either way; a tick never starts it) to the end, a wipe's
    /// last death, else the last damage between them, ticks included (ACT's convention). Null when the
    /// recording has no amounts (before 0.3.0) or no such damage.
    /// </summary>
    public static double? Length(Recording r, (double First, double Last) fought)
    {
        if (double.IsNaN(fought.First)) return null;
        var party = r.Party.Select(p => p.Id).ToHashSet();
        var deaths = r.Events.OfType<DeathEvent>().Where(d => party.Contains(d.Who)).Select(d => d.T).ToList();
        var end = r.Outcome == Outcome.Wipe && deaths.Count > 0 ? deaths.Max() : fought.Last;
        return Math.Max(0, CastEvent.Round(CastEvent.Round(end, 2) - CastEvent.Round(fought.First, 2), 2));
    }

    /// <summary>A party member's HP at a time, from the frames (the last at or before it; −1 when the frames don't have it).</summary>
    private static Func<int, double, long> PartyHp(Recording r)
    {
        var byMember = new Dictionary<int, List<(double T, long Hp)>>();
        foreach (var f in r.Frames)
        {
            if (f.Hp == null) continue;
            foreach (var (id, hp) in f.Hp)
            {
                if (id > 100) continue;
                if (!byMember.TryGetValue(id, out var list)) byMember[id] = list = new();
                list.Add((f.T, hp));
            }
        }
        return (id, t) =>
        {
            if (!byMember.TryGetValue(id, out var list) || list.Count == 0 || list[0].T > t) return -1;
            int lo = 0, hi = list.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (list[mid].T <= t) lo = mid;
                else hi = mid - 1;
            }
            return list[lo].Hp;
        };
    }

    /// <summary>
    /// The summary's <c>stats</c> (contract §3): each spot's totals, the limit break's damage, the
    /// enemies' hits on the party (autos left out), the damage downs and vulnerability ups gained, and
    /// the names of the actions and statuses those use. At most <see cref="MaxBytes"/> (as the server measures it: <see cref="Size"/>):
    /// past that the damage by phase goes first (its latest phases), then the latest hits, then the latest debuffs, then <c>x</c>.
    /// </summary>
    /// <param name="failKind">A status's kind (<see cref="CombatLists.FailKind"/>); by default from its name in the recording.</param>
    /// <param name="phaseStarts">When each phase began (the summary's <c>phases</c>), for <c>ph</c>; by default <see cref="PhaseStarts"/>.</param>
    public static JsonObject Stats(Recording r, Func<uint, int>? failKind = null, Func<uint, bool>? isDot = null, IReadOnlyList<double>? phaseStarts = null,
        Func<uint, string?>? dotName = null)
    {
        failKind ??= id => r.Statuses.TryGetValue(id, out var s) ? CombatLists.FailKind(s.Name) : CombatLists.NotAFail;
        var slots = r.Party.Take(MaxSlots).ToList();
        var bit = slots.Select((p, i) => (p.Id, i)).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().i);
        // Each spot's damage by phase (pets and DoTs in, the limit break out), as it's added up.
        var starts = (phaseStarts is { Count: > 0 } ? phaseStarts : PhaseStarts(r)).Take(PullSummary.MaxPhases).ToList();
        var byPhase = new long[starts.Count, slots.Count];
        void InPhase(int member, double t, long amount)
        {
            if (!bit.TryGetValue(member, out var b)) return;
            var i = starts.Count - 1;
            while (i > 0 && starts[i] > t) i--;
            byPhase[i, b] += amount;
        }
        var tally = Totals(r, isDot, out var fought, InPhase, dotName);
        var length = Length(r, fought);
        var wipe = WipeDeaths(r);

        // Damage downs and vulnerability ups gained, each gain counted with its stacks.
        var dd = new Dictionary<int, int>();
        var vuln = new Dictionary<int, int>();
        var stacks = new Dictionary<(int On, uint Id), int>();
        var debuffs = new List<(long Ds, uint Status, int Mask)>();
        foreach (var s in r.Events.OfType<StatusEvent>().OrderBy(e => e.T))
        {
            if (!bit.TryGetValue(s.On, out var b)) continue;
            var kind = failKind(s.Id);
            if (kind == CombatLists.NotAFail) continue;
            if (!s.Gain)
            {
                stacks.Remove((s.On, s.Id));
                continue;
            }
            var had = stacks.TryGetValue((s.On, s.Id), out var n) ? n : 0;
            var now = Math.Max(1, s.Stacks);
            var gained = s.Refresh ? Math.Max(1, now - had) : now;
            stacks[(s.On, s.Id)] = now;
            var counts = kind == CombatLists.FailDamageDown ? dd : vuln;
            counts[s.On] = (counts.TryGetValue(s.On, out var c) ? c : 0) + gained;
            var ds = Ds(s.T);
            var at = debuffs.FindIndex(x => x.Ds == ds && x.Status == s.Id);
            if (at >= 0) debuffs[at] = debuffs[at] with { Mask = debuffs[at].Mask | (1 << b) };
            else debuffs.Add((ds, s.Id, 1 << b));
        }

        // The enemies' hits on the party, autos left out (as the timeline leaves them out).
        var tanks = r.Party.Where(p => p.Role == "tank").Select(p => p.Id).ToHashSet();
        var party = r.Party.Select(p => p.Id).ToHashSet();
        var hits = new List<(long Ds, uint Action, int Mask, long Damage)>();
        foreach (var h in r.Events.OfType<HitEvent>().OrderBy(e => e.T))
        {
            if (party.Contains(h.Source) || !r.Actions.TryGetValue(h.Action, out var info) || !Named(info)) continue;
            // Only those it landed on: a miss (fully resisted), a dodge or an invulnerable target isn't
            // a hit to fail by (as the site reads a recording's hits).
            var mask = 0;
            for (var i = 0; i < h.Targets.Count; i++)
                if (bit.TryGetValue(h.Targets[i], out var b) && (h.Fx == null || (h.Fx[i] & NotLanded) == 0))
                    mask |= 1 << b;
            if (mask == 0) continue;
            if (info.CastType <= 1 && h.Targets.Count <= 1 && !(h.Targets.Count == 1 && tanks.Contains(h.Targets[0]) && info.Cast > 0)) continue;
            hits.Add((Ds(h.T), h.Action, mask, h.Damage?.Sum() ?? 0));
        }
        if (hits.Count > MaxHits) hits.RemoveRange(MaxHits, hits.Count - MaxHits);
        if (debuffs.Count > MaxDebuffs) debuffs.RemoveRange(MaxDebuffs, debuffs.Count - MaxDebuffs);

        // Seconds dead run to the fight's end (a wipe's last death, else the last damage), as the meter's do.
        var extra = Extras(r, wipe, length is { } fightLength ? CastEvent.Round(fought.First, 2) + fightLength : null);
        var slotsJson = new JsonArray();
        foreach (var p in slots)
        {
            var t = tally.Has(p.Id) ? tally.Of(p.Id) : new MemberTotals();
            var slot = new JsonObject
            {
                ["slot"] = p.Slot,
                ["job"] = p.Job,
                ["dmg"] = t.Damage,
                ["heal"] = t.Healing,
                ["over"] = t.Overheal,
                ["taken"] = t.Taken,
                // Halves away from zero, as the site's server summary rounds them (JavaScript's Math.round), not to even.
                ["crit"] = Math.Round(t.CritRate, 3, MidpointRounding.AwayFromZero),
                ["dh"] = Math.Round(t.DirectHitRate, 3, MidpointRounding.AwayFromZero),
                ["active"] = Math.Round(t.Active, 1, MidpointRounding.AwayFromZero),
                ["deaths"] = r.Events.OfType<DeathEvent>().Count(d => d.Who == p.Id && !wipe.Contains(d)),
                ["dd"] = dd.TryGetValue(p.Id, out var ddn) ? ddn : 0,
                ["vuln"] = vuln.TryGetValue(p.Id, out var vn) ? vn : 0,
            };
            // Since 0.4.0, each only when not 0.
            if (p.Self) slot["self"] = true;
            if (extra.Of(p.Id) is var e && e.Gcds > 0) slot["gcds"] = e.Gcds;
            if (e.Pots > 0) slot["pots"] = e.Pots;
            if (e.Raises > 0) slot["raises"] = e.Raises;
            if (e.Raised > 0) slot["raised"] = e.Raised;
            if (e.Dead > 0) slot["dead"] = Math.Round(e.Dead, 1, MidpointRounding.AwayFromZero);
            if (e.Ints > 0) slot["ints"] = e.Ints;
            slotsJson.Add(slot);
        }
        // The damage by phase, with the phase's start (whole seconds, as `phases`), when the recording has amounts.
        List<JsonArray>? ph = null;
        if (r.Combat != null)
        {
            ph = new List<JsonArray>();
            for (var i = 0; i < starts.Count; i++)
            {
                var row = new JsonArray((long)Math.Round(double.IsFinite(starts[i]) ? Math.Max(0, starts[i]) : 0, MidpointRounding.AwayFromZero));
                for (var b = 0; b < slots.Count; b++) row.Add(byPhase[i, b]);
                ph.Add(row);
            }
        }
        var x = extra.X;
        var phCount = ph?.Count ?? 0;

        // The first so many hits, debuffs and phases' damage, with the names they use; the extras unless dropped.
        JsonObject Make(int hitCount, int debuffCount, int phaseCount, bool withX = true)
        {
            var names = new JsonObject();
            foreach (var h in hits.Take(hitCount))
                if (!names.ContainsKey(Key(h.Action)) && r.Actions.TryGetValue(h.Action, out var a) && a.Name.Trim().Length > 0)
                    names[Key(h.Action)] = a.Name.Trim();
            foreach (var d in debuffs.Take(debuffCount))
                if (!names.ContainsKey(Key(d.Status)) && r.Statuses.TryGetValue(d.Status, out var s) && s.Name.Trim().Length > 0)
                    names[Key(d.Status)] = s.Name.Trim();
            var o = new JsonObject
            {
                ["v"] = 1,
                ["slots"] = slotsJson.DeepClone(),
                ["lb"] = tally.LimitBreak.Damage,
                ["hits"] = new JsonArray(hits.Take(hitCount).Select(h => (JsonNode)new JsonArray(h.Ds, (long)h.Action, (long)h.Mask, h.Damage)).ToArray()),
                ["debuffs"] = new JsonArray(debuffs.Take(debuffCount).Select(d => (JsonNode)new JsonArray(d.Ds, (long)d.Status, (long)d.Mask)).ToArray()),
                ["names"] = names,
            };
            // The fight's length the numbers are over (the meter's), when there was damage to measure it by.
            if (length is { } len) o["len"] = len;
            if (ph != null && phaseCount > 0) o["ph"] = new JsonArray(ph.Take(phaseCount).Select(p => (JsonNode)p.DeepClone()).ToArray());
            if (withX && x.Count > 0) o["x"] = x.DeepClone();
            return o;
        }

        // The most that fits: as many of the earliest hits as fit with every debuff; with none of the
        // hits too big, as many of the earliest debuffs as fit.
        static int Most(int count, Func<int, bool> fits)
        {
            int lo = 0, hi = count;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (fits(mid)) lo = mid;
                else hi = mid - 1;
            }
            return lo;
        }

        // Past the size: the damage by phase from the latest phases (a fight with dozens of them: the summary's `phases` still
        // has every start, so a phase kept still has its end), then the latest hits (what failed, by whom: Progress's heart),
        // then the latest debuffs, then the extras.
        bool Fits(JsonObject o) => Size(o) <= MaxBytes;
        var stats = Make(hits.Count, debuffs.Count, phCount);
        if (Fits(stats)) return stats;
        if (Fits(Make(hits.Count, debuffs.Count, 0)))
            return Make(hits.Count, debuffs.Count, Most(phCount, n => Fits(Make(hits.Count, debuffs.Count, n))));
        if (Fits(Make(0, debuffs.Count, 0)))
            return Make(Most(hits.Count, n => Fits(Make(n, debuffs.Count, 0))), debuffs.Count, 0);
        if (Fits(Make(0, 0, 0)))
            return Make(0, Most(debuffs.Count, n => Fits(Make(0, n, 0))), 0);
        return Make(0, 0, 0, false);
    }

    /// <summary>Since 0.4.0: a spot's counts for the summary (each 0 when the recording hasn't the data).</summary>
    public readonly record struct SlotExtras(int Gcds, int Pots, int Raises, int Raised, double Dead, int Ints);

    /// <summary>The 0.4.0 numbers of a pull: each member's (<see cref="SlotExtras"/>) and the summary's <c>x</c>.</summary>
    public sealed class PullExtras
    {
        public readonly Dictionary<int, SlotExtras> Members = new();
        public readonly JsonObject X = new();

        public SlotExtras Of(int member) => Members.TryGetValue(member, out var e) ? e : default;
    }

    /// <summary>
    /// What 0.4.0 adds to the summary: each member's GCDs used (actions in the GCD's cooldown group, their pets' not), items
    /// (pre-pull ones too), raises given and taken, seconds dead (from each death not in the wipe to their raise, or the
    /// fight's end), interrupts credited; and <c>x</c>: enemy casts interrupted of those that could be (<c>int</c>), tank swaps on
    /// the bosses (<c>swaps</c>, <see cref="TankSwaps"/>), the limit breaks used (<c>lbUses</c>, the first 10) and the
    /// countdown's end (<c>cd</c>).
    /// </summary>
    /// <param name="fightEnd">When the fight ended (the meter's: <see cref="Length"/>'s end), what an unraised death's time runs to; by default the recording's end.</param>
    public static PullExtras Extras(Recording r, HashSet<DeathEvent>? wipe = null, double? fightEnd = null)
    {
        wipe ??= WipeDeaths(r);
        var ex = new PullExtras();
        var gcds = new Dictionary<int, int>();
        var pots = new Dictionary<int, int>();
        void Add(Dictionary<int, int> d, int k) => d[k] = (d.TryGetValue(k, out var n) ? n : 0) + 1;
        if (r.Combat is { } c)
        {
            foreach (var u in c.Uses)
            {
                var f = (UseFlags)u.Flags;
                if ((f & UseFlags.Item) != 0) Add(pots, u.Source);
                else if ((f & UseFlags.Pet) == 0 && r.Actions.TryGetValue(u.Action, out var a) && CombatLists.IsGcd(a.CooldownGroup, a.CooldownGroup2)) Add(gcds, u.Source);
            }
            foreach (var u in c.Pre)
                if (((UseFlags)u.Flags & UseFlags.Item) != 0) Add(pots, u.Source);
        }
        var raises = r.Events.OfType<RaiseEvent>().OrderBy(e => e.T).ToList();
        var cancels = r.Events.OfType<CancelEvent>().ToList();
        foreach (var p in r.Party)
        {
            var dead = 0.0;
            foreach (var d in r.Events.OfType<DeathEvent>().Where(d => d.Who == p.Id && !wipe.Contains(d)))
            {
                // To their raise or the fight's end, whichever came first (a raise after the fight isn't time dead in it: Review's rule).
                var back = raises.FirstOrDefault(x => x.Who == p.Id && x.T >= d.T);
                var end = fightEnd ?? r.Duration;
                dead += Math.Max(0, Math.Min(back?.T ?? end, end) - d.T);
            }
            ex.Members[p.Id] = new SlotExtras(gcds.TryGetValue(p.Id, out var g) ? g : 0, pots.TryGetValue(p.Id, out var pt) ? pt : 0,
                raises.Count(x => x.By == p.Id), raises.Count(x => x.Who == p.Id), dead, cancels.Count(x => x.Interrupted && x.By == p.Id));
        }
        var interruptible = r.Events.OfType<CastEvent>().Count(x => x.Interruptible);
        var interrupted = cancels.Count(x => x.Interrupted);
        if (interruptible > 0 || interrupted > 0) ex.X["int"] = new JsonArray(interrupted, interruptible);
        if (r.Events.OfType<AggroEvent>().Any()) ex.X["swaps"] = TankSwaps(r);
        var lbs = new List<(long Ds, uint Action)>();
        if (r.Combat is { HasUses: true } cu)
        {
            foreach (var u in cu.Uses.Where(u => ((UseFlags)u.Flags & UseFlags.LimitBreak) != 0).OrderBy(u => u.T)) lbs.Add((Ds(u.T), u.Action));
        }
        else if (r.Combat is { } cf)
        {
            // Before the uses: the limit break's hits, one per action a second apart.
            var last = (T: double.NegativeInfinity, A: 0u);
            foreach (var f in cf.Fx.Where(f => (f.Kind & (int)FxFlags.LimitBreak) != 0).OrderBy(f => f.T))
            {
                if (f.Action == last.A && f.T - last.T < 1) continue;
                last = (f.T, f.Action);
                lbs.Add((Ds(f.T), f.Action));
            }
        }
        if (lbs.Count > 0) ex.X["lbUses"] = new JsonArray(lbs.Take(10).Select(l => (JsonNode)new JsonArray(l.Ds, (long)l.Action)).ToArray());
        if (r.Combat?.Countdown is { } cd) ex.X["cd"] = CastEvent.Round(cd.End, 2);
        // Since 0.5.0: the recording player's average item level as the pull began, only when their gear was read (the fight page's Personal bests).
        if (r.Gear is { ItemLevel: > 0 } gear) ex.X["ilvl"] = gear.ItemLevel;
        return ex;
    }

    /// <summary>A target held this long or more is a span that counts (a tank swap, aggro lost: the site's rule).</summary>
    public const double AggroSpan = 1.0;

    /// <summary>A wipe's recording runs on past its last death at most this long and still ends there as fought (the site's <c>WIPE_TAIL</c>).</summary>
    public const double WipeTail = 20;

    /// <summary>
    /// The pull as fought, on its clock (the site's <c>foughtLength</c>): a wipe ends at its last death when the recording ran on
    /// at most <see cref="WipeTail"/> past it; else the recording's length.
    /// </summary>
    public static double FoughtLength(Recording r)
    {
        if (r.Outcome != Outcome.Wipe) return r.Duration;
        var last = r.Events.OfType<DeathEvent>().Select(d => d.T).Where(double.IsFinite).DefaultIfEmpty(0).Max();
        if (last <= 0) return r.Duration;
        if (r.Duration <= 0) return last;
        return last < r.Duration && r.Duration - last <= WipeTail ? last : r.Duration;
    }

    /// <summary>
    /// The bosses' tank swaps (the site's rule, <c>pullEvents.ts</c>): each boss's target as the <c>aggro</c> events say, in
    /// spans to the next (the last to the pull as fought, <see cref="FoughtLength"/>); those of at least <see cref="AggroSpan"/>
    /// on a tank and not a cast's (inside one of its casts aimed at them, from half a second before it to a second and a half
    /// after its end: a boss looking back after a tankbuster on the other tank isn't a swap); one tank's span followed by
    /// another tank's is a swap.
    /// </summary>
    public static int TankSwaps(Recording r)
    {
        var fought = FoughtLength(r);
        var tanks = r.Party.Where(p => p.Role == "tank").Select(p => p.Id).ToHashSet();
        var bosses = r.Actors.Where(a => a.Kind == ActorKind.Boss).Select(a => a.Id).ToHashSet();
        var swaps = 0;
        foreach (var g in r.Events.OfType<AggroEvent>().Where(e => bosses.Contains(e.Actor)).GroupBy(e => e.Actor))
        {
            var list = g.OrderBy(e => e.T).ToList();
            var casts = r.Events.OfType<CastEvent>().Where(c => c.Source == g.Key && c.Target != 0).ToList();
            var held = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var (start, on) = (list[i].T, list[i].On);
                var end = Math.Min(fought, i + 1 < list.Count ? list[i + 1].T : fought);
                if (!tanks.Contains(on) || end - start < AggroSpan) continue;
                if (casts.Any(c => c.Target == on && start >= c.T - 0.5 && end <= c.T + c.Duration + 1.5)) continue;
                if (held != 0 && held != on) swaps++;
                held = on;
            }
        }
        return swaps;
    }

    private static string Key(uint id) => id.ToString(CultureInfo.InvariantCulture);

    private static long Ds(double t) => double.IsFinite(t) ? (long)Math.Round(Math.Max(0, t) * 10, MidpointRounding.AwayFromZero) : 0;

    /// <summary>
    /// A summary part's size as the server measures it (<c>octet_length(stats::text)</c>: Postgres writes jsonb with a space
    /// after each <c>:</c> and <c>,</c>): the compact JSON's bytes and one for each of those outside a string. (The compact
    /// JSON escapes non-ASCII letters, six bytes each where jsonb's text has two or three, so this never comes out short.)
    /// </summary>
    public static int Size(JsonNode node)
    {
        var json = node.ToJsonString();
        var spaces = 0;
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
            }
            else if (c == '"') inString = true;
            else if (c is ':' or ',') spaces++;
        }
        return Encoding.UTF8.GetByteCount(json) + spaces;
    }

    /// <summary>A target's effect bits that mean the hit didn't count on them: missed (fully resisted), invulnerable, dodged.</summary>
    private const int NotLanded = Effects.FxResisted | Effects.FxInvulnerable | Effects.FxDodged;

    /// <summary>An auto-attack's names, as the site's <c>AUTO_ATTACK</c> has them: never a mechanic.</summary>
    private static readonly string[] Autos = { "attack", "auto-attack", "shot" };

    private static bool Named(ActionInfo info) =>
        !string.IsNullOrWhiteSpace(info.Name) && !Autos.Contains(info.Name.Trim(), StringComparer.OrdinalIgnoreCase);
}
