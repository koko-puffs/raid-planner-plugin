using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RaidPlanner.Core;

namespace RaidPlanner.UI.Model;

/// <summary>
/// The kept pulls as the main window counts them (0.11.8: worked out once a list, no longer every frame): each pull's place
/// in the list, its number by night (<see cref="PullNights.Numbers"/>) and the pull before it. The store hands out a new list
/// on every change, so a <see cref="PullList"/> is made again only when <see cref="RecordingStore.All"/> is another list.
/// </summary>
public sealed class PullList
{
    public static readonly PullList Empty = new(Array.Empty<RecordingInfo>());

    private readonly Dictionary<string, int> places = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> numbers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(DateTime Local, string Duty)> local;

    public PullList(IReadOnlyList<RecordingInfo> all)
    {
        All = all;
        local = new List<(DateTime, string)>(all.Count);
        foreach (var i in all) local.Add((i.RecordedAt.ToLocalTime().DateTime, i.Duty));
        var n = PullNights.Numbers(local);
        for (var i = 0; i < all.Count; i++)
        {
            places.TryAdd(all[i].File, i);
            numbers[all[i].File] = n[i];
        }
    }

    /// <summary>The list it was made from (the store's, newest first).</summary>
    public IReadOnlyList<RecordingInfo> All { get; }

    /// <summary>The kept pulls' local times and duties, in the list's order (for grouping by night).</summary>
    public IReadOnlyList<(DateTime Local, string Duty)> Local => local;

    /// <summary>A kept pull's place in the list (-1 when it isn't in it).</summary>
    public int PlaceOf(string file) => places.TryGetValue(file, out var i) ? i : -1;

    /// <summary>A kept pull's number: its place in its night of its duty; the number it was saved with for one not in the list.</summary>
    public int Number(RecordingInfo info) => numbers.TryGetValue(info.File, out var no) ? no : Math.Max(1, info.Pull);

    /// <summary>The number of a pull of <paramref name="duty"/> beginning at <paramref name="at"/> (being recorded, or the next): its night's kept pulls of it, and one.</summary>
    public int NextNumber(string duty, DateTimeOffset at) => PullNights.Next(local, duty, at.ToLocalTime().DateTime);

    /// <summary>The pull before this one in the same duty, kept, from the same night (what "2 seconds further than pull 11" is against).</summary>
    public RecordingInfo? Before(RecordingInfo info)
    {
        var i = PlaceOf(info.File);
        for (var j = i + 1; i >= 0 && j < All.Count; j++)
        {
            var o = All[j];
            if (info.RecordedAt - o.RecordedAt > TimeSpan.FromHours(12)) return null;
            if (string.Equals(o.Duty, info.Duty, StringComparison.OrdinalIgnoreCase)) return o;
        }
        return null;
    }
}

/// <summary>
/// What a pull's row says besides the list and the clock: how many pulls' facts have been read (each one read can give a
/// row its "P3"), whether the account is linked, and what Upload my logs sends (<see cref="UploadPrefs"/>, by its parts,
/// so asking each frame makes nothing).
/// </summary>
public readonly record struct PullRowFacts(int Gists, bool Linked, int UploadVersion, bool UploadLogs, DateTimeOffset? UploadSince)
{
    public UploadPrefs Uploads => new(UploadVersion, UploadLogs, UploadSince);
}

/// <summary>A pull's row in words (Home's Tonight, the Pulls tab): its id, number, length, when and where it ended, its outcome, uploaded or waiting, Best.</summary>
public sealed record PullRowWords(RecordingInfo Info, string Id, string Number, string Length, string Sub, Outcome Outcome, bool Uploaded, string? Waiting, bool Best);

/// <summary>A night's rows: its head's id, its name ("Tonight") and count ("12 pulls"), its rows' panel id, its rows.</summary>
public sealed record PullNightRows(string HeadId, string Label, string Count, string RowsId, IReadOnlyList<PullRowWords> Rows);

/// <summary>
/// The pull lists' rows in words (0.11.8: made once, not every frame): the Pulls tab's nights, every kept pull by night
/// with the night's main duty left unsaid on its rows; and Home's Tonight, the latest night's earlier pulls (up to
/// <see cref="EarlierShown"/>, the latest pull itself being Home's card). Each row's "x minutes ago" holds until
/// <see cref="Until"/>; the night's names and the days of "yesterday" hold for the local day and night they were said on.
/// </summary>
public sealed class PullRows
{
    /// <summary>The night's earlier pulls Home shows (the rest are in the Pulls tab).</summary>
    public const int EarlierShown = 5;

    private PullRows(IReadOnlyList<PullNightRows> nights, PullNightRows? tonight, DateTimeOffset until)
    {
        Nights = nights;
        Tonight = tonight;
        Until = until;
    }

