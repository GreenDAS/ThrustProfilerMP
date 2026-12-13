// Plain data and text formatting for the Thrust Profiler panel. Nothing here touches the game,
// so this file never needs fixing after a game update.
using System.Globalization;
using System.Text;

namespace ThrustProfilerMP;

/// <summary>Directions relative to the reference seat. Order = display order.</summary>
internal enum RelDir { Forward, Backward, Up, Down, Left, Right }

/// <summary>What the reference orientation came from.</summary>
internal enum RefKind { SeatedHere, FirstCockpit, GridAxes, SomeoneSeated }

/// <summary>One grid, as plain numbers (no game types).</summary>
internal sealed class GridReading
{
    /// <summary>Which block the directions are measured from (see RefKind).</summary>
    public RefKind Reference;
    /// <summary>That block's name as shown in the terminal, such as "Cockpit".</summary>
    public string ReferenceName = "";
    // Both arrays below are indexed by (int)RelDir: [0] Forward, [1] Backward ... [5] Right.
    /// <summary>Rated max thrust per relative direction (the way it pushes the grid), newtons.</summary>
    public readonly float[] RatedN = new float[6];
    /// <summary>Thrust available right now per direction (on/off, power/fuel, air density), newtons.</summary>
    public readonly float[] AvailableN = new float[6];
    /// <summary>How many thrusters the grid has.</summary>
    public int Thrusters;
    /// <summary>Kilograms. Null when the grid's mass isn't known.</summary>
    public float? EmptyMassKg;
    /// <summary>Kilograms of inventory contents and seated characters (total mass minus empty mass).</summary>
    public float? CargoAndCrewKg;
}

/// <summary>Builds the text shown in the grid's status box, and the direction words for renaming.</summary>
internal static class GridText
{
    // Shown until the first server reading arrives.
    public const string Waiting = "Thrust and empty mass: reading...";
    // Shown as a multiplayer guest, where the plugin can't read the server's state.
    public const string NeedsSinglePlayer = "Thrust and empty mass are only available in single player.";
    // Multiplayer guest: what the host link says.
    public const string WaitingForHost = "Thrust and empty mass: asking the host...";
    public const string HostLacksPlugin = "Host doesn't run Thrust Profiler MP, so thrust and empty mass can't be read here.";
    public const string HostGridNotFound = "Thrust and empty mass: the host couldn't find this grid.";
    public const string HostNoAnswer = "Thrust and empty mass: no answer from the host yet.";

    /// <summary>The English word for a direction, used in the panel and in thruster names.</summary>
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
        // Strip one existing direction word from the end, if there is one.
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

    /// <summary>
    /// The panel text, for example:
    ///   Max thrust, relative to Cockpit (your seat):
    ///   Forward: 120 kN
    ///   Backward: 80.0 kN (now 40.0 kN)
    ///   ...
    ///   Empty mass: 12,345 kg (plus 678 kg cargo and crew)
    ///   Press NumpadMultiply while seated to name thrusters by direction.
    /// "(now ...)" only appears when less than the rated thrust is available right now.
    /// </summary>
    public static string Format(GridReading r, string renameKeyLabel)
    {
        var sb = new StringBuilder();
        // Heading: say which seat the directions are relative to.
        switch (r.Reference)
        {
            case RefKind.SeatedHere:
                sb.Append("Max thrust, relative to ").Append(r.ReferenceName).Append(" (your seat):");
                break;
            case RefKind.SomeoneSeated:
                sb.Append("Max thrust, relative to ").Append(r.ReferenceName).Append(" (another player's seat):");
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
            // One line per direction, in RelDir order.
            for (int i = 0; i < 6; i++)
            {
                float rated = r.RatedN[i], now = r.AvailableN[i];
                sb.Append('\n').Append(Word((RelDir)i)).Append(": ").Append(Force(rated));
                if (rated > 0f && now < rated * 0.999f)
                    sb.Append(" (now ").Append(Force(now)).Append(')');
            }
        }

        // Mass, with cargo and crew mentioned only when there's at least half a kilo of it.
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

    /// <summary>Formats a force as N, kN or MN, with fewer decimals for bigger numbers.
    /// Invariant culture keeps "." as the decimal point on every PC.</summary>
    public static string Force(float newtons)
    {
        var ci = CultureInfo.InvariantCulture;
        float a = Math.Abs(newtons);
        if (a >= 1_000_000f) return (newtons / 1_000_000f).ToString(a >= 10_000_000f ? "0.0" : "0.00", ci) + " MN";
        if (a >= 1_000f) return (newtons / 1_000f).ToString(a >= 100_000f ? "0" : "0.0", ci) + " kN";
        return newtons.ToString("0", ci) + " N";
    }

    /// <summary>Whole kilograms with thousands separators, such as "12,345 kg".</summary>
    public static string Mass(float kg) => kg.ToString("#,0", CultureInfo.InvariantCulture) + " kg";

    // ---------------- host -> guest reply, as short text ----------------
    // "<refKind>;<thrusters>;<rated x6>;<available x6>;<emptyKg or ->;<extraKg or ->;<refName>"
    // Whole newtons/kilograms; the name goes last because it may contain any character.

    public static string Encode(GridReading r)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append((int)r.Reference).Append(';').Append(r.Thrusters);
        foreach (var v in r.RatedN) sb.Append(';').Append(MathF.Round(v).ToString("0", ci));
        foreach (var v in r.AvailableN) sb.Append(';').Append(MathF.Round(v).ToString("0", ci));
        sb.Append(';').Append(r.EmptyMassKg is float e ? MathF.Round(e).ToString("0", ci) : "-");
        sb.Append(';').Append(r.CargoAndCrewKg is float x ? MathF.Round(x).ToString("0", ci) : "-");
        sb.Append(';').Append(r.ReferenceName);
        return sb.ToString();
    }

    public static GridReading? Decode(string s)
    {
        var ci = CultureInfo.InvariantCulture;
        var f = s.Split(';', 17);
        if (f.Length != 17 || !int.TryParse(f[0], out int kind) || !int.TryParse(f[1], out int n))
            return null;
        var r = new GridReading { Reference = (RefKind)kind, Thrusters = n, ReferenceName = f[16] };
        for (int i = 0; i < 6; i++)
        {
            if (!float.TryParse(f[2 + i], NumberStyles.Float, ci, out r.RatedN[i]) ||
                !float.TryParse(f[8 + i], NumberStyles.Float, ci, out r.AvailableN[i]))
                return null;
        }
        r.EmptyMassKg = float.TryParse(f[14], NumberStyles.Float, ci, out var e) ? (float?)e : null;
        r.CargoAndCrewKg = float.TryParse(f[15], NumberStyles.Float, ci, out var x) ? (float?)x : null;
        return r;
    }
}
