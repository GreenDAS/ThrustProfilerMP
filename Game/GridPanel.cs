using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Terminal Control Panel: when the grid row is selected, add thrust per direction and empty mass
/// under Mass / PCU / Owner in the grid's status box (GridStatusScreen, right side).
/// The block description slot (DetailsInfo) is hidden by the game while a grid is selected, so we
/// inject our own TextBlock into GridStatusScreen's root StackPanel when the view is built.
///
/// - UI thread (GridStatusScreen ctor postfix): add the TextBlock.
/// - UI thread (ShowGridInInspector postfix): note the grid, show a placeholder.
/// - Server thread (Scene.Tick postfix, single player): read the grid now, then about once a
///   second while it stays selected, and post the text back to the UI thread.
/// </summary>
internal static class GridPanel
{
    public static FieldInfo? TerminalScreenField;   // optional: SessionInGameUISessionComponent._terminalScreen

    /// <summary>The grid currently selected in a Control Panel, shared by the UI and server threads.</summary>
    private sealed class Request
    {
        public required ControlPanelViewModel Vm;   // the Control Panel it was selected in
        public required EntityId GridId;            // the grid's id, as the UI knows it
        public DateTime Created = DateTime.UtcNow;
        public Entity? Grid;          // server thread only: resolved once
        public bool Resolved;         // true once we've tried to resolve Grid (found or not)
    }

    // Guards _current, _pending and _serverTicks, which both threads use.
    private static readonly object Gate = new();
    private static Request? _current;      // null = nothing to read
    private static bool _pending;          // new selection: read it on the very next server tick
    private static int _serverTicks;       // ticks since the last read (60 ~ 1 second)
    private static bool _loggedUi, _loggedServer, _loggedInject, _loggedScan;   // first-time log lines
    private static bool _noSeatLookup;   // this game build has no possession list (retail 4.1)

    // UI thread only.
    // Every TextBlock we added (weak references, so closed screens can be garbage-collected).
    private static readonly List<WeakReference<TextBlock>> Boxes = new();
    // Which status screens already have our TextBlock, so we never add a second one.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GridStatusScreen, TextBlock> Injected = new();
    // The current text, also given to boxes created later.
    private static string _text = "";

    // ---------------- UI thread ----------------

