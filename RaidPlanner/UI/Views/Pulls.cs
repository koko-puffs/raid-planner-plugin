using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using RaidPlanner.Core;
using RaidPlanner.UI.Model;
using static RaidPlanner.UI.Theme;

namespace RaidPlanner.UI;

/// <summary>
/// The Pulls tab (0.8.0, the mock-ups' plug-main rows): every kept pull, the newest first, by night ("Tonight · 12
/// pulls", "Last night", "Friday night", a date), each a row (its number, its length in mono, how long ago and where
/// it ended, its outcome, a tick once uploaded, a chevron) opening the pull. A pull's facts (the phase and mechanic it
/// ended at, its deaths) are read from its file once, on a worker, one file at a time and never while a pull goes.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>A pull's facts once read (null when its file couldn't be).</summary>
    private sealed record GistState(PullGist? Gist);

    private readonly ConcurrentDictionary<string, GistState> gists = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RecordingInfo> gistsWanted = new(StringComparer.OrdinalIgnoreCase);
    private int gistsReading;

    /// <summary>Bumped after each pull's facts are kept, so the lists' rows say them (<see cref="PullRowFacts.Gists"/>).</summary>
    private int gistsRead;

    /// <summary>A pull's facts kept (from a worker), then the lists told.</summary>
    private void KeepGist(string file, GistState gist)
    {
        gists[file] = gist;
        Interlocked.Increment(ref gistsRead);
    }

    /// <summary>
    /// A kept pull's facts, if read; otherwise asks for them (with <paramref name="want"/>), read on a worker one file
    /// at a time, never while a pull is recorded or followed (its reads would cost the game a frame).
    /// </summary>
    private PullGist? GistOf(RecordingInfo info, bool want = true)
    {
        if (gists.TryGetValue(info.File, out var g)) return g.Gist;
        if (!want || recorder.InPull || site.Closed) return null;
        gistsWanted.TryAdd(info.File, info);
        if (Interlocked.CompareExchange(ref gistsReading, 1, 0) == 0) _ = Task.Run(ReadGists);
        return null;
    }

    private void ReadGists()
    {
        try
        {
            while (!site.Closed && !recorder.InPull)
            {
                var file = gistsWanted.Keys.FirstOrDefault();
                if (file == null || !gistsWanted.TryRemove(file, out var info)) break;
                // Read meanwhile (its own screen), or deleted.
                if (gists.ContainsKey(file) || store.Find(file) == null) continue;
                try
                {
                    var r = store.Read(info);
                    KeepGist(file, new GistState(PullGist.Of(r, PullView.Build(r))));
                }
                catch (Exception ex)
                {
                    Services.Log.Warning(ex, "Raid Codex couldn't read a pull's facts");
                    KeepGist(file, new GistState(null));
                }
            }
        }
        finally
        {
            Volatile.Write(ref gistsReading, 0);
        }
    }

    private void DrawPulls()
    {
        Frame.BeginHeader();
        NavTabs();
        Frame.EndHeader();
        Frame.BeginBody("##pulls", null);
        var all = store.All;
        if (all.Count == 0)
        {
            DrawNoPulls();
            Frame.EndBody();
            return;
        }
        Txt.Para(new[] { Run.Note($"Every pull kept on this PC, the newest first. Past {config.Keep}, the oldest go, those on your Raid Codex first.") }, 19.5f);
        var nights = PullRowsNow().Nights;
        for (var n = 0; n < nights.Count; n++)
        {
            var night = nights[n];
            Kit.Gap(18);
            // A night's head as a panel's title ("Tonight", its count faint after it), as the site heads its groups.
            Kit.Section(night.HeadId, night.Label, night.Count);
            Kit.Gap(10);
            DrawPullRows(night);
        }
        Frame.EndBody();
    }

    /// <summary>
    /// No pulls kept (the site's StatePanel: never a dead end): the Boss asleep, a callout, one line, and the next step: with
    /// recording off, Turn recording on (the primary); on, Recording settings.
    /// </summary>
    private void DrawNoPulls()
    {
        var dl = Kit.Dl;
        var w = Kit.Width;
        Kit.Gap(30);
        var at = Kit.At;
        Boss.Empty(dl, new Vector2(at.X + w / 2, at.Y + S(48)), 68, BossMood.Asleep, 96);
        Kit.Reserve(at, w, S(96));
        Kit.Gap(8.8f);
        var cy = Kit.At;
        Kit.Reserve(cy, w, Kit.Callout(dl, cy, "No pulls yet", 22, w, 2, 1.05f, center: true));
        Kit.Gap(10);
        Txt.Note(config.AutoRecord ? "Each pull in a raid or trial is kept here by itself, the newest first." : "Recording is off, so no pull is kept.", center: true);
        Kit.Gap(16);
        var label = config.AutoRecord ? "Recording settings" : "Turn recording on";
        var style = config.AutoRecord ? Btn.Outline : Btn.Tele;
        var bw = Kit.ButtonWidth(label, BtnSize.Md, config.AutoRecord ? Icon.Sliders : null, style);
        var bp = Kit.At;
        if (Kit.Button("##no-pulls-next", new Vector2(bp.X + (w - bw) / 2, bp.Y), label, style, BtnSize.Md, config.AutoRecord ? Icon.Sliders : null))
        {
            if (config.AutoRecord)
            {
                settingsFrom = screen;
                screen = Screen.Settings;
                GoToPage(SettingsTab.Recording);
            }
            else
            {
                config.AutoRecord = true;
                config.Save();
            }
        }
        Kit.Reserve(bp, w, Kit.ButtonHeight());
    }
}
