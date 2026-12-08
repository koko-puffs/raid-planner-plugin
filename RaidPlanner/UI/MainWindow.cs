using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using RaidPlanner.Core;
using RaidPlanner.Core.Meter;
using RaidPlanner.Game;
using static RaidPlanner.UI.Theme;

namespace RaidPlanner.UI;

/// <summary>
/// The plugin's main window, in Ready Check (the mock-ups' "The plugin"; 0.8.0's plug-main and plug-setup). Its tabs
/// along the top (Home · Pulls · Settings, Open the Raid Codex quiet at their right): Home (what the plugin's doing
/// and a chip per main part, the latest pull in a sentence, the night's earlier pulls; while a pull is recorded, the
/// ember card with its clock and the plan's step), Pulls (every kept pull by night) and a pull (its sentence, its
/// strip, its upload, what happened), and Settings. A fresh install opens the setup guide instead, five steps with no
/// tabs. Dalamud's title bar is kept.
/// </summary>
public sealed partial class MainWindow : Window, IDisposable
{
    private enum Screen
    {
        Home,
        Pull,
        Settings,

        /// <summary>Every kept pull (0.8.0: the Pulls tab).</summary>
        Pulls,

        /// <summary>The first-time setup guide (0.8.0): five steps, no tabs.</summary>
        Setup,
    }

    private readonly Configuration config;
    private readonly RecordingStore store;
    private readonly FightRecorder recorder;
    private readonly SiteSession site;
    private readonly PlanService plans;
    private readonly Uploads uploads;

    /// <summary>Upload my logs (since 0.6.0): Settings shows how it goes.</summary>
    private readonly LogUploader logs;
    private readonly Fonts fonts;
    private readonly FileDialogManager dialogs = new();
    private readonly List<Action> later = new();
    private Screen screen;

    /// <summary>The pull open on its own screen (by its file).</summary>
    private string? openFile;

    private DateTime dialogFailedAt;
    private DateTime drawFailedAt;

    public MainWindow(Configuration config, RecordingStore store, FightRecorder recorder, SiteSession site, PlanService plans, Uploads uploads, LogUploader logs,
        Fonts fonts)
        : base("Raid Codex###RaidPlannerMain")
    {
        this.config = config;
        this.store = store;
        this.recorder = recorder;
        this.site = site;
        this.plans = plans;
        this.uploads = uploads;
        this.logs = logs;
        this.fonts = fonts;
        Txt.Fonts = fonts;

        Size = Theme.Units(FirstSize);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = Limits.Within(Vector2.Zero, UiScale.WasTotal);
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        // Escape never closes it: the plugin reads no keys (CLAUDE.md), and Escape can be the player's own bind.
        RespectCloseHotkey = false;
        dialogs.AddedWindowFlags = ImGuiWindowFlags.NoCollapse;
    }

    /// <summary>Opens the window on Home.</summary>
    public void ShowMain()
    {
        Dismiss();
        LeaveSetup();
        screen = Screen.Home;
        IsOpen = true;
    }

    /// <summary>Opens Settings (Dalamud's cog, /raidcodex settings).</summary>
    public void ShowSettings()
    {
        Dismiss();
        LeaveSetup();
        settingsFrom = Screen.Home;
        screen = Screen.Settings;
        settingsQuery = string.Empty;
        IsOpen = true;
    }

    /// <summary>Opens Settings on Account (the plan window's Link your account).</summary>
    public void ShowAccount()
    {
        Dismiss();
        LeaveSetup();
        settingsFrom = Screen.Home;
        screen = Screen.Settings;
        settingsTab = SettingsTab.Account;
        settingsQuery = string.Empty;
        IsOpen = true;
    }

    /// <summary>Opens the first-time setup guide on its first step (a fresh install, Settings → Features' Run the setup guide).</summary>
    public void ShowSetup()
    {
        Dismiss();
        setupStep = 0;
        screen = Screen.Setup;
        IsOpen = true;
    }

