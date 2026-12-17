using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;
using GreensUtil;
// Avalonia.Controls also has a Grid: in this file Grid always means greensutil's.
using Grid = GreensUtil.Grid;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Terminal Control Panel: when the grid row is selected, add thrust per direction and empty mass
/// under Mass / PCU / Owner in the grid's status box (GridStatusScreen, right side).
/// The block description slot (DetailsInfo) is hidden by the game while a grid is selected, so we
/// inject our own TextBlock into GridStatusScreen's root StackPanel when the view is built.
///
/// FULLY PLAYER-SIDE (2026-12-15): the guest, the host and single player all read the selected grid
/// from their OWN game's copy of it (the client world), with GridScan.Read. Nothing is ever asked of
/// the host: the plugin sends no network messages at all, and the host doesn't need it. Dan accepted
/// the limit that comes with that: a grid that isn't loaded in your game (far away) shows
/// "Grid not loaded". The person looking at a ship is normally on it or near it. What differs is only how the client copy of
/// the selected row's grid is found, tried in this order (Dan's rule: the game's ids and references
/// first, name/position matching only as the very last resort):
///   1. The terminal's own grid: if the row's id equals the Control Panel's MainEntity id (the grid of
///      the block the terminal was opened on), take the grid of that block. The block is the real
///      client entity the terminal screen holds (TerminalScreenViewModel.Interacted).
///   2. Your seat's grid: if you sit in a seat and the in-process server (host / single player)
///      confirms by id that your seat's grid IS the row's grid (row id -> server grid; your player id
///      -> your seat on the server -> its grid; same entity).
///   3. Host / single player only: the row id resolves on this machine's own server
///      (ISecureEntityIds). Then the SAME reader runs on the server's copy of the grid.
///   4. Last resort, logged as a fallback: the only loaded grid whose name, PCU and mass match the row.
/// Not found: try again once a second, logging every failure; after 5 tries the panel shows
/// "Grid not loaded", and the lookup starts over every 10 s while the row stays selected.
///
/// greensutil (2026-12-15): the grid is a greensutil Grid (found with Grid.FromEntity /
/// Grid.FromTerminalId), the local player and their seat come from greensutil's Player, and the
/// 5 tries with a log line each are greensutil's Lookup&lt;Grid&gt;.
///
/// Threads:
/// - UI thread (GridStatusScreen ctor postfix): add the TextBlock.
/// - UI thread (TerminalScreenViewModel ctor postfix): remember the open terminal screen.
/// - UI thread (ShowGridInInspector postfix): note the selected grid row, show a placeholder.
/// - Client scene tick: find the grid (steps 1, 2, 4), then read it about once a second.
/// - Server scene tick (host / single player only): the id lookups for steps 2 and 3, and the
///   reading when step 3 was used.
/// The text is always posted back to the UI thread.
/// </summary>
internal static class GridPanel
{
    public static FieldInfo? TerminalScreenField;   // optional: SessionInGameUISessionComponent._terminalScreen

    /// <summary>Where the current reading comes from.</summary>
    private enum Source
    {
        Finding,   // still looking for the grid (steps 1-4)
        Client,    // our own client copy of the grid (steps 1, 2, 4)
        Server,    // this machine's server copy (step 3, host / single player)
        Failed,    // not found after 5 tries: "Grid not loaded" is shown (retried every 10 s)
    }

    /// <summary>The grid row currently selected in a Control Panel, shared by the threads.</summary>
    private sealed class Request
    {
        // Captured on the UI thread when the row is selected (never changed afterwards).
        public required ControlPanelViewModel Vm;   // the Control Panel it was selected in
        public required EntityId GridId;            // the row's grid id (made by the server for this player)
        public EntityId? MainId;                    // the Control Panel's main grid id (the terminal's own grid)
        public Entity? Interacted;                  // client entity the terminal was opened on (a block)
        public string Name = "";                    // row's grid name, PCU and mass: only for step 4
        public int Pcu;
        public float Mass;
        public DateTime Created = DateTime.UtcNow;

        // Written by the server tick (host / single player), read by the client tick.
        // ServerGrid and SeatIsRow are written BEFORE ServerChecked; ServerChecked is volatile, so
        // once the client thread sees it true it also sees the other two.
        public Grid? ServerGrid;            // the row's grid on this machine's server (null = not found)
        public bool SeatIsRow;              // the local player's seat is on that grid (by id)
        public volatile bool ServerChecked; // the two above are filled in

