using System.Buffers.Binary;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using AtlasPlayer.App.Services;
using AtlasPlayer.App.ViewModels;
using AtlasPlayer.App.Views;
using AtlasPlayer.Core.Ripping.Cd;
using AtlasPlayer.Core.Ripping.Dvd;

namespace AtlasPlayer.App.Tests;

public class RipDialogTests
{
    private static readonly OpticalDrive Cd = new("/dev/sr0", "sr0", "Audio CD");
    internal static readonly OpticalDrive Dvd = new("/run/media/me/CONCERT", "sr1", "CONCERT");

    /// <summary>Three tracks of seeded noise standing in for a CD in a drive.</summary>
    internal static ImageCdDrive CdDrive()
    {
        var audio = new byte[900 * CdToc.SectorBytes];
        new Random(3).NextBytes(audio);
        var toc = new CdToc([new CdTrack(1, 0, true), new CdTrack(2, 300, true), new CdTrack(3, 600, true)], 900);
        return new ImageCdDrive(new MemoryStream(audio), toc)
        {
            CdText = new CdText("Test Album", "Test Artist", new Dictionary<int, string> { [1] = "One", [2] = "Two", [3] = "Three" },
                new Dictionary<int, string>()),
        };
    }

    internal static DvdInfo DvdDisc() => new()
    {
        Name = "Concert",
        Titles =
        [
            new DvdTitle(1, 1, 1, 1, TimeSpan.FromMinutes(2), [], []),
            new DvdTitle(2, 1, 12, 1, TimeSpan.FromMinutes(95), [new DvdAudio("AC-3", 6, "en")], ["en"]),
        ],
        Files = [("VIDEO_TS.IFO", 2048L)],
    };

