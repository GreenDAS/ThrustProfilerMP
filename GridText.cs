using System.Globalization;
using System.Text;

namespace ThrustProfilerMP;

/// <summary>Directions relative to the reference seat. Order = display order.</summary>
internal enum RelDir { Forward, Backward, Up, Down, Left, Right }

/// <summary>What the reference orientation came from.</summary>
internal enum RefKind { SeatedHere, FirstCockpit, GridAxes }

/// <summary>One grid, as plain numbers (no game types).</summary>
internal sealed class GridReading
{
    public RefKind Reference;
    public string ReferenceName = "";
    /// <summary>Rated max thrust per relative direction (the way it pushes the grid), newtons.</summary>
    public readonly float[] RatedN = new float[6];
    /// <summary>Thrust available right now per direction (on/off, power/fuel, air density), newtons.</summary>
    public readonly float[] AvailableN = new float[6];
    public int Thrusters;
    /// <summary>Kilograms. Null when the grid's mass isn't known.</summary>
    public float? EmptyMassKg;
    public float? CargoAndCrewKg;
}

internal static class GridText
{
    public const string Waiting = "Thrust and empty mass: reading...";
    public const string NeedsSinglePlayer = "Thrust and empty mass are only available in single player.";

    public static string Word(RelDir d) => d switch
    {
        RelDir.Forward => "Forward",
        RelDir.Backward => "Backward",
        RelDir.Up => "Up",
        RelDir.Down => "Down",
        RelDir.Left => "Left",
        _ => "Right",
    };

    /// <summary>"Atmospheric Thruster 1m" -> "Atmospheric Thruster 1m Up". A direction word already at
    /// the end (from an earlier press) is replaced, so pressing again never stacks words.</summary>
    public static string WithDirection(string current, RelDir d)
    {
        string name = (current ?? "").TrimEnd();
        for (int i = 0; i < 6; i++)
        {
            string suffix = " " + Word((RelDir)i);
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                name = name[..^suffix.Length].TrimEnd();
                break;
            }
        }
        return name + " " + Word(d);
    }

    public static string Format(GridReading r, string renameKeyLabel)
    {
        var sb = new StringBuilder();
        switch (r.Reference)
        {
            case RefKind.SeatedHere:
                sb.Append("Max thrust, relative to ").Append(r.ReferenceName).Append(" (your seat):");
                break;
            case RefKind.FirstCockpit:
                sb.Append("Max thrust, relative to ").Append(r.ReferenceName).Append(" (nobody seated, first cockpit):");
                break;
            default:
                sb.Append("Max thrust, relative to the grid (no cockpit found):");
                break;
        }

        if (r.Thrusters == 0)
            sb.Append("\nNo thrusters on this grid.");
        else
        {
            for (int i = 0; i < 6; i++)
            {
                float rated = r.RatedN[i], now = r.AvailableN[i];
                sb.Append('\n').Append(Word((RelDir)i)).Append(": ").Append(Force(rated));
                if (rated > 0f && now < rated * 0.999f)
                    sb.Append(" (now ").Append(Force(now)).Append(')');
            }
        }

        if (r.EmptyMassKg.HasValue)
        {
            sb.Append("\n\nEmpty mass: ").Append(Mass(r.EmptyMassKg.Value));
            if (r.CargoAndCrewKg is float extra && extra >= 0.5f)
                sb.Append(" (plus ").Append(Mass(extra)).Append(" cargo and crew)");
        }

        if (r.Thrusters > 0)
            sb.Append("\n\nPress ").Append(renameKeyLabel).Append(" while seated to name thrusters by direction.");
        return sb.ToString();
    }

    public static string Force(float newtons)
    {
        var ci = CultureInfo.InvariantCulture;
        float a = Math.Abs(newtons);
        if (a >= 1_000_000f) return (newtons / 1_000_000f).ToString(a >= 10_000_000f ? "0.0" : "0.00", ci) + " MN";
        if (a >= 1_000f) return (newtons / 1_000f).ToString(a >= 100_000f ? "0" : "0.0", ci) + " kN";
        return newtons.ToString("0", ci) + " N";
    }

    public static string Mass(float kg) => kg.ToString("#,0", CultureInfo.InvariantCulture) + " kg";
}
