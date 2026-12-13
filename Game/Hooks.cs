// The game hooks this plugin uses, grouped into two features. SE2Core checks each feature's hooks
// against the installed game at startup; if an update renamed something, only that feature is
// switched off (with a line in the log) instead of crashing the game.
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.Shared;
using Keen.VRage.DCS.Scenes;
using SE2Core;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Features:
///  - Panel:  select the grid row in the terminal Control Panel to see max thrust in each of the six
///            directions relative to the seat you're in (else the first cockpit), plus empty mass.
///            Read on the in-process server (single player), refreshed about once a second.
///  - Rename: press a key (default NumpadMultiply) while seated to add the direction word to every
///            thruster's name on that grid. Only on the key press, never automatically.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    // Set by Declare(). Feature.Run(...) only runs code while that feature is ON.
    public static Feature Panel = null!, Rename = null!, Link = null!;

    /// <summary>Called once by SE2Core at install time to declare the features and their hooks.</summary>
    public static void Declare()
    {
        Panel = Feature.Define("Grid thrust and empty mass in terminal", f =>
        {
            // The player selected the grid row in the Control Panel (private game method).
            f.Postfix(typeof(ControlPanelViewModel), "ShowGridInInspector", typeof(Hooks), nameof(GridShownPostfix));
            // The grid status box (Mass / PCU / Owner) was created: we add our own text block to it.
            // ".ctor" is how Harmony names a constructor.
            f.Postfix(typeof(Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views.GridStatusScreen), ".ctor", typeof(Hooks), nameof(StatusScreenCtorPostfix));
            // Every simulation tick: the server-side reading happens here.
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(PanelTickPostfix));
            // Optional: lets the refresh stop as soon as the terminal closes.
            GridPanel.TerminalScreenField = Bind.Field(typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent), "_terminalScreen", out var why);
            if (GridPanel.TerminalScreenField == null)
                Log.Write($"Terminal-closed detection off ({why}); live refresh stops after 15 minutes instead.");
        });

        // Host <-> guest link (shared PeLink.cs, tag "TP"): guests ask the host for the reading.
        Link = PeLink.Define("TP", "ThrustProfilerMP");
        GuestThrust.Setup();

        Rename = Feature.Define("Name thrusters by direction (key)", f =>
        {
            // A character sat down in a seat: remember which seat is the player's.
            f.Postfix(typeof(SeatableComponent), "SittingStarted", typeof(Hooks), nameof(SittingStartedPostfix));
            // Every simulation tick: a pending rename is carried out on the server here.
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(RenameTickPostfix));
        });
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Panel.Run(() =>
        {
            // No world loaded: forget the selection. Otherwise stop refreshing once the terminal closes.
            var client = Sessions.Client;
            if (client == null)
                GridPanel.Reset();
            else
            {
                GridPanel.CheckTerminalOpen(client);
                GuestThrust.CaptureLocalIdentity(client);
            }
        });
        // Link housekeeping (hello/welcome), then the guest's request refresh.
        Link.Run(() =>
        {
            PeLink.Tick();
            if (Sessions.Server == null)
                Panel.Run(GuestThrust.Tick);
        });
        Rename.Run(() =>
        {
            // Start listening for the rename key once a world is loaded.
            if (Sessions.Client != null)
                Renamer.EnsureSubscribed();
        });
    }

    // Harmony passes "__instance": the object the original game method ran on.
    private static void GridShownPostfix(ControlPanelViewModel __instance) =>
        Panel.Run(() => GridPanel.OnGridShown(__instance));

    private static void StatusScreenCtorPostfix(Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views.GridStatusScreen __instance) =>
        Panel.Run(() => GridPanel.OnStatusScreenBuilt(__instance));

    private static void PanelTickPostfix(Scene __instance) =>
        Panel.Run(() => GridPanel.OnSceneTick(__instance));

    private static void SittingStartedPostfix(SeatableComponent __instance) =>
        Rename.Run(() => Renamer.OnSittingStarted(__instance));

    private static void RenameTickPostfix(Scene __instance) =>
        Rename.Run(() => Renamer.OnSceneTick(__instance));
}
