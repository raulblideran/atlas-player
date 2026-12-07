using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AtlasPlayer.App.ViewModels;
using AtlasPlayer.App.Views;

namespace AtlasPlayer.App.Tests;

/// <summary>The queue panel (2.0.0-beta.16): what plays and what's next, to jump to, reorder, take off or keep.</summary>
public class QueueTests
{
    private static async Task<(Rig R, string A, string B, string C)> ThreeQueued()
    {
        var r = new Rig();
        var (a, b, c) = (r.MediaFile("a.mkv"), r.MediaFile("b.mkv"), r.MediaFile("c.mkv"));
        await r.Vm.OpenArgumentsAsync([a, b, c]);
        ResumeTests.Playing(r, a, 0);
        return (r, a, b, c);
    }

    [Fact]
    public async Task Q_shows_what_plays_and_whats_next()
    {
        var (r, _, _, _) = await ThreeQueued();
        using var _r = r;
        Assert.True(r.Vm.HandleKey("q"));
        Assert.True(r.Vm.IsQueueOpen);
        Assert.Equal(["a.mkv", "b.mkv", "c.mkv"], r.Vm.QueueItems.Select(i => i.Name));
        Assert.True(r.Vm.QueueItems[0].IsCurrent);
        Assert.Equal("3 files", r.Vm.QueueSummary);
        Assert.Equal(Path.GetFileName(r.Root), r.Vm.QueueItems[1].Detail); // the folder: which a.mkv this is
        r.Vm.HandleKey("q");
        Assert.False(r.Vm.IsQueueOpen);
    }

    [Fact]
    public async Task Rows_play_move_and_come_off()
    {
        var (r, a, b, c) = await ThreeQueued();
        using var _r = r;
        r.Vm.ToggleQueueCommand.Execute(null);
        r.Vm.PlayQueueItemCommand.Execute(r.Vm.QueueItems[2]);
        Assert.Contains("PlayIndex 2", r.Player.Calls);
        Assert.True(r.Vm.QueueItems[2].IsCurrent);
        r.Vm.MoveQueueItem(2, 0); // dragged to the top
        Assert.Equal([c, a, b], r.Player.Queue);
        Assert.True(r.Vm.QueueItems[0].IsCurrent); // the one playing moved with it
        r.Vm.RemoveQueueItemCommand.Execute(r.Vm.QueueItems[1]);
        Assert.Equal([c, b], r.Player.Queue);
        r.Vm.ClearQueueCommand.Execute(null);
        Assert.Equal([c], r.Player.Queue);
        Assert.Single(r.Vm.QueueItems);
    }

    [Fact]
    public async Task The_queue_saves_and_loads_as_an_m3u()
    {
        var (r, a, b, c) = await ThreeQueued();
        using var _r = r;
        var file = Path.Combine(r.Root, "mine.m3u");
        r.Dialogs.NextPlaylistSave = file;
        await r.Vm.SaveQueueCommand.ExecuteAsync(null);
        Assert.Equal([Path.GetFileName(r.Root) + ".m3u"], r.Dialogs.PlaylistSaveSuggested);
        Assert.Equal("#EXTM3U\na.mkv\nb.mkv\nc.mkv\n", File.ReadAllText(file));

        // Loaded later, in its own order (not sorted by name), what isn't there said.
        File.WriteAllText(file, "#EXTM3U\nc.mkv\ngone.mkv\na.mkv\n");
        r.Player.Calls.Clear();
        r.Dialogs.NextPlaylist = file;
        await r.Vm.LoadQueueCommand.ExecuteAsync(null);
        Assert.Equal([$"Open {c}", $"Append {a}"], r.Player.Calls.Where(x => x.StartsWith("Open") || x.StartsWith("Append")));
        Assert.Equal("1 of the playlist's files aren't there", r.Vm.StatusMessage);
    }

    [Fact]
    public async Task A_torrents_files_are_its_queue()
    {
        using var r = new Rig();
        await r.Vm.OpenInputAsync("magnet:?xt=urn:btih:08ada5a7a6183aae1e09d831df6748d566095a10");
        r.Vm.ToggleQueueCommand.Execute(null);
        Assert.Equal(["Trailer.mkv", "Sintel.mp4"], r.Vm.QueueItems.Select(i => i.Name)); // by path: Extras/ first
        Assert.True(r.Vm.QueueItems[1].IsCurrent); // the main video plays
        Assert.Equal("100 B", r.Vm.QueueItems[1].Detail.Replace(" ", " "));
        Assert.False(r.Vm.CanEditQueue); // the torrent's own: not moved, taken off or saved
        Assert.StartsWith("Torrent: 2 files", r.Vm.QueueSummary);
        r.Vm.PlayQueueItemCommand.Execute(r.Vm.QueueItems[0]);
        Assert.Equal("Trailer.mkv", r.Vm.SelectedTorrentFile?.Name);
        await r.Vm.PendingTorrentWork;
    }

    [AvaloniaFact]
    public async Task The_panel_lists_them_in_the_themes_colours()
    {
        var (r, _, _, _) = await ThreeQueued();
        using var _r = r;
        r.Vm.ToggleQueueCommand.Execute(null);
        var panel = new QueuePanel { DataContext = r.Vm, Height = 500 };
        panel.Show();
        Dispatcher.UIThread.RunJobs();
        var items = panel.FindControl<ItemsControl>("Items")!;
        Assert.Equal(3, items.ItemCount);
        Assert.Equal("3 files", panel.FindControl<TextBlock>("Summary")!.Text);
        Assert.True(panel.FindControl<Button>("ClearButton")!.IsEnabled);
        panel.Close();
    }

    [Fact]
    public void The_panel_sits_at_the_right_between_the_bars()
    {
        var area = new Avalonia.PixelRect(100, 50, 1920, 1080);
        var spot = OverlayPlacement.QueueRect(area, 360, 64, 118, 1.0)!.Value;
        Assert.Equal(new Avalonia.PixelRect(100 + 1920 - 360, 50 + 64, 360, 1080 - 64 - 118), spot);
        Assert.Null(OverlayPlacement.QueueRect(new Avalonia.PixelRect(0, 0, 400, 300), 360, 64, 118, 1.0)); // too small for it
    }
}