    /// <summary>Opens the Pulls tab.</summary>
    public void ShowPulls()
    {
        Dismiss();
        LeaveSetup();
        screen = Screen.Pulls;
        IsOpen = true;
    }

    /// <summary>Opens a pull's own screen.</summary>
    public void ShowPull(RecordingInfo info)
    {
        Dismiss();
        LeaveSetup();
        openFile = info.File;
        screen = Screen.Pull;
        IsOpen = true;
    }

    /// <summary>The setup guide waits for the game: on the title screen the window isn't drawn while it's open on the guide.</summary>
    public override bool DrawConditions() => screen != Screen.Setup || Services.ClientState.IsLoggedIn;

    public override void OnClose()
    {
        // Stepping aside for Arrange windows isn't closing: the guide stays where it was (not yet Done), and Settings
        // on its page, to come back to after Done or Cancel.
        if (steppingAside)
        {
            steppingAside = false;
            Dismiss();
            return;
        }
        // Closing the guide is skipping it, with what's been picked so far (it can be run again from Settings).
        LeaveSetup();
        settingsTab = SettingsTab.Features;
        settingsQuery = string.Empty;
        Dismiss();
    }

    /// <summary>Closes the window for Arrange windows (it would cover the windows), to come back as it was after.</summary>
    public void StepAside()
    {
        if (!IsOpen) return;
        steppingAside = true;
        IsOpen = false;
    }

    private bool steppingAside;

    /// <summary>
    /// Leaving the guide for another screen (a command, Dalamud's buttons, the server info bar) or closing it: it's
    /// Done, so it doesn't open again at every load (it can be run again from Settings).
    /// </summary>
    private void LeaveSetup()
    {
        if (screen == Screen.Setup) MarkSetupDone();
    }

    /// <summary>The plugin unloads: a send under way is stopped by the site session (it won't mark or say anything after).</summary>
    public void Dispose()
    {
        Dismiss();
    }

    /// <summary>
    /// Arrange windows (0.8.0, set by the plugin): every overlay shown at once on the game's screen to drag into place,
    /// with Done, Cancel and Reset places (the setup guide's fourth step, Settings → Windows).
    /// </summary>
    public Action? StartArrange { get; set; }

    /// <summary>Arrange windows is on (set by the plugin).</summary>
    public Func<bool>? Arranging { get; set; }

    /// <summary>Shows or hides the plan window (set by the plugin).</summary>
    public Action? TogglePlanWindow { get; set; }

    /// <summary>Is the plan window open (set by the plugin), so its button says Show or Hide.</summary>
    public Func<bool>? PlanWindowOpen { get; set; }

    /// <summary>The meter's numbers (set by the plugin), for Settings → Meter's kept fights.</summary>
    public Func<IMeterSource?>? Meter { get; set; }

    /// <summary>Why the meter stopped, if it did (set by the plugin): said in a warning box on Settings → Meter.</summary>
    public Func<string?>? MeterProblem { get; set; }

    /// <summary>The meter's sample fight is on (set by the plugin), so Settings → Meter's button says Stop the sample.</summary>
    public Func<bool>? SampleOn { get; set; }

    /// <summary>A real fight is on, which would end a sample at once (set by the plugin): the button waits.</summary>
    public Func<bool>? SampleWaits { get; set; }

    /// <summary>Starts or stops the meter's sample fight (set by the plugin).</summary>
    public Action? ToggleSample { get; set; }

