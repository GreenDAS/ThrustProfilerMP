// Waits for greensutil (the shared helper plugin) before this plugin touches any greensutil class.
using System.Runtime.CompilerServices;
using SE2Core;

namespace ThrustProfilerMP;

/// <summary>
/// Is greensutil there and ready? ThrustProfilerMP uses greensutil's Player, Grid, Lookup and
/// PluginLog, so it starts nothing until greensutil says it is ready.
///
/// greensutil must come FIRST in the -plugins: launch line. It installs its game hooks about a second
/// after the engine is up, so a plugin listed after it normally waits only a moment. Two things can go
/// wrong, and both end with one log line instead of a crash:
///   - GreensUtil.dll can't be loaded at all (missing): the first call throws FileNotFoundException.
///   - GreensUtil.dll loads (it sits next to this DLL) but greensutil's own plugin never ran, because
///     it isn't in the -plugins: line: Loaded stays false.
/// Either way <see cref="Check"/> tries once a second, logs every miss, and after 5 tries gives up
/// with "put GreensUtil.dll first in the -plugins: line" (Dan's retry rule).
///
/// Every greensutil call sits in its own never-inlined method, so a missing GreensUtil.dll throws
/// inside the try/catch here, not when the plugin's pump is compiled.
/// </summary>
internal sealed class GreensGate
{
    private const int MaxTries = 5;
    private int _tries;
    private bool _gaveUp, _loggedWait, _loggedReady;

    /// <summary>True after 5 failed tries: greensutil is missing, the plugin stays off this run.</summary>
    public bool GaveUp => _gaveUp;

    /// <summary>Timer thread, once a second, only once the engine exists. True when greensutil is ready.</summary>
    public bool Check()
    {
        if (_gaveUp)
            return false;
        try
        {
            if (ReadyCore())
            {
                if (!_loggedReady)
                {
                    _loggedReady = true;
                    Log.Write($"greensutil {VersionCore()} is ready.");
                }
                return true;
            }
            if (LoadedCore())
            {
                // Loaded and still starting up: it gets ready by itself, so this isn't a failed try.
                if (!_loggedWait)
                {
                    _loggedWait = true;
                    Log.Write("Waiting for greensutil to finish starting.");
                }
                return false;
            }
            Miss("GreensUtil.dll is loaded but greensutil's plugin didn't run (it isn't in the -plugins: line)");
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException)
        {
            Miss($"GreensUtil.dll can't be loaded ({ex.GetType().Name})");
        }
        return false;
    }

    private void Miss(string why)
    {
        _tries++;
        Log.Write($"greensutil not ready, try {_tries} of {MaxTries}: {why}.");
        if (_tries < MaxTries)
            return;
        _gaveUp = true;
        Log.Write("greensutil isn't loaded: put GreensUtil.dll first in the -plugins: line. ThrustProfilerMP stays off until the game is restarted with it.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)] private static bool ReadyCore() => GreensUtil.Greens.Ready;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool LoadedCore() => GreensUtil.Greens.Loaded;
    [MethodImpl(MethodImplOptions.NoInlining)] private static string VersionCore() => GreensUtil.Greens.Version;
}
