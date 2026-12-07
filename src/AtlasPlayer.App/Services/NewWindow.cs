using System.Diagnostics;

namespace AtlasPlayer.App.Services;

/// <summary>
/// Another window of Atlas Player for files opened while one runs (Settings → Playback, "a new
/// window"): a copy of the app started with <see cref="Flag"/>, which opens them without taking
/// over the single-instance address, so the first window keeps receiving what's opened later.
/// </summary>
public static class NewWindow
{
    public const string Flag = "--new-window";

    /// <summary>Whether the arguments ask for an extra window; they're given back without the flag.</summary>
    public static bool Asked(string[] args, out string[] rest)
    {
        rest = args.Where(a => a != Flag).ToArray();
        return rest.Length != args.Length;
    }

    /// <summary>How this copy of the app starts again: its executable, or dotnet with its dll (a development run).</summary>
    internal static ProcessStartInfo StartInfo(IReadOnlyList<string> args, string? processPath, string entryAssembly)
    {
        var exe = processPath ?? "dotnet";
        var info = new ProcessStartInfo(exe) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(entryAssembly);
        info.ArgumentList.Add(Flag);
        foreach (var a in args) info.ArgumentList.Add(a);
        return info;
    }

    /// <summary>Starts the window; false if it couldn't be started.</summary>
    public static bool Start(IReadOnlyList<string> args)
    {
        try
        {
            using var started = Process.Start(StartInfo(args, Environment.ProcessPath, typeof(NewWindow).Assembly.Location));
            return started is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
