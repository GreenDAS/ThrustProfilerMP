using Keen.Game2.Simulation.GameSystems.Movement;
using Keen.Game2.Simulation.GameSystems.RangedAffectGenerators.Atmosphere;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Movement;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;   // MaxThrustData, Thrust6Directions
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Water;
using GreensUtil;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Reads one grid: the reference seat, thrust per direction relative to it, and empty mass. Also
/// renames thrusters by direction. Call it on the thread of the scene the grid entity belongs to:
/// the client scene's tick for a client copy, the server scene's tick for a server copy.
///
/// Components are found with `is` over entity.Components (exact-type TryGet misses subclasses such
/// as FunctionalBlockComponent : CubeBlockComponent).
///
/// The grid itself (its blocks, name, PCU, empty and total mass) comes from greensutil's Grid class
/// (moved onto greensutil 2026-12-15); this class adds only what is Thrust Profiler's own job: thrust
/// per direction relative to a seat, and renaming thrusters.
/// </summary>
internal static class GridScan
{
    /// <summary>Which grid axes a seat's forward, up and left point along.
    /// Base6Directions = the six grid axes (Forward, Backward, Up, Down, Left, Right).</summary>
    private struct Orientation
    {
        public Base6Directions.Direction Forward, Up, Left;
    }

    /// <summary>The first component of type T (or a subclass of it) on an entity, or null.</summary>
    private static T? Find<T>(Entity e) where T : class
    {
        foreach (var c in e.Components)
            if (c is T t)
                return t;
        return null;
    }

    /// <summary>A block's name as the terminal shows it: its custom name if it has one
    /// (functional blocks), else its block type's display name.</summary>
    private static string NameOf(CubeBlockComponent block) =>
        block is FunctionalBlockComponent fb ? fb.DisplayName.EvaluateText() : block.Definition.LocalizableBlockTypeDisplayName.EvaluateText();

    /// <summary>The seat's orientation on its grid. No seat: use the grid's own axes.</summary>
    private static Orientation OrientationOf(CubeBlockComponent? seat)
    {
        if (seat == null)
            return new Orientation { Forward = Base6Directions.Direction.Forward, Up = Base6Directions.Direction.Up, Left = Base6Directions.Direction.Left };
        var o = seat.BlockOrientation;
        return new Orientation { Forward = o.Forward, Up = o.Up, Left = o.Left };
    }

    /// <summary>Grid-space push direction -> direction relative to the seat.</summary>
    private static RelDir Relative(Base6Directions.Direction d, in Orientation o)
    {
        if (d == o.Forward) return RelDir.Forward;
        if (d == o.Forward.GetOppositeDirection()) return RelDir.Backward;
        if (d == o.Up) return RelDir.Up;
        if (d == o.Up.GetOppositeDirection()) return RelDir.Down;
        if (d == o.Left) return RelDir.Left;
        return RelDir.Right;
    }

