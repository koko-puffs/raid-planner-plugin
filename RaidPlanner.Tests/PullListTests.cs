using RaidPlanner.Core;
using RaidPlanner.UI.Model;
using Xunit;

namespace RaidPlanner.Tests;

/// <summary>
/// The main window's pull lists worked out once, not every frame (0.11.8, UI/Model/PullList.cs): the kept pulls counted once a
/// list (<see cref="PullList"/>), the rows said once (<see cref="PullRows"/>) and kept until anything they say changes
/// (<see cref="PullRowsCache"/>), and when "x minutes ago" next says another number (<see cref="Format.AgoChanges"/>).
/// Times are local, as the windows say them.
/// </summary>
public class PullListTests
{
    private static DateTimeOffset At(int day, int hour, int minute, double second = 0) =>
        new DateTimeOffset(new DateTime(2026, 11, day, hour, minute, 0)).AddSeconds(second);

    private static RecordingInfo Info(string file, string duty, DateTimeOffset at, double duration = 300, Outcome outcome = Outcome.Wipe, string? sent = null) =>
        new(file, duty, 7, at, duration, outcome, 0, false, sent);

    /// <summary>Tonight (the 20th): three of TOP and one of FRU; last night one of TOP. Newest first, as the store has them.</summary>
    private static readonly RecordingInfo[] Night =
    {
        Info("a", "TOP", At(20, 22, 30), 300),
        Info("b", "TOP", At(20, 22, 10), 500, sent: "site-b"),
        Info("c", "FRU", At(20, 21, 50), 200),
        Info("d", "top", At(20, 21, 30), 400),
        Info("e", "TOP", At(19, 22, 0), 100),
    };

    private static readonly PullRowFacts Linked = new(0, true, UploadPrefs.Current, true, null);

    private static string? NoWhere(RecordingInfo info) => null;

    [Fact]
    public void A_list_counts_its_pulls_by_night()
    {
        var list = new PullList(Night);
        Assert.Equal(new[] { 3, 2, 1, 1, 1 }, Night.Select(list.Number).ToArray());
        Assert.Equal(2, list.PlaceOf("C"));
        Assert.Equal(-1, list.PlaceOf("gone"));
        // Not in the list: the number it was saved with.
        Assert.Equal(7, list.Number(Info("gone", "TOP", At(20, 23, 0))));
        Assert.Equal(4, list.NextNumber("TOP", At(20, 23, 0)));
        Assert.Equal(2, list.NextNumber("FRU", At(20, 23, 0)));
        Assert.Equal(1, list.NextNumber("TOP", At(21, 20, 0)));
    }

    [Fact]
    public void The_pull_before_is_the_same_duty_within_twelve_hours()
    {
        var list = new PullList(Night);
        Assert.Same(Night[1], list.Before(Night[0]));
        // FRU between is passed over; "top" is TOP.
        Assert.Same(Night[3], list.Before(Night[1]));
        // Last night's is 23½ hours before.
        Assert.Null(list.Before(Night[3]));
        Assert.Null(list.Before(Night[2]));
        Assert.Null(list.Before(Info("gone", "TOP", At(20, 23, 0))));
    }