    internal static RipDialogViewModel Dialog(Rig r, OpticalDrive drive, ImageCdDrive? cd = null, IReadOnlySet<string>? encoders = null) =>
        new(r.Vm, [drive], drive.Root, _ => cd ?? CdDrive(), _ => DvdDisc(), flac: "", ffmpeg: "/usr/bin/ffmpeg", online: false,
            ffprobe: "/usr/bin/ffprobe", // named, so no machine's own tools (or their absence, on Windows) count
            encoders: encoders ?? new HashSet<string> { "libx264", "libx265" });

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition());
    }

    [Fact]
    public async Task An_audio_cd_reads_with_its_cd_text_and_rips_to_the_music_folder()
    {
        using var r = new Rig();
        var vm = Dialog(r, Cd);
        await Until(() => vm.IsCd);
        Assert.Equal("Test Artist", vm.AlbumArtist);
        Assert.Equal("Test Album", vm.Album);
        Assert.Equal(["One", "Two", "Three"], vm.Tracks.Select(t => t.Title));
        Assert.Equal(1, vm.FormatIndex); // no FLAC encoder given: WAV
        Assert.Contains("isn't in AccurateRip's list", vm.OffsetNote);
        // Save in follows the tags (Music/Artist/Album) until it's set by hand; then it stays.
        Assert.Equal(Path.Combine(r.Paths.Music, "Test Artist", "Test Album"), vm.CdFolder);
        vm.Album = "Test Album: Deluxe";
        vm.Date = "1991";
        Assert.Equal(Path.Combine(r.Paths.Music, "Test Artist", "Test Album - Deluxe (1991)"), vm.SaveFolder);
        var folder = Path.Combine(r.Paths.Music, "My rips");
        vm.SaveFolder = folder;
        vm.Album = "Test Album";
        vm.Date = "";
        Assert.Equal(folder, vm.SaveFolder);

        vm.Tracks[1].Title = "Two (Remix)";
        vm.OffsetText = "+6";
        Assert.Equal(6, vm.Offset);
        Assert.True(vm.StartCommand.CanExecute(null));
        vm.StartCommand.Execute(null);
        await Until(() => !r.Vm.IsRipping && r.Vm.RipResult.Length > 0);
        Assert.StartsWith("Ripped 3 tracks", r.Vm.RipResult);
        // Exactly there: no Artist/Album folder made inside it.
        Assert.Equal(folder, r.Vm.LastRipFolder);
        Assert.True(File.Exists(Path.Combine(folder, "02 - Two (Remix).wav")));
        Assert.Contains("6 (set by hand)", File.ReadAllText(Path.Combine(folder, "Test Artist - Test Album.log")));
        // Each track's result, under the rip: offline, neither database was asked.
        Assert.True(r.Vm.HasRipOutcomes);
        Assert.Equal(["One", "Two (Remix)", "Three"], r.Vm.RipOutcomes.Select(o => o.Name));
        Assert.All(r.Vm.RipOutcomes, o => Assert.Equal(RipTrackState.Unknown, o.State));
        Assert.Equal("CTDB: not asked", r.Vm.RipOutcomes[0].Ctdb);

        // The same files checked later, from the folder (Verify a CD rip…): the TOC from the rip's log.
        await r.Vm.VerifyRipAsync(folder, online: false);
        Assert.StartsWith($"Checked 3 tracks in {folder}: AccurateRip and the CUETools database couldn't be reached", r.Vm.RipResult);
        Assert.Equal(3, r.Vm.RipOutcomes.Count);
        Assert.Equal("Rip checked: My rips", r.Vm.RipOutcomesTitle);
        vm.Dispose();
    }

    [Fact]
    public void A_tracks_result_says_both_databases()
    {
        var ar = new Core.Ripping.Cd.AccurateRipResult(2, 12, 14, true);
        var good = MainViewModel.Outcome(1, "Jam", ar, true, new Core.Ripping.Cd.CtdbTrackResult(6683, 6712));
        Assert.Equal(("AccurateRip ✓ 12", "CTDB ✓ 6683/6712", RipTrackState.Accurate, "✓"), (good.AccurateRip, good.Ctdb, good.State, good.Mark));
        var bad = MainViewModel.Outcome(2, "Jam", Core.Ripping.Cd.AccurateRipResult.NotInDatabase, true, new Core.Ripping.Cd.CtdbTrackResult(0, 6712));
        Assert.Equal(("AccurateRip: not in database", "CTDB ✗ 0/6712", RipTrackState.NotAccurate), (bad.AccurateRip, bad.Ctdb, bad.State));
        Assert.Equal("; CTDB: the whole disc matches 6596 of 6712 rips",
            MainViewModel.CtdbSummary(new Core.Ripping.Cd.CtdbResult(true, 6712, 6596, 1225, [])));
    }

    [Fact]
    public async Task Only_the_tracks_ticked_are_ripped()
    {
        using var r = new Rig();
        var vm = Dialog(r, Cd);
        await Until(() => vm.IsCd);
        Assert.All(vm.Tracks, t => Assert.True(t.IsChecked));
        Assert.Equal("All 3 tracks · 0:12", vm.TracksSummary); // 300 sectors (4 s) each
        Assert.Null(vm.CheckedTracks);

        vm.NoTracksCommand.Execute(null);
        Assert.Equal("No tracks ticked", vm.TracksSummary);
        Assert.False(vm.StartCommand.CanExecute(null));
        vm.Tracks[1].IsChecked = true;
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.StartsWith("Track 2 of 3 · 0:04", vm.TracksSummary);
        Assert.Equal([2], vm.CheckedTracks);

        vm.StartCommand.Execute(null);
        await Until(() => !r.Vm.IsRipping && r.Vm.RipResult.Length > 0);
        Assert.StartsWith("Ripped track 2 of 3", r.Vm.RipResult);
        var folder = Path.Combine(r.Paths.Music, "Test Artist", "Test Album");
        Assert.Equal(["02 - Two.wav", "Test Artist - Test Album.log"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        vm.Dispose();
    }

    [Fact]
    public async Task All_ticks_every_track_again()
    {
        using var r = new Rig();
        var vm = Dialog(r, Cd);
        await Until(() => vm.IsCd);
        vm.Tracks[0].IsChecked = false;
        vm.Tracks[2].IsChecked = false;
        Assert.StartsWith("Track 2 of 3", vm.TracksSummary);
        vm.AllTracksCommand.Execute(null);
        Assert.Null(vm.CheckedTracks);
        Assert.Equal("All 3 tracks · 0:12", vm.TracksSummary);
        vm.Dispose();
    }

    [Fact]
    public async Task A_dvd_offers_its_titles_with_the_longest_first_picked()
    {
        using var r = new Rig();
        var vm = Dialog(r, Dvd);
        Assert.True(vm.IsDvd);
        Assert.Equal(2, vm.SelectedTitle!.Number);
        Assert.True(vm.IsMkv);
        // The raw drive on Linux, for libdvdcss's keys; on Windows the drive by its name ("D:").
        Assert.Equal(OperatingSystem.IsWindows() ? "sr1" : "/dev/sr1", vm.Source);
        Assert.Equal(Path.Combine(r.Paths.Videos, "Concert"), vm.DvdFolder);
        vm.DvdModeIndex = 1;
        Assert.False(vm.IsMkv);
        vm.UseDvdSource("/home/me/Concert.iso");
        Assert.Equal("/home/me/Concert.iso", vm.Source);
        await Task.CompletedTask;
    }

    [Fact]
    public void A_drive_without_a_disc_or_with_something_else_says_so()
    {
        using var r = new Rig();
        var vm = new RipDialogViewModel(r.Vm, [new OpticalDrive("/dev/sr0", "sr0", null)], online: false);
        Assert.Equal(RipDiscKind.None, vm.Kind);
        Assert.False(vm.StartCommand.CanExecute(null));
        var data = new RipDialogViewModel(r.Vm, [Dvd], Dvd.Root, readDvd: _ => throw new InvalidDataException("no VIDEO_TS folder on this disc"),
            online: false);
        Assert.Contains("isn't an Audio CD or a DVD-Video", data.Message);
    }

    [Fact]
    public async Task Open_disc_hands_a_drive_to_the_ripper()
    {
        using var r = new Rig();
        r.Dialogs.NextDisc = MainViewModel.RipPrefix + "/dev/sr0";
        await r.Vm.OpenDiscCommand.ExecuteAsync(null);
        Assert.Equal(["/dev/sr0"], r.Dialogs.RipperOpenedWith);
        await r.Vm.OpenRipperCommand.ExecuteAsync(null);
        Assert.Equal(["/dev/sr0", null], r.Dialogs.RipperOpenedWith);
    }

    [Fact]
    public async Task A_cancelled_rip_says_nothing_was_kept()
    {
        using var r = new Rig();
        var audio = new byte[6000 * CdToc.SectorBytes];
        var toc = new CdToc([new CdTrack(1, 0, true), new CdTrack(2, 3000, true)], 6000);
        var drive = new ImageCdDrive(new MemoryStream(audio), toc);
        var disc = await r.Vm.CdRipper.ReadDiscAsync(drive, online: false);
        var rip = r.Vm.StartCdRipAsync(drive, disc, new CdRipOptions
        {
            Tags = disc.DefaultTags, Format = CdRipFormat.Wav, OutputRoot = r.Paths.Music, Offset = 0,
        });
        r.Vm.CancelRipCommand.Execute(null);
        await rip;
        Assert.False(r.Vm.IsRipping);
        Assert.Contains("cancelled", r.Vm.RipResult);
        // Said for 5 s, then gone (beta.15 kept it until the next rip).
        await Task.Delay(MainViewModel.MessageMilliseconds + 600);
        Assert.Equal("", r.Vm.RipResult);
    }

    [Fact]
    public void The_time_left_is_said_once_the_rip_is_under_way()
    {
        var now = TimeSpan.Zero;
        var eta = new MainViewModel.RipEta(() => now);
        now = TimeSpan.FromSeconds(5);
        Assert.Null(eta.Update(0.10)); // too soon to tell
        now = TimeSpan.FromSeconds(60);
        Assert.Equal(540, eta.Update(0.10)!.Value.TotalSeconds, 0.5); // a tenth in a minute: nine to go
        now = TimeSpan.FromSeconds(70);
        // Eased: about 8 min 50 s, not jumping to the 4 min 40 s a sudden 20% would say.
        Assert.InRange(eta.Update(0.20)!.Value.TotalSeconds, 400, 520);
        Assert.Equal("12 min left", MainViewModel.Left(TimeSpan.FromSeconds(700)));
        Assert.Equal("1 h 05 min left", MainViewModel.Left(TimeSpan.FromMinutes(64.5)));
        Assert.Equal("40 s left", MainViewModel.Left(TimeSpan.FromSeconds(37)));
        Assert.Equal("Writing title 1 · 37% · 1.2× · 12 min left",
            MainViewModel.DescribeRip(new Core.Ripping.RipProgress("Writing title 1", 0, 0, 0.37, 1.2), TimeSpan.FromSeconds(700)));
    }

    [Theory]
    [InlineData("Copy", 3, 14, 0.42, 8.1, "Track 3/14 · Copy · 42% · 8.1×")]
    [InlineData("Finding the gaps between tracks", 0, 14, 0, 0, "Finding the gaps between tracks…")]
    [InlineData("Writing title 1", 0, 0, 0.37, 0, "Writing title 1 · 37%")]
    public void Progress_reads_well(string stage, int track, int tracks, double fraction, double speed, string text) =>
        Assert.Equal(text, MainViewModel.DescribeRip(new Core.Ripping.RipProgress(stage, track, tracks, fraction, speed)));
}

public class RipUiTests
{
    [AvaloniaFact]
    public void The_rip_window_shows_a_cds_tags_and_tracks()
    {
        using var r = new Rig();
        var audio = new byte[300 * CdToc.SectorBytes];
        var toc = new CdToc([new CdTrack(1, 0, true), new CdTrack(2, 150, true)], 300);
        var drive = new ImageCdDrive(new MemoryStream(audio), toc);
        var vm = new RipDialogViewModel(r.Vm, [new OpticalDrive("/dev/sr0", "sr0", "Audio CD")], "/dev/sr0", _ => drive, flac: "/usr/bin/flac",
            online: false);
        for (var i = 0; i < 200 && !vm.IsCd; i++) { Thread.Sleep(10); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
        var w = new RipDialog { DataContext = vm };
        w.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsCd);
        Assert.Equal("Unknown Artist", w.FindControl<TextBox>("AlbumArtist")!.Text);
        Assert.Equal(0, w.FindControl<ComboBox>("Format")!.SelectedIndex); // FLAC, level 8
        Assert.True(w.FindControl<Button>("StartButton")!.IsEffectivelyEnabled);
        Assert.NotNull(w.CaptureRenderedFrame());
        w.Close();
    }

    [AvaloniaFact]
    public void The_top_bar_shows_a_rip_going_on()
    {
        using var r = new Rig();
        r.Vm.IsIdle = false;
        var bar = new TopBar { DataContext = r.Vm, Width = 1280 };
        bar.Show();
        Assert.False(bar.FindControl<TextBlock>("RipStatus")!.IsVisible);
        r.Vm.IsRipping = true;
        r.Vm.RipStatus = "Track 3/14 · Copy · 42%";
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(bar.FindControl<TextBlock>("RipStatus")!.IsVisible);
        bar.Close();
    }
}