    /// <summary>
    /// Reads one grid. Works on ANY copy of the grid: the client's own copy (guest, host and single
    /// player alike: GridPanel's normal path) or the in-process server's copy (host / single player
    /// when the row's id resolves there). Everything it reads
    /// exists on both copies:
    ///   1. one pass over all blocks: rated thrust per grid axis (ThrusterComponent.Definition.ThrustPower
    ///      by ThrustData.Direction), seats and cockpits;
    ///   2. available thrust per grid axis from the grid's MaxThrustData.Regular (the server computes it
    ///      and sends it to every client);
    ///   3. pick the reference seat and turn grid axes into seat-relative directions;
    ///   4. cargo and crew = the grid's total mass minus the empty mass (both from greensutil's Grid,
    ///      read again here so the numbers are current).
    /// viewerSeat: the seat block the player we read for sits in (null if standing). viewerKnown: we
    /// know who that player is, so an occupied seat that isn't theirs is "another player's seat",
    /// not "your seat".
    /// </summary>
    public static GridReading Read(Grid gridInfo, Entity? viewerSeat, bool viewerKnown)
    {
        var r = new GridReading();
        // Name, block count, empty and total mass, read now (greensutil's Grid).
        gridInfo.Refresh();
        var grid = gridInfo.Entity;
        // Air density and water submersion where the grid is: they set each thrust type's efficiency.
        // Only needed for the per-thruster backup sum below (when the grid has no MaxThrustData).
        float density = 0f, water = 0f;
        if (grid.Data.TryGet<AirData>(out var air)) density = air.Density;
        if (grid.Data.TryGet<WaterSubmersionData>(out var sub)) water = sub.Submersion;
        // The game's thrust classes (ion, atmospheric, hydrogen...) with their efficiency curves.
        var classes = Singleton<DefinitionManager>.Instance.GetConfiguration<ThrustClassesConfiguration>();

        // One pass over the blocks: thrust per GRID-space direction and seats.
        // Indexed by the grid axis number masked to 0..7 (only 6 are used); 8 slots keep the mask safe.
        var ratedGrid = new float[8];
        var availGrid = new float[8];   // backup only: per-thruster sum, used if MaxThrustData is missing
        // piloted: any occupied seat. pilotedCockpit: an occupied cockpit (preferred).
        // firstCockpit: the fallback when nobody sits anywhere.
        CubeBlockComponent? piloted = null, pilotedCockpit = null, firstCockpit = null;
        foreach (var block in gridInfo.Blocks())
        {
            var entity = block.Entity;

            // What kind of block is it? Look at its components.
            ThrusterComponent? thruster = null;
            SeatComponent? seat = null;
            bool cockpit = false;
            foreach (var c in entity.Components)
            {
                if (c is ThrusterComponent t) thruster = t;
                else if (c is SeatComponent s) seat = s;
                else if (c is CockpitComponent) cockpit = true;
            }
            // "??=" keeps the first one found.
            if (seat?.Pilot != null)
            {
                piloted ??= block;
                if (cockpit) pilotedCockpit ??= block;
            }
            if (cockpit)
                firstCockpit ??= block;

            // From here on, thrusters only. ThrustData.Direction is the grid axis it pushes the grid along.
            if (thruster == null || !entity.Data.TryGet<ThrustData>(out var td))
                continue;
            var def = thruster.Definition;
            int g = (int)td.Direction & 7;
            r.Thrusters++;
            ratedGrid[g] += def.ThrustPower;   // rated: counts even when off or unpowered
            if (entity.Data.Has<DisabledTag>())
                continue;   // switched off: adds nothing to "now"
            float eff = classes.ThrustClasses.TryGetValue(def.ThrustClass, out var cls)
                ? GridMovementCollectorComponent.GetThrustEfficiency(in cls, density, water)
                : 1f;
            availGrid[g] += td.MaxThrustPower * eff;   // MaxThrustPower is 0 without power/fuel
        }

        // Step 2: available thrust per grid axis. The grid's MaxThrustData is what the game itself
        // uses to move the grid: the server's GridMovementCollectorComponent sums every working
        // thruster with its power/fuel and its efficiency in the current air density and water, and
        // sends the result to every client (SyncMaxThrusts). So guests, the host and single player
        // all read the same number. Regular holds one value per grid axis; GetDirectionValue(axis)
        // picks it. (Braking is the same as Regular.)
        // Thrust override: the game builds differ here. On the playtest (4.2) a thruster with an
        // override set is left OUT of Regular (the game keeps overridden thrust separately); on retail
        // (4.1) it is partly counted (its max thrust times the override level). So with an override
        // on, "(now ...)" can read lower on the playtest than on retail for the same ship.
        // Without MaxThrustData (shouldn't happen on a grid) fall back to the per-thruster sum above.
        bool synced = grid.Data.TryGet<MaxThrustData>(out var maxThrust);
        var regular = maxThrust.Regular;   // a copy: GetDirectionValue returns a ref, so it needs a variable
        r.AvailableFromGrid = synced;

        // Step 3: the reference seat, in order of preference: the viewer's own seat (if on this grid),
        // the occupied cockpit, any occupied seat, the first cockpit, or (none at all) the grid's axes.
        CubeBlockComponent? mine = viewerSeat != null ? Find<CubeBlockComponent>(viewerSeat) : null;
        if (mine != null && !ReferenceEquals(mine.Grid?.Entity, grid))
            mine = null;   // seated on another grid
        CubeBlockComponent? reference = mine ?? pilotedCockpit ?? piloted;
        if (mine != null)
            r.Reference = RefKind.SeatedHere;
        else if (reference != null)
            r.Reference = viewerKnown ? RefKind.SomeoneSeated : RefKind.SeatedHere;
        else
        {
            reference = firstCockpit;
            r.Reference = reference != null ? RefKind.FirstCockpit : RefKind.GridAxes;
        }
        if (reference != null)
            r.ReferenceName = NameOf(reference);
        var o = OrientationOf(reference);
        // Move each grid axis's totals into the matching seat-relative slot.
        foreach (Base6Directions.Direction d in new[] { Base6Directions.Direction.Forward, Base6Directions.Direction.Backward, Base6Directions.Direction.Up, Base6Directions.Direction.Down, Base6Directions.Direction.Left, Base6Directions.Direction.Right })
        {
            int i = (int)Relative(d, o), g = (int)d & 7;
            r.RatedN[i] += ratedGrid[g];
            r.AvailableN[i] += synced ? regular.GetDirectionValue(d) : availGrid[g];
        }

        // Step 4: empty mass = the sum of every block's own mass from its definition (no inventory,
        // no crew; the server's static grid mass is built from the same per-block values). Total mass
        // = the server's ComputedMass on the server copy, else the physics mass the server copies to
        // every client. Both come from greensutil's Grid. Cargo and crew = total minus empty (never
        // below zero: the two figures can differ by rounding).
        if (gridInfo.BlockCount > 0)
        {
            r.EmptyMassKg = gridInfo.EmptyMassKg;
            if (gridInfo.TotalMassKg is float total)
            {
                r.TotalMassKg = total;
                r.CargoAndCrewKg = Math.Max(0f, total - gridInfo.EmptyMassKg);
            }
        }
        return r;
    }

