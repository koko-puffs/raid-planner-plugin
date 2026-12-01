using System.Net;
using RaidPlanner.Core;
using RaidPlanner.UI.Model;
using Xunit;

namespace RaidPlanner.Tests;

/// <summary>0.11.3: PvP is never recorded, uploaded or sent, whatever the settings (Core/Pvp.cs; the site's model/pvp.ts).</summary>
public class PvpTests
{
    private const string Token = "rpp_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";

    [Fact]
    public void In_PvP_when_Dalamud_the_zone_or_the_duty_says_so()
    {
        Assert.True(Pvp.Here(true, false, 0));
        Assert.True(Pvp.Here(false, true, 0));
        Assert.True(Pvp.Here(false, false, Pvp.ContentType));
        // A raid (ContentType 5) in a zone that isn't PvP's.
        Assert.False(Pvp.Here(false, false, 5));
    }

    [Theory]
    // Crystalline Conflict's the Palaistra (its territory and duty), a custom match's territory, the Wolves' Den Pier.
    [InlineData(1032u, 835u, null)]
    [InlineData(1058u, 0u, null)]
    [InlineData(250u, 0u, null)]
    // Frontline's Borderland Ruins and Worqor Chirteh by their duty ids, Rival Wings' Hidden Gorge too.
    [InlineData(0u, 127u, null)]
    [InlineData(0u, 1080u, null)]
    [InlineData(0u, 599u, null)]
    // Archeia Harmonias (Crystalline Conflict's newest map) by its territory.
    [InlineData(1357u, 0u, null)]
    // No ids, an English name.
    [InlineData(0u, 0u, "The Palaistra")]
    [InlineData(0u, 0u, "The Borderland Ruins (Secure)")]
    [InlineData(0u, 0u, "Crystalline Conflict (Custom Match - The Red Sands)")]
    [InlineData(0u, 0u, "Wolves’ Den Pier")]
    public void PvP_duties_by_their_ids_else_their_names(uint territory, uint content, string? name) =>
        Assert.True(Pvp.IsDuty(territory, content, name));

    [Theory]
    [InlineData(1u, 99999u, "Test Arena (Savage)")]
    [InlineData(1226u, 1009u, "AAC Heavyweight M4 (Savage)")]
    [InlineData(0u, 0u, "")]
    [InlineData(0u, 0u, null)]
    [InlineData(0u, 0u, "Seal Rock Island")]
    public void Anything_else_isnt(uint territory, uint content, string? name) => Assert.False(Pvp.IsDuty(territory, content, name));

    [Fact]
    public void A_map_the_game_names_PvP_is_known_though_the_list_lacks_it()
    {
        Assert.False(Pvp.IsDuty(99001, 99002));
        Pvp.Learn(new uint[] { 99001 }, new uint[] { 99002 });
        try
        {
            Assert.True(Pvp.IsDuty(99001, 0));
            Assert.True(Pvp.IsDuty(0, 99002));
        }
        finally
        {
            Pvp.Learn(Array.Empty<uint>(), Array.Empty<uint>());
        }
        Assert.False(Pvp.IsDuty(99001, 99002));
    }

    private static string Palaistra()
    {
        var r = RecordingTests.Sample();
        r.Duty = new DutyInfo("The Palaistra", 1032, 835);
        return r.ToJson();
    }

    [Fact]
    public void A_kept_pull_is_told_from_its_file()
    {
        Assert.True(Pvp.InRecording(Palaistra()));
        Assert.False(Pvp.InRecording(RecordingTests.Sample().ToJson()));
        // The duty after everything else, by its name alone; not JSON; no duty.
        Assert.True(Pvp.InRecording("{\"events\":[[1,2,{\"a\":[3]}]],\"x\":\"duty\",\"duty\":{\"field\":false,\"name\":\"Hidden Gorge\"}}"));
        Assert.False(Pvp.InRecording("{\"duty\":"));
        Assert.False(Pvp.InRecording("[1,2]"));
        Assert.False(Pvp.InRecording("{\"events\":[]}"));
        Assert.False(Pvp.InRecording(string.Empty));
    }

    [Fact]
    public void The_sites_pvp_refusal_marks_it_refused_for_good()
    {
        var a = LogUpload.Read(400, "{\"ok\":false,\"hint\":\"pvp\",\"error\":\"PvP isn’t logged: the site doesn’t take PvP matches.\"}", null);
        Assert.Equal(UploadOutcome.Refused, a.Outcome);
        Assert.Equal("pvp", a.Hint);
        Assert.Contains("PvP", a.Why);
        Assert.Equal(Pvp.NotUploaded, LogUpload.Read(400, "{\"hint\":\"pvp\"}", null).Why);

        // The queue marks it so and goes on; it isn't picked again.
        var now = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);
        var pulls = new[]
        {
            new RecordingInfo("pvp" + Words.Extension, "The Palaistra", 1, new DateTimeOffset(now).AddMinutes(-30), 300, Outcome.Ended, 3, true),
            new RecordingInfo("raid" + Words.Extension, "Arena", 1, new DateTimeOffset(now).AddMinutes(-10), 120, Outcome.Wipe, 3, true),
        };
        var q = new UploadQueue();
        var p = q.Next(pulls, now, _ => true)!;
        Assert.Equal("pvp" + Words.Extension, p.File);
        Assert.Equal(new UploadMark(p.File, null, Pvp.NotUploaded), q.Done(p.File, new UploadAnswer(UploadOutcome.Refused, Why: Pvp.NotUploaded, Hint: "pvp"), now));
        var marked = pulls.Select(x => x.File == p.File ? x with { UploadRefused = Pvp.NotUploaded } : x).ToArray();
        Assert.Equal("raid" + Words.Extension, q.Next(marked, now, _ => true)!.File);
        Assert.Single(UploadQueue.Waiting(marked, _ => true));
    }

    private sealed class NeverCalled : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task A_kept_PvP_pull_is_never_sent()
    {
        var handler = new NeverCalled();
        using var http = new HttpClient(handler);
        var r = await SiteLink.SendAsync(http, Token, "The Palaistra · pull 1", Palaistra());
        Assert.False(r.Sent);
        Assert.Equal(Pvp.NotUploaded, r.Why);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void Other_duties_words_never_say_PvP()
    {
        Assert.DoesNotContain("PvP", DutyKinds.Line(DutyKind.Other));
        Assert.Equal("Every other duty: quest battles, treasure dungeons, the Gold Saucer.", DutyKinds.Line(DutyKind.Other));
        Assert.Contains("never PvP", RecordLevels.Hints[RecordLevels.Every - 1]);
    }
}
