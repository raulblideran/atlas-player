using System.Text;

namespace AtlasPlayer.Core.Playback;

/// <summary>
/// Playlists as .m3u (UTF-8, as .m3u8): a line per file. Files under the playlist's own folder
/// are written relative to it, so a music folder keeps its playlist when moved; others in full.
/// </summary>
public static class M3u
{
    public static string Write(IEnumerable<(string Path, string? Title)> entries, string playlistFile)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(playlistFile)) ?? "";
        var b = new StringBuilder("#EXTM3U\n");
        foreach (var (path, title) in entries)
        {
            if (title is { Length: > 0 }) b.Append("#EXTINF:-1,").Append(title.Replace('\n', ' ')).Append('\n');
            b.Append(Relative(path, folder)).Append('\n');
        }
        return b.ToString();
    }

    private static string Relative(string path, string folder)
    {
        if (path.Contains("://", StringComparison.Ordinal) || !Path.IsPathRooted(path)) return path;
        var relative = Path.GetRelativePath(folder, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }

    /// <summary>The playlist's files (full paths) and links, in order; comments and blank lines skipped.</summary>
    public static IReadOnlyList<string> Read(string text, string playlistFile)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(playlistFile)) ?? "";
        var list = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(line, UriKind.Absolute, out var uri)) line = uri.LocalPath;
            else if (!line.Contains("://", StringComparison.Ordinal))
            {
                line = line.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                line = Path.GetFullPath(Path.IsPathRooted(line) ? line : Path.Combine(folder, line));
            }
            list.Add(line);
        }
        return list;
    }
}