    public override void PreDraw()
    {
        var vp = ImGui.GetMainViewport().Size;
        if (!firstSizeFitted)
        {
            // The first size could be wider or taller than the screen, with the footer off it (Size is in Dalamud's units).
            firstSizeFitted = true;
            var units = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            if (vp.X > 0 && vp.Y > 0 && units > 0 && Size is { } size)
                Size = new Vector2(MathF.Min(size.X, vp.X * CssLimits.ScreenShare / units), MathF.Min(size.Y, vp.Y * 0.9f / units));
        }
        // Dalamud sizes the window from Size after this, so a size is given there for one frame (as the plan window's PutAt does).
        if (sizedOnce)
        {
            sizedOnce = false;
            SizeCondition = ImGuiCond.FirstUseEver;
        }
        if (follower.Resize(lastSize, vp) is { } resized)
        {
            // The windows' size moved (Settings → Windows → Size): it grows or shrinks with it.
            Size = resized;
            SizeCondition = ImGuiCond.Always;
            sizedOnce = true;
        }
        // At least 1040 wide (Settings' sidebar beside its pages), never wider or taller than the screen allows; at the
        // scale its size is from (until it's drawn, ImGui's from last time: the follower grows it after).
        SizeConstraints = Limits.Within(vp, follower.Seen);
        Theme.PushFrame();
    }

    private bool firstSizeFitted;

    /// <summary>
    /// Its size the first time it opens (CSS px): wide enough for Settings' sidebar and its pages side by side, the meter's
    /// preview beside its settings (since 0.8.1; it was 560 × 800).
    /// </summary>
    private static readonly Vector2 FirstSize = new(1040, 880);

    /// <summary>Its smallest and largest size (CSS px): never narrower than it first opens (since 0.8.1; it was 460 wide), as far as the screen allows.</summary>
    private static readonly CssLimits Limits = new(new Vector2(1040, 520), new Vector2(2400, 2400));

    /// <summary>Grows or shrinks it with the windows' size (Settings → Windows → Size).</summary>
    private readonly ScaleFollower follower = new();

    /// <summary>Size was set for one frame (the windows' size moved): back to FirstUseEver on the next.</summary>
    private bool sizedOnce;

    /// <summary>The window's size as last drawn (screen px).</summary>
    private Vector2 lastSize;

    public override void PostDraw()
    {
        Theme.Pop();
        // Outside the window's own catch: a fault here would turn off the plugin's whole interface.
        try
        {
            dialogs.Draw();
        }
        catch (Exception ex)
        {
            if (DateTime.UtcNow - dialogFailedAt > TimeSpan.FromSeconds(10))
            {
                Services.Log.Error(ex, "Raid Codex's file dialog failed");
                dialogFailedAt = DateTime.UtcNow;
            }
        }
    }

    public override void Draw()
    {
        lastSize = ImGui.GetWindowSize();
        Kit.ResetFrame();
        Frame.ResetFrame();
        Theme.PushInside();
        try
        {
            using (fonts.Push(Face.Sans, 14))
            {
                Frame.Window();
                Kit.Blocked = confirm != null;
                try
                {
                    switch (screen)
                    {
                        case Screen.Settings:
                            DrawSettings();
                            break;
                        case Screen.Pull when openFile != null && store.Find(openFile) is { } info:
                            DrawPull(info);
                            break;
                        case Screen.Pulls:
                            DrawPulls();
                            break;
                        case Screen.Setup:
                            DrawSetup();
                            break;
                        default:
                            screen = Screen.Home;
                            DrawHome();
                            break;
                    }
                }
                finally
                {
                    Frame.Unwind();
                    Frame.DrawToast();
                    Kit.Blocked = false;
                    DrawConfirm();
                }
            }
        }
        catch (Exception ex)
        {
            // Said now and then, not every frame (Dalamud's own catch would log it sixty times a second).
            if (DateTime.UtcNow - drawFailedAt > TimeSpan.FromSeconds(10))
            {
                drawFailedAt = DateTime.UtcNow;
                Services.Log.Error(ex, "Raid Codex's window couldn't draw");
            }
        }
        finally
        {
            Theme.Pop();
        }

        if (later.Count > 0)
        {
            var actions = later.ToArray();
            later.Clear();
            foreach (var a in actions)
            {
                try
                {
                    a();
                }
                catch (Exception ex)
                {
                    Services.Log.Error(ex, "Raid Codex action failed");
                    Notify("Something went wrong (see /xllog)", ToastKind.Bad);
                }
            }
        }
    }

    /// <summary>Runs after this frame's drawing is finished.</summary>
    private void Later(Action action) => later.Add(action);

