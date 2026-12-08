using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using RaidPlanner.Core;
using RaidPlanner.Core.Meter;

namespace RaidPlanner.Game;

/// <summary>
/// Records the fights you're in. In a duty, a pull starts when combat does and ends when it's been
/// over for a moment (or the duty is wiped, completed or left). While it goes, every frame: each
/// enemy's cast as it begins (from the cast bar the game keeps for it), tethers (from each
/// character's own), the statuses enemies put on the party, deaths, enemies going untargetable and
/// back, the waymarks once a second, and where everyone is twice a second; the hits and head
/// markers come from <see cref="GameHooks"/>. The plan window follows a pull through
/// <see cref="PullStarted"/>, <see cref="CastBegan"/>, <see cref="HitLanded"/> and <see cref="PullEnded"/>. At the end, a pull worth keeping (long
/// enough, something happened) is written to the store on a worker thread.
///
/// With recording off (or a duty it doesn't record), a pull is still followed when the plan window
/// shows a plan for the duty (<see cref="FollowWanted"/>): the same pull, hooks and events, but
/// follow-only, so it's never kept, sent or summed up, and the window and the bar don't show it.
///
/// Since 0.3.0 it also owns the one combat parser (<see cref="Combat"/>), which the hooks feed with
/// every action effect and DoT/HoT tick that concerns the party, and which hands what it finds to the
/// meter (<see cref="CombatMeter"/>) and, while a pull is recorded, to the recording's combat block.
/// The hooks are on while a pull goes or the meter wants them (<see cref="MeterWants"/>). Everything
/// is timed by one clock (<see cref="Now"/>, never restarted); a pull's times are from its start.
///
/// Since 0.4.0, every frame of a pull also: each targetable enemy's target, the party's MP and barriers,
/// the limit break gauge; once a second the recording player's target's enmity list and the head signs;
/// whether an enemy's cast can be interrupted; and from the hooks a cast stopped (<see cref="OnCancel"/>).
/// Since 0.7.4 also each enemy's facing and place while it's at a mechanic (<see cref="RecordingBuilder.Facing"/>: a
/// rotation's steps, a helper's heading), and a head marker over a helper not met yet.
/// Since 0.5.0 the party is <see cref="PartyMembers"/>'s (a cross-world party's group counts outside a duty), and a pull
/// recorded keeps your gear and attributes as it begins (<see cref="GearReader"/>).
/// Out of a pull in a duty it records, the hooks stay on and the party's uses of the last 30 seconds
/// and the countdown are kept (<see cref="PrePull"/>, <see cref="CountdownWatch"/>) for the pull's start.
/// With Settings → Recording → Diagnostics on (<see cref="Diagnostics"/>), the raw values behind the readings
/// not yet checked in the game go to the diagnostics file too (the hooks' own, and from here: the party at a
/// pull's start, the enmity list, the gauge, the head signs, the Raise and Weakness statuses' sources, an enemy
/// cast's interruptible flag, the countdown, your own recasts as you use an action); written at a pull's end,
/// a zone change and unloading.
///
/// Everything here runs on the game's framework thread, the hooks' detours too, so nothing is shared
/// with another thread but the finished recording.
/// </summary>
public sealed unsafe class FightRecorder : IDisposable
{
    /// <summary>Out of combat this long ends the pull (a raise, a brief gap between phases doesn't).</summary>
    private const double EndAfter = 2.0;

    /// <summary>With everyone down, how long to wait for the game to call it a wipe.</summary>
    private const double WipeWait = 15.0;

    private readonly Configuration config;
    private readonly GameData data;
    private readonly RecordingStore store;
    private readonly string version;
    private readonly Stopwatch session = new();
    private double pullStart;

    /// <summary>The hook's count of attacks as the pull began (<see cref="GameHooks.EffectsSeen"/>).</summary>
    private long effectsAtStart;
    private double pullEnd = double.NaN;
    private readonly Dictionary<int, (uint Action, double Start, double End)> casting = new();
    private readonly Dictionary<int, (uint Action, double Start)> partyCasting = new();
    private readonly RecordingSink sink;
    private readonly uint[] partyBuffer = new uint[24];
    private readonly uint[] tankBuffer = new uint[24];
    private double nextParty;
    private readonly GameHooks hooks;
    private RecordingBuilder? current;
    private Outcome? outcome;
    private double outOfCombat;
    private double nextWaymarks;

    /// <summary>When the party's DoTs on enemies are next read for the parser with no pull going (the meter alone listening).</summary>
    private double nextDots;

    /// <summary>A status's source that isn't in the party: the party member it's a pet or summon of, or 0 (a cache; cleared on a new zone or when big).</summary>
    private readonly Dictionary<uint, uint> petOwners = new();
    private uint pullTerritory;
    private int pullInZone;

    /// <summary>
    /// The visit to the zone the pulls are in (the file's <c>run</c>, since the dungeons round): made at the first pull after
    /// you enter, kept for every pull until you leave; null until then. <see cref="runZone"/> is the zone it's for,
    /// <see cref="enteredAt"/> the server's time as you came in (null: not seen, as when the plugin loads in the duty).
    /// </summary>
    private RunInfo? run;
    private uint runZone;
    private DateTimeOffset? enteredAt;
    private bool stopAsked;
    private DateTime sampleFailedAt;

    /// <summary>The pull going on is only followed (for the plan window), not recorded.</summary>
    private bool followOnly;

    /// <summary>In combat last frame: a pull is only followed from the frame combat begins (never mid-fight, from 0).</summary>
    private bool wasInCombat;

    /// <summary>Unloaded: nothing heard after this is acted on.</summary>
    private volatile bool disposed;

    /// <summary>The id the game gives objects that exist only on your screen: never anyone in the fight.</summary>
    private const uint InvalidId = 0xE0000000;

    /// <summary>Stopped by hand while the fight went on: not started again until combat is over.</summary>
    private bool waitForCombatToEnd;

    /// <summary>
    /// A finished pull that ended without the game saying how, kept back for a moment before it's
    /// saved: the game says "duty complete" (or wiped) a little after combat ends, and then it's a clear.
    /// </summary>
    private (RecordingBuilder B, double T, double Until)? held;

    /// <summary>How long a pull that just ended waits for the game to say it was a clear or a wipe (seconds, by <see cref="Now"/>: the computer's clock being set doesn't move it).</summary>
    private const double HoldFor = 10;

    private DateTime tickFailedAt;

    /// <summary>Pulls being written on workers.</summary>
    private readonly List<Task> saving = new();
    private readonly List<(int, int, uint)> tetherBuffer = new();

    // Since 0.4.0: the party's uses before a pull and the countdown (out of a pull in a duty that's recorded), and the buffers read once a second.
    private readonly PrePull prePull = new();
    private readonly CountdownWatch countdown = new();
    private bool prePullOn;
    private double nextPrePullCheck;
    private readonly (int Who, int Pct)[] hateBuffer = new (int, int)[32];
    private readonly Dictionary<int, int> signsBuffer = new();

    // Diagnostics: its listener for your own recasts, whether it's listening, the zone's name for its lines, and the raw
    // values last written (only changes are).
    private readonly DiagnosticsSink diagSink;
    private bool diagListening;
    private uint diagTerritory = uint.MaxValue;
    private string diagZone = string.Empty;
    private (int Units, int Bars, int BarUnits) diagGauge = (-1, -1, -1);
    private readonly ulong[] diagSigns = new ulong[SignsEvent.Count];
    private bool diagCountdown;

    /// <summary>
    /// Only the enemies in the party's own fight are recorded (<see cref="Engaged"/>): in a field
    /// operation's open zone (<see cref="GameData.IsFieldZone"/>: Occult Crescent, Bozja, Eureka) the
    /// object table also holds mobs other players are fighting and the next CE's or FATE's enemies.
    /// Set as the pull starts; everywhere else (trials, raids, dungeons, Delubrum Reginae) every enemy
    /// is recorded, as ever.
    /// </summary>
    private bool onlyEngaged;

    /// <summary>
    /// Within this of you (yalms, on the ground), an enemy that can't be targeted is in your fight in a
    /// field zone (a helper casting the boss's mechanics, a boss away for a moment): across the
    /// biggest CE or Forked Tower arena (a 31.5 circle, a 30 by 66 rectangle) from its far edge.
    /// </summary>
    private const float HelperNear = 70f;