        // Resolution state. Target and Finder are written before Source; Source is volatile.
        public Grid? Target;                // the grid being read (client or server copy)
        public volatile Source Source = Source.Finding;
        // The 5-try search (greensutil's Lookup: every failed try logged, then give up). A fresh
        // one is made on every restart. Client thread only, apart from being replaced in Restart.
        public Lookup<Grid> Finder = null!;
        public Source FoundSource;          // client thread: where the last successful try found it,
        public string FoundHow = "";        // and how (for the log)
        public bool LoggedRead;             // the first reading of this selection was logged
        public bool LoggedServerWait;       // "still waiting for the server" was logged
        public DateTime FailedAt;           // when Source became Failed (looked for again 10 s later)
        public DateTime NextClient, NextServer;   // when each tick may read again (about 1 s apart)
    }

    // Guards _current.
    private static readonly object Gate = new();
    private static Request? _current;      // null = nothing to read
    private static bool _loggedUi, _loggedInject, _loggedScan;   // first-time log lines

    // UI thread only.
    // The terminal screen most recently opened (only one is open at a time). Weak, so a closed
    // screen can be garbage-collected.
    private static WeakReference<TerminalScreenViewModel>? _terminal;
    // Every TextBlock we added (weak references, so closed screens can be garbage-collected).
    private static readonly List<WeakReference<TextBlock>> Boxes = new();
    // Which status screens already have our TextBlock, so we never add a second one.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GridStatusScreen, TextBlock> Injected = new();
    // The current text, also given to boxes created later.
    private static string _text = "";

    // ---------------- UI thread ----------------

