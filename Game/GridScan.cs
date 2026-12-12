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
    private struct Orientation
    {
        public Base6Directions.Direction Forward, Up, Left;
    }

    private static T? Find<T>(Entity e) where T : class
    {
        foreach (var c in e.Components)
            if (c is T t)
                return t;
        return null;
    }

    private static Span<CubeBlockComponent?> Blocks(Entity grid)
    {
        var storage = Find<BlockOctreeComponent>(grid);
        return storage == null ? Span<CubeBlockComponent?>.Empty : storage.GetAllCubeBlocks();
    }

    private static string NameOf(CubeBlockComponent block) =>
        block is FunctionalBlockComponent fb ? fb.DisplayName.EvaluateText() : block.Definition.LocalizableBlockTypeDisplayName.EvaluateText();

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

    public static GridReading Read(Entity grid)
    {
        var r = new GridReading();
        float density = 0f, water = 0f;
        if (grid.Data.TryGet<AirData>(out var air)) density = air.Density;
        if (grid.Data.TryGet<WaterSubmersionData>(out var sub)) water = sub.Submersion;
        var classes = Singleton<DefinitionManager>.Instance.GetConfiguration<ThrustClassesConfiguration>();

        // One pass over the blocks: thrust per GRID-space direction, seats, dynamic (cargo/crew) mass.
        var ratedGrid = new float[8];
        var availGrid = new float[8];
        CubeBlockComponent? piloted = null, pilotedCockpit = null, firstCockpit = null;
        float dynamicKg = 0f;
        foreach (var block in Blocks(grid))
        {
            if (block == null)
                continue;
            var entity = block.Entity;
            dynamicKg += IDynamicMassProvider.CollectDynamicMassFor(entity);

            ThrusterComponent? thruster = null;
            SeatComponent? seat = null;
            bool cockpit = false;
            foreach (var c in entity.Components)
            {
                if (c is ThrusterComponent t) thruster = t;
                else if (c is SeatComponent s) seat = s;
                else if (c is CockpitComponent) cockpit = true;
            }
            if (seat?.Pilot != null)
            {
                piloted ??= block;
                if (cockpit) pilotedCockpit ??= block;
            }
            if (cockpit)
                firstCockpit ??= block;

            if (thruster == null || !entity.Data.TryGet<ThrustData>(out var td))
                continue;
            var def = thruster.Definition;
            int g = (int)td.Direction & 7;
            r.Thrusters++;
            ratedGrid[g] += def.ThrustPower;
            if (entity.Data.Has<DisabledTag>())
                continue;
            float eff = classes.ThrustClasses.TryGetValue(def.ThrustClass, out var cls)
                ? GridMovementCollectorComponent.GetThrustEfficiency(in cls, density, water)
                : 1f;
            availGrid[g] += td.MaxThrustPower * eff;   // MaxThrustPower is 0 without power/fuel
        }

        CubeBlockComponent? reference = pilotedCockpit ?? piloted;
        if (reference != null)
            r.Reference = RefKind.SeatedHere;
        else
        {
            reference = firstCockpit;
            r.Reference = reference != null ? RefKind.FirstCockpit : RefKind.GridAxes;
        }
        if (reference != null)
            r.ReferenceName = NameOf(reference);
        var o = OrientationOf(reference);
        foreach (Base6Directions.Direction d in new[] { Base6Directions.Direction.Forward, Base6Directions.Direction.Backward, Base6Directions.Direction.Up, Base6Directions.Direction.Down, Base6Directions.Direction.Left, Base6Directions.Direction.Right })
        {
            int i = (int)Relative(d, o), g = (int)d & 7;
            r.RatedN[i] += ratedGrid[g];
            r.AvailableN[i] += availGrid[g];
        }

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
        var seat = Find<CubeBlockComponent>(seatBlockEntity);
        var grid = seat?.Grid?.Entity;
        if (seat == null || grid == null)
            return 0;
        seatName = NameOf(seat);
        var o = OrientationOf(seat);
        int renamed = 0;
        foreach (var block in Blocks(grid))
        {
            if (block is not FunctionalBlockComponent fb || Find<ThrusterComponent>(block.Entity) == null)
                continue;
            if (!block.Entity.Data.TryGet<ThrustData>(out var td))
                continue;
            // Keep the block's current name (stock or player-given); only add/replace the direction word.
            string name = GridText.WithDirection(fb.DisplayName.RawText, Relative(td.Direction, o));
            if (fb.DisplayName.RawText != name)
            {
                fb.DisplayName = new LocalizableText(name);
                renamed++;
            }
        }
        return renamed;
    }
}