    /// <summary>The Pulls tab: every kept pull by night, the newest night first.</summary>
    public IReadOnlyList<PullNightRows> Nights { get; }

    /// <summary>Home's Tonight: the latest night's pulls before the latest, its name and whole count; null with none.</summary>
    public PullNightRows? Tonight { get; }

    /// <summary>When a row's "x minutes ago" (or "x hours ago") next says another number.</summary>
    public DateTimeOffset Until { get; }

    /// <summary>The rows of <paramref name="list"/> said at <paramref name="now"/>; <paramref name="where"/> is where a pull ended, once its facts are read ("P3").</summary>
    public static PullRows Build(PullList list, PullRowFacts facts, DateTimeOffset now, Func<RecordingInfo, string?> where)
    {
        var all = list.All;
        var uploads = facts.Uploads;
        var until = DateTimeOffset.MaxValue;
        PullRowWords Row(string id, RecordingInfo info, ISet<string> best, string? dutyShown)
        {
            var sub = Format.Ago(info.RecordedAt, now);
            if (where(info) is { } w) sub += $" · {w}";
            if (!string.Equals(info.Duty, dutyShown, StringComparison.OrdinalIgnoreCase)) sub = $"{info.Duty} · {sub}";
            var sent = info.SentId != null;
            var waiting = !sent && facts.Linked && uploads.Wants(info) ? "waiting" : null;
            var changes = Format.AgoChanges(info.RecordedAt, now);
            if (changes < until) until = changes;
            return new PullRowWords(info, $"{id}-{info.File}", list.Number(info).ToString(CultureInfo.InvariantCulture), Format.Clock(info.Duration), sub, info.Outcome, sent, waiting,
                best.Contains(info.File));
        }

        var nights = PullNights.Group(list.Local.Select(p => p.Local).ToList(), now.ToLocalTime().DateTime);
        var said = new List<PullNightRows>(nights.Count);
        foreach (var night in nights)
        {
            var rows = night.Items.Select(i => all[i]).ToList();
            // The duty most of the night was in isn't said on each row; another is.
            var main = rows.GroupBy(r => r.Duty, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).First().Key;
            var best = BestOf(all, night);
            var id = $"##night-{night.Key:yyyyMMdd}";
            said.Add(new PullNightRows($"##night-head-{night.Key:yyyyMMdd}", night.Label, Words.Count(night.Items.Count, "pull"), id,
                rows.Select(r => Row(id, r, best, main)).ToList()));
        }

        PullNightRows? tonight = null;
        if (all.Count >= 2 && nights.FirstOrDefault(n => n.Items.Contains(1)) is { } latest)
        {
            var rows = latest.Items.Where(i => i > 0).Take(EarlierShown).Select(i => all[i]).ToList();
            if (rows.Count > 0)
            {
                var best = BestOf(all, latest);
                tonight = new PullNightRows("##home-all", latest.Label, Words.Count(latest.Items.Count, "pull"), "##tonight",
                    rows.Select(r => Row("##tonight", r, best, all[0].Duty)).ToList());
            }
        }
        return new PullRows(said, tonight, until);
    }

    /// <summary>A night's best pull in each duty (by file).</summary>
    private static HashSet<string> BestOf(IReadOnlyList<RecordingInfo> all, PullNight night)
    {
        var items = night.Items.Select(i => all[i]).ToList();
        var best = PullNights.Best(items.Select(i => (i.Duty, i.Duration, i.Outcome)).ToList());
        return best.Select(i => items[i].File).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// The pull lists' rows kept between frames (0.11.8): made again only when the kept pulls change (a new
/// <see cref="PullList"/>), a row's facts do (<see cref="PullRowFacts"/>), a row's "x minutes ago" would say another number
/// (<see cref="PullRows.Until"/>), or the local day or night turns (its "yesterday", "Tonight" and "Last night").
/// </summary>
public sealed class PullRowsCache
{
    private PullRows? rows;
    private PullList? list;
    private PullRowFacts facts;
    private DateTime day;
    private DateTime night;

    /// <summary>How many times the rows were made (tests).</summary>
    public int Builds { get; private set; }

    /// <summary>The rows for <paramref name="list"/> at <paramref name="now"/>: those kept, or made again when anything they say has changed.</summary>
    public PullRows Get(PullList list, PullRowFacts facts, DateTimeOffset now, Func<RecordingInfo, string?> where)
    {
        var local = now.ToLocalTime().DateTime;
        if (rows != null && ReferenceEquals(list, this.list) && facts == this.facts && now < rows.Until && local.Date == day && PullNights.KeyOf(local) == night)
            return rows;
        rows = PullRows.Build(list, facts, now, where);
        this.list = list;
        this.facts = facts;
        day = local.Date;
        night = PullNights.KeyOf(local);
        Builds++;
        return rows;
    }
}
