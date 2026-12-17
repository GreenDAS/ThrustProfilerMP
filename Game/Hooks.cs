// The game hooks this plugin uses, grouped into two features. SE2Core checks each feature's hooks
// against the installed game at startup; if an update renamed something, only that feature is
// switched off (with a line in the log) instead of crashing the game.
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.VRage.DCS.Scenes;
using SE2Core;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Features:
///  - Panel:  select the grid row in the terminal Control Panel to see max thrust in each of the six
///            directions relative to the seat you're in (else the first cockpit), plus empty mass.
///            Every player (guest, host, single player) reads the grid from their own game's copy,
///            refreshed about once a second (GridPanel). Fully player-side since 2026-12-15: the
///            plugin sends nothing over the network, so the host doesn't need it. Grids not loaded
///            in your game show "Grid not loaded".
///  - Rename: press a key (default NumpadMultiply) while seated to add the direction word to every
///            thruster's name on that grid. Only on the key press, never automatically.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    // Set by Declare(). Feature.Run(...) only runs code while that feature is ON.
    // (The host-guest "Link" feature was removed on 2026-12-15 with the host request.)
    public static Feature Panel = null!, Rename = null!;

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
            // A terminal screen was opened: remember it, so a grid selection can find the block
            // (client entity) the terminal was opened on (GridPanel step 1).
            f.Postfix(typeof(Keen.Game2.Client.UI.TerminalScreen.TerminalScreenViewModel), ".ctor", typeof(Hooks), nameof(TerminalCtorPostfix));
            // Every simulation tick, client and server scenes: finding and reading the grid happen here.
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(PanelTickPostfix));
            // Optional: lets the refresh stop as soon as the terminal closes.
            GridPanel.TerminalScreenField = Bind.Field(typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent), "_terminalScreen", out var why);
            if (GridPanel.TerminalScreenField == null)
                Log.Write($"Terminal-closed detection off ({why}); live refresh stops after 15 minutes instead.");
        });

        Rename = Feature.Define("Name thrusters by direction (key)", f =>
        {
            // Every simulation tick: a pending rename finds your seat (client tick on retail) and is
            // carried out on the server here. Your seat is found by the game's ids (Renamer).
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(RenameTickPostfix));
        });
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        // Who the local player is, and forgetting players when the world unloads, is greensutil's
        // job now (GreensUtil.Player), so nothing for that here.
        Panel.Run(() =>
        {
            // No world loaded: forget the selection. Otherwise stop refreshing once the terminal closes.
            var client = Sessions.Client;
            if (client == null)
                GridPanel.Reset();
            else
                GridPanel.CheckTerminalOpen(client);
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

    private static void TerminalCtorPostfix(Keen.Game2.Client.UI.TerminalScreen.TerminalScreenViewModel __instance) =>
        Panel.Run(() => GridPanel.OnTerminalBuilt(__instance));

    private static void PanelTickPostfix(Scene __instance) =>
        Panel.Run(() => GridPanel.OnSceneTick(__instance));

    private static void RenameTickPostfix(Scene __instance) =>
        Rename.Run(() => Renamer.OnSceneTick(__instance));
}
