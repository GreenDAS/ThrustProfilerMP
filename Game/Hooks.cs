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
    public static Feature Panel = null!, Rename = null!;

    public static void Declare()
    {
        Panel = Feature.Define("Grid thrust and empty mass in terminal", f =>
        {
            f.Postfix(typeof(ControlPanelViewModel), "ShowGridInInspector", typeof(Hooks), nameof(GridShownPostfix));
            f.Postfix(typeof(Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views.GridStatusScreen), ".ctor", typeof(Hooks), nameof(StatusScreenCtorPostfix));
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(PanelTickPostfix));
            GridPanel.TerminalScreenField = Bind.Field(typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent), "_terminalScreen", out var why);
            if (GridPanel.TerminalScreenField == null)
                Log.Write($"Terminal-closed detection off ({why}); live refresh stops after 15 minutes instead.");
        });

        Rename = Feature.Define("Name thrusters by direction (key)", f =>
        {
            f.Postfix(typeof(SeatableComponent), "SittingStarted", typeof(Hooks), nameof(SittingStartedPostfix));
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(RenameTickPostfix));
        });
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Panel.Run(() =>
        {
            var client = Sessions.Client;
            if (client == null)
                GridPanel.Reset();
            else
                GridPanel.CheckTerminalOpen(client);
        });
        Rename.Run(() =>
        {
            if (Sessions.Client != null)
                Renamer.EnsureSubscribed();
        });
    }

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
