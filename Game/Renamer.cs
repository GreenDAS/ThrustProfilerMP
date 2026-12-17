using Keen.Game2.Simulation.WorldObjects.Shared;
using Keen.VRage.Core.Input;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Input;
using Keen.VRage.Library.Utils;
using Keen.VRage.Core;
using SE2Core;
using GreensUtil;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Name thrusters by direction, only when the player presses the key (default NumpadMultiply,
/// rebindable as "nameThrusters" in keys.json). Never runs on its own: thrusters keep the names
/// the game or the player gave them until the key is pressed, and then only gain a direction word.
///
/// - Input thread: key edge -> request flag.
/// - Server thread (Scene.Tick postfix): find the seat the local player sits in, by the player's id
///   (the game's possession list, through greensutil's Player), and rename the thrusters on its grid.
///   Older game builds (retail 4.1) have no possession list; there the client tick takes the seat you
///   control (your own controls) and the game's client/server pairing gives its server copy
///   (greensutil ServerCopy). No name, position or "last to sit" matching (Dan, 2026-12-16).
/// </summary>
internal static class Renamer
{
    // The key's id in keys.json, and its default.
    private const string KeyId = "nameThrusters";
    private const string KeyDefault = "Keyboard::NumpadMultiply";

    // The key's short name, for the panel hint and the log ("NumpadMultiply").
    public static string KeyLabel => PluginKeys.Label(KeyId, KeyDefault);

    private static DigitalInput? _key;                 // the resolved key, looked up once
    private static InputDeviceManager? _subscribed;    // the input system we listen to
    private static bool _wasDown;                      // key state last frame, to catch the moment it goes down
    private static volatile bool _requested;           // set on key press, cleared by the server tick that does the work

    // Retail 4.1 only (no possession list): the server's copy of your seat, found on the client tick
    // from your own controls (greensutil Player.LocalSeat) and the game's client/server pairing
    // (greensutil ServerCopy), then used by the server tick. Written before _seatReady.
    private static Keen.VRage.DCS.Components.Entity? _serverSeat;
    private static volatile bool _seatReady;
    // The 5-try search for that seat (Dan's rule: every failed try logged). One per key press.
    private static Lookup<Keen.VRage.DCS.Components.Entity>? _seatFind;
    private static DateTime _nextSeatTry;

    // ---------------- input ----------------

    /// <summary>Engine thread, 1 Hz: subscribe once the input system exists.</summary>
    public static void EnsureSubscribed()
    {
        InputDeviceManager? dm;
        try { dm = Singleton<InputDeviceManager>.Instance; }
        catch { return; }   // input system not created yet: try again next second
        if (dm == null || ReferenceEquals(dm, _subscribed))
            return;   // already listening to this one
        // Resolve the key once, move our listener to the (new) input system.
        _key ??= PluginKeys.Get(KeyId, KeyDefault);
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        dm.OnBeforeProcessInput += OnBeforeProcessInput;
        _subscribed = dm;
        Log.Write($"Key: name thrusters by direction = {KeyLabel}.");
    }

    /// <summary>Stop listening for the key.</summary>
    public static void Unsubscribe()
    {
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        _subscribed = null;
    }

    /// <summary>Input thread, every frame before the game handles input. Turns a key press
    /// (up -> down) into a rename request. Holding the key only counts once.</summary>
    private static void OnBeforeProcessInput(InputDeviceManager dm) => Hooks.Rename.Run(() =>
    {
        if (_key is not DigitalInput key || dm.Keyboard == null)
            return;
        bool down = dm.Keyboard.GetDigitalState(key);
        bool pressed = down && !_wasDown;
        _wasDown = down;
        if (!pressed)
            return;
        try
        {
            var window = Singleton<VRageCore>.Instance.Engine?.Single<Keen.VRage.Core.Platform.IPlatformWindows>()?.Window;
            if (window != null && (!window.IsActive || window.ShowCursor))
                return;   // alt-tabbed, or a menu/terminal/chat is open (the key could be typing)
        }
        catch { }   // can't tell: allow the press
        // The actual renaming happens on the server thread (OnSceneTick).
        _seatReady = false;
        _seatFind = null;
        _requested = true;
        Log.Write($"{KeyLabel} pressed: naming thrusters by direction.");
    });

    // ---------------- scene ticks ----------------

    /// <summary>Scene.Tick postfix. When a rename was requested, find the player's seat by the game's
    /// ids and rename the thrusters on its grid, on the server (single player / host only).
    /// Playtest: the server tick finds your seat by your player id (possession list). Retail 4.1 has no
    /// possession list: the client tick takes the seat you control (your own controls) and asks the game
    /// for its server copy (in-process pairing), and the server tick renames on that.</summary>
    public static void OnSceneTick(Scene scene)
    {
        if (!_requested)
            return;   // the usual case: nothing to do
        var server = Sessions.Server;
        if (server == null)
        {
            _requested = false;
            Log.Write("Naming thrusters needs single player or the host (no server session here).");
            return;
        }
        var client = Sessions.Client;
        if (ReferenceEquals(scene, server.Scene))
            ServerTick(server);
        else if (client != null && ReferenceEquals(scene, client.Scene))
            ClientTick(client);
    }

    /// <summary>Server thread: find the seat (playtest) or take the one the client tick found (retail), and rename.</summary>
    private static void ServerTick(Keen.VRage.Core.Game.Systems.Session server)
    {
        var me = Player.Local;
        if (me == null)
        {
            _requested = false;
            Log.Write("Your player isn't known yet (greensutil checks once a second); press the key again in a moment.");
            return;
        }
        Keen.VRage.DCS.Components.Entity? seatEntity;
        // By player id (greensutil's Player). On a build without the list Body returns (null, null)
        // and switches Player.PossessionAvailable off; the client tick then finds the seat instead.
        var (character, seat) = me.Body(server);
        if (Player.PossessionAvailable)
        {
            if (character == null)
            {
                _requested = false;
                Log.Write("Your character wasn't found on the server yet; press the key again in a moment.");
                return;
            }
            seatEntity = seat;
        }
        else
        {
            if (!_seatReady)
                return;   // waiting for the client tick
            seatEntity = _serverSeat;
        }
        _requested = false;
        _seatReady = false;
        _serverSeat = null;
        if (seatEntity == null)
        {
            Log.Write("Not seated: sit in a seat, then press the key again.");
            return;
        }
        int n = GridScan.RenameThrusters(seatEntity, out var seatName);
        Log.Write($"Named {n} thruster(s) by direction relative to '{seatName}'.");
    }

    /// <summary>Client thread, retail 4.1 only: the server copy of the seat you control, by the game's
    /// own records. Up to 5 tries about 0.2 s apart, each failure logged, then give up.</summary>
    private static void ClientTick(Keen.VRage.Core.Game.Systems.Session client)
    {
        if (Player.PossessionAvailable || _seatReady)
            return;   // the server tick finds the seat by player id, or it's already found
        var me = Player.Local;
        if (me == null)
            return;   // the server tick reports this
        var clientSeat = me.LocalSeat(client);
        if (clientSeat == null)
        {
            // Standing: nothing to look up. Tell the server tick "no seat".
            _serverSeat = null;
            _seatReady = true;
            return;
        }
        var now = DateTime.UtcNow;
        if (now < _nextSeatTry)
            return;
        _nextSeatTry = now.AddSeconds(0.2);
        _seatFind ??= new Lookup<Keen.VRage.DCS.Components.Entity>("the server copy of your seat", PluginLog.For("ThrustProfilerMP"));
        var found = _seatFind.Try(() => (ServerCopy.Of(client, clientSeat, out var why), why));
        if (found != null)
        {
            _serverSeat = found;
            _seatReady = true;
        }
        else if (_seatFind.GaveUp)
        {
            _requested = false;
            Log.Write($"{_seatFind.StatusMessage}; thrusters not renamed. Press the key again to retry.");
        }
    }
}