    /// <summary>GridStatusScreen ctor postfix: add our TextBlock under Mass / PCU / Owner.</summary>
    public static void OnStatusScreenBuilt(GridStatusScreen screen)
    {
        if (Injected.TryGetValue(screen, out _))
            return;   // already has our text
        // The status box's content is a vertical StackPanel of lines; if a game update changes
        // that, log it and leave the box alone rather than guess.
        if (screen.Content is not StackPanel root)
        {
            Log.Write($"GridStatusScreen layout changed (content is {screen.Content?.GetType().Name ?? "null"}); can't add the thrust text.");
            return;
        }
        // Our text block: wraps long lines, 12 px gap above, hidden while there's no text.
        var tb = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(0, 12, 0, 0),
            Text = _text,
            IsVisible = _text.Length > 0,
        };
        tb.Classes.Add("ResourceInfo");   // same style as the Mass / PCU / Owner lines
        root.Children.Add(tb);
        Injected.AddOrUpdate(screen, tb);
        // Tidy up references to boxes that no longer exist, then remember this one.
        Boxes.RemoveAll(w => !w.TryGetTarget(out _));
        Boxes.Add(new WeakReference<TextBlock>(tb));
        if (!_loggedInject)
        {
            _loggedInject = true;
            Log.Write("Added thrust text to the grid status box.");
        }
    }

    /// <summary>
    /// The ctor postfix misses status screens built before the plugin patched (or if the ctor got
    /// inlined), so also look for them in the main window's visual tree when a grid is shown.
    /// </summary>
    private static void InjectIntoExistingScreens()
    {
        // The game's main window (Avalonia desktop app).
        var window = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window == null)
        {
            if (!_loggedScan) { _loggedScan = true; Log.Write("Visual tree scan: no main window."); }
            return;
        }
        // Walk every control in the window and give each status box our text block.
        int found = 0;
        foreach (var v in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window))
        {
            if (v is GridStatusScreen screen)
            {
                found++;
                OnStatusScreenBuilt(screen);
            }
        }
        if (!_loggedScan && found > 0)
        {
            _loggedScan = true;
            Log.Write($"Visual tree scan: {found} grid status box(es) found.");
        }
    }

    /// <summary>UI thread: puts the text in every box we added (empty text hides the box).</summary>
    private static void SetText(string text)
    {
        _text = text;
        foreach (var w in Boxes)
        {
            if (w.TryGetTarget(out var tb))
            {
                tb.Text = text;
                tb.IsVisible = text.Length > 0;
            }
        }
    }

    /// <summary>Is the same grid still selected in that Control Panel?</summary>
    private static bool StillShowing(Request req) =>
        req.Vm.SelectedGridModel is { } g && g.EntityId.Equals(req.GridId);

    /// <summary>
    /// UI thread, right after the player selected the grid row. Makes sure the status box has our
    /// text block, shows "reading..." (or the single-player notice), and leaves a Request for the
    /// server thread.
    /// </summary>
    public static void OnGridShown(ControlPanelViewModel vm)
    {
        var grid = vm.SelectedGridModel;
        if (grid == null)
        {
            Clear(vm);
            GuestThrust.Clear();
            return;
        }
        var req = new Request { Vm = vm, GridId = grid.EntityId };
        InjectIntoExistingScreens();
        // The status box may only be built/attached after this selection change: look again shortly.
        Dispatcher.UIThread.Post(() => Hooks.Panel.Run(InjectIntoExistingScreens), DispatcherPriority.Background);
        if (Sessions.Server == null)
        {
            // Multiplayer guest: ask the host through the link (GuestThrust). Replies arrive later
            // and are shown only while this same grid is still selected.
            SetText(GuestThrust.Select(grid.DisplayName ?? "", grid.Mass, text =>
            {
                if (StillShowing(req))
                    SetText(text);
            }));
        }
        else
        {
            GuestThrust.Clear();
            SetText(GridText.Waiting);
        }
        // Without an in-process server (multiplayer guest) there's nothing to read here.
        lock (Gate)
        {
            _current = Sessions.Server != null ? req : null;
            _pending = true;
        }
        if (!_loggedUi)
        {
            _loggedUi = true;
            Log.Write($"Grid selected in the terminal: {grid.DisplayName}.");
        }
    }

    /// <summary>Stop reading for this Control Panel.</summary>
    private static void Clear(ControlPanelViewModel vm)
    {
        lock (Gate)
        {
            if (_current != null && ReferenceEquals(_current.Vm, vm))
                _current = null;
        }
    }

    // ---------------- server thread ----------------

    /// <summary>Scene.Tick postfix, every scene. Acts only on the in-process server's scene:
    /// reads the selected grid when it's new, then about once a second.</summary>
    public static void OnSceneTick(Scene scene)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(scene, server.Scene))
            return;

        Request? req;
        lock (Gate)
        {
            req = _current;
            if (req == null)
                return;
            bool due = _pending || ++_serverTicks >= 60;   // new selection now, else ~1 s
            if (!due)
                return;
            _pending = false;
            _serverTicks = 0;
        }
        // Without terminal-closed detection, give up after 15 minutes so we don't read forever.
        if (TerminalScreenField == null && DateTime.UtcNow - req.Created > TimeSpan.FromMinutes(15))
        {
            Clear(req.Vm);
            return;
        }

        // First read of this selection: turn the UI's grid id into the server's grid entity.
        if (!req.Resolved)
        {
            req.Resolved = true;
            ISecureEntityIds? secure = null;
            foreach (var c in server.SessionComponents.Components)
                if (c is ISecureEntityIds s) { secure = s; break; }
            req.Grid = secure?.TryGetEntity(req.GridId, null);
            if (req.Grid == null)
                Log.Write($"Grid {req.GridId} not found on the server.");
        }
        if (req.Grid == null)
        {
            Clear(req.Vm);
            return;
        }

        string text;
        try
        {
            // Relative to the host player's own seat when we know who that is (multiplayer host).
            // Older game builds (retail 4.1) have no possession list: the lookup then throws a
            // TypeLoadException, and we fall back to the single-player rule (any occupied seat).
            bool known = false;
            Entity? seat = null;
            if (!_noSeatLookup)
            {
                try { (known, seat) = GuestThrust.LocalSeat(server); }
                catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
                {
                    _noSeatLookup = true;
                    Log.Write($"Seat lookup by player isn't available in this game build ({ex.GetType().Name}); using any occupied seat, as in single player.");
                }
            }
            var reading = GridScan.Read(req.Grid, seat, known);
            text = GridText.Format(reading, Renamer.KeyLabel);
            if (!_loggedServer)
            {
                _loggedServer = true;
                Log.Write($"Server read: ref={reading.Reference} '{reading.ReferenceName}', thrusters={reading.Thrusters}, " +
                          $"rated F/B/U/D/L/R={string.Join("/", reading.RatedN.Select(GridText.Force))}, empty={reading.EmptyMassKg} kg, extra={reading.CargoAndCrewKg} kg");
            }
        }
        catch (Exception ex)
        {
            // Grid closed or split since the selection: stop reading it.
            Log.Write($"Grid read failed, stopping: {ex.GetType().Name}: {ex.Message}");
            req.Grid = null;
            Clear(req.Vm);
            return;
        }

        // Avalonia controls may only be changed on the UI thread: hand the text over.
        Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() =>
        {
            if (!StillShowing(req))
            {
                // Selection changed: drop this request.
                lock (Gate)
                {
                    if (ReferenceEquals(_current, req))
                        _current = null;
                }
                return;
            }
            SetText(text);
        }));
    }

    /// <summary>Engine thread, 1 Hz: stop live refresh once the terminal is closed.</summary>
    public static void CheckTerminalOpen(Keen.VRage.Core.Game.Systems.Session client)
    {
        if (TerminalScreenField == null)
            return;
        // The in-game UI component's private _terminalScreen is null while the terminal is closed.
        foreach (var sc in client.SessionComponents.Components)
        {
            if (sc.GetType().Name != "SessionInGameUISessionComponent")
                continue;
            if (TerminalScreenField.GetValue(sc) == null)
                Reset();
            return;
        }
    }

    /// <summary>Forget the selection (terminal closed or world unloaded).</summary>
    public static void Reset()
    {
        GuestThrust.Clear();
        lock (Gate)
        {
            _current = null;
            _pending = false;
        }
    }
}
