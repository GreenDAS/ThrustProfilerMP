using System.Globalization;
using Avalonia.Threading;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Thrust Profiler for multiplayer guests, over the shared link (PeLink, tag "TP").
///
/// Guest: selecting a grid row sends "req" = "&lt;seq&gt;;&lt;mass kg&gt;;&lt;grid name&gt;" to the host, again
/// every 2 s while it stays selected. The reply "rep" = "&lt;seq&gt;;ok;&lt;reading&gt;" (GridText.Encode)
/// or "&lt;seq&gt;;notfound" is shown in the grid status box like in single player.
///
/// Host: finds the asking player's character and seat through the game's possession list, picks the
/// grid with that name nearest to the player (mass breaks ties), reads it relative to the player's
/// seat and replies to that player only.
///
/// Grid ids can't be used: the terminal's grid ids are private to each player's terminal session.
/// </summary>
internal static class GuestThrust
{
    // ---------------- guest ----------------
    private static readonly object Gate = new();
    private static string? _gridName;     // selected grid (null = nothing to ask about)
    private static float _gridMass;
    private static int _seq;              // request number; replies to older ones are ignored
    private static DateTime _lastSent, _lastReply;
    private static Action<string>? _show; // UI-thread text setter for the current selection
    private static bool _loggedAsk;

    /// <summary>Called from Hooks.Declare after PeLink.Define.</summary>
    public static void Setup()
    {
        PeLink.OnHostReceive = OnHostReceive;
        PeLink.OnGuestReceive = OnGuestReceive;
        PeLink.OnHostStateChanged = s =>
        {
            Action<string>? show;
            lock (Gate)
                show = _gridName != null ? _show : null;
            if (show == null)
                return;
            if (s == HostState.No)
                Post(show, GridText.HostLacksPlugin);
        };
    }

    /// <summary>UI thread: the guest selected a grid row. Returns the text to show for now.</summary>
    public static string Select(string gridName, float massKg, Action<string> show)
    {
        lock (Gate)
        {
            _gridName = gridName;
            _gridMass = massKg;
            _seq++;
            _show = show;
            _lastSent = DateTime.MinValue;   // ask on the next 1 Hz tick
            _lastReply = DateTime.UtcNow;
        }
        if (!_loggedAsk)
        {
            _loggedAsk = true;
            Log.Write($"Guest: grid '{gridName}' selected; asking the host (link state {PeLink.Host}).");
        }
        if (!PeLink.Feature.On)
            return GridText.NeedsSinglePlayer;
        return PeLink.Host == HostState.No ? GridText.HostLacksPlugin : GridText.WaitingForHost;
    }

