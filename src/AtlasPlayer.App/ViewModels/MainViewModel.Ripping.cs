using System.Globalization;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AtlasPlayer.App.Services;
using AtlasPlayer.Core.Input;
using AtlasPlayer.Core.Playback;
using AtlasPlayer.Core.Ripping;
using AtlasPlayer.Core.Ripping.Cd;
using AtlasPlayer.Core.Ripping.Dvd;
using AtlasPlayer.Core.Settings;

namespace AtlasPlayer.App.ViewModels;

/// <summary>
/// Ripping: the job runs here rather than in its window, so closing the window leaves it
/// running, with its progress (and Cancel) at the top of the player, as downloads do.
/// </summary>
public sealed partial class MainViewModel
{
    [ObservableProperty] private bool _isRipping;
    [ObservableProperty] private string _ripStatus = "";
    [ObservableProperty] private double _ripFraction;
    /// <summary>How the last rip went, for its window.</summary>
    [ObservableProperty] private string _ripResult = "";
    [ObservableProperty] private string? _lastRipFolder;

    private CancellationTokenSource? _ripCts;
    private Task? _ripTask;

    /// <summary>MusicBrainz asks for a User-Agent that names the app and where it's from.</summary>
    internal static readonly HttpClient RipHttp = MakeRipHttp();

