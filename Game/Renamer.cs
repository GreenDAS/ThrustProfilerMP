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
    private const string KeyId = "nameThrusters";
    private const string KeyDefault = "Keyboard::NumpadMultiply";

    public static string KeyLabel => PluginKeys.Label(KeyId, KeyDefault);

    private static DigitalInput? _key;
    private static InputDeviceManager? _subscribed;
    private static bool _wasDown;
    private static volatile bool _requested;

    private static readonly object Gate = new();
    private static readonly List<SeatableComponent> Seatables = new();

    // ---------------- seat tracking (any thread the game sits on) ----------------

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
        catch { return; }
        if (dm == null || ReferenceEquals(dm, _subscribed))
            return;
        _key ??= PluginKeys.Get(KeyId, KeyDefault);
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        dm.OnBeforeProcessInput += OnBeforeProcessInput;
        _subscribed = dm;
        Log.Write($"Key: name thrusters by direction = {KeyLabel}.");
    }

    public static void Unsubscribe()
    {
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        _subscribed = null;
    }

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
        catch { }
        _requested = true;
        Log.Write($"{KeyLabel} pressed: naming thrusters by direction.");
    });

    // ---------------- server thread ----------------

    public static void OnSceneTick(Scene scene)
    {
        if (!_requested)
            return;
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