    [Fact]
    public void The_Pulls_tab_says_each_night_and_its_rows()
    {
        var rows = PullRows.Build(new PullList(Night), Linked, At(20, 22, 40), i => i.File == "b" ? "P3" : null);
        Assert.Equal(2, rows.Nights.Count);
        var tonight = rows.Nights[0];
        Assert.Equal(("##night-head-20261120", "Tonight", "4 pulls", "##night-20261120"), (tonight.HeadId, tonight.Label, tonight.Count, tonight.RowsId));
        Assert.Equal(new[] { "##night-20261120-a", "##night-20261120-b", "##night-20261120-c", "##night-20261120-d" }, tonight.Rows.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { "3", "2", "1", "1" }, tonight.Rows.Select(r => r.Number).ToArray());
        Assert.Equal(new[] { "5:00", "8:20", "3:20", "6:40" }, tonight.Rows.Select(r => r.Length).ToArray());
        // The night's main duty (TOP) isn't said; FRU is; a pull's facts say where it ended.
        Assert.Equal(new[] { "10 minutes ago", "30 minutes ago · P3", "FRU · 50 minutes ago", "1 hour ago" }, tonight.Rows.Select(r => r.Sub).ToArray());
        // Uploaded, else waiting (linked, Upload my logs on); TOP's longest wipe is its best, FRU's only pull isn't.
        Assert.Equal(new[] { false, true, false, false }, tonight.Rows.Select(r => r.Uploaded).ToArray());
        Assert.Equal(new[] { "waiting", null, "waiting", "waiting" }, tonight.Rows.Select(r => r.Waiting).ToArray());
        Assert.Equal(new[] { false, true, false, false }, tonight.Rows.Select(r => r.Best).ToArray());
        Assert.All(tonight.Rows, r => Assert.Equal(Outcome.Wipe, r.Outcome));
        var last = rows.Nights[1];
        Assert.Equal(("Last night", "1 pull"), (last.Label, last.Count));
        Assert.Equal("yesterday", Assert.Single(last.Rows).Sub);
        // Not linked, nothing waits.
        var off = PullRows.Build(new PullList(Night), Linked with { Linked = false }, At(20, 22, 40), NoWhere);
        Assert.All(off.Nights.SelectMany(n => n.Rows), r => Assert.Null(r.Waiting));
    }

    [Fact]
    public void Home_says_the_nights_earlier_pulls()
    {
        var rows = PullRows.Build(new PullList(Night), Linked, At(20, 22, 40), NoWhere);
        var tonight = Assert.IsType<PullNightRows>(rows.Tonight);
        Assert.Equal(("##home-all", "Tonight", "4 pulls", "##tonight"), (tonight.HeadId, tonight.Label, tonight.Count, tonight.RowsId));
        // The latest is Home's card; the duty said is the latest's.
        Assert.Equal(new[] { "##tonight-b", "##tonight-c", "##tonight-d" }, tonight.Rows.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { "30 minutes ago", "FRU · 50 minutes ago", "1 hour ago" }, tonight.Rows.Select(r => r.Sub).ToArray());
        Assert.Equal(new[] { true, false, false }, tonight.Rows.Select(r => r.Best).ToArray());

        // Up to five; one pull alone has none.
        var many = Enumerable.Range(0, 9).Select(i => Info($"p{i}", "TOP", At(20, 22, 30).AddMinutes(-5 * i))).ToArray();
        Assert.Equal(PullRows.EarlierShown, PullRows.Build(new PullList(many), Linked, At(20, 22, 40), NoWhere).Tonight!.Rows.Count);
        Assert.Null(PullRows.Build(new PullList(Night[..1]), Linked, At(20, 22, 40), NoWhere).Tonight);
        Assert.Empty(PullRows.Build(PullList.Empty, Linked, At(20, 22, 40), NoWhere).Nights);
    }

    [Fact]
    public void Rows_hold_until_a_minute_turns_over()
    {
        // a ended 10 minutes ago at 22:40, b 30: both say another number at 22:40:59.5 (Ago rounds to the second).
        var rows = PullRows.Build(new PullList(Night), Linked, At(20, 22, 40), NoWhere);
        Assert.Equal(At(20, 22, 40, 59.5), rows.Until);
    }

