using Keen.Game2.Simulation.WorldObjects.Shared;
using Keen.VRage.Core.Input;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Input;
using Keen.VRage.Library.Utils;
using Keen.VRage.Core;
using SE2Core;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Name thrusters by direction, only when the player presses the key (default NumpadMultiply,
/// rebindable as "nameThrusters" in keys.json). Never runs on its own: thrusters keep the names
/// the game or the player gave them until the key is pressed, and then only gain a direction word.
///
/// - Input thread: key edge -> request flag.
/// - Server thread (Scene.Tick postfix): find the seat the player sits in (tracked from
///   SeatableComponent.SittingStarted on the server) and rename the thrusters on its grid.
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

    private static readonly object Gate = new();
    // Characters (their "can sit" components) that sat down recently, newest last.
    private static readonly List<SeatableComponent> Seatables = new();

    // ---------------- seat tracking (any thread the game sits on) ----------------

    /// <summary>A character sat down. Remember it (newest last, at most 32) so the server tick can
    /// find which seat the player is in.</summary>
    public static void OnSittingStarted(SeatableComponent seatable)
    {
        lock (Gate)
        {
            Seatables.RemoveAll(s => ReferenceEquals(s, seatable));
            Seatables.Add(seatable);
            if (Seatables.Count > 32)
                Seatables.RemoveAt(0);
        }
    }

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
        _requested = true;
        Log.Write($"{KeyLabel} pressed: naming thrusters by direction.");
    });

    // ---------------- server thread ----------------

    /// <summary>Scene.Tick postfix. When a rename was requested, find the player's seat and rename
    /// the thrusters on its grid, on the server (single player / host only).</summary>
    public static void OnSceneTick(Scene scene)
    {
        if (!_requested)
            return;   // the usual case: nothing to do
        var server = Sessions.Server;
        if (server == null)
        {
            _requested = false;
            Log.Write("Naming thrusters needs single player (no server session here).");
            return;
        }
        if (!ReferenceEquals(scene, server.Scene))
            return;
        _requested = false;

        // Newest first: the most recent character to sit down in this world who is still seated.
        Keen.VRage.DCS.Components.Entity? seatEntity = null;
        lock (Gate)
        {
            for (int i = Seatables.Count - 1; i >= 0; i--)
            {
                var s = Seatables[i];
                Keen.VRage.DCS.Components.Entity? e;
                try { e = ReferenceEquals(s.Entity.Scene, server.Scene) ? s.CurrentSeat?.Entity : null; }
                catch { e = null; }
                if (e != null)
                {
                    seatEntity = e;
                    break;
                }
            }
        }
        if (seatEntity == null)
        {
            Log.Write("Not seated (or seated before the plugin started): sit in a seat, then press the key again.");
            return;
        }
        int n = GridScan.RenameThrusters(seatEntity, out var seatName);
        Log.Write($"Named {n} thruster(s) by direction relative to '{seatName}'.");
    }
}

