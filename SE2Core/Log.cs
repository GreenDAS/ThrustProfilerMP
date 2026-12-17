// SE2Core - shared prototype core. VENDORED from the prototype-engineers skill (core\).
//
// LOCAL PATCH (2026-12-15, moving ThrustProfilerMP onto greensutil; not from the skill): the skill's
// Log made a new timestamped file every launch (<Short>_<time>_<pid>.log), so logs piled up. Dan's
// rule: one log per plugin, overwritten each session. This Log keeps the members SE2Core and the
// plugin use (Init, Write, Flush, Close, Short, Path) but writes through greensutil's PluginLog:
// %APPDATA%\SpaceEngineers2\<Short>\<Short>.log, emptied on each launch.
//
// When GreensUtil.dll can't be loaded at all (left out of the -plugins: line and not next to this
// DLL), this Log writes that SAME single file itself, so the "put GreensUtil.dll first" message
// still reaches the player. Every call to greensutil sits in its own never-inlined method inside a
// try/catch: a missing GreensUtil.dll then throws there, not in the plugin's constructor (an
// exception from a plugin constructor would take the game down).
// A core update from the skill would overwrite this file: re-apply the patch.
using System.Runtime.CompilerServices;

namespace SE2Core;

/// <summary>The plugin's log: greensutil's <c>PluginLog</c> when available, else the same single file written here.</summary>
internal static class Log
{
    // greensutil's log object, kept as object so this class never names a greensutil type in a field.
    private static object? _plugin;
    // Fallback writer, only used when GreensUtil.dll can't be loaded.
    private static StreamWriter? _fallback;
    private static readonly object FallbackLock = new();

    public static string Short { get; private set; } = "Plugin";
    public static string? Path { get; private set; }

    /// <summary>True while lines go through greensutil's PluginLog.</summary>
    public static bool UsingGreensUtil => _plugin != null;

    public static void Init(string shortName)
    {
        Short = shortName;
        try
        {
            _plugin = OpenPluginLog(shortName);
            Path = PluginLogPath(_plugin);
            return;
        }
        catch
        {
            _plugin = null;   // GreensUtil.dll couldn't be loaded: write the file ourselves
        }
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", shortName);
            Directory.CreateDirectory(dir);
            Path = System.IO.Path.Combine(dir, shortName + ".log");
            // Same rules as greensutil's PluginLog: one file, emptied on each launch, shareable.
            var stream = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            lock (FallbackLock)
                _fallback = new StreamWriter(stream) { AutoFlush = true };
            Write("greensutil (GreensUtil.dll) couldn't be loaded; writing this log without it.");
        }
        catch
        {
            _fallback = null; // logging is best-effort; never take down the game
        }
    }

    /// <summary>Queue a line (time and [Short] are added in front).</summary>
    public static void Write(string message)
    {
        if (_plugin != null)
        {
            try { PluginLogWrite(_plugin, message); return; }
            catch { }
        }
        lock (FallbackLock)
        {
            try { _fallback?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{Short}] {message}"); }
            catch { }
        }
    }

    /// <summary>Write queued lines to disk now. greensutil also flushes every log once a second, but
    /// only while its own plugin runs, so the plugin's pump calls this too.</summary>
    public static void Flush()
    {
        if (_plugin == null)
            return;
        try { PluginLogFlush(_plugin); }
        catch { }
    }

    public static void Close()
    {
        Flush();
        lock (FallbackLock)
        {
            try { _fallback?.Dispose(); } catch { }
            _fallback = null;
        }
    }

    // ---- the only places that name greensutil types (never inlined, see the file header) ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object OpenPluginLog(string name) => GreensUtil.PluginLog.For(name);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? PluginLogPath(object log) => ((GreensUtil.PluginLog)log).Path;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PluginLogWrite(object log, string message) => ((GreensUtil.PluginLog)log).Write(message);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PluginLogFlush(object log) => ((GreensUtil.PluginLog)log).Flush();
}