    [Fact]
    public void The_cache_keeps_rows_until_what_they_say_changes()
    {
        var cache = new PullRowsCache();
        var list = new PullList(Night);
        var first = cache.Get(list, Linked, At(20, 22, 40), NoWhere);
        Assert.Same(first, cache.Get(list, Linked, At(20, 22, 40, 59), NoWhere));
        Assert.Equal(1, cache.Builds);

        // The minute turns over.
        var later = cache.Get(list, Linked, At(20, 22, 41), NoWhere);
        Assert.NotSame(first, later);
        Assert.Equal("11 minutes ago", later.Nights[0].Rows[0].Sub);

        // A pull's facts read, the account unlinked, Upload my logs turned off: each says something new.
        var read = cache.Get(list, Linked with { Gists = 1 }, At(20, 22, 41), i => i.File == "a" ? "P2" : null);
        Assert.Equal("11 minutes ago · P2", read.Nights[0].Rows[0].Sub);
        Assert.Null(cache.Get(list, Linked with { Gists = 1, Linked = false }, At(20, 22, 41), NoWhere).Nights[0].Rows[0].Waiting);
        Assert.Null(cache.Get(list, Linked with { Gists = 1, UploadLogs = false }, At(20, 22, 41), NoWhere).Nights[0].Rows[0].Waiting);
        Assert.Equal(5, cache.Builds);

        // The store's list changed (a new list, even with the same pulls).
        cache.Get(new PullList(Night), Linked with { Gists = 1, UploadLogs = false }, At(20, 22, 41), NoWhere);
        Assert.Equal(6, cache.Builds);
    }

    [Fact]
    public void The_cache_says_a_new_day_and_a_new_night()
    {
        var cache = new PullRowsCache();
        // Three days ago: no minute or hour to count, so only the day turning changes it.
        var list = new PullList(new[] { Info("old", "TOP", At(17, 21, 0)) });
        Assert.Equal("3 days ago", cache.Get(list, Linked, At(20, 23, 59), NoWhere).Nights[0].Rows[0].Sub);
        Assert.Equal(DateTimeOffset.MaxValue, cache.Get(list, Linked, At(20, 23, 59, 30), NoWhere).Until);
        Assert.Equal(1, cache.Builds);
        Assert.Equal("4 days ago", cache.Get(list, Linked, At(21, 0, 0, 30), NoWhere).Nights[0].Rows[0].Sub);

        // Last evening's pulls are Tonight until 6:00, then Last night (the day itself didn't turn).
        var night = new PullList(new[] { Info("late", "TOP", At(19, 22, 0)) });
        Assert.Equal("Tonight", cache.Get(night, Linked, At(20, 5, 59), NoWhere).Nights[0].Label);
        Assert.Equal("Last night", cache.Get(night, Linked, At(20, 6, 1), NoWhere).Nights[0].Label);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-90)]
    [InlineData(30)]
    [InlineData(59.4)]
    [InlineData(59.5)]
    [InlineData(61)]
    [InlineData(119.5)]
    [InlineData(3599.4)]
    [InlineData(3599.5)]
    [InlineData(3600)]
    [InlineData(7199.5)]
    [InlineData(5 * 3600 + 17)]
    [InlineData(11 * 3600 + 59 * 60)]
    [InlineData(13 * 3600)]
    [InlineData(3 * 86400)]
    public void Ago_says_the_same_until_it_changes(double ago)
    {
        // Noon: a whole morning to count hours in, and the day turns only past the last check.
        var now = At(20, 12, 0);
        var at = now.AddSeconds(-ago);
        var said = Format.Ago(at, now);
        var until = Format.AgoChanges(at, now);
        Assert.True(until > now);
        var endOfDay = new DateTimeOffset(now.ToLocalTime().Date.AddDays(1)).AddTicks(-1);
        if (until == DateTimeOffset.MaxValue)
        {
            // Days and dates: the same until midnight.
            Assert.Equal(said, Format.Ago(at, endOfDay));
            return;
        }
        var last = until.AddTicks(-1) < endOfDay ? until.AddTicks(-1) : endOfDay;
        for (var k = 0; k <= 20; k++)
            Assert.Equal(said, Format.Ago(at, now + (last - now) * (k / 20.0)));
        if (until <= endOfDay) Assert.NotEqual(said, Format.Ago(at, until));
    }

    [Fact]
    public void Ago_changes_never_overflows() =>
        Assert.Equal(DateTimeOffset.MaxValue, Format.AgoChanges(DateTimeOffset.MaxValue.AddSeconds(-10), DateTimeOffset.MaxValue.AddSeconds(-20)));
}