    private static HttpClient MakeRipHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        // A product token has no spaces: "AtlasPlayer/2.0.0".
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"{AppInfo.Name.Replace(" ", "", StringComparison.Ordinal)}/{AppInfo.Version} ( {AppInfo.Homepage} )");
        return http;
    }

    internal CdRipper CdRipper => new(RipHttp, _paths.RipCache);
    internal PortablePaths Paths => _paths;

    [RelayCommand]
    private async Task OpenRipper()
    {
        if (Dialogs is not null) await Dialogs.ShowRipperAsync(null);
    }

    [RelayCommand] private void CancelRip() => _ripCts?.Cancel();

    [RelayCommand]
    private void OpenRipFolder()
    {
        if (LastRipFolder is { } folder) Dialogs?.OpenFolder(File.Exists(folder) ? Path.GetDirectoryName(folder)! : folder);
    }

    /// <summary>A disc playing can't be ripped at the same time: the player lets go of it.</summary>
    private void StopDiscPlayback()
    {
        if (!IsIdle && _openedKind is InputKind.AudioCd or InputKind.Dvd or InputKind.Bluray) Execute(PlayerAction.Stop);
    }

    /// <summary>Rips the CD in <paramref name="drive"/>, which is disposed when done.</summary>
    public Task StartCdRipAsync(ICdDrive drive, CdDisc disc, CdRipOptions options) =>
        RunRipAsync("CD", async (progress, ct) =>
        {
            try
            {
                var r = await CdRipper.RipAsync(drive, disc, options, progress, ct);
                var outcomes = r.Tracks.Select(t => Outcome(t.Tags.Number, t.Tags.Title, t.AccurateRip, true, t.Ctdb)).ToList();
                var accurate = disc.AccurateRip.Count == 0 ? "not in AccurateRip"
                    : r.AllAccurate ? "all accurately ripped (AccurateRip)"
                    : $"{r.Tracks.Count(t => t.AccurateRip.Accurate)} of {r.Tracks.Count} accurately ripped";
                var errors = r.AllOk ? "" : $", {r.Tracks.Count(t => !t.Read.Ok)} with errors";
                var all = disc.Toc.AudioTrackCount;
                var count = r.Tracks.Count == all ? $"{all} tracks"
                    : r.Tracks.Count == 1 ? $"track {r.Tracks[0].Tags.Number} of {all}"
                    : $"{r.Tracks.Count} of {all} tracks";
                var verdict = r.Tracks.Count == 1 && disc.AccurateRip.Count > 0
                    ? (r.AllAccurate ? "accurately ripped (AccurateRip)" : "not verified as accurate") : accurate;
                return new RipDone(r.Folder, $"Ripped {count} to {r.Folder}: {verdict}{errors}{CtdbSummary(r.Ctdb)}. Log score {r.Score}%.",
                    outcomes, "Tracks ripped");
            }
            finally
            {
                drive.Dispose();
            }
        });

    public Task StartDvdRipAsync(DvdInfo info, DvdRipOptions options) => StartDvdRipAsync(info, [options]);

    /// <summary>Rips a DVD's titles, one job each (or its VIDEO_TS folder), as one rip with one progress bar.</summary>
    public Task StartDvdRipAsync(DvdInfo info, IReadOnlyList<DvdRipOptions> jobs) =>
        RunRipAsync("DVD", async (progress, ct) =>
        {
            var r = await DvdRipper.RipAsync(info, jobs, progress, ct);
            
            var problems = r.Problems.Count(p => !p.Contains("left out", StringComparison.Ordinal));
            var what = jobs.Count > 1 ? $"Ripped {jobs.Count} titles to {r.Output}" : $"Saved to {r.Output}";
            what += problems == 0 ? "." : $": {problems} file(s) had unreadable parts (see its log).";
            // What was done to the picture, said: a rip that quietly wasn't deinterlaced looked like a broken one.
            if (r.Picture.Count > 0) what += " " + string.Join("; ", r.Picture.Select(p => char.ToUpperInvariant(p[0]) + p[1..])) + ".";
            return new RipDone(r.Output, what);
        });

    /// <summary>"Verify a CD rip…": a folder of a rip's files, against AccurateRip and the CUETools database.</summary>
    [RelayCommand]
    private async Task VerifyRip()
    {
        if (Dialogs is null || IsRipping || await Dialogs.PickFolderAsync() is not { } folder) return;
        Forget(VerifyRipAsync(folder));
        await Dialogs.ShowRipperAsync(null); // where its progress and results show
    }

    /// <param name="online">Off (tests): the databases aren't asked.</param>
    public Task VerifyRipAsync(string folder, bool online = true) =>
        RunRipAsync("rip", async (progress, ct) =>
        {
            var r = await CdRipVerifier.VerifyAsync(folder, online ? RipHttp : null, FlacEncoder.Find(), RipTools.Find("ffmpeg"), progress, ct);
            var outcomes = r.Tracks.Select(t => Outcome(t.Number, Path.GetFileNameWithoutExtension(t.File), t.AccurateRip, r.AccurateRipAsked, t.Ctdb))
                .ToList();
            var accurate = outcomes.Count(o => o.State == RipTrackState.Accurate);
            var toc = r.TocSource switch
            {
                TocSource.Log => "",
                TocSource.CueSheet => " (the disc's layout from the cue sheet)",
                _ => " (no log or cue sheet: the disc's layout guessed from the files)",
            };
            var verdict = accurate == outcomes.Count ? "all accurate" : $"{accurate} of {outcomes.Count} accurate";
            if (!r.AccurateRipAsked && !r.Ctdb.Checked) verdict = "AccurateRip and the CUETools database couldn't be reached";
            else if (!r.InAccurateRip && !r.Ctdb.Found) verdict = "the disc is in neither AccurateRip nor the CUETools database";
            return new RipDone(folder, $"Checked {outcomes.Count} tracks in {folder}{toc}: {verdict}{CtdbSummary(r.Ctdb)}.", outcomes,
                $"Rip checked: {Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))}");
        }, starting: "Checking the rip…", cancelled: "Check cancelled.");

    /// <summary>"; CTDB: the whole disc matches 6596 of 6712 rips", or nothing when it wasn't asked.</summary>
    internal static string CtdbSummary(CtdbResult? r) => r switch
    {
        null or { Checked: false } => "",
        { Found: false } => "; not in the CUETools database",
        { DiscConfidence: > 0 } => $"; CTDB: the whole disc matches {r.DiscConfidence} of {r.Total} rips",
        _ when r.Tracks.All(t => t.Accurate || !t.Checked) => "; CTDB: every track matches",
        _ => $"; CTDB: {r.Tracks.Count(t => t.Accurate)} of {r.Tracks.Count(t => t.Checked)} tracks match",
    };

    internal static RipTrackOutcome Outcome(int number, string name, AccurateRipResult ar, bool arAsked, CtdbTrackResult ctdb)
    {
        var arText = !arAsked ? "AccurateRip: not asked"
            : ar.Accurate ? $"AccurateRip ✓ {ar.Confidence}"
            : ar.InDatabase ? $"AccurateRip ✗ 0/{ar.Total}"
            : "AccurateRip: not in database";
        var ctdbText = !ctdb.Checked ? "CTDB: not asked"
            : ctdb.Accurate ? $"CTDB ✓ {ctdb.Confidence}/{ctdb.Total}"
            : ctdb.InDatabase ? $"CTDB ✗ 0/{ctdb.Total}"
            : "CTDB: not in database";
        var state = ar.Accurate || ctdb.Accurate ? RipTrackState.Accurate
            : (arAsked && ar.InDatabase) || ctdb.InDatabase ? RipTrackState.NotAccurate
            : RipTrackState.Unknown;
        return new RipTrackOutcome(number, name, arText, ctdbText, state);
    }

    /// <summary>Each track's result, after a CD rip or a check, in the rip window (until the next).</summary>
    public System.Collections.ObjectModel.ObservableCollection<RipTrackOutcome> RipOutcomes { get; } = [];
    [ObservableProperty] private string _ripOutcomesTitle = "";
    public bool HasRipOutcomes => RipOutcomes.Count > 0;

    internal void ShowRipOutcomes(IEnumerable<RipTrackOutcome> tracks, string title)
    {
        RipOutcomes.Clear();
        foreach (var t in tracks) RipOutcomes.Add(t);
        RipOutcomesTitle = title;
        OnPropertyChanged(nameof(HasRipOutcomes));
    }

    /// <summary>What a rip (or a check) hands back: where it went, the line saying how it went, and each track's result.</summary>
    internal sealed record RipDone(string Output, string Summary, IReadOnlyList<RipTrackOutcome>? Tracks = null, string? TracksTitle = null);

    private async Task RunRipAsync(string what, Func<IProgress<RipProgress>, CancellationToken, Task<RipDone>> rip,
        string? starting = null, string cancelled = "Rip cancelled: nothing was kept.")
    {
        if (IsRipping) return;
        StopDiscPlayback();
        using var cts = _ripCts = new CancellationTokenSource();
        IsRipping = true;
        RipFraction = 0;
        SetRipResult("");
        LastRipFolder = null;
        ShowRipOutcomes([], "");
        RipStatus = starting ?? $"Ripping the {what}…";
        var eta = new RipEta(System.Diagnostics.Stopwatch.StartNew());
        var progress = new Reporter(p => _ui.Post(() =>
        {
            if (!IsRipping) return;
            RipFraction = p.Fraction;
            RipStatus = DescribeRip(p, eta.Update(p.Fraction));
        }));
        try
        {
            var task = Task.Run(() => rip(progress, cts.Token));
            _ripTask = task;
            var done = await task;
            LastRipFolder = done.Output;
            if (done.Tracks is { } tracks) ShowRipOutcomes(tracks, done.TracksTitle ?? "");
            SetRipResult(done.Summary);
            ShowStatus(done.Summary);
        }
        catch (OperationCanceledException)
        {
            SetRipResult(cancelled);
            ShowStatus(RipResult);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                                      or ArgumentException or HttpRequestException or DllNotFoundException or EntryPointNotFoundException)
        {
            SetRipResult($"Rip failed: {e.Message}");
            ShowStatus(RipResult);
        }
        catch (Exception e)
        {
            // Unforeseen (flac or ffmpeg that won't start, a reply that isn't JSON…): still said,
            // never a rip that just stops. Its stack goes to crash.log for a report.
            var log = CrashLog.Write(_paths.Logs, e);
            SetRipResult($"Rip failed: {e.Message}");
            ShowStatus(RipResult + (log is null ? "" : CrashLogHint));
        }
        finally
        {
            IsRipping = false;
            RipStatus = "";
            _ripCts = null;
        }
    }

    private CancellationTokenSource? _ripResultCts;

    /// <summary>A rip's result in its window, for <see cref="MessageMilliseconds"/> (Open folder stays).</summary>
    private void SetRipResult(string message)
    {
        RipResult = message;
        _ripResultCts?.Cancel();
        if (message.Length > 0) _ripResultCts = ClearLater(() => { if (RipResult == message) RipResult = ""; });
    }

    /// <summary>"Track 3/14 · Copy 42% · 8.1× · 4 min left", "Writing title 1 · 37% · 12 min left".</summary>
    internal static string DescribeRip(RipProgress p, TimeSpan? left = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var percent = string.Create(inv, $"{p.Fraction * 100:0}%");
        var speed = p.Speed >= 0.1 ? string.Create(inv, $" · {p.Speed:0.0}×") : "";
        var remaining = left is { } l ? $" · {Left(l)}" : "";
        // A DVD's encode: its speed against the film's (1.0× takes as long as the film).
        if (p.Tracks == 0) return $"{p.Stage} · {percent}{speed}{remaining}";
        if (p.Track == 0) return p.Stage + "…";
        return $"Track {p.Track}/{p.Tracks} · {p.Stage} · {percent}{speed}{remaining}";
    }

    /// <summary>"40 s left", "12 min left", "1 h 05 min left".</summary>
    internal static string Left(TimeSpan t)
    {
        if (t.TotalSeconds < 60) return $"{Math.Max(5, (int)Math.Ceiling(t.TotalSeconds / 5) * 5)} s left";
        var minutes = (int)Math.Ceiling(t.TotalMinutes);
        return minutes < 60 ? $"{minutes} min left" : $"{minutes / 60} h {minutes % 60:00} min left";
    }

    /// <summary>
    /// The time a rip has left, from how long it has taken so far: said once it's 2% through and
    /// 10 s in, eased so it doesn't jump with every report (a CD's test pass, a slow chapter).
    /// </summary>
    internal sealed class RipEta(System.Diagnostics.Stopwatch clock)
    {
        private readonly Func<TimeSpan> _elapsed = () => clock.Elapsed;
        private double? _left;
        private TimeSpan _at;

        internal RipEta(Func<TimeSpan> elapsed) : this(new System.Diagnostics.Stopwatch()) => _elapsed = elapsed;

        public TimeSpan? Update(double fraction)
        {
            var now = _elapsed();
            if (fraction < 0.02 || fraction >= 1 || now < TimeSpan.FromSeconds(10)) return _left is null ? null : Rest(now);
            var raw = now.TotalSeconds * (1 - fraction) / fraction;
            _left = _left is { } before ? 0.8 * Math.Max(0, before - (now - _at).TotalSeconds) + 0.2 * raw : raw;
            _at = now;
            return TimeSpan.FromSeconds(_left.Value);
        }

        private TimeSpan Rest(TimeSpan now) => TimeSpan.FromSeconds(Math.Max(0, _left!.Value - (now - _at).TotalSeconds));
    }

    /// <summary>Reports straight away, on whatever thread the rip runs (Progress&lt;T&gt; would need a context).</summary>
    private sealed class Reporter(Action<RipProgress> report) : IProgress<RipProgress>
    {
        public void Report(RipProgress value) => report(value);
    }
}

public enum RipTrackState { Accurate, NotAccurate, Unknown }

/// <summary>A track's result in the rip window: AccurateRip's and the CUETools database's, and the verdict.</summary>
public sealed record RipTrackOutcome(int Number, string Name, string AccurateRip, string Ctdb, RipTrackState State)
{
    public string Mark => State switch { RipTrackState.Accurate => "✓", RipTrackState.NotAccurate => "✗", _ => "?" };
    public bool IsAccurate => State == RipTrackState.Accurate;
    public bool IsNotAccurate => State == RipTrackState.NotAccurate;
    public string NumberText => Number.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
}
