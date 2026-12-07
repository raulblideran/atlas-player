using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AtlasPlayer.App.Services;
using AtlasPlayer.Core.Input;
using AtlasPlayer.Core.Mpv;
using AtlasPlayer.Core.Playback;
using AtlasPlayer.Core.Settings;
using AtlasPlayer.Core.Torrent;

namespace AtlasPlayer.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly SettingsStore _store;
    private readonly PortablePaths _paths;
    private readonly Func<long?, IPlayer> _playerFactory;
    private readonly ITorrentService _torrents;
    private readonly IUiDispatcher _ui;
    private IPlayer? _player;
    private string? _pendingOpen;
    private TorrentInfo? _torrent;
    private DateTime _lastActivity = DateTime.UtcNow;
    private DateTime _lastQuip = DateTime.MinValue;
    private (int X, int Y)? _lastPointer;
    private readonly YtDlp _ytdlp;
    private readonly PlaybackHealth _health = new();
    private readonly PlaybackRecorder _recorder = new();
    private MediaSource _source = MediaSource.None;
    [ObservableProperty] private string _renderProfileText = "";

    public PlayerSettings Settings { get; }
    public IDialogService? Dialogs { get; set; }
    public IPlayer? Player => _player;

    /// <summary>Raised when the view should toggle (true/false) or leave (false) fullscreen.</summary>
    public event Action<bool?>? FullscreenRequested;

    /// <param name="discPlayerFactory">
    /// The disc engine (libVLC), made on first use for the window it renders into; null where
    /// there's none, and discs then play through mpv without their menus.
    /// </param>
    public MainViewModel(PlayerSettings settings, SettingsStore store, PortablePaths paths,
        Func<long?, IPlayer> playerFactory, ITorrentService torrents, IUiDispatcher ui, YtDlp? ytdlp = null,
        Func<long, IPlayer>? discPlayerFactory = null)
    {
        _ytdlp = ytdlp ?? new YtDlp(AppContext.BaseDirectory);
        _discPlayerFactory = discPlayerFactory;
        Settings = settings;
        _store = store;
        _paths = paths;
        _playerFactory = playerFactory;
        _torrents = torrents;
        _ui = ui;
    }

    // ---- Observable state -----------------------------------------------------------------

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDownload))] private bool _isIdle = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlayIcon), nameof(ShowPauseIcon))]
    private bool _isPaused;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBufferingText))]
    private bool _isBuffering;
    /// <summary>
    /// A link (or a torrent's or MEGA's stream) is opening and hasn't played yet. It used to look
    /// like nothing happened: a black picture and a pause button, which then paused it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBufferingText), nameof(PlayButtonTip), nameof(ShowPlayIcon), nameof(ShowPauseIcon))]
    private bool _isStartingStream;
    /// <summary>The play button's icon: play while paused, pause while playing, a spinner while a link opens.</summary>
    public bool ShowPlayIcon => IsPaused && !IsStartingStream;
    public bool ShowPauseIcon => !IsPaused && !IsStartingStream;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isFullscreen;
    [ObservableProperty] private bool _controlsVisible = true;
    /// <summary>The mouse pointer is hidden over the player (see <see cref="CursorHidden"/>).</summary>
    [ObservableProperty] private bool _isCursorHidden;
    [ObservableProperty] private bool _isPointerOverControls;
    [ObservableProperty] private double _position;
    [ObservableProperty] private double _duration;
    [ObservableProperty] private double _bufferedUntil;
    [ObservableProperty] private double _volume = 100;
    [ObservableProperty] private string _mediaTitle = "";
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _hdrBadge = "";
    [ObservableProperty] private string _codecBadge = "";
    /// <summary>The decoder's own description of the codec, e.g. "hevc (HEVC (High Efficiency Video Coding))".</summary>
    [ObservableProperty] private string _codecTip = "";
    [ObservableProperty] private string _decoderBadge = "";
    [ObservableProperty] private string _resolutionBadge = "";
    [ObservableProperty] private string _audioBadge = "";
    /// <summary>The audio's channels and rate, and what the device gets where that differs.</summary>
    [ObservableProperty] private string _audioTip = "";
    [ObservableProperty] private bool _isTorrent;
    [ObservableProperty] private bool _isResolving;
    [ObservableProperty] private string _bufferingText = "";
    /// <summary>The top bar's buffering line: while a stream stalls, and while one opens.</summary>
    public bool ShowsBufferingText => IsBuffering || IsStartingStream;
    public string PlayButtonTip => IsStartingStream ? "Opening: it plays as soon as a few seconds are buffered" : "Play / Pause (Space)";
    [ObservableProperty] private string _deinterlaceBadge = "";
    [ObservableProperty] private string _deinterlaceTip = "";
    [ObservableProperty] private string _ytDlpStatus = "";
    [ObservableProperty] private string _torrentStatus = "";
    [ObservableProperty] private TorrentFileItem? _selectedTorrentFile;
    /// <summary>Set by the view: the window's display is in HDR mode (only detectable on Windows).</summary>
    [ObservableProperty] private bool _displayIsHdr;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDownload))] private bool _isDownloading;
    [ObservableProperty] private string _downloadStatus = "";
    [ObservableProperty] private string? _lastDownloadedFile;

    public string PositionText => TimeFormat.Format(Position, Duration >= 3600);
    public string DurationText => TimeFormat.Format(Duration);
    public string WindowTitle => string.IsNullOrEmpty(MediaTitle) ? "Atlas Player" : $"{MediaTitle} — Atlas Player";
    public bool HasTorrentFiles => TorrentFiles.Count > 1;
    public string VolumeText => $"{Volume:0}%";
    /// <summary>The slider is logarithmic; the tooltip says what it means in decibels.</summary>
    public string VolumeDecibels => VolumeCurve.Describe(Volume);
    public bool HasYtDlp => _ytdlp.BundledPath is not null;
    public string AppVersion => AppInfo.Display;
    public string AppVersionLine => $"{AppInfo.Name} {AppInfo.Display}";

    public ObservableCollection<TrackItem> AudioTracks { get; } = [];
    public ObservableCollection<TrackItem> SubtitleTracks { get; } = [];
    public ObservableCollection<TorrentFileItem> TorrentFiles { get; } = [];
    public ObservableCollection<ChapterItem> Chapters { get; } = [];
    /// <summary>A DVD's or Blu-ray's titles (main film, extras); empty for ordinary files.</summary>
    public ObservableCollection<ChapterItem> DiscTitles { get; } = [];
    /// <summary>Chapters to step through: more than one, in what's playing (none while stopped).</summary>
    public bool HasChapters => !IsIdle && Chapters.Count > 1;
    public bool HasDiscTitles => !IsIdle && DiscTitles.Count > 1;
    public bool HasChapterMenu => HasChapters || HasDiscTitles;
    public IReadOnlyList<string> ToneMappingCurves => PlayerSettings.ToneMappingCurves;
    public IReadOnlyList<(string Keys, PlayerAction Action)> Shortcuts { get; } = ShortcutMap.Describe().ToList();

    partial void OnPositionChanged(double value) => OnPropertyChanged(nameof(PositionText));
    partial void OnDurationChanged(double value)
    {
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(PositionText));
    }
    partial void OnMediaTitleChanged(string value) => OnPropertyChanged(nameof(WindowTitle));
    partial void OnDisplayIsHdrChanged(bool value)
    {
        _player?.SetDisplayHdr(value);
        OnHdrEffectChanged();
        UpdateHdrBadge();
    }

    // ---- Player lifecycle -----------------------------------------------------------------

    /// <summary>Called once the video surface exists (its native handle is mpv's render target).</summary>
    public void AttachPlayer(long? windowId)
    {
        if (_player is not null) return;
        _player = _mpvPlayer = _playerFactory(windowId);
        Wire(_player);
        if (_osdInset > 0) _player.SetOsdTopInset(_osdInset);
        RenderProfileText = DescribeProfile(_player.RenderProfile);
        if (DisplayIsHdr) _player.SetDisplayHdr(true);
        OpenPendingWhenReady();
    }

    /// <summary>
    /// Something opened at startup (command line, file association) waits until every video
    /// surface exists: a disc opened before the disc engine's surface would fall back to mpv
    /// and lose its menus.
    /// </summary>
    private void OpenPendingWhenReady()
    {
        if (_player is null || (_discPlayerFactory is not null && _discSurface is null)) return;
        _surfacesReady.TrySetResult();
        if (_pendingOpen is not { } p) return;
        _pendingOpen = null;
        PendingOpenTask = OpenInputAsync(p);
    }

    private readonly TaskCompletionSource _surfacesReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Every video surface exists (the engines can open): a selection opened at startup waits for
    /// it, so all of it plays rather than just the first file (only one could wait as pending).
    /// </summary>
    private Task WhenSurfacesReady() =>
        _player is not null && (_discPlayerFactory is null || _discSurface is not null) ? Task.CompletedTask : _surfacesReady.Task;

    /// <summary>What was opened at startup, once the surfaces existed; tests await it.</summary>
    internal Task PendingOpenTask { get; private set; } = Task.CompletedTask;

    /// <summary>Events count only while their engine is the one playing.</summary>
    private void Wire(IPlayer player)
    {
        void Post(Action action) => _ui.Post(() => { if (ReferenceEquals(player, _player)) action(); });
        player.StateChanged += name => Post(() => SyncState(name));
        player.TracksChanged += () => Post(SyncTracks);
        player.ChaptersChanged += () => Post(SyncChapters);
        player.KeyPressed += key => Post(() => HandleKey(key));
        player.MouseMoved += () => Post(() => NotifyPointerMoved("the engine"));
        player.MouseClicked += () => Post(() => { if (!ClicksFromSystem) HandleClick(DateTime.UtcNow); });
        player.FileLoaded += () => Post(() =>
        {
            _health.Reset();
            _recorder.Reset();
            AddDroppedSubtitles();
            OfferResume();
            _launchLoaded?.TrySetResult();
        });
        player.RenderProfileChanged += p => Post(() => RenderProfileText = DescribeProfile(p));
        player.EndFile += (reason, error) => Post(() =>
        {
            if (reason != EndFileReason.Error) return;
            _launchLoaded?.TrySetResult(); // it won't load: what's handed over plays instead
            ShowStatus($"Can't play this: {error}");
            _droppedSubtitles.Clear(); // they were for this file
        });
    }

    // ---- Engines: mpv for everything, libVLC for discs (their menus) ----------------------------

    private IPlayer? _mpvPlayer;
    private IPlayer? _discPlayer;
    private readonly Func<long, IPlayer>? _discPlayerFactory;
    private long? _discSurface;

    /// <summary>A disc is playing through libVLC: the view shows its video surface instead of mpv's.</summary>
    [ObservableProperty] private bool _isDiscMode;

    /// <summary>The native window the disc engine renders into, once the view has made it.</summary>
    public void AttachDiscSurface(long windowId)
    {
        _discSurface = windowId;
        OpenPendingWhenReady();
    }

    private Task<IPlayer?>? _discEngineStart;

    /// <summary>
    /// The disc engine, made on first use; null if there isn't one (or it failed to load). It's
    /// made off the UI thread: libVLC loading its plugins could take seconds (on Windows, before
    /// it had its plugin cache), and the window froze meanwhile.
    /// </summary>
    private Task<IPlayer?> DiscEngineAsync()
    {
        if (_discPlayer is not null || _discPlayerFactory is null || _discSurface is not { } surface) return Task.FromResult(_discPlayer);
        return _discEngineStart ??= StartDiscEngineAsync(_discPlayerFactory, surface);
    }

    private async Task<IPlayer?> StartDiscEngineAsync(Func<long, IPlayer> factory, long surface)
    {
        const string starting = "Starting the disc player…";
        ShowStatus(starting, sticky: true);
        try
        {
            var engine = await Task.Run(() => factory(surface));
            Wire(engine);
            if (_osdInset > 0) engine.SetOsdTopInset(_osdInset);
            _discPlayer = engine;
            ShowStatus("");
        }
        catch (Exception e) when (e is DllNotFoundException or InvalidOperationException or TypeInitializationException
                                      or LibVLCSharp.Shared.VLCException or AggregateException)
        {
            ShowStatus("Disc menus aren't available in this build: playing the disc without them.");
        }
        finally
        {
            EndStatus(starting);
        }
        return _discPlayer;
    }

    /// <summary>A DVD or Blu-ray plays through libVLC, with its menus: the Disc menu button applies.</summary>
    [ObservableProperty] private bool _canShowDiscMenu;

    /// <summary>Hands playback to another engine, stopping the one that was playing.</summary>
    private void UseEngine(IPlayer next)
    {
        if (ReferenceEquals(next, _player)) return;
        _player?.Stop();
        _player = next;
        IsDiscMode = ReferenceEquals(next, _discPlayer);
        if (!IsDiscMode) CanShowDiscMenu = false;
        next.SetCursorHidden(IsCursorHidden);
        SyncTracks();
        SyncChapters();
        SyncAllState();
    }

    /// <summary>
    /// Everything shown comes from the engine now playing. Each engine only reports changes,
    /// so without this a disc's "paused" or deinterlacing badge stayed up for the next file.
    /// (Idle isn't taken over: the engine reports it itself as it opens, and taking it a moment
    /// early would flash the welcome screen.)
    /// </summary>
    private void SyncAllState()
    {
        foreach (var name in EngineStateNames) SyncState(name);
        ShowPosition(force: true);
    }

    private static readonly string[] EngineStateNames =
    [
        "duration", "pause", "mute", "volume", "paused-for-cache", "media-title", "deinterlace-active",
        "hwdec-current", "video-params/gamma", "hardware-decoding", "chapter", "video-params/w",
        "audio-params/channel-count", "audio-params/samplerate", "video-format", "video-codec", "stereo-channel", "has-video", "stream-starting",
        "video-params/aspect", "picture-fit", "stream-heights", "playlist-count",
    ];

    /// <summary>Back to the disc's root menu (the Menu button).</summary>
    [RelayCommand] private void ShowDiscMenu() => _player?.ShowDiscMenu();

    private void SyncState(string name)
    {
        if (_player is null) return;
        var s = _player.State;
        TrackResume(name, s);
        switch (name)
        {
            case "time-pos" or "demuxer-cache-time": ShowPosition(); break;
            case "duration": Duration = s.Duration; break;
            case "pause":
                IsPaused = s.IsPaused;
                ShowPosition(force: true);
                if (IsPaused) NotifyActivity();
                break;
            case "mute": IsMuted = s.IsMuted; break;
            case "volume": Volume = s.Volume; break;
            case "deinterlace-active": UpdateDeinterlace(s); break;
            case "paused-for-cache": IsBuffering = s.IsBuffering; break;
            case "stream-starting": IsStartingStream = s.IsStartingStream; break;
            case "idle-active":
                IsIdle = s.IsIdle;
                OnPropertyChanged(nameof(CanDownload));
                OnAudioOnlyChanged();
                UpdateCodecBadge();
                break;
            case "has-video":
                OnAudioOnlyChanged();
                UpdateCodecBadge();
                break;
            case "stream-heights": FillStreamQualities(s.StreamHeights); break;
            case "video-params/aspect" or "picture-fit": OnPictureChanged(); break;
            case "eof-reached":
                // A torrent's files play one after the other (mpv stays at the end of each).
                if (s.EofReached && IsTorrent) StepTorrentFile(1);
                break;
            case "media-title": MediaTitle = s.Title ?? ""; break;
            case "video-format" or "video-codec" or "audio-codec-name": UpdateCodecBadge(); break;
            case "stereo-channel": OnPropertyChanged(nameof(StereoChannelIndex)); break;
            case "hwdec-current": UpdateVideoBadges(); break;
            case "video-params/gamma" or "video-params/primaries": UpdateHdrBadge(); break;
            case "hardware-decoding":
                OnPropertyChanged(nameof(HasVideoSwitches));
                OnPropertyChanged(nameof(HardwareDecodingApplies));
                OnPropertyChanged(nameof(HardwareDecoding));
                break;
            case "chapter": MarkCurrentChapter(); break;
            case "playlist-count" or "playlist-pos":
                OnPropertyChanged(nameof(HasPlaylist));
                if (IsQueueOpen) RefreshQueue();
                break;
            case "video-params/h" or "video-params/w": UpdateVideoBadges(); break;
            case "audio-params/channel-count" or "audio-out-params/channel-count" or "audio-params/samplerate"
                or "audio-out-params/samplerate":
                UpdateAudioBadge();
                if (IsAudioOnly) UpdateCodecBadge(); // its tooltip has the rate
                OnPropertyChanged(nameof(IsSurroundAudio));
                OnPropertyChanged(nameof(IsStereoAudio));
                break;
        }
    }

    private void UpdateBuffered(PlayerState s) =>
        BufferedUntil = s.CacheTime is { } c ? Math.Min(Duration, Math.Max(c, s.Position)) : s.Position;

    /// <summary>How often the position shown (time and seek bar) may change while the controls are up.</summary>
    public static readonly TimeSpan PositionInterval = TimeSpan.FromMilliseconds(200);
    private DateTime _positionShownAt = DateTime.MinValue;

    /// <summary>
    /// mpv reports the position with every frame. Each change re-lays out and re-renders the
    /// overlay bars (on Windows they're never hidden, only parked off-screen), so it's shown at
    /// most 5 times a second while the controls are up and not at all while they're hidden; a
    /// jump (a seek) shows at once.
    /// </summary>
    private void ShowPosition(bool force = false)
    {
        if (_player is null) return;
        var s = _player.State;
        var now = DateTime.UtcNow;
        var jumped = Math.Abs(s.Position - Position) >= 1.5;
        if (!force && !jumped && (!ControlsVisible || now - _positionShownAt < PositionInterval)) return;
        _positionShownAt = now;
        Position = s.Position;
        UpdateBuffered(s);
    }

    /// <summary>The playing video is interlaced: only then is there a deinterlacing switch.</summary>
    public bool IsInterlacedVideo => _player?.State.SourceInterlaced == true;

    private void UpdateDeinterlace(PlayerState s)
    {
        OnPropertyChanged(nameof(HasVideoSwitches));
        DeinterlaceBadge = !s.SourceInterlaced ? "" : s.DeinterlaceActive ? s.DeinterlaceFilter ?? "BWDIF" : "Interlaced";
        DeinterlaceTip = !s.SourceInterlaced ? ""
            : (s.InterlaceDetectedBy == PlayerState.ByPicture ? "Interlaced: seen in the picture (the video isn't flagged)" : "Interlaced: flagged by the video")
              + (s.DeinterlaceActive ? $". {s.DeinterlaceFilter} makes a frame of each field." : ". Deinterlacing is off for this video.");
        OnPropertyChanged(nameof(IsInterlacedVideo));
        OnPropertyChanged(nameof(Deinterlacing));
        UpdateVideoBadges(); // "576i": interlacing can be found after the size is known
    }

    /// <summary>The playing video is HDR: only then does the HDR / tonemapping menu apply.</summary>
    public bool IsHdrVideo => _player?.State.IsHdr == true;

    /// <summary>5.1, 7.1 and the like: only then is there anything to downmix to stereo.</summary>
    public bool IsSurroundAudio => _player?.State.SourceChannels > 2;

    /// <summary>A stereo source: only then can one of its channels play on both speakers.</summary>
    public bool IsStereoAudio => _player?.State.SourceChannels == 2;

    /// <summary>
    /// The playing video gets hardware decoding: it helps (HEVC, AV1, or 1080p up) and the GPU
    /// can decode it. Only then is there a switch; it's decided anew for each video.
    /// </summary>
    public bool HardwareDecodingApplies => _player?.State.HardwareDecodingApplies == true;

    /// <summary>Settings → Video has a switch for the playing video (deinterlacing or hardware decoding).</summary>
    public bool HasVideoSwitches => IsInterlacedVideo || HardwareDecodingApplies;

    /// <summary>Audio alone (a music file, an Audio CD, an SACD): no frames to step through, no picture to shape.</summary>
    public bool IsAudioOnly => !IsIdle && _player?.State.HasVideo == false;

    private void OnAudioOnlyChanged()
    {
        OnPropertyChanged(nameof(IsAudioOnly));
        OnPictureChanged();
        UpdateVideoBadges();
    }

    /// <summary>
    /// The picture's badges (resolution, decoder): none for audio alone. A song's cover is a
    /// picture to mpv (a FLAC's 1400 px cover read as "1440p", decoded in "SW").
    /// </summary>
    private void UpdateVideoBadges()
    {
        var s = _player?.State;
        var picture = s is not null && !IsAudioOnly;
        ResolutionBadge = picture ? ResolutionLabel(s!.VideoWidth, s.VideoHeight, s.SourceInterlaced) : "";
        DecoderBadge = !picture || string.IsNullOrEmpty(s!.HwdecCurrent) && s.VideoWidth is null or 0 ? ""
            : s.IsHardwareDecoding ? $"HW · {s.HwdecCurrent}" : "SW";
    }

    internal void UpdateHdrBadge()
    {
        OnPropertyChanged(nameof(IsHdrVideo));
        var s = _player?.State;
        if (s is null || !s.IsHdr) { HdrBadge = ""; return; }
        var kind = s.Transfer == "hlg" ? "HLG" : "HDR";
        HdrBadge = HdrPassthrough ? $"{kind} passthrough" : $"{kind} → SDR";
    }

    /// <summary>
    /// The source's channels, and "→ stereo" only where the downmix switch folds them: the badge
    /// says what the player does. A device set up with fewer speakers than the source (Windows
    /// set to stereo) gets a fold-down from the system all the same; the tooltip tells that.
    /// </summary>
    internal void UpdateAudioBadge()
    {
        var s = _player?.State;
        if (s?.SourceChannels is not { } src) { AudioBadge = ""; AudioTip = ""; return; }
        var label = TrackInfo.ChannelLabel(src);
        var downmixed = DownmixApplies(src);
        AudioBadge = downmixed ? $"{label} → stereo" : label;
        AudioTip = AudioDescription(s, src, downmixed);
    }

    private bool DownmixApplies(int sourceChannels) => Settings.DownmixToStereo && !Settings.AudioPassthrough && sourceChannels > 2;

    internal static string AudioDescription(PlayerState s, int src, bool downmixed)
    {
        var label = TrackInfo.ChannelLabel(src);
        var lines = new List<string> { s.SourceSampleRate is { } rate ? $"{label} · {RateLabel(rate)}" : label };
        if (downmixed) lines.Add("Downmixed to stereo (Settings → Audio)");
        else if (s.OutputChannels is { } o && o < src)
            lines.Add($"Your audio device is set to {TrackInfo.ChannelLabel(o)}, so the system mixes this {label} down for it");
        if (s.OutputSampleRate is { } outRate && s.SourceSampleRate is { } inRate && outRate != inRate)
            lines.Add($"Played at {RateLabel(outRate)}");
        return string.Join("\n", lines);
    }

    internal static string RateLabel(int hz) =>
        (hz / 1000.0).ToString(hz % 1000 == 0 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture) + " kHz";

    /// <summary>
    /// The codec badge: what people know the source by where that's a disc (an Audio CD, an SACD,
    /// a DVD more than its MPEG-2), otherwise the video's codec.
    /// </summary>
    private void UpdateCodecBadge()
    {
        var s = _player?.State;
        var codec = CodecLabels.Describe(s?.VideoFormat);
        var playing = s is { IsIdle: false };
        (CodecBadge, CodecTip) = _openedKind switch
        {
            InputKind.AudioCd when playing => ("CD", "Audio CD · 44.1 kHz / 16-bit"),
            InputKind.Sacd when playing => ("SACD", SacdTip()),
            InputKind.Dvd when codec.Length > 0 => ("DVD", !string.IsNullOrEmpty(s?.VideoCodec) ? s.VideoCodec! : $"DVD ({codec})"),
            // A song's cover isn't a video: the badge is the audio's codec.
            _ when IsAudioOnly => AudioCodecBadge(s),
            _ => (codec, !string.IsNullOrEmpty(s?.VideoCodec) ? s.VideoCodec! : codec),
        };
    }

    /// <summary>An audio file's badge, "FLAC", and its tooltip, "FLAC, lossless · 96 kHz".</summary>
    internal static (string Badge, string Tip) AudioCodecBadge(PlayerState? s)
    {
        var name = CodecLabels.DescribeAudio(s?.AudioCodec);
        if (name.Length == 0) return ("", "");
        var about = CodecLabels.AboutAudio(s!.AudioCodec);
        return (name, s.SourceSampleRate is { } rate ? $"{about} · {RateLabel(rate)}" : about);
    }

    private string SacdTip()
    {
        var area = _player?.Titles.FirstOrDefault(t => t.Selected)?.Title;
        var name = area is null ? "" : " · " + area.Split(" (")[0].ToLowerInvariant() + " area";
        return $"Super Audio CD · DSD64 (2.8 MHz){name}";
    }

    /// <summary>
    /// "1080p", "720p", "4K"; an interlaced video's lines are fields, so "576i" (a DVD), "1080i".
    /// No size yet (libVLC says 0×0 as a picture starts) is no badge rather than "0p".
    /// </summary>
    internal static string ResolutionLabel(int? w, int? h, bool interlaced = false)
    {
        var scan = interlaced ? "i" : "p";
        return (w, h) switch
        {
            (null or <= 0, _) or (_, null or <= 0) => "",
            ( >= 3800, _) or (_, >= 2100) => "4K",
            ( >= 2500, _) or (_, >= 1400) => "1440" + scan,
            ( >= 1900, _) or (_, >= 1000) => "1080" + scan,
            ( >= 1260, _) or (_, >= 700) => "720" + scan,
            _ => $"{h}{scan}",
        };
    }

    private void SyncTracks()
    {
        if (_player is null) return;
        var tracks = _player.Tracks;
        Replace(AudioTracks, tracks.Where(t => t.Type == TrackType.Audio).Select(t => new TrackItem(t, t.Label)));
        var subs = tracks.Where(t => t.Type == TrackType.Subtitle).Select(t => new TrackItem(t, t.Label)).ToList();
        subs.Insert(0, TrackItem.Off(!subs.Any(s => s.IsSelected)));
        Replace(SubtitleTracks, subs);
    }

    private void SyncChapters()
    {
        if (_player is null) return;
        Replace(Chapters, _player.Chapters.Select(c => new ChapterItem(c.Index, c.Label)));
        Replace(DiscTitles, _player.Titles.Select(t => new ChapterItem(t.Id, t.Title) { IsCurrent = t.Selected }));
        MarkCurrentChapter();
        OnChaptersShownChanged();
        if (_openedKind == InputKind.Sacd) UpdateCodecBadge(); // the area is in its tooltip
    }

    partial void OnIsIdleChanged(bool value) => OnChaptersShownChanged();

    private void OnChaptersShownChanged()
    {
        OnPropertyChanged(nameof(HasChapters));
        OnPropertyChanged(nameof(HasDiscTitles));
        OnPropertyChanged(nameof(HasChapterMenu));
    }

    private void MarkCurrentChapter()
    {
        var current = _player?.State.Chapter;
        foreach (var c in Chapters) c.IsCurrent = c.Id == current;
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    // ---- Opening media --------------------------------------------------------------------

    /// <summary>Opens a file path, URL or magnet link (from drop, paste, command line or dialog).</summary>
    public async Task OpenInputAsync(string? input)
    {
        var (kind, value) = InputClassifier.Classify(input);
        if (kind == InputKind.None)
        {
            if (!string.IsNullOrWhiteSpace(input)) ShowStatus("That isn't a file, link or magnet I can open.");
            return;
        }
        if (_player is null || (_discPlayerFactory is not null && _discSurface is null))
        {
            _pendingOpen = value;
            return;
        }
        _openedKind = kind;
        UpdateCodecBadge();
        ForgetStreamQualities();
        switch (kind)
        {
            case InputKind.Magnet:
                await OpenMagnetAsync(value);
                return;
            case InputKind.Mega:
                await OpenMegaAsync(value);
                return;
            case InputKind.MegaApp:
                await OpenMegaAppAsync(value);
                return;
        }
        CloseTorrent();
        SetSource(kind is InputKind.Url ? MediaSource.Web : MediaSource.Local, kind is InputKind.Url ? value : null);
        if (kind == InputKind.Sacd)
        {
            // libVLC doesn't read SACDs; mpv does, through Atlas Player's own reader.
            UseEngine(_mpvPlayer!);
            try { _player!.OpenSacd(value); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or MpvException)
            {
                ShowStatus($"Can't play this SACD image: {e.Message}");
            }
        }
        else if (kind is InputKind.Dvd or InputKind.Bluray or InputKind.AudioCd)
        {
            // libVLC shows the disc's menus and plays CDs; without it, mpv plays a disc's main title.
            UseEngine(await DiscEngineAsync() ?? _mpvPlayer!);
            CanShowDiscMenu = IsDiscMode && kind is not InputKind.AudioCd;
            try
            {
                if (kind == InputKind.AudioCd) _player!.OpenAudioCd(value);
                else _player!.OpenDisc(value, bluray: kind == InputKind.Bluray);
            }
            catch (MpvException)
            {
                ShowStatus(kind switch
                {
                    InputKind.Dvd => "This build can't play DVD folders.",
                    InputKind.Bluray => "This build can't play Blu-ray folders.",
                    _ => "This build can't play Audio CDs.",
                });
                return;
            }
        }
        else if (kind == InputKind.File && Path.GetExtension(value).Equals(".cue", StringComparison.OrdinalIgnoreCase))
        {
            // A CD rip: its cue sheet's tracks play as one timeline of the files really there,
            // with the tracks as chapters (CueSheet), under the album's title.
            UseEngine(_mpvPlayer!);
            string? album = null;
            try { album = CueSheet.Read(value).Title; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var dir = Path.GetDirectoryName(Path.GetFullPath(value)) ?? ".";
            // A sheet naming none of the files beside it (one for the disc's image, beside a rip's
            // track files): mpv would find nothing to play in it, so the folder's music plays.
            if (CueSheet.PlayableUrl(value) is not { } url) OpenFolderPlaylist(dir);
            else _player!.Open(url, string.IsNullOrWhiteSpace(album) ? Path.GetFileNameWithoutExtension(value) : album,
                coverArt: FolderMedia.Cover(dir, album ?? Path.GetFileNameWithoutExtension(value)));
        }
        else if (kind == InputKind.Folder)
        {
            UseEngine(_mpvPlayer!);
            OpenFolderPlaylist(value);
        }
        else
        {
            UseEngine(_mpvPlayer!);
            _player!.Open(value, streaming: InputClassifier.IsStreaming(kind));
        }
    }

    /// <summary>
    /// A folder plays its audio and video files, in order, and nothing else: a CD rip's log, cue
    /// sheet and scans don't reach mpv (FolderMedia). Its music shows the folder's cover.
    /// </summary>
    private void OpenFolderPlaylist(string dir)
    {
        var files = FolderMedia.Playlist(dir);
        if (files.Count == 0)
        {
            ShowStatus("Nothing in this folder can be played: no audio or video files.");
            return;
        }
        _player!.Open(files[0]);
        foreach (var file in files.Skip(1)) _player.Append(file);
    }

    /// <summary>What was opened last (a DVD shows as "DVD" rather than by its codec, an Audio CD as "CD", an SACD as "SACD").</summary>
    private InputKind _openedKind;

    private async Task OpenMagnetAsync(string magnet)
    {
        if (IsResolving) return;
        try
        {
            IsResolving = true;
            ShowStatus("Finding peers and fetching torrent info…", sticky: true);
            await EnsureEngineAsync();
            await OnEngineAsync(() => 0); // a torrent closed just before is gone first (it may be this one)
            var info = await _torrents.AddAsync(magnet, TimeSpan.FromSeconds(Settings.TorrentMetadataTimeoutSeconds));
            if (_torrent is { } previous && previous.Id != info.Id) CloseTorrent();
            _torrent = info;
            IsTorrent = true;

            // Its videos and music, in the order of their names: a playlist to go through.
            Replace(TorrentFiles, info.Files
                .Where(IsMediaFile)
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Select(f => new TorrentFileItem(f.Index, f.FileName, TimeFormat.Bytes(f.Length))));
            OnPropertyChanged(nameof(HasTorrentFiles));

            // The engine starts at the main video (the largest); an album starts at its first track.
            var (streamUrl, fileIdx) = (info.StreamUrl, info.SelectedFile);
            if (!info.Files.Any(f => f.IsVideo) && TorrentFiles.FirstOrDefault() is { } first && first.Index != fileIdx)
                (streamUrl, fileIdx) = (await OnEngineAsync(() => _torrents.SelectFile(info.Id, first.Index)), first.Index);
            _selectingTorrentFile = true;
            SelectedTorrentFile = TorrentFiles.FirstOrDefault(f => f.Index == fileIdx);
            _selectingTorrentFile = false;

            if (streamUrl is null || fileIdx is not { } index)
            {
                ShowStatus("This torrent has no playable files.");
                return;
            }
            var file = info.Files.First(f => f.Index == index);
            SetSource(MediaSource.Torrent);
            UseEngine(_mpvPlayer!);
            _player!.Open(streamUrl, file.FileName, streaming: true);
            ShowStatus($"Streaming {file.FileName}");
        }
        catch (TorrentException e)
        {
            ShowStatus($"Torrent failed: {e.Message}");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            ShowStatus(NoTorrentEngine(e));
        }
        finally
        {
            IsResolving = false;
            EndStatus("Finding peers and fetching torrent info…");
        }
    }

    internal static string NoTorrentEngine(Exception e) =>
        $"Torrent and MEGA streaming isn't available: its library didn't load ({e.Message})";

    /// <summary>The engine serves both torrents and MEGA; it starts on first use, off the window's thread.</summary>
    private async Task EnsureEngineAsync()
    {
        if (_torrents.IsStarted) return;
        var config = new TorrentEngineConfig
        {
            CacheDir = TorrentCacheFolder,
            ListenPort = Settings.TorrentListenPort,
            EnableUpnp = Settings.TorrentUpnp,
        };
        await OnEngineAsync(() =>
        {
            if (_torrents.IsStarted) return 0;
            // Leftovers from a crash or a killed process would otherwise pile up (deleted in the background).
            _ = ClearTorrentCache();
            _torrents.Start(config);
            return 0;
        });
    }

    /// <summary>
    /// Calls into the engine that can take a while (switching file waits for a torrent still
    /// starting; removing one deletes what it fetched), one at a time and off the window's
    /// thread, so the window never freezes on them.
    /// </summary>
    private readonly SemaphoreSlim _engineGate = new(1, 1);

    /// <summary>The latest switch or close in the engine (tests wait for it).</summary>
    internal Task PendingTorrentWork { get; private set; } = Task.CompletedTask;

    private async Task<T> OnEngineAsync<T>(Func<T> call)
    {
        await _engineGate.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(call).ConfigureAwait(false); }
        finally { _engineGate.Release(); }
    }

    private async Task OpenMegaAsync(string link)
    {
        if (IsResolving) return;
        try
        {
            IsResolving = true;
            ShowStatus("Fetching the file from MEGA…", sticky: true);
            await EnsureEngineAsync();
            var info = await _torrents.AddMegaAsync(link, TimeSpan.FromSeconds(30));
            CloseTorrent();
            SetSource(MediaSource.Mega);
            UseEngine(_mpvPlayer!);
            _player!.Open(info.StreamUrl, info.Name, streaming: true);
            ShowStatus($"Streaming {info.Name} from MEGA");
        }
        catch (TorrentException e)
        {
            ShowStatus($"MEGA: {e.Message}");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            ShowStatus(NoTorrentEngine(e));
        }
        finally
        {
            IsResolving = false;
            EndStatus("Fetching the file from MEGA…");
        }
    }

    /// <summary>
    /// A link from MEGA's desktop app ("Stream from MEGA"). It sends about 4-5 MB/s per
    /// connection, less than a 4K film needs, so the engine reads it six chunks at once and mpv
    /// reads the engine. If the engine can't (no byte ranges), mpv reads the link itself.
    /// </summary>
    private async Task OpenMegaAppAsync(string link)
    {
        if (IsResolving) return;
        var name = Uri.TryCreate(link, UriKind.Absolute, out var uri) ? Uri.UnescapeDataString(uri.Segments[^1]) : link;
        string url = link;
        try
        {
            IsResolving = true;
            ShowStatus("Opening the MEGA app's stream…", sticky: true);
            await EnsureEngineAsync();
            var info = await _torrents.AddReadAheadAsync(link, TimeSpan.FromSeconds(15));
            (url, name) = (info.StreamUrl, info.Name);
        }
        catch (Exception e) when (e is TorrentException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Played directly, as before 1.12.
        }
        finally
        {
            IsResolving = false;
        }
        CloseTorrent();
        SetSource(MediaSource.Mega);
        UseEngine(_mpvPlayer!);
        _player!.Open(url, name, streaming: true);
        ShowStatus($"Streaming {name} from the MEGA app");
    }

    private bool _selectingTorrentFile;

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".wav", ".wv", ".ape", ".dsf", ".dff", ".mka", ".ac3", ".dts",
    };

    /// <summary>A video, or music: what a torrent's playlist is made of.</summary>
    internal static bool IsMediaFile(TorrentFile file) => file.IsVideo || AudioExtensions.Contains(Path.GetExtension(file.Path));

    /// <summary>The previous or next file of a torrent with several; false at either end.</summary>
    private bool StepTorrentFile(int delta)
    {
        if (!HasTorrentFiles || SelectedTorrentFile is not { } current) return false;
        var i = TorrentFiles.IndexOf(current) + delta;
        if (i < 0 || i >= TorrentFiles.Count) return false;
        SelectedTorrentFile = TorrentFiles[i];
        return true;
    }


    partial void OnSelectedTorrentFileChanged(TorrentFileItem? value)
    {
        if (_selectingTorrentFile || value is null || _torrent is not { } torrent || _player is null) return;
        ShowStatus($"Switching to {value.Name}…", sticky: true);
        PendingTorrentWork = SwitchAsync();
        Forget(PendingTorrentWork);

        async Task SwitchAsync()
        {
            try
            {
                var url = await OnEngineAsync(() => _torrents.SelectFile(torrent.Id, value.Index));
                // Another file picked, or the torrent closed, meanwhile: that one wins.
                if (_torrent != torrent || SelectedTorrentFile != value || _player is null)
                {
                    if (StatusMessage == $"Switching to {value.Name}…") StatusMessage = "";
                    return;
                }
                _player.Open(url, value.Name, streaming: true);
                ShowStatus($"Streaming {value.Name}");
            }
            catch (TorrentException e)
            {
                ShowStatus($"Torrent failed: {e.Message}");
            }
        }
    }

    private void CloseTorrent()
    {
        if (_torrent is null) return;
        // Torrents are played, never kept: what was fetched goes with them (in the background).
        var id = _torrent.Id;
        PendingTorrentWork = OnEngineAsync(() =>
        {
            try { _torrents.Remove(id, deleteFiles: true); }
            catch (TorrentException) { } // the next engine start clears the cache anyway
            return 0;
        });
        Forget(PendingTorrentWork);
        _torrent = null;
        IsTorrent = false;
        TorrentStatus = "";
        TorrentFiles.Clear();
        OnPropertyChanged(nameof(HasTorrentFiles));
    }

    private Task? _statsCall;

    /// <summary>
    /// Polled by the view about once a second while a torrent is active. The engine is asked off
    /// the window's thread: it can take a moment to answer while it opens a large torrent's files
    /// or switches file, and the window mustn't wait for it. A poll still under way skips the next.
    /// </summary>
    public Task RefreshTorrentStats()
    {
        if (_torrent is not { } torrent || _statsCall is { IsCompleted: false }) return _statsCall ?? Task.CompletedTask;
        return _statsCall = Fetch();

        async Task Fetch()
        {
            TorrentStats s;
            try { s = await Task.Run(() => _torrents.GetStats(torrent.Id)).ConfigureAwait(false); }
            catch (TorrentException) { return; }
            var done = new TaskCompletionSource();
            _ui.Post(() =>
            {
                // Closed or another one opened meanwhile: this answer is out of date.
                if (ReferenceEquals(_torrent, torrent)) ShowTorrentStats(torrent, s);
                done.SetResult();
            });
            await done.Task.ConfigureAwait(false);
        }
    }

    private void ShowTorrentStats(TorrentInfo torrent, TorrentStats s)
    {
        var file = SelectedTorrentFile is { } f && f.Index < s.FileProgress.Count ? s.FileProgress[f.Index] : s.ProgressBytes;
        var len = torrent.Files.FirstOrDefault(x => x.Index == SelectedTorrentFile?.Index)?.Length ?? s.TotalBytes;
        var pct = len > 0 ? 100.0 * file / len : 0;
        TorrentStatus = s.Error is { } err
            ? $"Torrent error: {err}"
            : DescribeTorrent(s.DownloadMiBps, s.PeersLive, IsIdle ? null : _health.Latest?.CachedSeconds, pct);
    }

    /// <summary>
    /// "↓ 4.2 MiB/s · 31 peers · 45 s ahead · 18% downloaded": how much mpv holds past the
    /// playhead, and how much of the file has come in (not the same thing: seeking skips ahead).
    /// </summary>
    internal static string DescribeTorrent(double mibps, int peers, double? secondsAhead, double percentDownloaded)
    {
        var inv = CultureInfo.InvariantCulture;
        var ahead = secondsAhead is { } a and >= 0 ? string.Create(inv, $" · {a:0} s ahead") : "";
        return string.Create(inv, $"↓ {mibps:0.0} MiB/s · {peers} peers{ahead} · {percentDownloaded:0}% downloaded");
    }

    private string? _webUrl;

    private void SetSource(MediaSource source, string? webUrl = null)
    {
        _source = source;
        _webUrl = webUrl;
        OnPropertyChanged(nameof(CanDownload));
    }

    // ---- Downloads ------------------------------------------------------------------------

    private CancellationTokenSource? _downloadCts;
    private Task? _downloadTask;

    /// <summary>The playing video came from a web page yt-dlp can save (YouTube and the like).</summary>
    public bool CanDownload => _webUrl is not null && HasYtDlp && !IsDownloading && !IsIdle;

    /// <summary>The downloader, prefilled with the playing web video's link.</summary>
    [RelayCommand]
    private Task Download() => Dialogs?.ShowDownloaderAsync(_webUrl) ?? Task.CompletedTask;

    /// <summary>The downloader, with an empty box (or a link from the clipboard).</summary>
    [RelayCommand]
    private async Task OpenDownloader()
    {
        if (Dialogs is null) return;
        if (!HasYtDlp) { ShowStatus("Downloading needs yt-dlp, which isn't bundled with this build."); return; }
        await Dialogs.ShowDownloaderAsync(null);
    }

    internal YtDlp YtDlp => _ytdlp;
    public string DownloadsFolderName => Path.GetFileName(_paths.Downloads.TrimEnd(Path.DirectorySeparatorChar));

    /// <summary>
    /// Saves a page's video to the Downloads folder: the best video up to
    /// <paramref name="maxHeight"/> (0 for the best of all) merged with the best audio, or with
    /// <paramref name="audioOnly"/> just the best audio.
    /// </summary>
    public async Task StartDownloadAsync(string url, int maxHeight = 0, bool audioOnly = false)
    {
        if (IsDownloading) return;
        using var cts = _downloadCts = new CancellationTokenSource();
        IsDownloading = true;
        DownloadStatus = "Starting download…";
        try
        {
            var task = Task.Run(() => _ytdlp.DownloadAsync(url, _paths.Downloads,
                p => _ui.Post(() => { if (IsDownloading) DownloadStatus = p.ToString(); }), cts.Token, maxHeight, audioOnly));
            _downloadTask = task;
            var file = await task;
            LastDownloadedFile = file;
            ShowStatus($"Saved to {DownloadsFolderName}: {Path.GetFileName(file)}");
        }
        catch (OperationCanceledException) { ShowStatus("Download cancelled."); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            ShowStatus($"Download failed: {e.Message}");
        }
        finally
        {
            _downloadCts = null;
            IsDownloading = false;
            DownloadStatus = "";
        }
    }

    [RelayCommand] private void CancelDownload() => _downloadCts?.Cancel();

    [RelayCommand] private void OpenDownloadsFolder() => Dialogs?.OpenFolder(_paths.Downloads);

    // ---- Commands -------------------------------------------------------------------------

    [RelayCommand] private void TogglePause() => Execute(PlayerAction.TogglePause);
    [RelayCommand] private void Stop() => Execute(PlayerAction.Stop);
    [RelayCommand] private void FrameStep() => _player?.FrameStep();
    [RelayCommand] private void FrameBackStep() { if (!SaidNotOnDiscs()) _player?.FrameBackStep(); }
    [RelayCommand] private void ToggleMute() => _player?.ToggleMute();
    [RelayCommand] private void NextChapter() => _player?.StepChapter(1);
    [RelayCommand] private void PreviousChapter() => _player?.StepChapter(-1);
    [RelayCommand] private void GoToChapter(ChapterItem item) => _player?.GoToChapter(item.Id);
    [RelayCommand] private void SelectDiscTitle(ChapterItem item) => _player?.SelectTitle(item.Id);
    [RelayCommand] private void ToggleStats() { if (!SaidNotOnDiscs()) _player?.ToggleStats(); }

    /// <summary>On a disc with its menus (libVLC), says that what was asked for isn't there; true if it did.</summary>
    private bool SaidNotOnDiscs()
    {
        if (!IsDiscMode) return false;
        Toast(NotOnDiscs);
        return true;
    }
    [RelayCommand] private void ToggleFullscreen() => FullscreenRequested?.Invoke(null);

    [RelayCommand]
    private void Screenshot(bool withSubtitles)
    {
        if (_player is null || IsIdle) return;
        try
        {
            var file = _player.Screenshot(withSubtitles);
            Toast($"Screenshot saved: {Path.GetFileName(file)}");
            ShowStatus($"Saved {Path.GetFileName(file)}");
        }
        catch (MpvException e)
        {
            ShowStatus($"Screenshot failed: {e.Message}");
        }
    }

    [RelayCommand] private void OpenScreenshotsFolder() => Dialogs?.OpenFolder(_paths.Screenshots);

    [RelayCommand]
    private async Task OpenFile()
    {
        if (Dialogs is null) return;
        if (await Dialogs.PickMediaFileAsync() is { } f) await OpenInputAsync(f);
    }

    [RelayCommand]
    private async Task OpenFolder()
    {
        if (Dialogs is null) return;
        if (await Dialogs.PickFolderAsync() is { } f) await OpenInputAsync(f);
    }

    /// <summary>Before a drive's path, from the Open Disc window: rip that disc.</summary>
    public const string RipPrefix = "rip:";

    /// <summary>
    /// A DVD or Blu-ray (with its menus) or an Audio CD, from a drive, a folder or a disc image (an
    /// SACD's too); a CD rip's folder plays its cue sheet, with the tracks as chapters.
    /// </summary>
    [RelayCommand]
    private async Task OpenDisc()
    {
        if (Dialogs is null) return;
        if (await Dialogs.PickDiscAsync() is not { } root) return;
        // The dialog's Rip button: the disc goes to the ripper instead.
        if (root.StartsWith(RipPrefix, StringComparison.Ordinal))
        {
            await Dialogs.ShowRipperAsync(root[RipPrefix.Length..]);
            return;
        }
        var (kind, value) = InputClassifier.Classify(root);
        var cueSheet = kind == InputKind.File && Path.GetExtension(value).Equals(".cue", StringComparison.OrdinalIgnoreCase);
        if (kind is InputKind.Dvd or InputKind.Bluray or InputKind.AudioCd or InputKind.Sacd || cueSheet) await OpenInputAsync(root);
        else ShowStatus("That isn't a disc: look for a folder with VIDEO_TS or BDMV inside, a CD rip's .cue sheet, or a DVD, Blu-ray or SACD .iso.");
    }

    [RelayCommand]
    private async Task OpenLink()
    {
        if (Dialogs is null) return;
        if (await Dialogs.AskLinkAsync() is { } m) await OpenInputAsync(m);
    }

    [RelayCommand]
    private async Task PasteAndPlay()
    {
        if (Dialogs is null) return;
        var text = await Dialogs.ReadClipboardTextAsync();
        if (string.IsNullOrWhiteSpace(text)) ShowStatus("Clipboard is empty.");
        else await OpenInputAsync(text);
    }

    // ---- Drag and drop ------------------------------------------------------------------------

    public static readonly string[] SubtitleExtensions = [".srt", ".ass", ".ssa", ".sub", ".vtt", ".sup", ".idx"];

    private static bool IsSubtitle(string path) => SubtitleExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Subtitles dropped with a video: added once it has loaded (mpv takes them only then).</summary>
    private readonly List<string> _droppedSubtitles = [];

    /// <summary>
    /// Something dropped on the player (its window or bars; on Linux through X11's drag and drop):
    /// subtitles join the video playing, or the one dropped with them. The first other file,
    /// folder, disc or image opens as it would from Open, and the files and folders after it play
    /// on after it, as a folder's do. Text (a link or a magnet, as a browser drops one) opens.
    /// </summary>
    public async Task DropAsync(IReadOnlyList<string> paths, string? text)
    {
        // A settings file (exported, or another install's settings.json): taken over, if wanted.
        if (paths.Count == 1 && SettingsStore.IsSettingsFile(paths[0]))
        {
            await ImportSettingsAsync(paths[0], ask: true);
            return;
        }
        var media = paths.Where(p => !IsSubtitle(p)).ToList();
        // A whole CD rip folder's files dropped at once: its music plays, in track order, and its
        // log, scans, notes and cue sheet (whose tracks are those same files) don't.
        if (media.Count > 1 && media.Any(FolderMedia.IsPlayable))
        {
            media.RemoveAll(p => IsRipSidecar(p) || (File.Exists(p) && Path.GetExtension(p).Equals(".cue", StringComparison.OrdinalIgnoreCase)));
            if (media.All(File.Exists) && media.Select(Path.GetDirectoryName).Distinct().Count() == 1)
                media = [.. media.Order(FolderMedia.NaturalComparer.Instance)];
        }
        var subtitles = paths.Where(IsSubtitle).ToList();
        if (paths.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(text)) await OpenInputAsync(text);
            return;
        }
        if (media.Count == 0)
        {
            if (IsIdle || _player is null) ShowStatus("Open a video first: subtitles join the one that's playing.");
            else foreach (var sub in subtitles) AddSubtitleFile(sub);
            return;
        }
        _droppedSubtitles.Clear();
        _droppedSubtitles.AddRange(subtitles);
        await OpenInputAsync(media[0]);
        // Discs play on their own engine, which has no queue; files and folders go after the first.
        foreach (var more in media.Skip(1))
        {
            if (IsDiscMode || _player is null) break;
            switch (InputClassifier.Classify(more))
            {
                case (InputKind.Folder, var folder):
                    foreach (var file in FolderMedia.Playlist(folder)) _player.Append(file);
                    break;
                case (InputKind.File, var value) when !value.EndsWith(".cue", StringComparison.OrdinalIgnoreCase):
                    _player.Append(value);
                    break;
            }
        }
    }

    private Task _launch = Task.CompletedTask;
    /// <summary>Set once what the app was started with has loaded (or failed to).</summary>
    private TaskCompletionSource? _launchLoaded;

    /// <summary>At startup: opens what Atlas Player was started with; files handed over meanwhile wait for it.</summary>
    public Task LaunchAsync(IReadOnlyList<string> args)
    {
        _launchLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _launch = OpenArgumentsAsync(args);
    }

    /// <summary>
    /// What Atlas Player was started with (<see cref="LaunchArgs.Normalize"/>d): every file and
    /// folder plays, the first first, as if they were dropped together; with none, the first link.
    /// </summary>
    public async Task OpenArgumentsAsync(IReadOnlyList<string> args)
    {
        await WhenSurfacesReady();
        var local = args.Where(LaunchArgs.IsLocal).ToList();
        if (local.Count > 0) await DropAsync(local, null);
        else if (args.FirstOrDefault() is { } link) await OpenInputAsync(link);
    }

    /// <summary>A window another one started for files opened in it: its torrents keep a cache folder of their own.</summary>
    public bool IsExtraWindow { get; init; }

    /// <summary>Starts another window for these files (<see cref="NewWindow.Start"/>); false if it couldn't.</summary>
    public Func<IReadOnlyList<string>, bool>? StartNewWindow { get; set; }

    /// <summary>Where this window's torrents go: the cache, or a folder of its own in it for an extra window.</summary>
    internal string TorrentCacheFolder => IsExtraWindow
        ? Path.Combine(_paths.TorrentCache, "windows", Environment.ProcessId.ToString(CultureInfo.InvariantCulture))
        : _paths.TorrentCache;

    /// <summary>Whether files handed over now go to a new window (so this one stays where it is).</summary>
    public bool OpensInNewWindow(IReadOnlyList<string> args) =>
        Settings.OpenMode == OpenMode.NewWindow && StartNewWindow is not null && !IsIdle
        && _launchLoaded is not { Task.IsCompleted: false } && args.Any(a => LaunchArgs.IsLocal(a) && !IsSubtitle(a));

    /// <summary>
    /// Files opened while the app runs (from the file manager; <see cref="SingleInstance"/>), a
    /// selection at a time (<see cref="HandOverBatch"/>). With something playing, Settings →
    /// Playback decides (<see cref="OpenMode"/>): they play instead (the first, the rest queued
    /// behind it), in a new window, or join the queue when they're from the playing file's folder.
    /// Nothing playing, a disc or a torrent: they play here. A link plays straight away.
    /// </summary>
    public async Task QueueArgumentsAsync(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return; // started again with nothing: the window just comes forward
        // Copies started together (Explorer starts one per file): the first copy's own file is
        // still opening, and the others' join its queue rather than take its place.
        var sameSelection = false;
        if (_launchLoaded is { Task.IsCompleted: false } loading)
        {
            await _launch;
            await Task.WhenAny(loading.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            sameSelection = true;
        }
        var local = args.Where(LaunchArgs.IsLocal).ToList();
        if (local.Count == 0 || IsIdle || _player is null || IsDiscMode || IsTorrent)
        {
            await OpenArgumentsAsync(args);
            return;
        }
        // Subtitles on their own join the video playing, whatever the choice.
        if (!sameSelection && !local.All(IsSubtitle))
        {
            switch (Settings.OpenMode)
            {
                case OpenMode.NewWindow when StartNewWindow is { } start:
                    if (start(local)) return;
                    ShowStatus("Couldn't open a new window: playing it here");
                    await OpenArgumentsAsync(args);
                    return;
                case OpenMode.QueueSameFolder when InPlayingFolder(local):
                    break; // joins the queue, below
                default:
                    await OpenArgumentsAsync(args);
                    return;
            }
        }
        var added = 0;
        foreach (var path in local)
        {
            if (IsSubtitle(path)) { AddSubtitleFile(path); continue; }
            switch (InputClassifier.Classify(path))
            {
                case (InputKind.Folder, var folder):
                    foreach (var file in FolderMedia.Playlist(folder)) { _player.Append(file); added++; }
                    break;
                case (InputKind.File, var file) when !IsRipSidecar(file) && !file.EndsWith(".cue", StringComparison.OrdinalIgnoreCase):
                    _player.Append(file);
                    added++;
                    break;
            }
        }
        if (added > 0) ShowStatus(added == 1 ? "Added to the queue: it plays after this" : $"Added {added} files to the queue");
        else if (local.Count > 0 && !local.All(IsSubtitle)) ShowStatus("Nothing there can join the queue (a disc or a cue sheet plays on its own)");
    }

    /// <summary>Every one of them in the folder of the file playing (a folder: that folder itself).</summary>
    private bool InPlayingFolder(IReadOnlyList<string> paths)
    {
        if (_player?.State.Path is not { } playing || !LaunchArgs.IsLocal(playing) || Path.GetDirectoryName(playing) is not { } folder) return false;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string Trim(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
        return paths.All(p => string.Equals(Trim(Directory.Exists(p) ? p : Path.GetDirectoryName(p) ?? ""), Trim(folder), comparison));
    }

    private static readonly HashSet<string> SidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log", ".txt", ".nfo", ".sfk", ".accurip", ".md5", ".ffp", ".sfv", ".pdf", ".psd", ".tmp", ".ini", ".db",
    };

    /// <summary>What rippers and scanners leave beside the music: logs, checksums, notes, pictures.</summary>
    private static bool IsRipSidecar(string path) =>
        File.Exists(path) && (SidecarExtensions.Contains(Path.GetExtension(path)) || FolderMedia.ImageExtensions.Contains(Path.GetExtension(path)));

    private void AddDroppedSubtitles()
    {
        foreach (var sub in _droppedSubtitles) AddSubtitleFile(sub);
        _droppedSubtitles.Clear();
    }

    private void AddSubtitleFile(string path)
    {
        try { _player?.AddSubtitle(path); }
        catch (Exception e) when (e is MpvException or UriFormatException or InvalidOperationException)
        {
            ShowStatus($"Couldn't load subtitles: {e.Message}");
        }
    }

    [RelayCommand]
    private async Task LoadSubtitle()
    {
        if (Dialogs is null || _player is null) return;
        if (await Dialogs.PickSubtitleFileAsync() is { } f)
        {
            try { _player.AddSubtitle(f); }
            catch (MpvException e) { ShowStatus($"Couldn't load subtitles: {e.Message}"); }
        }
    }

    [RelayCommand]
    private void SelectAudio(TrackItem item)
    {
        if (item.Track is { } t) _player?.SelectTrack(TrackType.Audio, t.Id);
    }

    [RelayCommand] private void SelectSubtitle(TrackItem item) => _player?.SelectTrack(TrackType.Subtitle, item.Track?.Id);

    [RelayCommand]
    private async Task OpenSettings()
    {
        if (Dialogs is not null) await Dialogs.ShowSettingsAsync();
        SaveSettings();
    }


    internal string DescribeProfile(RenderProfile p) =>
        Settings.RenderQuality == RenderQuality.Auto ? $"Auto is using {p}" : $"Using {p}";

    /// <summary>
    /// Fed about once a second by the view. With Auto rendering, sustained frame drops
    /// switch to the Fast profile for the rest of the session.
    /// </summary>
    public void RefreshHealth()
    {
        if (_player is null || IsIdle) return;
        var (cpu, memory) = ProcessUsage();
        var sample = _player.SampleHealth() with { CpuPercent = cpu, MemoryMb = memory };
        _health.Add(sample);
        _recorder.Add(sample);
        if (Settings.RenderQuality == RenderQuality.Auto && _player.RenderProfile != RenderProfile.Fast && _health.RenderingStruggling)
        {
            _player.FallBackToFastRendering();
            _health.Reset(); // judge the new profile on its own frames
            const string msg = "Frames were dropping, so Atlas Player switched to Fast rendering (Settings → Video → Rendering quality)";
            Toast(msg, TimeSpan.FromSeconds(5));
            ShowStatus(msg);
        }
    }

    private (TimeSpan Cpu, DateTime At)? _lastCpu;

    /// <summary>The app's CPU use since the last reading (100 = one core busy) and its memory.</summary>
    private (double? Cpu, double Memory) ProcessUsage()
    {
        using var process = Process.GetCurrentProcess();
        var (cpu, now) = (process.TotalProcessorTime, DateTime.UtcNow);
        double? percent = _lastCpu is { } last && now > last.At ? (cpu - last.Cpu).TotalSeconds / (now - last.At).TotalSeconds * 100 : null;
        _lastCpu = (cpu, now);
        return (percent is { } p ? Math.Round(p, 1) : null, Math.Round(process.WorkingSet64 / 1048576.0));
    }

    // ---- Create Log --------------------------------------------------------------------------

    [ObservableProperty] private string _logStatus = "";
    [ObservableProperty] private string? _lastLogFile;

    /// <summary>
    /// Saves what's been recorded since the playing video started (every second's playback
    /// statistics, the machine, the video and how it's played, the engine's messages) to a file in
    /// the logs folder, for benchmarking and for whoever is helping.
    /// </summary>
    [RelayCommand]
    private void CreateLog()
    {
        try
        {
            var file = PlaybackLog.Write(_paths.Logs, BuildLog(), DateTime.Now);
            LastLogFile = file;
            LogStatus = $"Saved {Path.GetFileName(file)} in the logs folder";
            ShowStatus($"Log saved: {Path.GetFileName(file)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogStatus = $"Couldn't save the log: {e.Message}";
        }
    }

    internal string BuildLog() => PlaybackLog.Build(new PlaybackLogInput(
        _player is null || IsIdle ? null : _player.State, Settings, _player?.RenderProfile, _health, _recorder.Samples,
        _source, TorrentStatus, IsDiscMode ? "libVLC (disc)" : "mpv",
        _player is null || IsIdle ? [] : _player.Details(), _player?.RecentMessages() ?? [], DateTime.Now, Pointer: PointerReport()));

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try { Directory.CreateDirectory(_paths.Logs); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Dialogs?.OpenFolder(_paths.Logs);
    }

    public string BuildDiagnostics() => _player is null
        ? $"{AppInfo.Name} {AppInfo.Display}\nNothing is playing."
        : DiagnosticsReport.Build(_player.State, Settings, _player.RenderProfile, _health, _source, TorrentStatus);

    /// <summary>Copies a report to paste to whoever is helping; play the problem video first.</summary>
    [RelayCommand]
    private async Task CopyDiagnostics()
    {
        if (Dialogs is null) return;
        await Dialogs.CopyToClipboardAsync(BuildDiagnostics());
        ShowStatus("Diagnostics copied: paste them to whoever is helping you.");
        Toast("Diagnostics copied to the clipboard");
    }

    /// <summary>Sites (YouTube especially) change often; a yt-dlp update fixes most failures.</summary>
    [RelayCommand]
    private async Task UpdateYtDlp()
    {
        if (!HasYtDlp) { YtDlpStatus = "yt-dlp isn't bundled with this build."; return; }
        YtDlpStatus = "Updating yt-dlp…";
        try { YtDlpStatus = await _ytdlp.UpdateAsync(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            YtDlpStatus = $"Update failed: {e.Message}";
        }
    }

    /// <summary>Seek bar: jump to an absolute time.</summary>
    public void SeekTo(double seconds) => _player?.SeekAbsolute(seconds);

    partial void OnVolumeChanged(double value)
    {
        OnPropertyChanged(nameof(VolumeText));
        OnPropertyChanged(nameof(VolumeDecibels));
        if (_player is not null && Math.Abs(_player.State.Volume - value) > 0.01) _player.SetVolume(value);
    }

    // ---- Keyboard -------------------------------------------------------------------------

    /// <summary>Handles a canonical key name (from the app window or forwarded by mpv).</summary>
    public bool HandleKey(string key)
    {
        // On a disc menu, the arrows and Enter move through it instead of seeking.
        if (MenuKey(key) is { } nav && _player?.IsInDiscMenu == true)
        {
            NotifyActivity();
            _player.NavigateMenu(nav);
            return true;
        }
        if (!ShortcutMap.TryGet(key, out var action)) return false;
        NotifyActivity();
        Execute(action);
        return true;
    }

    private static MenuNavigation? MenuKey(string key) => key switch
    {
        "UP" => MenuNavigation.Up,
        "DOWN" => MenuNavigation.Down,
        "LEFT" => MenuNavigation.Left,
        "RIGHT" => MenuNavigation.Right,
        "ENTER" => MenuNavigation.Activate,
        _ => null,
    };

    public void Execute(PlayerAction action)
    {
        var p = _player;
        switch (action)
        {
            case PlayerAction.TogglePause when IsStartingStream && p is not null:
                // Play pressed while a link opens means play: it isn't paused, it's buffering.
                p.SetPaused(false);
                Osd("Opening: it plays as soon as a few seconds are buffered");
                break;
            case PlayerAction.TogglePause: p?.TogglePause(); break;
            case PlayerAction.SeekForward: p?.SeekRelative(Settings.SeekSeconds); break;
            case PlayerAction.SeekBackward: p?.SeekRelative(-Settings.SeekSeconds); break;
            case PlayerAction.SeekForwardLong: p?.SeekRelative(Settings.LongSeekSeconds); break;
            case PlayerAction.SeekBackwardLong: p?.SeekRelative(-Settings.LongSeekSeconds); break;
            case PlayerAction.FrameStep: p?.FrameStep(); break;
            case PlayerAction.FrameBackStep: if (!SaidNotOnDiscs()) p?.FrameBackStep(); break;
            case PlayerAction.NextChapter: p?.StepChapter(1); break;
            case PlayerAction.PreviousChapter: p?.StepChapter(-1); break;
            case PlayerAction.VolumeUp: p?.ChangeVolume(5); ToastVolume(); break;
            case PlayerAction.VolumeDown: p?.ChangeVolume(-5); ToastVolume(); break;
            case PlayerAction.ToggleMute: p?.ToggleMute(); ToastVolume(); break;
            case PlayerAction.ToggleFullscreen: FullscreenRequested?.Invoke(null); break;
            case PlayerAction.ExitFullscreen: FullscreenRequested?.Invoke(false); break;
            case PlayerAction.Screenshot: Screenshot(false); break;
            case PlayerAction.ScreenshotWithSubtitles: Screenshot(true); break;
            case PlayerAction.ToggleDeinterlace: ToggleDeinterlacing(); break;
            case PlayerAction.ToggleStats: if (!SaidNotOnDiscs()) p?.ToggleStats(); break;
            case PlayerAction.ToggleHdrMode:
                HdrPassthrough = !HdrPassthrough;
                Osd(HdrPassthrough ? "HDR passthrough" : $"HDR → SDR tonemapping ({ToneMapping})");
                break;
            case PlayerAction.ToggleDownmix:
                DownmixToStereo = !DownmixToStereo;
                Osd(DownmixToStereo ? "Downmix to stereo: on" : "Downmix to stereo: off (original channels)");
                break;
            case PlayerAction.CycleAudioTrack: p?.CycleTrack(TrackType.Audio); break;
            case PlayerAction.CycleSubtitleTrack: p?.CycleTrack(TrackType.Subtitle); break;
            case PlayerAction.ToggleSubtitles: p?.ToggleSubtitleVisibility(); break;
            case PlayerAction.SubtitleDelayUp: ShiftSubtitles(0.1); break;
            case PlayerAction.SubtitleDelayDown: ShiftSubtitles(-0.1); break;
            case PlayerAction.OpenFile: _ = OpenFile(); break;
            case PlayerAction.OpenFolder: _ = OpenFolder(); break;
            case PlayerAction.OpenLink: _ = OpenLink(); break;
            case PlayerAction.PasteAndPlay: _ = PasteAndPlay(); break;
            case PlayerAction.Stop: CloseTorrent(); p?.Stop(); break;
            case PlayerAction.CopyDiagnostics: _ = CopyDiagnostics(); break;
            case PlayerAction.ToggleQueue: ToggleQueue(); break;
        }
    }

    /// <summary>Shows the total shift after every press, e.g. "Subtitles +0.1s", then "+0.2s".</summary>
    [RelayCommand]
    private void ShiftSubtitles(double seconds)
    {
        if (_player is null) return;
        Osd($"Subtitles {FormatShift(_player.AdjustSubtitleDelay(seconds))}");
    }

    internal static string FormatShift(double seconds) =>
        seconds == 0 ? "0.0s" : seconds.ToString("+0.0#;-0.0#", System.Globalization.CultureInfo.InvariantCulture) + "s";

    /// <summary>D: the deinterlacing switch, for an interlaced video; others have nothing to deinterlace.</summary>
    private void ToggleDeinterlacing()
    {
        if (IsInterlacedVideo) Deinterlacing = !Deinterlacing;
        else Osd("This video isn't interlaced: nothing to deinterlace");
    }

    private void Osd(string text) => Toast(text);

    // ---- Auto-hiding controls -------------------------------------------------------------

    /// <summary>In a window the bars hide this long after the last activity.</summary>
    public static readonly TimeSpan ControlsHideDelay = TimeSpan.FromSeconds(2.5);

    /// <summary>
    /// In fullscreen the bars hide this long after the last activity, and the pointer this long
    /// after it last moved, paused or not.
    /// </summary>
    public static readonly TimeSpan FullscreenHideDelay = TimeSpan.FromSeconds(2);

    /// <summary>In fullscreen the pointer hides this long after it last moved, paused or not.</summary>
    public static readonly TimeSpan CursorHideDelay = FullscreenHideDelay;

    /// <summary>How long the bars wait before hiding, in a window or in fullscreen.</summary>
    internal TimeSpan HideDelay => IsFullscreen ? FullscreenHideDelay : ControlsHideDelay;
    private DateTime _lastPointerMove = DateTime.UtcNow;

    /// <summary>
    /// Set by the view: clicks on the video are read from the OS (VideoClicks), so the engine's own
    /// reports of them, where it makes any, would count each click twice.
    /// </summary>
    public bool ClicksFromSystem { get; set; }

    /// <summary>Two clicks on the video within this time toggle fullscreen.</summary>
    public static readonly TimeSpan DoubleClickTime = TimeSpan.FromMilliseconds(500);
    private DateTime _lastClick = DateTime.MinValue;

    /// <summary>A left click on the video; the second of two quick clicks toggles fullscreen.</summary>
    public void HandleClick(DateTime utcNow)
    {
        NotifyPointerMoved("a click");
        // On a disc menu a click presses a button; quick clicks there aren't a double-click.
        if (_player?.IsInDiscMenu == true) return;
        if (utcNow - _lastClick <= DoubleClickTime)
        {
            _lastClick = DateTime.MinValue; // a third click starts a new pair
            Execute(PlayerAction.ToggleFullscreen);
        }
        else _lastClick = utcNow;
    }

    partial void OnControlsVisibleChanged(bool value)
    {
        UpdateCursor(DateTime.UtcNow);
        if (value) ShowPosition(force: true); // it isn't kept current while they're hidden
    }

    partial void OnIsFullscreenChanged(bool value) => UpdateCursor(DateTime.UtcNow);

    partial void OnIsCursorHiddenChanged(bool value) => _player?.SetCursorHidden(value);

    /// <summary>
    /// Whether the pointer is hidden. In fullscreen: 2 s after it last moved, whether the video
    /// plays or is paused, but never while a menu is open or the pointer is on the bars (or on
    /// the welcome screen); only moving it brings it back. In a window it goes with the controls.
    /// </summary>
    internal bool CursorHidden(DateTime utcNow) => IsFullscreen
        ? !IsIdle && !IsMenuOpen && !IsPointerOverControls && utcNow - _lastPointerMove > CursorHideDelay
        : !ControlsVisible;

    private void UpdateCursor(DateTime utcNow)
    {
        var hidden = CursorHidden(utcNow);
        if (hidden != IsCursorHidden)
        {
            if (hidden) _pointerHiddenAt = utcNow;
            else (_pointerShownAt, _pointerShownBy) = (utcNow, utcNow - _lastPointerMove < TimeSpan.FromSeconds(1)
                ? _pointerMovedBy : "a menu, the bars or leaving fullscreen");
        }
        IsCursorHidden = hidden;
    }

    /// <summary>The mouse moved (or clicked): the pointer shows again, and the controls with it.</summary>
    /// <param name="by">Who noticed, for the log: the window, a bar, the engine, the OS pointer position.</param>
    public void NotifyPointerMoved(string by = "the window")
    {
        _lastPointerMove = DateTime.UtcNow;
        _pointerMovedBy = by;
        NotifyActivity();
        UpdateCursor(_lastPointerMove);
    }

    // For the log: when the pointer last hid and showed, and what showed it (a pointer that stays is
    // either never hidden or shown again by something that thinks the mouse moved).
    private string _pointerMovedBy = "";
    private DateTime? _pointerHiddenAt, _pointerShownAt;
    private string _pointerShownBy = "";

    internal string PointerReport()
    {
        static string At(DateTime? t) => t is { } u ? u.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) : "never";
        return $"{(IsCursorHidden ? "hidden" : "shown")} ({(IsFullscreen ? "fullscreen" : "windowed")}); last hidden {At(_pointerHiddenAt)}; "
               + $"last shown {At(_pointerShownAt)}" + (_pointerShownAt is null ? "" : $", by {_pointerShownBy}");
    }

    // A menu of the bars is open: the bars stay up. They used to hide (Linux) or move off screen
    // (Windows) under a menu the pointer rested on, and the menu followed them to the corner.
    private int _openMenus;
    public bool IsMenuOpen => _openMenus > 0;

    public void MenuOpened()
    {
        _openMenus++;
        OnPropertyChanged(nameof(IsMenuOpen));
        NotifyActivity();
    }

    public void MenuClosed()
    {
        if (_openMenus == 0) return;
        _openMenus--;
        OnPropertyChanged(nameof(IsMenuOpen));
        NotifyActivity();
    }

    public void NotifyActivity()
    {
        _lastActivity = DateTime.UtcNow;
        ControlsVisible = true;
    }

    /// <summary>Called periodically by the view; hides controls after inactivity during playback.</summary>
    public void TickAutoHide(DateTime utcNow)
    {
        TickToast(utcNow); // before a new buffering line is shown, not after
        UpdateClock();
        UpdateBufferingText(utcNow);
        ReconcilePause();
        if (ControlsVisible && _player is { } p && p.State.Position != Position) ShowPosition();
        var keepVisible = IsIdle || IsPaused || IsPointerOverControls || IsResolving || IsBuffering || IsStartingStream || IsMenuOpen;
        if (keepVisible) ControlsVisible = true;
        else if (utcNow - _lastActivity > HideDelay) ControlsVisible = false;
        UpdateCursor(utcNow);
    }

    /// <summary>
    /// The pointer's screen position, polled by the view. mpv's video window swallows mouse
    /// events on some systems, so movement is detected here as well as from mpv.
    /// </summary>
    public void ReportPointer(int x, int y, bool insideWindow)
    {
        var moved = _lastPointer is { } last && last != (x, y);
        _lastPointer = (x, y);
        if (moved && insideWindow) NotifyPointerMoved("the OS pointer position");
    }

    /// <summary>
    /// The play / pause button goes by the engine's events; a missed or stray one (an engine
    /// switch, a disc's still frame) left it showing "play" while the video played. The engine is
    /// asked directly a few times a second.
    /// </summary>
    private void ReconcilePause()
    {
        if (_player is null || IsIdle || _player.QueryPaused() is not { } paused || paused == IsPaused) return;
        IsPaused = paused;
    }

    public static readonly TimeSpan QuipInterval = TimeSpan.FromSeconds(3);

    private void UpdateBufferingText(DateTime utcNow)
    {
        if (!IsBuffering && !IsResolving && !IsStartingStream)
        {
            BufferingText = "";
            _lastQuip = DateTime.MinValue;
            return;
        }
        if (utcNow - _lastQuip < QuipInterval) return;
        _lastQuip = utcNow;
        BufferingText = BufferingQuips.Next(BufferingText);
        // On the video too, where people are looking while it stalls, unless the top bar (which
        // shows it) is up: then it would only say it twice.
        if (IsBuffering && !IsIdle && !BarsShown) Toast(BufferingText, QuipInterval + TimeSpan.FromMilliseconds(300));
    }

    // ---- On-screen messages ----------------------------------------------------------------

    /// <summary>Set by the view: the control bars are on screen.</summary>
    public bool BarsShown { get; set; }

    /// <summary>The share of the video's height the top bar covers; the engines' messages start below it.</summary>
    private double _osdInset;

    public void SetOsdInset(double fraction)
    {
        if (Math.Abs(fraction - _osdInset) < 0.002) return;
        _osdInset = fraction;
        _mpvPlayer?.SetOsdTopInset(fraction);
        _discPlayer?.SetOsdTopInset(fraction);
    }

    // ---- Status line ----------------------------------------------------------------------

    private CancellationTokenSource? _statusCts;

    /// <summary>How long a message stays on screen (the status line, a rip's result): 5 s.</summary>
    public const int MessageMilliseconds = 5000;

    /// <summary>Shown for <see cref="MessageMilliseconds"/>; a sticky one ("Finding peers…") until the next.</summary>
    public void ShowStatus(string message, bool sticky = false)
    {
        StatusMessage = message;
        _statusCts?.Cancel();
        if (sticky) return;
        _statusCts = ClearLater(() => { if (StatusMessage == message) StatusMessage = ""; });
    }

    /// <summary>A sticky status that's still up when what it stood for is over ("Starting the disc player…" after an error) goes.</summary>
    private void EndStatus(string sticky)
    {
        if (StatusMessage == sticky) ShowStatus("");
    }

    /// <summary>Runs <paramref name="clear"/> on the UI thread after <see cref="MessageMilliseconds"/>, unless cancelled first.</summary>
    private CancellationTokenSource ClearLater(Action clear)
    {
        var cts = new CancellationTokenSource();
        _ = Task.Delay(MessageMilliseconds, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _ui.Post(clear);
        }, TaskScheduler.Default);
        return cts;
    }

    /// <summary>
    /// An error nothing else caught (App's last-resort handlers, a rip's unforeseen failure):
    /// written to crash.log and said on screen, rather than lost or closing the app.
    /// </summary>
    public void ReportUnexpected(Exception e)
    {
        var log = CrashLog.Write(_paths.Logs, e);
        Toast($"Something went wrong: {e.Message}", TimeSpan.FromSeconds(6));
        ShowStatus($"Something went wrong: {e.Message}" + (log is null ? "" : CrashLogHint));
    }

    /// <summary>
    /// For a task nothing waits for (started from a click or a constructor): a failure in it is
    /// reported (<see cref="ReportUnexpected"/>) instead of vanishing with the task.
    /// </summary>
    public void Forget(Task task) => task.ContinueWith(
        t => _ui.Post(() => ReportUnexpected(t.Exception!.GetBaseException())),
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    internal const string CrashLogHint =" (details in crash.log: Settings → Backup and logs → Open logs folder)";

    // ---- Shutdown -------------------------------------------------------------------------

    public void SaveSettings()
    {
        try { _store.Save(Settings); }
        catch (IOException e) { ShowStatus($"Couldn't save settings: {e.Message}"); }
        catch (UnauthorizedAccessException) { ShowStatus("The app folder is read-only; settings won't be saved."); }
    }

    public void Dispose()
    {
        RememberWhereLeft(); // the file playing as the app closes
        SaveSettings();
        // Stop yt-dlp rather than leave it running without us; cancelling kills it.
        _downloadCts?.Cancel();
        try { _downloadTask?.Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
        // A rip that didn't finish is cleaned up (its files deleted) before the app goes.
        _ripCts?.Cancel();
        try { _ripTask?.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { }
        // A torrent playing as the app closes goes as one closed in it does (its files moved aside
        // and deleted in the background), rather than deleted here, on the window's thread.
        CloseTorrent();
        _discPlayer?.Dispose();
        var mpv = _mpvPlayer;
        _player = null;
        // mpv and the torrent engine stop off the window's thread, with a limit: an engine still
        // busy, or a disk still deleting a large film, never holds the app open (the next start
        // clears what's left).
        var shutdown = Task.Run(() =>
        {
            mpv?.Dispose();
            if (_engineGate.Wait(TimeSpan.FromSeconds(3))) _torrents.Dispose();
            ClearTorrentCache().Wait(TimeSpan.FromSeconds(3));
        });
        try { shutdown.Wait(ShutdownLimit); }
        catch (AggregateException) { }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }

    /// <summary>How long closing waits for mpv and the torrent engine to stop, at most.</summary>
    internal static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Empties the torrent cache: each entry is renamed aside at once (so a torrent started
    /// straight after starts afresh) and deleted in the background; the task ends when it's gone.
    /// </summary>
    internal Task ClearTorrentCache()
    {
        var cache = TorrentCacheFolder;
        if (!Directory.Exists(cache)) return Task.CompletedTask;
        var aside = new List<FileSystemInfo>();
        foreach (var entry in new DirectoryInfo(cache).EnumerateFileSystemInfos())
        {
            if (!IsExtraWindow && entry is DirectoryInfo { Name: "windows" } windows)
            {
                // Other windows' caches: only those of windows that are gone.
                foreach (var other in windows.EnumerateDirectories())
                    if (!int.TryParse(other.Name, CultureInfo.InvariantCulture, out var pid) || !IsRunning(pid)) aside.Add(other);
                continue;
            }
            if (entry.Name.StartsWith(".deleting-", StringComparison.Ordinal))
            {
                aside.Add(entry);
                continue;
            }
            var target = Path.Combine(cache, $".deleting-{entry.Name}-{Guid.NewGuid():N}");
            try
            {
                if (entry is DirectoryInfo d) d.MoveTo(target);
                else ((FileInfo)entry).MoveTo(target);
                aside.Add(entry is DirectoryInfo ? new DirectoryInfo(target) : new FileInfo(target));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { aside.Add(entry); }
        }
        return aside.Count == 0 ? Task.CompletedTask : Task.Run(() =>
        {
            foreach (var entry in aside)
            {
                try
                {
                    if (entry is DirectoryInfo d) d.Delete(recursive: true);
                    else entry.Delete();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }
}