    /// <summary>
    /// The game's invisible helpers (BNpcBase 9020, 0x233C, and their kin): the actors that cast nearly every
    /// real AoE of a fight, the boss's own cast mostly the name over its head. A battle NPC of sub-kind 11, which
    /// Dalamud's <see cref="BattleNpcSubKind"/> has no name for (BossMod's <c>ActorType.Helper = 0x20B</c>: battle
    /// NPC 2 &lt;&lt; 8, sub-kind 11). Until 0.7.5 only combatants (5) and their parts (1) were read, so every
    /// helper's cast, hit, status and marker was left out and a replay showed almost no mechanics.
    /// </summary>
    internal const BattleNpcSubKind HelperKind = (BattleNpcSubKind)11;

    /// <summary>
    /// Whom the party targeted or was tethered to last frame (entity ids), and this frame so far: an
    /// enemy you're fighting is in your fight even before it turns to you.
    /// </summary>
    private readonly HashSet<uint> partyTouched = new();
    private readonly HashSet<uint> partyTouching = new();

    public FightRecorder(Configuration config, GameData data, RecordingStore store, string version)
    {
        this.config = config;
        this.data = data;
        this.store = store;
        this.version = version;
        session.Start();
        Combat = new CombatParser(data.ActionCategory, data.IsShield, data.IsDot, data.IsArea, data.DotName);
        sink = new RecordingSink(() => Current, () => pullStart);
        Diagnostics = new DiagnosticsLog(store.Folder) { Context = DiagnosticsContext };
        PartyMembers.Diagnostics = Diagnostics;
        // As you left it (Settings → Recording; kept since 0.7.5).
        Diagnostics.On = config.Diagnostics;
        diagSink = new DiagnosticsSink(this);
        hooks = new GameHooks(this);
        Services.Framework.Update += OnUpdate;
        Services.DutyState.DutyWiped += OnWiped;
        Services.DutyState.DutyCompleted += OnCompleted;
        Services.ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    /// <summary>Why hits or head markers can't be read (the game changed under the plugin), or null.</summary>
    public string? HookProblem => hooks.Problem;

    /// <summary>The pull being recorded, or null (a pull only followed isn't).</summary>
    public RecordingBuilder? Current => followOnly ? null : current;

    /// <summary>A pull is being recorded.</summary>
    public bool Recording => current != null && !followOnly;

    /// <summary>A pull is going on, recorded or only followed: the plan window follows either.</summary>
    public bool InPull => current != null;

    /// <summary>
    /// A fight is on or about to start (since the uploads round, not yet released): you're in combat, a pull is recorded or followed, or (in a duty that's
    /// recorded, where the countdown is watched) a countdown is going. The uploads start nothing then, and the pull on its
    /// way is stopped and sent again once it's over (<see cref="LogUploader"/>, <see cref="Uploads"/>).
    /// </summary>
    public bool FightNear => current != null || Services.Condition[ConditionFlag.InCombat] || (prePullOn && countdown.Running(Now));

    /// <summary>
    /// Is a pull wanted followed though it won't be recorded (set by the plugin: the plan window
    /// shows a plan for this duty)? Asked as combat begins.
    /// </summary>
    public Func<bool>? FollowWanted { get; set; }

    /// <summary>Seconds since the pull began (to its end, once it's over).</summary>
    public double Elapsed => (double.IsNaN(pullEnd) ? Now : pullEnd) - pullStart;

    /// <summary>The clock everything is timed by: seconds since the plugin loaded.</summary>
    public double Now => session.Elapsed.TotalSeconds;

    /// <summary>The combat parser, fed by the hooks; the meter and the recording listen to it.</summary>
    public CombatParser Combat { get; }

    /// <summary>The meter wants the hooks on (set by it every frame).</summary>
    public bool MeterWants { get; set; }

    /// <summary>
    /// Settings → Recording → Diagnostics (since 0.4.0; off at first, and since 0.7.5 kept as you leave it): the raw
    /// values behind the readings not yet checked in the game, written to <c>diagnostics-&lt;date&gt;.log</c> in the recordings
    /// folder while it's on (<see cref="DiagnosticsLog"/>).
    /// </summary>
    public DiagnosticsLog Diagnostics { get; }

    /// <summary>Anything else that listens to <see cref="Combat"/> and wants the hooks on (the cooldown tracker); asked every frame. Since 0.4.0.</summary>
    public Func<bool>? HooksWanted { get; set; }

    /// <summary>
    /// The game said someone's cast stopped (an entity id, the action, interrupted rather than cancelled), whether a pull is
    /// recorded or not: the meter's events. On the framework thread. Since 0.4.0.
    /// </summary>
    public event Action<uint, uint, bool>? CastStopped;

    /// <summary>The pull going on's number in this zone (recorded or followed), or 0.</summary>
    public int PullNumber => current?.Pull ?? 0;

    /// <summary>The pulls begun in this zone since you came in (0.8.0: Home's "pull 13"; the next is one more).</summary>
    public int PullsHere => pullInZone;

    /// <summary>A kept pull (on the framework thread, once it's written).</summary>
    public event Action<RecordingInfo>? Kept;

    /// <summary>A kept pull's summary for the progress tracker (<see cref="PullSummary"/>, as JSON), just after <see cref="Kept"/>.</summary>
    public event Action<RecordingInfo, string>? Summarised;

    /// <summary>
    /// A kept pull's summary for its upload (since 0.11.6), told on the saving worker once the file is written and before the
    /// store lists the pull (<see cref="RecordingStore.Save"/>), so an upload never starts without it: a listener must be
    /// thread-safe. Before, the summary reached the uploader on the framework thread after the store had listed the pull, and
    /// the uploader (looking four times a second) could send it without one; past the site's 3 MB the site makes none of its
    /// own, so a long pull was stored with no summary at all.
    /// </summary>
    public event Action<RecordingInfo, string>? SummaryForUpload;

    /// <summary>A pull began (on the framework thread, as every event here).</summary>
    public event Action? PullStarted;

    /// <summary>The pull ended.</summary>
    public event Action? PullEnded;

    /// <summary>An enemy's cast began: the action, seconds into the pull, and seconds until it goes off. Called once per cast.</summary>
    public event Action<uint, double, double>? CastBegan;

    /// <summary>An enemy's action landed: the action, seconds into the pull.</summary>
    public event Action<uint, double>? HitLanded;

    private DateTime listenerFailedAt;

    /// <summary>A listener that threw: logged now and then, never thrown back into the game or the recording.</summary>
    private void ListenerFailed(Exception ex)
    {
        if (DateTime.UtcNow - listenerFailedAt < TimeSpan.FromSeconds(10)) return;
        listenerFailedAt = DateTime.UtcNow;
        Services.Log.Error(ex, "Raid Codex's plan couldn't follow the pull");
    }

    private void Tell(Action? listeners)
    {
        if (listeners == null) return;
        try
        {
            listeners();
        }
        catch (Exception ex)
        {
            ListenerFailed(ex);
        }
    }

    /// <summary>What became of the last pull that wasn't kept, for the window ("Too short to keep"), with when.</summary>
    public (string Why, DateTime At)? NotKept { get; private set; }

    /// <summary>In a duty right now (where a pull would be recorded): its name, or null.</summary>
    public DutyInfo? DutyHere => InDuty ? data.Duty(Services.ClientState.TerritoryType) : null;

    private static bool InDuty =>
        Services.Condition[ConditionFlag.BoundByDuty] || Services.Condition[ConditionFlag.BoundByDuty56] || Services.Condition[ConditionFlag.BoundByDuty95];

    /// <summary>Ends the pull being recorded now and keeps it (the window's Stop, /raidcodex stop).</summary>
    public void Stop()
    {
        if (Recording) stopAsked = true;
    }

    private void OnWiped(Dalamud.Game.DutyState.IDutyStateEventArgs _) => Guarded(() =>
    {
        if (!disposed) Said(Outcome.Wipe);
    });

    private void OnCompleted(Dalamud.Game.DutyState.IDutyStateEventArgs _) => Guarded(() =>
    {
        if (!disposed) Said(Outcome.Clear);
    });

    /// <summary>A game event's handler: what goes wrong is logged, never thrown back into the game.</summary>
    private static void Guarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Raid Codex couldn't handle a game event");
        }
    }

    /// <summary>The game said how it went: the pull going on, or the one just ended and held back.</summary>
    private void Said(Outcome how)
    {
        if (current == null && held is { } h)
        {
            held = null;
            Keep(h.B, h.T, how);
            return;
        }
        outcome = how;
    }

    private void OnTerritoryChanged(uint territory) => Guarded(() =>
    {
        if (disposed) return;
        if (current != null) Finish(outcome ?? Outcome.Ended);
        ReleaseHeld();
        petOwners.Clear();
        prePull.Clear();
        countdown.Clear();
        pullInZone = 0;
        pullTerritory = territory;
        // A new visit: its run begins with its first pull, timed from now.
        run = null;
        runZone = territory;
        enteredAt = EnteredNow();
        Diagnostics.Flush();
    });

    /// <summary>The server's time now (the computer's when it can't be read), for a run's <c>startedAt</c>.</summary>
    private static DateTimeOffset EnteredNow()
    {
        try
        {
            return GameClock.ServerTime() ?? DateTimeOffset.UtcNow;
        }
        catch (Exception)
        {
            return DateTimeOffset.UtcNow;
        }
    }

    /// <summary>The run a pull starting in <paramref name="territory"/> is part of: this visit's, begun now if it has none yet.</summary>
    private RunInfo RunFor(uint territory)
    {
        if (territory != runZone)
        {
            // Not seen coming in (the plugin loaded here, or the zone changed unheard): a new run, from this pull.
            run = null;
            runZone = territory;
            enteredAt = null;
        }
        return run ??= RunInfo.Begin(enteredAt ?? EnteredNow());
    }

    /// <summary>The held pull, saved as it is (the game didn't say).</summary>
    private void ReleaseHeld()
    {
        if (held is not { } h) return;
        held = null;
        Keep(h.B, h.T, Outcome.Ended);
    }

    /// <summary>
    /// Is the fight still on: you're in combat, or someone in your party is (you can be down while
    /// they fight on, and that's still the same pull).
    /// </summary>
    private static bool FightGoesOn()
    {
        if (Services.Condition[ConditionFlag.InCombat]) return true;
        foreach (var m in PartyMembers.Read())
            if (m.InCombat)
                return true;
        return false;
    }

    /// <summary>
    /// Whether a pull here is recorded: in a duty, never in PvP nor the Occult Crescent (whatever the level), and one of the
    /// kinds Settings' <i>Which duties</i> takes in (<see cref="UI.Model.RecordLevels"/>, the duty's kind from the game's data:
    /// <see cref="GameData.Facts"/>, <see cref="UI.Model.DutyKinds.Of"/>).
    /// </summary>
    private bool RecordsHere()
    {
        var territory = Services.ClientState.TerritoryType;
        return InDuty && !PvpHere && !data.IsOccultCrescent(territory)
            && UI.Model.RecordLevels.Records(config.RecordLevel, UI.Model.DutyKinds.Of(data.Facts(territory)));
    }

    /// <summary>
    /// In PvP now (0.11.3: never recorded, uploaded or sent, whatever the settings; <see cref="Pvp"/>): Dalamud says so
    /// (<c>IClientState.IsPvP</c>, the Wolves' Den too), or the zone is PvP's by the game's data (<see cref="GameData.IsPvp"/>:
    /// its <c>IsPvpZone</c>, its duty's ContentType). Asked as a pull would start and every frame while one is recorded.
    /// </summary>
    public bool PvpHere => Services.ClientState.IsPvP || data.IsPvp(Services.ClientState.TerritoryType);

    private void OnUpdate(IFramework framework)
    {
        if (disposed) return;
        // What the game waited on (Stalls): the hooks' time since the last frame, this frame's, a long collection.
        Stalls.Took("reading the game's messages", hooks.TakeSpentMs());
        Stalls.CheckCollections();
        var started = Stalls.Start();
        try
        {
            Tick();
        }
        catch (Exception ex)
        {
            // A frame that can't be read is lost, not the pull, nor the game (and said once in a while, not every frame).
            if (DateTime.UtcNow - tickFailedAt > TimeSpan.FromSeconds(10))
            {
                Services.Log.Error(ex, "Raid Codex couldn't read this frame");
                tickFailedAt = DateTime.UtcNow;
            }
        }
        Stalls.End("the recorder's frame", started);
        try
        {
            // The hooks: on while a pull goes, the meter or anything else wants them, or the moments before a pull are kept;
            // the parser told who the party is, four times a second.
            var on = current != null || MeterWants || prePullOn || WantedByOthers();
            hooks.Set(on);
            if (on && Now >= nextParty) RefreshParty();
            // Your own recasts as you use an action, only while diagnostics are on.
            if (Diagnostics.On != diagListening)
            {
                diagListening = Diagnostics.On;
                if (diagListening) Combat.Add(diagSink);
                else Combat.Remove(diagSink);
            }
        }
        catch (Exception ex)
        {
            if (DateTime.UtcNow - tickFailedAt > TimeSpan.FromSeconds(10))
            {
                Services.Log.Error(ex, "Raid Codex couldn't set its hooks");
                tickFailedAt = DateTime.UtcNow;
            }
        }
    }

    private bool WantedByOthers()
    {
        if (HooksWanted is not { } wanted) return false;
        try
        {
            return wanted();
        }
        catch (Exception ex)
        {
            ListenerFailed(ex);
            return false;
        }
    }

    /// <summary>
    /// Out of a pull: in a duty a pull would be recorded in, the party's uses are kept (the last 30 seconds) and the countdown
    /// watched, for the pull's start (<c>combat.pre</c>, <c>combat.cd</c>); elsewhere they're let go of. Checked twice a second.
    /// </summary>
    private void WatchBeforePull()
    {
        var now = Now;
        if (now >= nextPrePullCheck)
        {
            nextPrePullCheck = now + 0.5;
            var want = RecordsThisDuty;
            if (want != prePullOn)
            {
                prePullOn = want;
                if (want) Combat.Add(prePull);
                else
                {
                    Combat.Remove(prePull);
                    prePull.Clear();
                    countdown.Clear();
                }
            }
        }
        if (!prePullOn) return;
        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentCountDownSettingDialog.Instance();
        if (agent == null) return;
        countdown.Frame(now, agent->Active, agent->TimeRemaining);
        // The countdown's agent as read ([verify]), as it starts and stops.
        // Noted as changed first, then written if there's room: a full log counts one line lost, not one a frame.
        if (Diagnostics.On && agent->Active != diagCountdown)
        {
            diagCountdown = agent->Active;
            if (Diagnostics.Room()) Diagnostics.Write("countdown", $"active {agent->Active} remaining {agent->TimeRemaining:0.000}");
        }
    }

    /// <summary>
    /// The party by entity ids (just you when alone; since 0.5.0 a cross-world party's group too: <see cref="PartyMembers"/>),
    /// for the parser: whose effects are the party's.
    /// </summary>
    private void RefreshParty()
    {
        nextParty = Now + 0.25;
        var n = PartyMembers.Ids(partyBuffer);
        // The tanks among them: a tank's DoT weighs less in the game's shared tick (CombatLists.TankDotShare).
        var tanks = 0;
        foreach (var m in PartyMembers.Read())
            if (tanks < tankBuffer.Length && Array.IndexOf(partyBuffer, m.EntityId, 0, n) >= 0 && data.Job(m.ClassJob).Role == 1)
                tankBuffer[tanks++] = m.EntityId;
        if (n == 0 && Services.Objects.LocalPlayer is { } me)
        {
            partyBuffer[n++] = me.EntityId;
            if (data.Job(me.ClassJob.RowId).Role == 1) tankBuffer[tanks++] = me.EntityId;
        }
        Combat.SetParty(partyBuffer.AsSpan(0, n), tankBuffer.AsSpan(0, tanks));
    }

    private void Tick()
    {
        // The server's clock against the computer's, each frame (a recording's startedAt to the millisecond; since 0.6.0).
        GameClock.Observe();
        // Released on time even at the title screen (a held pull is only in memory until then).
        if (held is { } h && Now >= h.Until) ReleaseHeld();
        if (!Services.ClientState.IsLoggedIn || Services.Objects.LocalPlayer == null)
        {
            wasInCombat = false;
            if (current != null) Finish(outcome ?? Outcome.Ended);
            return;
        }
        var combat = Services.Condition[ConditionFlag.InCombat];
        var began = combat && !wasInCombat;
        wasInCombat = combat;
        if (current == null)
        {
            WatchBeforePull();
            // The meter alone: the party's DoTs on the enemies for it to share a tick out by (in a pull they're read with the rest).
            if (combat && Combat.Listening) ReadDots();
            stopAsked = false;
            if (!combat && !FightGoesOn()) waitForCombatToEnd = false;
            if (!combat || waitForCombatToEnd) return;
            if (config.AutoRecord && RecordsHere()) Start(false);
            // Followed only from the pull: a plan opened (or read) mid-fight waits for the next one.
            else if (began && InDuty && WantsFollowing()) Start(true);
            return;
        }
        combat = combat || FightGoesOn();
        // PvP is never recorded (0.11.3): a pull that finds itself in it (the game saying so only after the pull began) is
        // let go of at once, never kept.
        if (!followOnly && PvpHere)
        {
            Finish(outcome ?? Outcome.Ended, pvp: true);
            return;
        }

        var t = Elapsed;
        try
        {
            Sample(t);
        }
        catch (Exception ex)
        {
            // A frame that can't be read is lost, never the end of the pull.
            if (DateTime.UtcNow - sampleFailedAt > TimeSpan.FromSeconds(10))
            {
                Services.Log.Error(ex, "Raid Codex couldn't read this frame");
                sampleFailedAt = DateTime.UtcNow;
            }
        }
        if (stopAsked)
        {
            waitForCombatToEnd = combat;
            Finish(outcome ?? Outcome.Ended, true);
            return;
        }
        if (combat && outcome == null)
        {
            outOfCombat = 0;
            return;
        }
        outOfCombat += Services.Framework.UpdateDelta.TotalSeconds;
        // A wipe or a clear ends it once combat is over; else a little after, or, with the whole
        // party down, once the game has had time to say it's a wipe (it says so at the fade-out).
        var wait = outcome == null && PartyDown() ? WipeWait : EndAfter;
        if (!combat && (outcome != null || outOfCombat >= wait)) Finish(outcome ?? (PartyDown() ? Outcome.Wipe : Outcome.Ended));
    }

    /// <summary>Would a pull starting here now be recorded (recording on, in a duty it records)?</summary>
    public bool RecordsThisDuty => config.AutoRecord && RecordsHere();

    /// <summary>Does the plan window want this pull followed (asked once, on the frame combat begins)?</summary>
    private bool WantsFollowing()
    {
        if (FollowWanted is not { } wanted) return false;
        try
        {
            return wanted();
        }
        catch (Exception ex)
        {
            ListenerFailed(ex);
            return false;
        }
    }

    /// <summary>A pull begins: recorded, or (<paramref name="follow"/>) only followed for the plan window.</summary>
    private void Start(bool follow)
    {
        // No full collection stops the game while the pull goes (since 0.7.9: QuietCollections).
        QuietCollections.PullBegan();
        ReleaseHeld();
        followOnly = follow;
        var territory = Services.ClientState.TerritoryType;
        if (territory != pullTerritory)
        {
            pullTerritory = territory;
            pullInZone = 0;
        }
        pullInZone++;
        onlyEngaged = data.IsFieldZone(territory);
        var duty = (data.Duty(territory) ?? new DutyInfo(data.PlaceName(territory), territory, 0)) with { Field = onlyEngaged };
        current = new RecordingBuilder(duty, pullInZone, DateTimeOffset.Now, config.RecordParty, version, data.Action, data.Status, data.Kinds, data.Item)
        {
            FrameStep = config.SmoothReplays ? RecordingBuilder.SmoothFrameEvery : RecordingBuilder.FrameEvery,
            FrameCap = config.SmoothReplays ? RecordingBuilder.SmoothMaxFrames : RecordingBuilder.MaxFrames,
            OwnRecast = data.OwnRecast,
        };
        current.SetParty(Party());
        if (Services.Objects.LocalPlayer is { } self) current.SetSelf(self.EntityId);
        // Your gear and attributes as the pull begins (since 0.5.0; guarded: none when it can't be read; a pull only followed keeps nothing).
        if (!follow) current.SetGear(GearReader.Read(data, Diagnostics));
        // The game's version and its server's time (since 0.6.0; the site's logs tell the patch and the same pull apart by them).
        if (!follow) current.SetGame(GameClock.Version(), GameClock.ServerTime());
        // The visit to the duty it's part of (since the dungeons round: the site shows a dungeon run boss by boss).
        var visit = RunFor(territory);
        if (!follow) current.SetRun(visit);
        // How hard the duty is (since the dungeons round): the level Which duties records it from, so the site keeps hard content's replays longer.
        if (!follow) current.SetLevel(UI.Model.RecordLevels.For(data.Facts(territory)));
        partyTouched.Clear();
        partyTouching.Clear();
        casting.Clear();
        partyCasting.Clear();
        outcome = null;
        outOfCombat = 0;
        nextWaymarks = 0;
        stopAsked = false;
        pullStart = Now;
        effectsAtStart = hooks.EffectsSeen;
        pullEnd = double.NaN;
        // What the party did in the 30 seconds before, and the countdown (a pull only followed keeps nothing).
        if (!follow)
        {
            var b = current;
            var before = prePull.Before(pullStart)
                .Select(u => (u.T, b.PartyId(u.Member) ?? 0, u.Action, u.Target == 0 ? 0 : b.Who(u.Target), (int)u.Flags))
                .Where(u => u.Item2 != 0)
                .ToList();
            b.PrePull(before, countdown.At(pullStart));
        }
        prePull.Clear();
        countdown.Clear();
        hooks.Enable();
        RefreshParty();
        if (Diagnostics.On) DiagnoseParty(current);
        // The party's own fight goes into the recording (a pull only followed keeps nothing).
        if (!follow) Combat.Add(sink);
        Tell(PullStarted);
        Sample(0);
        Services.Log.Information(follow ? $"Following {duty.Name}, pull {pullInZone}, for the plan (not recorded)" : $"Recording {duty.Name}, pull {pullInZone}");
    }

    /// <summary>Is everyone in the party down (a wipe on its way)?</summary>
    private static bool PartyDown()
    {
        var any = false;
        foreach (var m in PartyMembers.Read())
        {
            // Only those whose HP is known (the party list's, or near).
            if (m.EntityId is 0 or InvalidId || m.MaxHp == 0) continue;
            any = true;
            if (m.Hp > 0) return false;
        }
        return any ? true : Services.Objects.LocalPlayer is { IsDead: true };
    }

    /// <summary>The party (<see cref="PartyMembers"/>: the party list, a cross-world party's group, or just you), those with a known entity id.</summary>
    private List<Partier> Party()
    {
        var list = new List<Partier>();
        foreach (var m in PartyMembers.Read())
        {
            if (m.EntityId is 0 or InvalidId) continue;
            var (job, role) = data.Job(m.ClassJob);
            // Since 0.6.0 with their name, home world and level (the site's logs; never their content id).
            list.Add(new Partier(m.EntityId, job, role, m.MaxHp, m.Name, data.WorldName(m.HomeWorld), m.Level));
        }
        if (list.Count == 0 && Services.Objects.LocalPlayer is { } me)
        {
            var (job, role) = data.Job(me.ClassJob.RowId);
            list.Add(new Partier(me.EntityId, job, role, me.MaxHp, me.Name.TextValue, data.WorldName(me.HomeWorld.RowId), me.Level));
        }
        return list;
    }

    private void Finish(Outcome how, bool stopped = false, bool pvp = false)
    {
        var b = current;
        var follow = followOnly;
        if (b != null) pullEnd = Now;
        // A pull of half a minute and more with not one attack handed over: the game stopped giving them to the plugin
        // (its hook in place, nothing through it), so the pull has no hits, no damage and no numbers. Said, not guessed at.
        if (b != null && !follow && Now - pullStart >= 30 && hooks.EffectsSeen == effectsAtStart)
            Services.Log.Warning(hooks.Problem is { } why
                ? $"Raid Codex: this pull was recorded without a single attack ({why})"
                : $"Raid Codex: not one attack came through to the plugin this pull ({hooks.EffectsState()}), so it has no hits, damage or numbers. Please report it with this log.");
        current = null;
        QuietCollections.PullEnded();
        followOnly = false;
        Combat.Remove(sink);
        hooks.Set(MeterWants || prePullOn || WantedByOthers());
        // The uses kept before the next pull start from here (none of this one's).
        prePull.Clear();
        Diagnostics.Flush();
        if (b == null) return;
        Tell(PullEnded);
        var t = Elapsed;
        casting.Clear();
        partyCasting.Clear();
        outcome = null;
        // Only followed: let go of, never kept.
        if (follow) return;
        // In PvP (0.11.3): let go of, never kept, whatever its length.
        if (pvp)
        {
            NotKept = (Pvp.NotRecorded, DateTime.UtcNow);
            return;
        }
        // Too short: said at once. Whether any mechanic went off is a pass over every event, asked on
        // the save's worker (Keep), not here: on a long pull it stalled the game as the pull ended.
        if (t < RecordingBuilder.ShortestKept)
        {
            NotKept = ("That pull was too short to keep.", DateTime.UtcNow);
            return;
        }
        NotKept = null;
        // Ended without the game saying how: held a moment for its "duty complete".
        if (how == Outcome.Ended && !stopped)
        {
            held = (b, t, Now + HoldFor);
            return;
        }
        Keep(b, t, how);
    }

    /// <summary>A finished pull, written to the store.</summary>
    private void Keep(RecordingBuilder b, double t, Outcome how)
    {
        // The last word before it's saved (a pull held for its "duty complete" too): never a PvP duty's (0.11.3).
        if (Pvp.IsDuty(b.Duty.Territory, b.Duty.Content) || data.IsPvp(b.Duty.Territory))
        {
            NotKept = (Pvp.NotRecorded, DateTime.UtcNow);
            return;
        }
        // Only the game's own recasts are read here (the framework thread's to read); the rest of the
        // pull's finishing (helpers taken out of every frame, casts settled, the mechanics check) is
        // the worker's: on a long pull it took a frame of 50 ms or more and a burst of allocations
        // (the game stalled at each wipe: inputs dropped, people "teleporting"). Once a pull is no
        // longer `current` nothing else touches its builder.
        b.ReadOwnRecasts();
        var phase = b.Phase;
        // The phases as the builder counted them (the summary's phases, with its furthest phase), copied for the worker.
        var starts = b.PhaseStarts.ToArray();
        // The status lists, made on this thread (once) and only read on the worker.
        var fails = data.FailKinds;
        var dots = data.DotIds;
        // Written on a worker (a long pull is a big file); the window hears of it back on the framework thread.
        // Kept track of, so unloading waits for it rather than leaving it half done.
        saving.RemoveAll(x => x.IsCompleted);
        saving.Add(Task.Run(() =>
        {
            try
            {
                if (!b.HasMechanics())
                {
                    if (!disposed) Services.Framework.RunOnFrameworkThread(() => NotKept = ("No mechanics went off in that pull, so it wasn't kept.", DateTime.UtcNow));
                    return;
                }
                var recording = b.Finish(t, how);
                // Summed up before it's saved, and handed to the uploader before the store lists it (SummaryForUpload): once
                // listed the uploader may take it (it looks four times a second), and it would go without one.
                string? summary = null;
                try
                {
                    summary = PullSummary.Build(recording, phase, id => fails.TryGetValue(id, out var kind) ? kind : CombatLists.NotAFail, dots.ContainsKey, starts,
                        id => dots.TryGetValue(id, out var name) ? name : null)
                        .ToJsonString();
                }
                catch (Exception ex)
                {
                    Services.Log.Warning(ex, "Raid Codex couldn't sum the pull up");
                }
                Action<RecordingInfo>? handOver = null;
                if (summary is { } ready)
                    handOver = kept =>
                    {
                        try
                        {
                            SummaryForUpload?.Invoke(kept, ready);
                        }
                        catch (Exception ex)
                        {
                            Services.Log.Warning(ex, "Raid Codex couldn't hand the pull's summary to its upload");
                        }
                    };
                var info = store.Save(recording, handOver);
                if (disposed) return;
                Services.Framework.RunOnFrameworkThread(() => Guarded(() =>
                {
                    // Unloaded meanwhile: no one's listening any more.
                    if (disposed) return;
                    Kept?.Invoke(info);
                    if (summary != null) Summarised?.Invoke(info, summary);
                }));
            }
            catch (Exception ex)
            {
                Services.Log.Error(ex, "Raid Codex couldn't save the pull");
                if (!disposed) Services.Framework.RunOnFrameworkThread(() => NotKept = ("The pull couldn't be saved (see /xllog).", DateTime.UtcNow));
            }
        }));
    }

    // ---------------------------------------------------------------------------------------------
    // Every frame while a pull goes.

    private void Sample(double t)
    {
        var b = current!;
        var frame = b.WantsFrame(t) ? new Dictionary<int, (float, float, float)>() : null;
        var hp = frame != null ? new Dictionary<int, long>() : null;
        var tethers = tetherBuffer;
        tethers.Clear();
        partyTouching.Clear();
        var you = Services.Objects.LocalPlayer?.Position;
        var now = Now;
        b.BeginStatuses();
        Combat.BeginStatuses();
        foreach (var obj in Services.Objects)
        {
            if (obj == null || !obj.IsValid() || obj.EntityId is 0 or InvalidId) continue;
            var key = (ulong)obj.EntityId;
            int id;
            var member = false;
            var skipFrame = false;
            if (b.PartyId(key) is { } p)
            {
                id = p;
                member = true;
                // Whom they're fighting (the low half of a target's id is its entity id).
                if (onlyEngaged && (uint)obj.TargetObjectId is var aim and not (0 or InvalidId)) partyTouching.Add(aim);
            }
            else if (obj is IBattleNpc npc && npc.BattleNpcKind is BattleNpcSubKind.Combatant or HelperKind)
            {
                // A field zone: an enemy not in the party's fight is left out until it is (then kept).
                if (onlyEngaged && b.KnownActor(key) == null && !Engaged(b, npc, you)) continue;
                // Its name read only while it's needed (a new enemy, or one still nameless, at most once a second): reading it
                // makes a string.
                id = b.Actor(key, b.NeedsName(key, t) ? npc.Name.TextValue : string.Empty, npc.HitboxRadius, npc.BaseId, npc.NameId);
                var targetable = npc.IsTargetable && !npc.IsDead;
                if (targetable) b.SeenTargetable(id, npc.MaxHp);
                else b.SeenMaxHp(id, npc.MaxHp);
                b.Targetable(t, id, targetable);
                // Whom it's on (the low half of its target's id is the entity id; 0 none, or someone not in the recording).
                if (targetable) b.Aggro(t, id, (uint)npc.TargetObjectId is var aim and not (0 or InvalidId) ? b.Who(aim) : 0);
                var castingNow = ReadCast(b, t, id, npc);
                // Its facing and place every frame while it's at a mechanic (since 0.7.4: a rotation's steps, a helper's heading).
                b.Facing(t, id, npc.Position.X, npc.Position.Z, npc.Rotation, castingNow);
                // A helper never targetable yet has no place or HP in the frames (since 0.7.8): the pull's end takes out every
                // one never targetable anyway, and dozens a frame for a whole ultimate were tens of MB kept to the end.
                if (npc.BattleNpcKind == HelperKind && !b.EverTargetable(id)) skipFrame = true;
                else if (hp != null) hp[id] = npc.CurrentHp;
            }
            else continue;

            if (frame != null && !skipFrame) frame[id] = (obj.Position.X, obj.Position.Z, obj.Rotation);
            if (obj is ICharacter)
            {
                var chara = (Character*)obj.Address;
                if (chara == null) continue;
                foreach (var tether in chara->Vfx.Tethers)
                {
                    if (tether.Id == 0) continue;
                    if (member && onlyEngaged) partyTouching.Add(tether.TargetId.ObjectId);
                    var to = b.Who(tether.TargetId.ObjectId);
                    if (to != 0) tethers.Add((id, to, tether.Id));
                }
                if (member)
                {
                    b.Alive(t, id, chara->CharacterData.Health == 0 && chara->CharacterData.MaxHealth > 0);
                    if (hp != null) hp[id] = chara->CharacterData.Health;
                    b.Resources(t, id, (int)Math.Min(chara->CharacterData.Mana, int.MaxValue), chara->CharacterData.ShieldValue);
                    if (obj is IBattleChara)
                    {
                        ReadPartyCast(b, t, id, (BattleChara*)chara);
                        ReadStatuses(b, t, id, obj.EntityId, (BattleChara*)chara);
                    }
                }
                else if (obj is IBattleChara)
                {
                    // An enemy's own statuses (a boss's buff, a phase's marker) and the party's on it (DoTs, Reprisal);
                    // the party's DoTs for the parser too, from the same list in the same frame.
                    ReadStatuses(b, t, id, obj.EntityId, (BattleChara*)chara);
                    ReadDots(now, obj.EntityId, (BattleChara*)chara);
                }
            }
        }
        b.EndStatuses(t);
        Combat.EndStatuses(now);
        b.EndTargets(t);
        partyTouched.Clear();
        partyTouched.UnionWith(partyTouching);
        if (frame != null) b.Positions(t, frame, hp);
        b.Tethers(t, tethers);
        ReadGauge(b, t);
        if (t >= nextWaymarks)
        {
            nextWaymarks = t + 1;
            ReadWaymarks(b, t);
            ReadSigns(b, t);
            ReadHate(b, t);
        }
    }

    /// <summary>The limit break gauge: its units now and the most (bars × units a bar [verify]).</summary>
    private void ReadGauge(RecordingBuilder b, double t)
    {
        var lb = LimitBreakController.Instance();
        if (lb == null) return;
        b.LimitGauge(t, lb->CurrentUnits, lb->BarCount * lb->BarUnits);
        if (Diagnostics.On && (lb->CurrentUnits, lb->BarCount, lb->BarUnits) != diagGauge)
        {
            diagGauge = (lb->CurrentUnits, lb->BarCount, lb->BarUnits);
            if (Diagnostics.Room()) Diagnostics.Write("lb-gauge", $"units {lb->CurrentUnits} bars {lb->BarCount} barUnits {lb->BarUnits}");
        }
    }

    /// <summary>
    /// The recording player's target's enmity list (the game's own, as its party list's enmity shows it): each party member on
    /// it and their % of the top [verify: 0–100], highest first. Only for a target the recording knows.
    /// </summary>
    private void ReadHate(RecordingBuilder b, double t)
    {
        var ui = UIState.Instance();
        if (ui == null) return;
        var hate = &ui->Hate;
        if (Diagnostics.Room()) DiagnoseHate(hate);
        if (hate->HateTargetId is 0 or InvalidId || b.KnownActor(hate->HateTargetId) is not { } on) return;
        var n = 0;
        var count = Math.Clamp(hate->HateArrayLength, 0, hateBuffer.Length);
        var list = hate->HateInfo;
        for (var i = 0; i < count && i < list.Length; i++)
            if (list[i].EntityId is not (0 or InvalidId) && b.PartyId(list[i].EntityId) is { } who)
                hateBuffer[n++] = (who, Math.Clamp(list[i].Enmity, 0, 100));
        Array.Sort(hateBuffer, 0, n, HateOrder);
        b.Hate(t, on, hateBuffer.AsSpan(0, n));
    }

    private static readonly Comparer<(int Who, int Pct)> HateOrder = Comparer<(int Who, int Pct)>.Create((x, y) => y.Pct != x.Pct ? y.Pct.CompareTo(x.Pct) : x.Who.CompareTo(y.Who));

    /// <summary>The head signs (the party's target markers, by the game's 17 slots: the Marker sheet's rows in order) on anyone in the recording.</summary>
    private void ReadSigns(RecordingBuilder b, double t)
    {
        var marking = MarkingController.Instance();
        if (marking == null) return;
        signsBuffer.Clear();
        var markers = marking->Markers;
        if (Diagnostics.On) DiagnoseSigns(marking);
        for (var i = 0; i < markers.Length && i < SignsEvent.Count; i++)
        {
            var id = markers[i].ObjectId;
            if (id is 0 or InvalidId) continue;
            var who = b.Who(id);
            if (who != 0) signsBuffer[i] = who;
        }
        b.Signs(t, signsBuffer);
    }

    /// <summary>
    /// Is an enemy not yet recorded in the party's fight (asked in a field zone only)? It is when it
    /// targets one of the party, one of them targeted it or was tethered to it last frame, it's casting
    /// at one of them or tethered to one, or it can't be targeted (a helper casting the boss's
    /// mechanics) and is within <see cref="HelperNear"/> of you. Its hits on the party count too
    /// (<see cref="OnHit"/>). Once in, it stays in.
    /// </summary>
    private bool Engaged(RecordingBuilder b, IBattleNpc npc, System.Numerics.Vector3? you)
    {
        if (b.IsParty((uint)npc.TargetObjectId) || partyTouched.Contains(npc.EntityId)) return true;
        var chara = (Character*)npc.Address;
        if (chara == null) return false;
        var cast = ((BattleChara*)chara)->GetCastInfo();
        if (cast != null && cast->IsCasting && b.IsParty(cast->TargetId.ObjectId)) return true;
        foreach (var tether in chara->Vfx.Tethers)
            if (tether.Id != 0 && b.IsParty(tether.TargetId.ObjectId)) return true;
        return !npc.IsTargetable && you is { } me && Near(me, npc.Position);
    }

    /// <summary>Within <see cref="HelperNear"/> of each other, on the ground (height left out).</summary>
    private static bool Near(System.Numerics.Vector3 a, System.Numerics.Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return dx * dx + dz * dz <= HelperNear * HelperNear;
    }

    /// <summary>A cast that's begun since the last frame: recorded once, from when it began. Whether its cast bar is up.</summary>
    private bool ReadCast(RecordingBuilder b, double t, int id, IBattleNpc npc)
    {
        var bc = (BattleChara*)npc.Address;
        if (bc == null) return false;
        var cast = bc->GetCastInfo();
        if (cast == null || !cast->IsCasting || cast->ActionType != 1 || cast->ActionId == 0)
        {
            casting.Remove(id);
            return false;
        }
        var start = t - cast->CurrentCastTime;
        // The same cast while it goes (since 0.7.10: by its start alone, one read 0.3 s off was written again as a new
        // cast: Ihuykatumu's Wing of Lightning, every helper's twice). An enemy can't cast the same thing twice at once.
        if (casting.TryGetValue(id, out var had) && had.Action == cast->ActionId &&
            (Math.Abs(had.Start - start) < 0.3 || t < had.End - 0.05)) return true;
        casting[id] = (cast->ActionId, start, start + cast->TotalCastTime);
        var target = cast->TargetId.ObjectId is var tid and not 0 and not 0xE0000000 ? b.Who(tid) : 0;
        var loc = cast->TargetLocation;
        var aimed = loc.X != 0 || loc.Z != 0;
        // The caster's own facing as the cast began (since 0.7.10): the cast's own `Rotation` the game leaves at 0, so
        // until then every cast faced south, and a line or cone with no hit after it was drawn pointing the wrong way.
        b.Cast(Math.Max(0, start), id, cast->ActionId, cast->TotalCastTime, npc.Position.X, npc.Position.Z, npc.Rotation, target,
            aimed ? loc.X : null, aimed ? loc.Z : null, cast->Interruptible);
        if (Diagnostics.Room())
            Diagnostics.Write("enemy-cast", $"actor {npc.EntityId:X8} action {cast->ActionId} cast {cast->TotalCastTime:0.00} interruptible {cast->Interruptible} target {cast->TargetId.ObjectId:X8}");
        if (CastBegan is { } listeners)
        {
            try
            {
                listeners(cast->ActionId, t, cast->TotalCastTime - cast->CurrentCastTime);
            }
            catch (Exception ex)
            {
                ListenerFailed(ex);
            }
        }
        return true;
    }

    /// <summary>
    /// A party member's cast that's begun since the last frame (one with a cast bar: an instant isn't
    /// one): recorded once, from when it began, for the combat block (cancelled unless their action
    /// goes off by its end: the builder tells).
    /// </summary>
    private void ReadPartyCast(RecordingBuilder b, double t, int id, BattleChara* bc)
    {
        var cast = bc->GetCastInfo();
        if (cast == null || !cast->IsCasting || cast->ActionType != 1 || cast->ActionId == 0 || cast->TotalCastTime <= 0)
        {
            partyCasting.Remove(id);
            return;
        }
        var start = t - cast->CurrentCastTime;
        if (partyCasting.TryGetValue(id, out var had) && had.Action == cast->ActionId && Math.Abs(had.Start - start) < 0.3) return;
        partyCasting[id] = (cast->ActionId, start);
        b.PartyCast(Math.Max(0, start), id, cast->ActionId, cast->TotalCastTime);
    }

    /// <summary>
    /// Someone's statuses this frame (a party member's, an enemy's): each new one is classed by whose
    /// it is (an enemy's, a helper's or no one's: a status event; the party's: a combat row; anyone
    /// else's: neither), one already on is checked for stacks and being put on again, and those gone
    /// are recorded as gone. Only a new one's source is looked into.
    /// </summary>
    private void ReadStatuses(RecordingBuilder b, double t, int on, uint onEntity, BattleChara* chara)
    {
        // The field itself, not the virtual GetStatusManager (never a call through the game's table).
        var sm = &chara->StatusManager;
        b.StatusesOf(on);
        var list = sm->Status;
        for (var i = 0; i < list.Length; i++)
        {
            var id = (uint)list[i].StatusId;
            if (id == 0) continue;
            var from = list[i].SourceObject.ObjectId;
            if (from == InvalidId) from = 0;
            if (b.StatusKnown(t, on, id, from, list[i].Param, list[i].RemainingTime)) continue;
            var (kind, source, member) = StatusSource(b, from);
            // On an enemy only the party's are kept, and the enemies' own; on the party, as ever.
            var action = kind == StatusFrom.Party ? Combat.ActionFor(onEntity, id, member) : 0;
            b.StatusGained(t, on, id, from, kind, source, list[i].Param, list[i].RemainingTime, action);
            // The Raise status's source on someone down, and Weakness's or Brink's ([verify] the raiser; no one or the member).
            if ((data.Kinds.RaiseStatus(id) || data.Kinds.Weakness(id) > 0) && Diagnostics.Room())
                Diagnostics.Write("status", $"on {onEntity:X8} {NameOf(onEntity)} status {id} {data.StatusName(id)} source {list[i].SourceObject.ObjectId:X8} {NameOf(list[i].SourceObject.ObjectId)} kind {kind} param {list[i].Param} left {list[i].RemainingTime:0.0} hp {((Character*)chara)->CharacterData.Health}");
        }
    }

    /// <summary>
    /// With no pull going and the meter listening in combat: the party's DoTs on every enemy (the
    /// combatants a pull's frame reads), four times a second, for the parser to share out a tick that
    /// names no one (<see cref="CombatParser.StatusOn"/>).
    /// </summary>
    private void ReadDots()
    {
        var now = Now;
        if (now < nextDots) return;
        nextDots = now + 0.25;
        Combat.BeginStatuses();
        foreach (var obj in Services.Objects)
        {
            if (obj is not IBattleNpc npc || npc.BattleNpcKind != BattleNpcSubKind.Combatant || npc.EntityId is 0 or InvalidId) continue;
            var bc = (BattleChara*)npc.Address;
            if (bc != null) ReadDots(now, npc.EntityId, bc);
        }
        Combat.EndStatuses(now);
    }

    /// <summary>
    /// An enemy's statuses the party put on, for the parser (it keeps the jobs' DoTs): each with the
    /// party member it's from (a pet's or summon's owner).
    /// </summary>
    private void ReadDots(double now, uint onEntity, BattleChara* chara)
    {
        Combat.StatusesOf(onEntity);
        var list = chara->StatusManager.Status;
        for (var i = 0; i < list.Length; i++)
        {
            var id = (uint)list[i].StatusId;
            if (id == 0 || !data.IsDot(id)) continue;
            var from = list[i].SourceObject.ObjectId;
            if (from is 0 or InvalidId) continue;
            var member = Combat.IsParty(from) ? from : PetOwner(from);
            if (member != 0) Combat.StatusOn(now, onEntity, id, member);
        }
    }

    /// <summary>The party member whose pet or summon this is (0 for none), looked up once and kept.</summary>
    private uint PetOwner(uint entity)
    {
        if (petOwners.TryGetValue(entity, out var owner)) return owner;
        if (petOwners.Count > 256) petOwners.Clear();
        owner = Services.Objects.SearchByEntityId(entity) is IBattleNpc npc && npc.OwnerId is not (0 or InvalidId) && Combat.IsParty(npc.OwnerId)
            ? npc.OwnerId
            : 0;
        petOwners[entity] = owner;
        return owner;
    }

    /// <summary>
    /// Who put a status on: no one (an enemy's kind, source 0), the party (a member, or their pet or
    /// summon: that member), an enemy or a helper (its number), or another player or someone else's pet
    /// (not kept). One gone from the game already is no one. With the party member's entity id.
    /// </summary>
    private static (StatusFrom Kind, int Source, uint Member) StatusSource(RecordingBuilder b, uint src)
    {
        if (src is 0 or InvalidId) return (StatusFrom.Enemy, 0, 0);
        if (b.PartyId(src) is { } member) return (StatusFrom.Party, member, src);
        if (b.KnownActor(src) is { } known) return (StatusFrom.Enemy, known, 0);
        var obj = Services.Objects.SearchByEntityId(src);
        if (obj == null) return (StatusFrom.Enemy, 0, 0);
        if (obj is IBattleNpc npc && npc.OwnerId is not (0 or InvalidId))
            return b.PartyId(npc.OwnerId) is { } owner ? (StatusFrom.Party, owner, npc.OwnerId) : (StatusFrom.Other, 0, 0);
        if (obj is IBattleNpc enemy && enemy.BattleNpcKind is BattleNpcSubKind.Combatant or BattleNpcSubKind.BNpcPart or HelperKind)
            return (StatusFrom.Enemy, b.Actor(src, enemy.Name.TextValue, enemy.HitboxRadius, enemy.BaseId, enemy.NameId), 0);
        return (StatusFrom.Other, 0, 0);
    }

    // ---------------------------------------------------------------------------------------------
    // Diagnostics (Settings → Recording → Diagnostics): the raw values, only while it's on.

    /// <summary>Where a diagnostics line is: the zone (its name read once a zone), the pull going on and how far into it.</summary>
    private (uint, string, int, double) DiagnosticsContext()
    {
        var territory = Services.ClientState.TerritoryType;
        if (territory != diagTerritory)
        {
            diagTerritory = territory;
            diagZone = data.Duty(territory)?.Name ?? data.PlaceName(territory);
        }
        return (territory, diagZone, current?.Pull ?? 0, current != null ? Elapsed : double.NaN);
    }

    /// <summary>A name for a diagnostics line (the object table's; "?" for someone not in it).</summary>
    private static string NameOf(uint entityId) =>
        entityId is 0 or InvalidId ? "-" : Services.Objects.SearchByEntityId(entityId) is { } o ? o.Name.TextValue : "?";

    /// <summary>The party as a pull begins: each member's entity id, name, job and number in the recording (what the other lines' ids are).</summary>
    private void DiagnoseParty(RecordingBuilder b)
    {
        var text = new System.Text.StringBuilder();
        text.Append(' ').Append(PartyMembers.From switch { PartyFrom.List => "list", PartyFrom.CrossWorld => "cross-world", _ => "alone" });
        foreach (var m in PartyMembers.Read())
            if (m.EntityId is not (0 or InvalidId))
                text.Append(System.FormattableString.Invariant($" [{m.EntityId:X8} {m.Name} {data.Job(m.ClassJob).Item1} #{b.PartyId(m.EntityId) ?? 0}]"));
        if (text.Length == 0 && Services.Objects.LocalPlayer is { } me)
            text.Append(System.FormattableString.Invariant($" [{me.EntityId:X8} {me.Name.TextValue} #{b.PartyId(me.EntityId) ?? 0}]"));
        Diagnostics.Write("party", $"you {Services.Objects.LocalPlayer?.EntityId ?? 0:X8}{text}");
    }

    /// <summary>The enmity list as the game has it ([verify]: your target's, % of the top), every entry, once a second.</summary>
    private void DiagnoseHate(Hate* hate)
    {
        var text = new System.Text.StringBuilder();
        var list = hate->HateInfo;
        for (var i = 0; i < list.Length && i < Math.Max(0, hate->HateArrayLength); i++)
            text.Append(System.FormattableString.Invariant($" [{list[i].EntityId:X8} {list[i].Enmity}]"));
        Diagnostics.Write("hate", $"target {hate->HateTargetId:X8} length {hate->HateArrayLength}{text}");
    }

    /// <summary>The head signs' 17 slots as the game has them ([verify] their order), when any changed.</summary>
    private void DiagnoseSigns(MarkingController* marking)
    {
        var markers = marking->Markers;
        var changed = false;
        for (var i = 0; i < markers.Length && i < diagSigns.Length; i++)
        {
            ulong id = markers[i].ObjectId;
            if (id == diagSigns[i]) continue;
            diagSigns[i] = id;
            changed = true;
        }
        if (!changed) return;
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < markers.Length && i < diagSigns.Length; i++)
            if (markers[i].ObjectId is not (0 or InvalidId))
                text.Append(System.FormattableString.Invariant($" [{i} {markers[i].ObjectId:X8} {NameOf(markers[i].ObjectId)}]"));
        Diagnostics.Write("signs", $"slots{(text.Length == 0 ? " none" : text.ToString())}");
    }

    /// <summary>
    /// Diagnostics' listener: as you use an action, your recast for it as the game has it then (ActionManager: the recast and
    /// how far into it, the adjusted recast [verify: ms, traits at the synced level], the most and current charges), with the
    /// sheet's. Listens to the parser only while diagnostics are on.
    /// </summary>
    private sealed class DiagnosticsSink : ICombatSink
    {
        private readonly FightRecorder recorder;

        public DiagnosticsSink(FightRecorder recorder) => this.recorder = recorder;

        public void Used(double t, uint member, uint caster, uint action)
        {
        }

        public void Effect(in PartyEffect e)
        {
        }

        public void Taken(in TakenHit e)
        {
        }

        public void Tick(in TickEvent e, ReadOnlySpan<TickShare> shares)
        {
        }

        public void Use(in PartyUse u)
        {
            var diag = recorder.Diagnostics;
            if (!diag.On || (u.Flags & (UseFlags.Item | UseFlags.Pet)) != 0) return;
            try
            {
                if (Services.Objects.LocalPlayer is not { } me || u.Caster != me.EntityId) return;
                var am = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance();
                if (am == null) return;
                var id = u.Action;
                const FFXIVClientStructs.FFXIV.Client.Game.ActionType Act = FFXIVClientStructs.FFXIV.Client.Game.ActionType.Action;
                var sheet = recorder.data.Action(id);
                diag.Write("own-recast", $"action {id} {sheet?.Name} recast {am->GetRecastTime(Act, id):0.000} elapsed {am->GetRecastTimeElapsed(Act, id):0.000} adjusted {FFXIVClientStructs.FFXIV.Client.Game.ActionManager.GetAdjustedRecastTime(Act, id, true)} ms maxCharges {FFXIVClientStructs.FFXIV.Client.Game.ActionManager.GetMaxCharges(id, 0)} charges {am->GetCurrentCharges(id)} sheet recast {sheet?.Recast ?? 0:0.0} cdg {sheet?.CooldownGroup ?? 0} cdg2 {sheet?.CooldownGroup2 ?? 0} sheet charges {sheet?.Charges ?? 0}");
            }
            catch (Exception)
            {
                // Never into the game: the line is lost.
            }
        }
    }

    private static readonly string[] MarkNames = WaymarksEvent.Names;

    private static void ReadWaymarks(RecordingBuilder b, double t)
    {
        var marking = MarkingController.Instance();
        if (marking == null) return;
        var marks = new Dictionary<string, (float, float)>();
        var markers = marking->FieldMarkers;
        for (var i = 0; i < markers.Length && i < MarkNames.Length; i++)
            if (markers[i].Active) marks[MarkNames[i]] = (markers[i].Position.X, markers[i].Position.Z);
        b.Waymarks(t, marks);
    }

    // ---------------------------------------------------------------------------------------------
    // From the hooks (on the framework thread).

    /// <summary>
    /// An action landed: an enemy's (a party member's own aren't kept here: they're the combat
    /// block's), facing <paramref name="rotation"/> (the action's own, from the message; the caster's
    /// facing only if that isn't a number), with what it did to each party member it hit (the damage,
    /// the hit's flags, their HP before: <see cref="Effects.Taken"/>).
    /// </summary>
    private readonly HitIntake.Lists hitLists = new();

    internal void OnHit(uint casterId, Character* caster, float hitX, float hitZ, float rotation, uint action, EffectBatch hit)
    {
        if (disposed) return;
        var b = current;
        if (b == null || casterId is 0 or InvalidId || b.IsParty(casterId)) return;
        // Lists reused hit after hit (since 0.7.8): the builder only reads them, and everything here is on the framework thread.
        var lists = hitLists;
        HitIntake.Collect(hit, b, lists);
        var targets = lists.Targets;
        var src = b.KnownActor(casterId);
        if (src == null)
        {
            // A caster the frames haven't met (a helper come and gone between them): an enemy's, never a pet or a summon
            // (theirs are the party's own actions). One that hurt the party is kept whatever the game says it is (a pet never hurts it),
            // and when the game has no object for it at all (HitIntake.TakeUnmet): before, its hit was dropped whole.
            var has = caster != null;
            var npc = has && caster->GameObject.ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.BattleNpc;
            var owned = has && caster->GameObject.OwnerId is not (0 or InvalidId);
            var near = has && onlyEngaged && targets.Count == 0
                && Services.Objects.LocalPlayer?.Position is { } you && Near(you, caster->GameObject.Position);
            if (!HitIntake.TakeUnmet(has, npc, has ? caster->GameObject.SubKind : (byte)0, owned, near, lists, onlyEngaged)) return;
            src = has
                ? b.Actor(casterId, string.Empty, caster->GameObject.HitboxRadius, caster->GameObject.BaseId)
                : b.Actor(casterId, string.Empty, 0, 0);
        }
        float x = hitX, z = hitZ, rot = float.IsFinite(rotation) ? rotation : 0;
        if (caster != null)
        {
            x = caster->GameObject.Position.X;
            z = caster->GameObject.Position.Z;
            if (!float.IsFinite(rotation)) rot = caster->GameObject.Rotation;
        }
        var t = Elapsed;
        b.Hit(t, src.Value, action, x, z, rot, hitX, hitZ, targets, lists.Damage, lists.Fx, lists.Hp, lists.Shield, lists.X, lists.Z);
        if (HitLanded is { } listeners)
        {
            try
            {
                listeners(action, t);
            }
            catch (Exception ex)
            {
                ListenerFailed(ex);
            }
        }
    }

    /// <summary>
    /// A head marker appeared over someone: a party member, or an enemy or helper (a rotation's "clockwise" over the boss; since
    /// 0.7.4 also over a helper the frames haven't met yet, come and gone between them, taken in as <see cref="OnHit"/> takes one),
    /// with the one the game says it points at (<paramref name="targetId"/>, [verify]: the message's second argument, BossMod's).
    /// </summary>
    internal void OnMarker(uint entityId, uint icon, uint targetId)
    {
        if (disposed) return;
        var b = current;
        if (b == null || entityId is 0 or InvalidId) return;
        var on = b.Who(entityId);
        if (on == 0 && EnemyNotSeen(b, entityId) is { } added) on = added;
        if (on == 0) return;
        var target = targetId is 0 or InvalidId ? 0 : b.Who(targetId);
        b.Marker(Elapsed, on, icon, target);
    }

    /// <summary>
    /// An enemy or helper the recording hasn't met (a marker over it came between frames): taken in when it's a combatant or a part
    /// of one, no one's pet, and (in a field zone) within <see cref="HelperNear"/> of you; else 0.
    /// </summary>
    private int? EnemyNotSeen(RecordingBuilder b, uint entityId)
    {
        if (Services.Objects.SearchByEntityId(entityId) is not IBattleNpc npc) return null;
        if (npc.BattleNpcKind is not (BattleNpcSubKind.Combatant or BattleNpcSubKind.BNpcPart or HelperKind)) return null;
        if (npc.OwnerId is not (0 or InvalidId)) return null;
        if (onlyEngaged && !(Services.Objects.LocalPlayer?.Position is { } you && Near(you, npc.Position))) return null;
        return b.Actor(entityId, npc.Name.TextValue, npc.HitboxRadius, npc.BaseId, npc.NameId);
    }

    /// <summary>
    /// The game said someone's cast stopped (actor control 15): told to the meter (<see cref="CastStopped"/>), and to the pull's
    /// recording (a party member's cast marked so, an enemy's a <c>cancel</c> event: <see cref="RecordingBuilder.Cancel"/>).
    /// </summary>
    internal void OnCancel(uint entityId, uint action, bool interrupted)
    {
        if (disposed || entityId is 0 or InvalidId) return;
        if (CastStopped is { } listeners)
        {
            try
            {
                listeners(entityId, action, interrupted);
            }
            catch (Exception ex)
            {
                ListenerFailed(ex);
            }
        }
        var b = current;
        if (b == null) return;
        var who = b.Who(entityId);
        if (who != 0) b.Cancel(Elapsed, who, action, interrupted);
    }

    /// <summary>The arena changed.</summary>
    internal void OnMapEffect(byte index, uint state)
    {
        if (!disposed) current?.MapEffect(Elapsed, index, state);
    }

    /// <summary>A pull is going on, recorded or followed (the hooks read nothing otherwise).</summary>
    internal bool Listening => current != null && !disposed;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            // The game's functions are let go of first, whatever happens after.
            Guarded(hooks.Dispose);
            Guarded(QuietCollections.PullEnded);
            Guarded(() => Services.Framework.Update -= OnUpdate);
            Guarded(() => Services.DutyState.DutyWiped -= OnWiped);
            Guarded(() => Services.DutyState.DutyCompleted -= OnCompleted);
            Guarded(() => Services.ClientState.TerritoryChanged -= OnTerritoryChanged);
            Guarded(() => Combat.Remove(prePull));
            Guarded(() => Combat.Remove(diagSink));
            Guarded(PartyMembers.Reset);
        }
        finally
        {
            // Unloaded (an update, a reload) mid-pull, or just after one: what was recorded is kept, written now,
            // and the pulls still being written are waited for (a few seconds at most).
            SaveNow(held is { } h ? (h.B, h.T) : null);
            held = null;
            if (current is { } b)
            {
                current = null;
                // A pull only followed is never kept.
                if (!followOnly) SaveNow((b, Elapsed));
                followOnly = false;
            }
            try
            {
                Task.WaitAll(saving.ToArray(), TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // A save that failed has said so already.
            }
            // What diagnostics gathered, written (a moment at most), and off.
            Guarded(Diagnostics.Dispose);
        }
    }

    private void SaveNow((RecordingBuilder B, double T)? pull)
    {
        if (pull is not { } p) return;
        try
        {
            if (p.B.Worthwhile(p.T)) store.Save(p.B.Finish(p.T, Outcome.Ended));
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Raid Codex couldn't save the pull while unloading");
        }
    }
}