    /// <summary>A toast: it worked, it didn't, or news (with its icon), and at most one action.</summary>
    private static void Notify(string text, ToastKind kind = ToastKind.News, Icon? icon = null, string? action = null, Action? onAction = null) =>
        Frame.Toast(text, kind, icon, action, onAction);

    // ---------------------------------------------------------------------------------------------
    // The tabs along the top (0.8.0): Home · Pulls · Settings, on every screen but the setup guide.

    private static readonly TabSpec[] NavTabSpecs = { new("Home", Icon.House), new("Pulls", Icon.List), new("Settings", Icon.Sliders) };

    /// <summary>
    /// The window's tabs (Home, Pulls, Settings), drawn first in a screen's header with the rule under them across
    /// the window; a pull is the Pulls tab's. Picking one opens it.
    /// </summary>
    private void NavTabs()
    {
        var at = Kit.At;
        var current = screen switch
        {
            Screen.Pulls or Screen.Pull => 1,
            Screen.Settings => 2,
            _ => 0,
        };
        var size = Kit.TabsWidth(NavTabSpecs, TabSize.Md) <= Kit.Width ? TabSize.Md : TabSize.Sm;
        var picked = Kit.Tabs("##nav", at, NavTabSpecs, current, size, true, Kit.Width);
        var rowH = S(size == TabSize.Md ? H : HSm);
        // Open the Raid Codex, quiet, at the row's right: in words where they fit, else its icon, else not at all.
        const string site = "Open the Raid Codex";
        var room = Kit.Width - Kit.TabsWidth(NavTabSpecs, size) - S(12);
        var siteW = Kit.ButtonWidth(site, BtnSize.Sm, Icon.ExternalLink, Btn.Quiet);
        var siteAt = new Vector2(at.X + Kit.Width, at.Y + (rowH - S(HSm)) / 2 - S(1));
        if (siteW <= room)
        {
            if (Kit.Button("##nav-site", siteAt - new Vector2(siteW, 0), site, Btn.Quiet, BtnSize.Sm, Icon.ExternalLink)) Dalamud.Utility.Util.OpenLink(SiteLink.CodexUrl);
        }
        else if (S(HSm) <= room && Kit.IconButton("##nav-site", siteAt - new Vector2(S(HSm), 0), Icon.ExternalLink, site, Btn.Quiet, BtnSize.Sm))
            Dalamud.Utility.Util.OpenLink(SiteLink.CodexUrl);
        Kit.Reserve(at, Kit.Width, rowH);
        if (picked == current) return;
        Dismiss();
        if (picked == 0) screen = Screen.Home;
        else if (picked == 1) screen = Screen.Pulls;
        else
        {
            settingsFrom = screen;
            screen = Screen.Settings;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // The header every screen below Home has.

    /// <summary>
    /// The header of every screen below Home (`.dw-hd`): the 40px square back button at the top left,
    /// the eyebrow in mono capitals and the screen's small callout beside it, and the screen's own
    /// buttons on the right (<paramref name="right"/> draws them from the top-left corner it's given,
    /// in <paramref name="rightWidth"/>). True when back was pressed.
    /// </summary>
    private static bool ScreenHeader(string backTip, string? eyebrow, string title, float rightWidth = 0, Action<Vector2>? right = null)
    {
        var at = Kit.At;
        var w = Kit.Width;
        var dl = Kit.Dl;
        var tx = at.X + S(H) + S(12);
        var textW = at.X + w - tx - (rightWidth > 0 ? rightWidth + S(12) : 0);
        var back = Kit.IconButton("##back", at, Icon.ArrowLeft, backTip);
        float h;
        if (!string.IsNullOrEmpty(eyebrow))
        {
            // `.col` with 6px between, 2px down.
            var y = at.Y + S(2);
            Kit.Eyebrow(dl, new Vector2(tx, y), eyebrow, null, textW);
            y += Kit.EyebrowH + S(6);
            y += Kit.Callout(dl, new Vector2(tx, y), title, 17, textW, 2, 1.05f);
            h = MathF.Max(S(H), y - at.Y);
        }
        else
        {
            var th = Kit.CalloutHeight(title, 17, textW, 1);
            Kit.Callout(dl, new Vector2(tx, at.Y + (S(H) - th) / 2), title, 17, textW, 1);
            h = S(H);
        }
        right?.Invoke(new Vector2(at.X + w - rightWidth, at.Y));
        Kit.Reserve(at, w, h);
        return back;
    }

    // ---------------------------------------------------------------------------------------------
    // The question: the site's dialog over the window, its answers saying what happens.

    /// <summary>A question (the site's ConfirmDialog): its title, its line, its action (the verb alone: "Delete"), whether it can't be undone.</summary>
    private sealed record Confirmation(string Title, string Body, string Yes, Action OnYes, bool Danger, Icon? YesIcon);

    private Confirmation? confirm;
    private float confirmCardH;

    /// <summary>The question has been brought to the front once (after that, only when the plugin's window is clicked).</summary>
    private bool confirmFocused;

    /// <summary>When the question was asked (it fades in from then).</summary>
    private double confirmAt;

    /// <summary>Asks first (the site's ConfirmDialog, never "press again"): Cancel, the one "don't" of every question, and the action.</summary>
    private void Ask(string title, string body, string yes, Action onYes, bool danger = false, Icon? yesIcon = null)
    {
        confirm = new Confirmation(title, body, yes, onYes, danger, yesIcon);
        confirmFocused = false;
        confirmAt = ImGui.GetTime();
    }

    /// <summary>The question goes unanswered: the window closed, or another screen opened.</summary>
    private void Dismiss()
    {
        confirm = null;
        confirmCardH = 0;
    }

    /// <summary>
    /// The question over the plugin's window (the site's ConfirmDialog, `.dlg`): a window of its own the size of the plugin's,
    /// kept in front, which dims the window under Dalamud's title bar (the scrim, rgb 3 3 4 at 66%) and takes every click; in
    /// its middle the dialog: a panel's ground and lit edge with 20px corners and the shadow faked with rings; its head (a red
    /// well with the action's icon for what can't be undone, the title in Geist 600 15px, its line in 13px muted), and its foot
    /// under a hairline: Cancel, then the action (red for what can't be undone, else the primary). No key answers it. It
    /// fades in over 260ms (text can't scale crisply in ImGui, so it doesn't rise).
    /// </summary>
    private void DrawConfirm()
    {
        if (confirm == null) return;
        var c = confirm;
        var winPos = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        var titleH = ImGui.GetCursorStartPos().Y;
        var under = winPos + new Vector2(0, MathF.Max(0, titleH));
        var underSize = winSize - new Vector2(0, MathF.Max(0, titleH));
        ImGui.SetNextWindowPos(under, ImGuiCond.Always);
        ImGui.SetNextWindowSize(underSize, ImGuiCond.Always);
        // To the front as it opens, and when the plugin's window is clicked; never taken from another window.
        if (!confirmFocused || ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
        {
            ImGui.SetNextWindowFocus();
            confirmFocused = true;
        }
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
        var shown = ImGui.Begin("##rp-confirm-over", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoFocusOnAppearing);
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(3);
        try
        {
            if (!shown) return;
            var old = Palette.Opacity;
            var since = (float)(ImGui.GetTime() - confirmAt);
            Palette.Opacity = ReducedMotion ? 1 : Model.Ease.Out(Math.Clamp(since / TSettle, 0, 1));
            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(under, under + underSize, Palette.U32(Palette.Scrim), S(Palette.RadiusLg), ImDrawFlags.RoundCornersBottom);
            var width = MathF.Min(S(480), winSize.X - S(48));
            var cardH = confirmCardH > 0 ? confirmCardH : S(180);
            var cardPos = new Vector2(winPos.X + (winSize.X - width) / 2, under.Y + MathF.Max(S(40), (underSize.Y - cardH) / 2));
            var rr = S(Palette.RadiusXl);
            // The shadow (`0 40px 90px -30px`), faked with rings, inside this window (it would otherwise sit under the window it's over).
            dl.AddRect(cardPos - new Vector2(S(3)), cardPos + new Vector2(width, cardH) + new Vector2(S(3)), Palette.U32(Palette.WithAlpha(Palette.Black, 0.3f)), rr + S(3), ImDrawFlags.None, S(6));
            dl.AddRect(cardPos - new Vector2(S(10)), cardPos + new Vector2(width, cardH) + new Vector2(S(10)), Palette.U32(Palette.WithAlpha(Palette.Black, 0.15f)), rr + S(10), ImDrawFlags.None, S(8));
            Kit.PanelGround(dl, cardPos, cardPos + new Vector2(width, cardH), rr);
            Kit.PanelEdge(dl, cardPos, cardPos + new Vector2(width, cardH), rr);

            // The head (`.rp-dlg-h`: 22 over, 24 in, 8 under).
            var pad = S(24);
            var at = cardPos + new Vector2(pad, S(22));
            var x = at.X;
            if (c.Danger)
            {
                // `.rp-warnic`: 40px, 12px corners, the danger wash and line, the action's icon in red.
                var well = S(40);
                dl.AddRectFilled(at, at + new Vector2(well), Palette.U32(Palette.DangerWash), S(12));
                dl.AddRect(at + new Vector2(0.5f), at + new Vector2(well) - new Vector2(0.5f), Palette.U32(Palette.DangerLine), S(12), ImDrawFlags.None, 1f);
                Icons.Draw(dl, c.YesIcon ?? Icon.Trash, at + new Vector2((well - S(18)) / 2), S(18), Palette.Danger, 1.75f);
                x += well + S(12);
            }
            var inner = cardPos.X + width - pad - x;
            ImGui.SetCursorScreenPos(new Vector2(x, at.Y));
            Kit.PushBox(x, inner);
            var tp = Kit.At;
            Txt.Line(dl, tp, Txt.Fit(c.Title, Face.SansSemibold, 15, inner), Face.SansSemibold, 15, Palette.White, 15 * 1.3f);
            Kit.Reserve(tp, inner, S(15 * 1.3f));
            Kit.Gap(4);
            Txt.Para(new[] { new Run(c.Body, Face.Sans, 13, Palette.Muted) }, 19);
            Kit.PopBox();
            var headBottom = MathF.Max(Kit.At.Y, at.Y + (c.Danger ? S(40) : 0)) + S(8) + S(12);

            // The foot (`.rp-dlg-f`): a hairline, 14 over and under, 20 in; Cancel, then the action.
            Kit.Rule(dl, cardPos.X + 1, cardPos.X + width - 1, headBottom);
            var by = headBottom + S(14);
            var yesStyle = c.Danger ? Btn.DangerFill : Btn.Tele;
            var yesW = Kit.ButtonWidth(c.Yes, BtnSize.Md, c.YesIcon, yesStyle);
            const string no = "Cancel";
            var noW = Kit.ButtonWidth(no);
            var right = cardPos.X + width - S(20);
            var close = false;
            if (Kit.Button("##no", new Vector2(right - yesW - S(8) - noW, by), no)) close = true;
            if (Kit.Button("##yes", new Vector2(right - yesW, by), c.Yes, yesStyle, BtnSize.Md, c.YesIcon))
            {
                close = true;
                Later(c.OnYes);
            }
            // No key answers it (the plugin reads no keys: CLAUDE.md); Cancel and the action are pressed.
            ImGui.SetCursorScreenPos(new Vector2(cardPos.X, by + Kit.ButtonHeight() + S(14)));
            ImGui.Dummy(Vector2.Zero);
            confirmCardH = by + Kit.ButtonHeight() + S(14) - cardPos.Y;

            Palette.Opacity = old;
            if (close && ReferenceEquals(confirm, c)) confirm = null;
        }
        finally
        {
            ImGui.End();
        }
    }
}
