using Keen.Game2.Simulation.GameSystems.Movement;
using Keen.Game2.Simulation.GameSystems.RangedAffectGenerators.Atmosphere;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Water;

namespace ThrustProfilerMP.Game;

/// <summary>
/// Server thread only (single player in-process server). Reads one grid: the reference seat,
/// thrust per direction relative to it, and empty mass. Also renames thrusters by direction.
///
/// Components are found with `is` over entity.Components (exact-type TryGet misses subclasses such
/// as FunctionalBlockComponent : CubeBlockComponent).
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

    /// <summary>Every block on a grid. The grid's block octree holds them; entries may be null.</summary>
    private static Span<CubeBlockComponent?> Blocks(Entity grid)
    {
        var storage = Find<BlockOctreeComponent>(grid);
        return storage == null ? Span<CubeBlockComponent?>.Empty : storage.GetAllCubeBlocks();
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
    /// Reads one grid in three steps:
    ///   1. one pass over all blocks: add up thrust per grid axis, find seats and cockpits,
    ///      and add up cargo/crew mass;
    ///   2. pick the reference seat and turn grid axes into seat-relative directions;
    ///   3. empty mass = the grid's total mass minus cargo and crew.
    /// </summary>
    public static GridReading Read(Entity grid) => Read(grid, null, false);

    /// <summary>
    /// viewerSeat: the seat block the asking player sits in (null if standing). viewerKnown: we know
    /// who is asking, so an occupied seat that isn't theirs is "another player's seat", not "your seat".
    /// </summary>
    public static GridReading Read(Entity grid, Entity? viewerSeat, bool viewerKnown)
    {
        var r = new GridReading();
        // Air density and water submersion where the grid is: they set each thrust type's efficiency.
        float density = 0f, water = 0f;
        if (grid.Data.TryGet<AirData>(out var air)) density = air.Density;
        if (grid.Data.TryGet<WaterSubmersionData>(out var sub)) water = sub.Submersion;
        // The game's thrust classes (ion, atmospheric, hydrogen...) with their efficiency curves.
        var classes = Singleton<DefinitionManager>.Instance.GetConfiguration<ThrustClassesConfiguration>();

        // One pass over the blocks: thrust per GRID-space direction, seats, dynamic (cargo/crew) mass.
        // Indexed by the grid axis number masked to 0..7 (only 6 are used); 8 slots keep the mask safe.
        var ratedGrid = new float[8];
        var availGrid = new float[8];
        // piloted: any occupied seat. pilotedCockpit: an occupied cockpit (preferred).
        // firstCockpit: the fallback when nobody sits anywhere.
        CubeBlockComponent? piloted = null, pilotedCockpit = null, firstCockpit = null;
        float dynamicKg = 0f;
        foreach (var block in Blocks(grid))
        {
            if (block == null)
                continue;
            var entity = block.Entity;
            // Mass that comes and goes: inventory contents and seated characters.
            dynamicKg += IDynamicMassProvider.CollectDynamicMassFor(entity);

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

        // Step 2: the reference seat, in order of preference: the occupied cockpit, any occupied
        // seat, the first cockpit, or (none at all) the grid's own axes.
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
            r.AvailableN[i] += availGrid[g];
        }

        // Step 3: ComputedMass is the same total the terminal's Mass shows (blocks + cargo + crew).
        var mass = Find<GridMassComputerComponent>(grid);
        if (mass != null && mass.ComputedMass > 0f)
        {
            r.CargoAndCrewKg = dynamicKg;
            r.EmptyMassKg = Math.Max(0f, mass.ComputedMass - dynamicKg);
        }
        return r;
    }

    /// <summary>Only on the player's key press: adds the direction word to every thruster's current
    /// name on the seat's grid ("&lt;name&gt; &lt;Direction&gt;"). Returns how many changed.</summary>
    public static int RenameThrusters(Entity seatBlockEntity, out string seatName)
    {
        seatName = "";
        // The seat block and the grid it's on.
        var seat = Find<CubeBlockComponent>(seatBlockEntity);
        var grid = seat?.Grid?.Entity;
        if (seat == null || grid == null)
            return 0;
        seatName = NameOf(seat);
        var o = OrientationOf(seat);
        int renamed = 0;
        foreach (var block in Blocks(grid))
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