    /// <summary>Only on the player's key press: adds the direction word to every thruster's current
    /// name on the seat's grid ("&lt;name&gt; &lt;Direction&gt;"). Returns how many changed.</summary>
    public static int RenameThrusters(Entity seatBlockEntity, out string seatName)
    {
        seatName = "";
        // The seat block and the grid it's on (greensutil's Grid, from the seat block entity).
        var seat = Find<CubeBlockComponent>(seatBlockEntity);
        var grid = Grid.FromEntity(seatBlockEntity, out _);
        if (seat == null || grid == null)
            return 0;
        seatName = NameOf(seat);
        var o = OrientationOf(seat);
        int renamed = 0;
        foreach (var block in grid.Blocks())
        {
            // Only thrusters (they are functional blocks, which are the ones that have a name).
            if (block is not FunctionalBlockComponent fb || Find<ThrusterComponent>(block.Entity) == null)
                continue;
            if (!block.Entity.Data.TryGet<ThrustData>(out var td))
                continue;
            // Keep the block's current name (stock or player-given); only add/replace the direction word.
            string name = GridText.WithDirection(fb.DisplayName.RawText, Relative(td.Direction, o));
            // Setting DisplayName on the server is enough: the game sends the new name to clients.
            if (fb.DisplayName.RawText != name)
            {
                fb.DisplayName = new LocalizableText(name);
                renamed++;
            }
        }
        return renamed;
    }
}