    /// <summary>Selection cleared or terminal closed.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            _gridName = null;
            _show = null;
        }
    }

    /// <summary>Engine thread, 1 Hz (guest only): send or refresh the request.</summary>
    public static void Tick()
    {
        string? name;
        float mass;
        int seq;
        Action<string>? show;
        lock (Gate)
        {
            name = _gridName;
            mass = _gridMass;
            seq = _seq;
            show = _show;
            if (name == null || PeLink.Host != HostState.Yes || DateTime.UtcNow - _lastSent < TimeSpan.FromSeconds(2))
                return;
            _lastSent = DateTime.UtcNow;
        }
        PeLink.SendToHost("req", string.Create(CultureInfo.InvariantCulture, $"{seq};{MathF.Round(mass):0};{name}"));
        if (show != null && DateTime.UtcNow - _lastReply > TimeSpan.FromSeconds(8))
            Post(show, GridText.HostNoAnswer);
    }

    /// <summary>Client thread: a reply from the host.</summary>
    private static void OnGuestReceive(string kind, string payload)
    {
        if (kind != "rep")
            return;
        var f = payload.Split(';', 3);
        if (f.Length < 2 || !int.TryParse(f[0], out int seq))
            return;
        Action<string>? show;
        lock (Gate)
        {
            if (seq != _seq || _show == null)
                return;   // reply to an older selection
            show = _show;
            _lastReply = DateTime.UtcNow;
        }
        if (f[1] == "ok" && f.Length == 3 && GridText.Decode(f[2]) is { } reading)
            Post(show, GridText.Format(reading, Renamer.KeyLabel));
        else if (f[1] == "notfound")
            Post(show, GridText.HostGridNotFound);
        else
            Log.Write($"Guest: unreadable reply '{payload}'.");
    }

    private static void Post(Action<string> show, string text) =>
        Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() => show(text)));

    // ---------------- host ----------------
    private static readonly Dictionary<IdentityId, DateTime> LastServed = new();

    /// <summary>Server thread: a guest's message.</summary>
    private static void OnHostReceive(IdentityId player, string kind, string payload)
    {
        if (kind != "req")
            return;
        var server = Sessions.Server;
        if (server == null)
            return;
        // At most 4 answers a second per player.
        lock (LastServed)
        {
            if (LastServed.TryGetValue(player, out var last) && DateTime.UtcNow - last < TimeSpan.FromMilliseconds(250))
                return;
            LastServed[player] = DateTime.UtcNow;
        }

        var f = payload.Split(';', 3);
        if (f.Length != 3)
            return;
        string seq = f[0], name = f[2];
        float.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float mass);

        var (character, seat) = PlayerBody(server, player);
        var grid = FindGrid(server, name, mass, character, seat);
        if (grid == null)
        {
            Log.Write($"Host: player {player} asked about grid '{name}' ({mass:0} kg): not found.");
            PeLink.SendToPlayer(player, "rep", seq + ";notfound");
            return;
        }
        try
        {
            var reading = GridScan.Read(grid, seat, viewerKnown: character != null);
            PeLink.SendToPlayer(player, "rep", seq + ";ok;" + GridText.Encode(reading));
        }
        catch (Exception ex)
        {
            Log.Write($"Host: reading grid '{name}' for player {player} failed: {ex.GetType().Name}: {ex.Message}");
            PeLink.SendToPlayer(player, "rep", seq + ";notfound");
        }
    }

    /// <summary>The player's character and, if seated, the seat block, from the game's possession list.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]   // uses playtest-only game types: keep them out of callers' JIT
    public static (Entity? Character, Entity? Seat) PlayerBody(Session server, IdentityId player)
    {
        Entity? character = null, seat = null;
        foreach (var sc in server.SessionComponents.Components)
        {
            if (sc is not PossessionSessionComponent possession)
                continue;
            foreach (var e in possession.GetStack(player))
            {
                if (e == null)
                    continue;
                if (character == null && e.TryGet<CharacterComponent>() != null)
                    character = e;
                foreach (var c in e.Components)
                    if (c is SeatComponent)
                    {
                        seat ??= e;
                        break;
                    }
            }
            break;
        }
        return (character, seat);
    }

    /// <summary>The grid called name: the player's own seat grid if it matches, else the nearest one
    /// with that name (within 2 km), preferring one whose mass matches what the guest's terminal shows.</summary>
    private static Entity? FindGrid(Session server, string name, float mass, Entity? character, Entity? seat)
    {
        var seatGrid = seat?.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>()?.Grid?.Entity;
        if (seatGrid != null && GridName(seatGrid) == name)
            return seatGrid;
        Vector3D? at = null;
        try { if (character != null) at = character.Data.GetWorldTransform().Position; }
        catch { }
        Entity? best = null;
        double bestScore = double.MaxValue;
        foreach (var g in server.GetEntitiesOfType<CubeGridComponent>())
        {
            if (GridName(g) != name)
                continue;
            double d = at is { } p ? Vector3D.Distance(g.Data.GetWorldTransform().Position, p) : 0;
            if (at != null && d > 2000)
                continue;
            float m = g.TryGet<GridMassComputerComponent>()?.ComputedMass ?? 0f;
            // Mass within 1% (or 5 kg) wins over distance.
            double score = d + (Math.Abs(m - mass) <= Math.Max(5f, mass * 0.01f) ? 0 : 100000);
            if (score < bestScore)
            {
                bestScore = score;
                best = g;
            }
        }
        return best;
    }

    private static string GridName(Entity grid)
    {
        try { return grid.TryGet<CubeGridComponent>()?.DisplayName.EvaluateText() ?? ""; }
        catch { return ""; }
    }

    // ---------------- host's own identity (for "your seat" on the host) ----------------
    private static volatile object? _localIdentity;   // boxed IdentityId: written on the engine thread, read on the server thread

    /// <summary>Engine thread, 1 Hz: remember the local player's identity.</summary>
    public static void CaptureLocalIdentity(Session client)
    {
        foreach (var sc in client.SessionComponents.Components)
            if (sc is ClientPlayersSessionComponent players)
            {
                try { _localIdentity = (object)players.LocalPlayerIdentity; }
                catch { _localIdentity = null; }
                return;
            }
    }

    /// <summary>Server thread: the local player's seat (host), or null.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]   // uses playtest-only game types: keep them out of callers' JIT
    public static (bool Known, Entity? Seat) LocalSeat(Session server)
    {
        if (_localIdentity is not IdentityId id)
            return (false, null);
        var (character, seat) = PlayerBody(server, id);
        return (character != null, seat);
    }

    public static void Reset()
    {
        Clear();
        _localIdentity = null;
        lock (LastServed)
            LastServed.Clear();
    }
}
