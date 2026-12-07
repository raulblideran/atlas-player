using AtlasPlayer.Core.Playback;
using AtlasPlayer.Core.Settings;

namespace AtlasPlayer.Core.Tests;

/// <summary>The queue (2.0.0-beta.16): .m3u playlists, its button on the presets.</summary>
public class QueueCoreTests
{
    [Fact]
    public void A_playlist_keeps_files_beside_it_relative_and_reads_back_in_order()
    {
        var root = TestEnvironment.TempDir();
        var album = Path.Combine(root, "Album");
        var playlist = Path.Combine(root, "Album.m3u");
        var elsewhere = Path.Combine(Path.GetTempPath(), "elsewhere", "clip.mkv");
        var text = M3u.Write(
        [
            (Path.Combine(album, "02 Two.flac"), null),
            (Path.Combine(album, "01 One.flac"), "One"),
            (elsewhere, null),
            ("https://example.org/live.m3u8", null),
        ], playlist);
        Assert.Equal($"#EXTM3U\n{Path.Combine("Album", "02 Two.flac")}\n#EXTINF:-1,One\n{Path.Combine("Album", "01 One.flac")}\n{elsewhere}\nhttps://example.org/live.m3u8\n", text);
        Assert.Equal([Path.Combine(album, "02 Two.flac"), Path.Combine(album, "01 One.flac"), elsewhere, "https://example.org/live.m3u8"],
            M3u.Read(text, playlist));
        // Other players' playlists: Windows separators, a BOM, file:// links, blank lines.
        Assert.Equal([Path.Combine(album, "03 Three.flac"), Path.Combine(album, "04 Four.flac")],
            M3u.Read("﻿#EXTM3U\r\nAlbum\\03 Three.flac\r\n\r\n" + new Uri(Path.Combine(album, "04 Four.flac")).AbsoluteUri + "\r\n", playlist));
    }

    [Fact]
    public void Entries_show_their_title_or_file_name()
    {
        Assert.Equal("01 One.flac", new PlaylistEntry("/m/Album/01 One.flac", null, false).Name);
        Assert.Equal("One", new PlaylistEntry("/m/Album/01 One.flac", "One", false).Name);
        Assert.Equal("https://youtu.be/x", new PlaylistEntry("https://youtu.be/x", null, false).Name);
    }

    [Fact]
    public void A_bar_still_one_of_the_presets_gets_the_queue_button_once()
    {
        var path = Path.Combine(TestEnvironment.TempDir(), "settings.json");
        var simple = BarItems.Simple.Without(["queue"]);
        File.WriteAllText(path, $$"""
            { "settingsVersion": 8, "barLeft": {{Json(simple.Left)}}, "barCentre": {{Json(simple.Centre)}}, "barRight": {{Json(simple.Right)}} }
            """);
        var s = new SettingsStore(path).Load();
        Assert.True(BarItems.Simple.SameAs(s.BarLeft, s.BarCentre, s.BarRight));
        Assert.Contains("queue", s.BarRight);
        // A bar arranged by hand stays as it was: the queue is in the More menu.
        File.WriteAllText(path, """{ "settingsVersion": 8, "barLeft": [], "barCentre": ["play"], "barRight": ["more", "settings"] }""");
        var own = new SettingsStore(path).Load();
        Assert.Equal(["more", "settings"], own.BarRight);
        static string Json(IEnumerable<string> ids) => System.Text.Json.JsonSerializer.Serialize(ids);
    }
}