    /// <summary>TerminalScreenViewModel ctor postfix: remember the terminal screen, so a grid
    /// selection can find the block (client entity) the terminal was opened on.</summary>
    public static void OnTerminalBuilt(TerminalScreenViewModel terminal) =>
        _terminal = new WeakReference<TerminalScreenViewModel>(terminal);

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
    /// text block, shows "reading...", and leaves a Request for the ticks. Everything the ticks
    /// need from the UI side (ids, the terminal's block, the row's name/PCU/mass) is copied here.
    /// </summary>
    public static void OnGridShown(ControlPanelViewModel vm)
    {
        var grid = vm.SelectedGridModel;
        if (grid == null)
        {
            Clear(vm);
            return;
        }
        Entity? interacted = null;
        if (_terminal != null && _terminal.TryGetTarget(out var terminal))
            interacted = terminal.Interacted;
        var req = new Request
        {
            Vm = vm,
            GridId = grid.EntityId,
            MainId = vm.ControlPanelModel?.MainEntity,
            Interacted = interacted,
            Name = grid.DisplayName ?? "",
            Pcu = grid.Pcu,
            Mass = grid.Mass,
        };
        req.Finder = NewFinder(req);
        InjectIntoExistingScreens();
        // The status box may only be built/attached after this selection change: look again shortly.
        Dispatcher.UIThread.Post(() => Hooks.Panel.Run(InjectIntoExistingScreens), DispatcherPriority.Background);
        SetText(GridText.Waiting);
        lock (Gate)
            _current = req;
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

    /// <summary>Any thread: show a text for this request, on the UI thread, if its grid row is still
    /// selected; otherwise forget the request.</summary>
    private static void Post(Request req, string text) =>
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

    // ---------------- scene ticks ----------------

    /// <summary>Scene.Tick postfix, every scene. Passes the client scene's and the in-process
    /// server scene's ticks on; ignores every other scene.</summary>
    public static void OnSceneTick(Scene scene)
    {
        Request? req;
        lock (Gate)
            req = _current;
        if (req == null)
            return;
        var client = Sessions.Client;
        var server = Sessions.Server;
        if (client != null && ReferenceEquals(scene, client.Scene))
            ClientTick(client, req);
        else if (server != null && ReferenceEquals(scene, server.Scene))
            ServerTick(server, req);
    }

    /// <summary>Client scene thread: find the grid (if not found yet), then read it about once a second.</summary>
    private static void ClientTick(Session client, Request req)
    {
        var now = DateTime.UtcNow;
        if (now < req.NextClient)
            return;
        req.NextClient = now.AddSeconds(1);
        // Without terminal-closed detection, give up after 15 minutes so we don't read forever.
        if (TerminalScreenField == null && now - req.Created > TimeSpan.FromMinutes(15))
        {
            Clear(req.Vm);
            return;
        }
        // A grid that couldn't be found is looked for again every 10 s while the row stays selected
        // (it may have come into range since).
        if (req.Source == Source.Failed && now - req.FailedAt > TimeSpan.FromSeconds(10))
            Restart(req);
        if (req.Source == Source.Finding)
            Find(client, req);
        if (req.Source != Source.Client || req.Target is not { } grid)
            return;   // nothing found yet, or read elsewhere (server tick / the host)

        if (!grid.IsLoaded)
        {
            // The grid left this world (unloaded, removed, merged): look for it again.
            Log.Write($"Grid '{req.Name}' is no longer loaded on this machine; looking for it again.");
            Restart(req);
            return;
        }
        var me = Player.Local;
        ReadAndShow(req, grid, me?.LocalSeat(client), me != null, "client");
    }

    /// <summary>Server scene thread (host / single player only): the id lookups for steps 2 and 3,
    /// once per selection, and the readings when step 3 was used.</summary>
    private static void ServerTick(Session server, Request req)
    {
        if (!req.ServerChecked)
        {
            // Row id -> this server's grid (the same table single player has always used).
            var serverGrid = Grid.FromTerminalId(server, req.GridId.EntityGuid, out string why);
            bool seatIsRow = false;
            if (serverGrid == null)
                Log.Write($"Grid '{req.Name}': its id isn't known to this machine's server ({why}).");
            else
            {
                // Your seat on the server, by your player id (greensutil's Player; playtest builds only).
                var serverSeat = ServerSeat(server, out _);
                seatIsRow = serverSeat != null && serverGrid.Equals(Grid.FromEntity(serverSeat, out _));
            }
            req.ServerGrid = serverGrid;
            req.SeatIsRow = seatIsRow;
            req.ServerChecked = true;   // last: publishes the two fields above to the client thread
        }

        if (req.Source != Source.Server || req.Target is not { } grid)
            return;
        var now = DateTime.UtcNow;
        if (now < req.NextServer)
            return;
        req.NextServer = now.AddSeconds(1);
        if (!grid.IsLoaded)
        {
            Log.Write($"Grid '{req.Name}' is gone from this machine's server; looking for it again.");
            Restart(req);
            return;
        }
        // Relative to the local player's own seat, found by their player id (greensutil's Player).
        // Retail 4.1 has no possession list: the seat is then "unknown" and any occupied seat is used.
        var seat = ServerSeat(server, out bool known);
        ReadAndShow(req, grid, seat, known, "server");
    }

    /// <summary>Server thread: the local player's seat on this machine's server, by their player id
    /// (greensutil's Player and the game's possession list). <paramref name="known"/>: their character
    /// was found, so a null seat means "standing". Always unknown on builds without the possession list.</summary>
    private static Entity? ServerSeat(Session server, out bool known)
    {
        known = false;
        var me = Player.Local;
        if (me == null)
            return null;
        var (character, seat) = me.Body(server);
        known = character != null;
        return seat;
    }

    /// <summary>Read the grid with the shared reader and post the text. On an error (grid closed or
    /// split since it was found), look for the grid again.</summary>
    private static void ReadAndShow(Request req, Grid grid, Entity? seat, bool known, string where)
    {
        GridReading reading;
        try
        {
            reading = GridScan.Read(grid, seat, known);
        }
        catch (Exception ex)
        {
            Log.Write($"Reading grid '{req.Name}' on the {where} copy failed ({ex.GetType().Name}: {ex.Message}); looking for it again.");
            Restart(req);
            return;
        }
        if (!req.LoggedRead)
        {
            req.LoggedRead = true;
            Log.Write($"Read '{req.Name}' ({where} copy): ref={reading.Reference} '{reading.ReferenceName}', thrusters={reading.Thrusters}, " +
                      $"rated F/B/U/D/L/R={string.Join("/", reading.RatedN.Select(GridText.Force))}, " +
                      $"now={string.Join("/", reading.AvailableN.Select(GridText.Force))} ({(reading.AvailableFromGrid ? "grid MaxThrustData" : "per-thruster sum, no MaxThrustData")}), " +
                      $"empty={reading.EmptyMassKg?.ToString("0") ?? "?"} kg, total={reading.TotalMassKg?.ToString("0") ?? "?"} kg (terminal shows {req.Mass:0}), extra={reading.CargoAndCrewKg?.ToString("0") ?? "?"} kg");
        }
        Post(req, GridText.Format(reading, Renamer.KeyLabel));
    }

    /// <summary>Forget what was found and start looking again (with a fresh try count). The server's
    /// id lookups are redone too, so a removed grid isn't picked up again from them.
    /// May run on the server thread; Source is set last, so the client thread sees a clean state.</summary>
    private static void Restart(Request req)
    {
        req.Target = null;
        req.Finder = NewFinder(req);
        req.LoggedRead = false;
        req.ServerChecked = false;
        req.Source = Source.Finding;
    }

    /// <summary>A fresh 5-try search for the request's grid (greensutil's Lookup, logging to this plugin's log).</summary>
    private static Lookup<Grid> NewFinder(Request req) =>
        new($"grid '{req.Name}'", PluginLog.For("ThrustProfilerMP"));

    /// <summary>Use this grid from now on (and say in the log how it was found).</summary>
    private static void Use(Request req, Source source, Grid grid, string how)
    {
        req.Target = grid;
        req.Source = source;   // after Target: the other thread checks Source first
        Log.Write($"Grid '{req.Name}' found: {how}.");
    }

    /// <summary>
    /// Client scene thread: find the client copy of the selected row's grid, steps 1-4 of the class
    /// summary. One call is one try of greensutil's Lookup, which logs every failed try (Dan's rule);
    /// after 5 the panel shows "Grid not loaded".
    /// </summary>
    private static void Find(Session client, Request req)
    {
        // Steps 2 and 3 need the server's id lookups, which run on the server tick (host / single
        // player). Wait for them unless step 1 already works; waiting doesn't count as a failed try.
        if (Sessions.Server != null && !req.ServerChecked && TerminalGrid(client, req) == null)
        {
            if (!req.LoggedServerWait && DateTime.UtcNow - req.Created > TimeSpan.FromSeconds(5))
            {
                req.LoggedServerWait = true;
                Log.Write($"Grid '{req.Name}': still waiting for this machine's server to look up the id (server tick not seen).");
            }
            return;
        }

        var grid = req.Finder.Try(() => (TryFind(client, req, out string why), why));
        if (grid != null)
        {
            Use(req, req.FoundSource, grid, req.FoundHow);
            return;
        }
        if (!req.Finder.GaveUp)
            return;   // logged by the Lookup; tried again in a second

        // Out of tries: the grid isn't in this game's world (normally because it's too far away to be
        // loaded). Nobody else is asked (Dan, 2026-12-15: fully player-side). Say so, and look again
        // in 10 s (ClientTick) in case it comes into range while the row stays selected.
        Log.Write($"Grid '{req.Name}': showing \"{GridText.NotLoaded}\". Looking again in 10 s.");
        req.FailedAt = DateTime.UtcNow;
        req.Source = Source.Failed;
        Post(req, GridText.NotLoaded);
    }

    /// <summary>Step 1: the terminal's own grid, by id: the row IS the Control Panel's main grid, and the
    /// terminal holds the real client block it was opened on. Null when that doesn't apply.</summary>
    private static Grid? TerminalGrid(Session client, Request req)
    {
        if (req.MainId is { } main && main.Equals(req.GridId) && req.Interacted is { } block
            && ReferenceEquals(block.Scene, client.Scene))
            return Grid.FromEntity(block, out _);
        return null;
    }

    /// <summary>One try of steps 1-4. Sets req.FoundSource / FoundHow when it finds the grid; otherwise
    /// returns null with the reason (for the Lookup's log line).</summary>
    private static Grid? TryFind(Session client, Request req, out string why)
    {
        bool hasServer = Sessions.Server != null;

        // 1. The terminal's own grid.
        if (TerminalGrid(client, req) is { } own)
            return Found(req, Source.Client, own, "the terminal's own grid (row id = the Control Panel's main grid id; the block the terminal was opened on)", out why);

        // 2. Your seat's grid, confirmed by id on this machine's server.
        if (hasServer && req.SeatIsRow && Player.Local?.LocalSeat(client) is { } seat
            && Grid.FromEntity(seat, out _) is { } seatGrid)
            return Found(req, Source.Client, seatGrid, "your seat's grid (confirmed by id on this machine's server)", out why);

        // 3. Host / single player: the row id resolved on this machine's server. Same reader,
        //    on the server's copy of the grid.
        if (hasServer && req.ServerGrid is { } serverGrid)
            return Found(req, Source.Server, serverGrid, "by id on this machine's server (read from the server's copy)", out why);

        // 4. Last resort: the only loaded grid with the row's name, PCU and mass.
        if (!client.Scene.IsCurrentThreadDCS())
        {
            why = "the loaded grids can't be listed from this thread (not the client scene's thread)";
            return null;
        }
        if (MatchByNamePcuMass(client, req, out var matched, out why))
            return Found(req, Source.Client, matched!, $"FALLBACK match by name, PCU and mass ({why}); no id path worked", out why);
        return null;
    }

    private static Grid Found(Request req, Source source, Grid grid, string how, out string why)
    {
        req.FoundSource = source;
        req.FoundHow = how;
        why = "";
        return grid;
    }

    /// <summary>
    /// Step 4, the last resort (Dan's rule: names and numbers only when no id works): among the grids
    /// loaded in this game, the ones with exactly the row's name; of those, the one whose PCU and mass
    /// match the row's. Accepted only when exactly one grid fits. <paramref name="why"/> says what
    /// happened, for the log.
    /// </summary>
    private static bool MatchByNamePcuMass(Session client, Request req, out Grid? grid, out string why)
    {
        grid = null;
        if (req.Name.Length == 0)
        {
            why = "the row has no name to match";
            return false;
        }
        var named = new List<(Grid Grid, int Pcu, float? Mass)>();
        try
        {
            // Check the name cheaply first; only grids with the row's name are read in full
            // (greensutil's Grid reads every block for its PCU and mass).
            foreach (var e in client.GetEntitiesOfType<CubeGridComponent>())
                if (NameOf(e) == req.Name && Grid.FromEntity(e, out _) is { } g)
                    named.Add((g, g.Pcu, g.TotalMassKg));
        }
        catch (Exception ex)
        {
            why = $"listing the loaded grids failed ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
        if (named.Count == 0)
        {
            why = "no loaded grid has that name (not loaded here?)";
            return false;
        }
        // PCU equal, mass within 2 % (the row's mass can lag a moment behind the physics mass).
        bool Fits((Grid Grid, int Pcu, float? Mass) c) =>
            c.Pcu == req.Pcu && c.Mass is float m && Math.Abs(m - req.Mass) <= Math.Max(1f, req.Mass * 0.02f);
        var fits = named.Where(Fits).ToList();
        string seen = string.Join(", ", named.Select(c => $"PCU {c.Pcu}, mass {c.Mass?.ToString("0") ?? "?"} kg"));
        if (fits.Count == 1)
        {
            grid = fits[0].Grid;
            why = $"PCU {req.Pcu}, mass {req.Mass:0} kg";
            return true;
        }
        why = fits.Count == 0
            ? $"{named.Count} grid(s) named '{req.Name}', none with the row's PCU {req.Pcu} and mass {req.Mass:0} kg (seen: {seen})"
            : $"{fits.Count} grids named '{req.Name}' with the same PCU and mass; can't tell them apart";
        return false;
    }

    /// <summary>A grid entity's name as the terminal shows it ("" if it isn't a grid). Only for step 4's
    /// cheap name check before a grid is read in full.</summary>
    private static string NameOf(Entity e)
    {
        foreach (var c in e.Components)
            if (c is CubeGridComponent g)
                return g.DisplayName.EvaluateText();
        return "";
    }

    /// <summary>Engine thread, 1 Hz: stop live refresh once the terminal is closed.</summary>
    public static void CheckTerminalOpen(Session client)
    {
        if (TerminalScreenField == null)
            return;
        // The in-game UI component's private _terminalScreen is null while the terminal is closed.
        foreach (var sc in client.SessionComponents.Components)
        {
            if (sc is not Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent)
                continue;
            if (TerminalScreenField.GetValue(sc) == null)
                Reset();
            return;
        }
    }

    /// <summary>Forget the selection (terminal closed or world unloaded).</summary>
    public static void Reset()
    {
        lock (Gate)
            _current = null;
    }
}
