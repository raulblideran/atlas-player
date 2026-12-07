using System.Text.Json.Serialization;

namespace AtlasPlayer.Core.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<HdrMode>))]
public enum HdrMode
{
    /// <summary>Passthrough when the display is in HDR mode, otherwise tonemap.</summary>
    Auto,
    /// <summary>Tonemap HDR to SDR on the fly (like PotPlayer / madVR).</summary>
    TonemapToSdr,
    /// <summary>Send HDR untouched to an HDR-capable display.</summary>
    Passthrough,
}

/// <summary>What opening a file (from the file manager) does while Atlas Player plays something.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OpenMode>))]
public enum OpenMode
{
    /// <summary>It plays instead of what's playing; several opened together play one after the other.</summary>
    Replace,
    /// <summary>It plays in a window of its own, even the file already playing.</summary>
    NewWindow,
    /// <summary>From the folder of what's playing, it joins the queue; from anywhere else, it plays instead.</summary>
    QueueSameFolder,
}

/// <summary>The rendering pipeline actually in use.</summary>
public enum RenderProfile
{
    /// <summary>mpv's best scalers (EWA) and full HDR analysis.</summary>
    High,
    /// <summary>Separable scalers and no contrast recovery: most of the quality at a fraction of the cost.</summary>
    Balanced,
    /// <summary>Bilinear and static HDR tonemapping: about what VLC's renderer costs.</summary>
    Fast,
}

[JsonConverter(typeof(JsonStringEnumConverter<RenderQuality>))]
public enum RenderQuality
{
    /// <summary>High below 4K, Balanced for 4K, and Fast if frames still drop.</summary>
    Auto,
    High,
    Balanced,
    Fast,
}

public sealed class PlayerSettings
{
    /// <summary>Bumped when a default changes for existing users too (see <see cref="Normalize"/>).</summary>
    public const int CurrentVersion = 9;

    /// <summary>The settings.json format; 0 for files written before versioning.</summary>
    public int SettingsVersion { get; set; }

    public static readonly string[] ToneMappingCurves =
        ["mobius", "spline", "bt.2446a", "bt.2390", "st2094-40", "hable", "reinhard", "clip", "auto"];

    // Video. Hardware decoding and deinterlacing aren't settings: they're decided for each video
    // (PlayerService), and their switches in the video menu last for that video only.
    /// <summary>
    /// Times frames to the display's refresh (mpv's display-resample) instead of the audio clock.
    /// Off by default: with a refresh rate mpv gets wrong (high-refresh monitors, laptops with two
    /// GPUs) it made playback stutter, and the audio clock never does.
    /// </summary>
    public bool SyncToDisplay { get; set; }
    /// <summary>
    /// The display refresh rate <see cref="SyncToDisplay"/> times frames for, in Hz; 0 (default)
    /// trusts what the monitor reports.
    /// </summary>
    public double DisplayFps { get; set; }
    /// <summary>
    /// Windows laptops with two GPUs: render and decode on the high-performance one, as games do,
    /// rather than the power-saving one Windows hands out by default. Takes effect at the next start.
    /// </summary>
    public bool PreferHighPerformanceGpu { get; set; } = true;
    /// <summary>Highest resolution streamed from YouTube and other sites (e.g. 1080); 0 for the best.</summary>
    public int StreamMaxHeight { get; set; }
    public RenderQuality RenderQuality { get; set; } = RenderQuality.Balanced;
    public HdrMode HdrMode { get; set; } = HdrMode.Auto;
    /// <summary>The HDR → SDR curve; mobius keeps in-range colours exact and rolls off only the highlights.</summary>
    public string ToneMapping { get; set; } = "mobius";
    /// <summary>Measure each frame's brightness so tonemapping adapts scene by scene.</summary>
    public bool HdrDynamicPeak { get; set; } = true;
    /// <summary>Restores fine detail lost in highlights during tonemapping (gpu-next).</summary>
    public double HdrContrastRecovery { get; set; } = 0.3;
    public string GamutMapping { get; set; } = "perceptual";

    // Audio — never normalised unless asked; downmix is strictly opt-in.
    /// <summary>Applies to surround sources only (5.1, 7.1…).</summary>
    public bool DownmixToStereo { get; set; }
    /// <summary>Evens out loud and quiet passages (dynamic normalization). Off by default.</summary>
    public bool NormalizeAudio { get; set; }
    /// <summary>
    /// The level normalization brings the audio's peaks to when it's switched on, in dB below
    /// full scale (<see cref="MinNormalizeDb"/> to 0); it starts at -3 dB.
    /// </summary>
    public double NormalizeTargetDb { get; set; } = DefaultNormalizeDb;
    public const double DefaultNormalizeDb = -3;
    public const double MinNormalizeDb = -12;
    /// <summary>Send Dolby/DTS bitstreams untouched to an AV receiver (WASAPI exclusive on Windows).</summary>
    public bool AudioPassthrough { get; set; }
    /// <summary>
    /// Windows: the audio device is the player's alone (WASAPI exclusive), so it runs at each
    /// file's own rate (192 kHz for DSD) instead of the system mixer's. Other apps go quiet.
    /// </summary>
    public bool ExclusiveAudio { get; set; }
    /// <summary>Slider position, 0-150. Logarithmic: see <see cref="Playback.VolumeCurve"/>.</summary>
    public double Volume { get; set; } = 100;
    public bool Muted { get; set; }
    public string PreferredAudioLanguages { get; set; } = "";

    // Subtitles
    public bool AutoLoadExternalSubtitles { get; set; } = true;
    public string PreferredSubtitleLanguages { get; set; } = "";
    public double SubtitleScale { get; set; } = 1.0;
    /// <summary>The text subtitles' font family; empty for the default (sans-serif).</summary>
    public string SubtitleFont { get; set; } = "";
    public bool SubtitleBold { get; set; }
    /// <summary>Colours as #RRGGBB.</summary>
    public string SubtitleColor { get; set; } = DefaultSubtitleColor;
    public string SubtitleBorderColor { get; set; } = DefaultSubtitleBorderColor;
    /// <summary>The outline's thickness (mpv's sub-border-size, at 720p); 0 for none.</summary>
    public double SubtitleBorderSize { get; set; } = DefaultSubtitleBorderSize;
    /// <summary>The drop shadow's offset (mpv's sub-shadow-offset); 0 for none.</summary>
    public double SubtitleShadow { get; set; }
    /// <summary>A box behind the text, as TV subtitles have, instead of the outline.</summary>
    public bool SubtitleBackground { get; set; }
    /// <summary>The box's opacity, 0 to 1 (black).</summary>
    public double SubtitleBackgroundOpacity { get; set; } = 0.6;
    /// <summary>Where the subtitles sit: 100 at the bottom (mpv's sub-pos), less is higher up.</summary>
    public int SubtitlePosition { get; set; } = 100;
    /// <summary>Styled subtitles (ASS/SSA, anime's) take these settings too, instead of their own look.</summary>
    public bool SubtitleStyleAss { get; set; }

    public const string DefaultSubtitleColor = "#FFFFFF";
    public const string DefaultSubtitleBorderColor = "#000000";
    public const double DefaultSubtitleBorderSize = 2.5;

    /// <summary>Puts every subtitle style setting back as it was out of the box.</summary>
    public void ResetSubtitleStyle()
    {
        SubtitleScale = 1.0;
        SubtitleFont = "";
        SubtitleBold = false;
        SubtitleColor = DefaultSubtitleColor;
        SubtitleBorderColor = DefaultSubtitleBorderColor;
        SubtitleBorderSize = DefaultSubtitleBorderSize;
        SubtitleShadow = 0;
        SubtitleBackground = false;
        SubtitleBackgroundOpacity = 0.6;
        SubtitlePosition = 100;
        SubtitleStyleAss = false;
    }

    // The controls bar (BarItems): each group's pieces in order; a piece in none of them is off the bar.
    public List<string> BarLeft { get; set; } = [.. BarItems.Simple.Left];
    public List<string> BarCentre { get; set; } = [.. BarItems.Simple.Centre];
    public List<string> BarRight { get; set; } = [.. BarItems.Simple.Right];

    /// <summary>
    /// Settings version 6 and before: the bar's buttons hidden from a fixed order. Read only to
    /// move it into <see cref="BarLeft"/>, <see cref="BarCentre"/> and <see cref="BarRight"/>; never written.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? HiddenControls { get; set; }

    /// <summary>
    /// The bar as it was before the MPC-HC theme gave it MPC-HC's layout, to put back when another
    /// theme is picked while the bar is still that layout. Null when there's nothing to put back.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavedBar? BarBeforeClassic { get; set; }

    /// <summary>2.0.0's Simple bar (show-or-hide ids), and the one before it, which left the frame steps off too.</summary>
    private static readonly string[] SimpleBarHidden = ["stop", "chapters", "screenshot", "download", "openlink", "open"];
    private static readonly string[] SimpleBarHidden200 = ["frames", "stop", "chapters", "screenshot", "download", "openlink", "open"];

    /// <summary>Moves a version 6 (or older) show-or-hide list to the bar's groups: the Everything bar without what was hidden.</summary>
    private void MigrateHiddenControls(List<string> hidden)
    {
        // 2.0.0 made the Simple bar the default; whoever had every button showing (the old default) moved too.
        if (SettingsVersion < 5 && hidden.Count == 0) hidden = [.. SimpleBarHidden];
        // The Simple bar then got the frame steps back: whoever had 2.0.0's Simple bar got them too.
        if (SettingsVersion < 6 && hidden.Count == SimpleBarHidden200.Length && SimpleBarHidden200.All(hidden.Contains))
            hidden = [.. SimpleBarHidden];
        var layout = BarItems.Everything.Without(hidden.SelectMany(BarItems.Expand));
        // The gap between the volume and the badges goes with them.
        static List<string> Trim(IEnumerable<string> ids) =>
            [.. ids.SkipWhile(i => i == BarItems.Spacer).Reverse().SkipWhile(i => i == BarItems.Spacer).Reverse()];
        BarLeft = Trim(layout.Left);
        BarCentre = Trim(layout.Centre);
        BarRight = Trim(layout.Right);
    }

    /// <summary>
    /// The bar's groups made sound: pieces it knows, each once (spacers and separators aside), and
    /// Play, More and Settings always on it.
    /// </summary>
    private void NormalizeBar()
    {
        if (BarLeft is null && BarCentre is null && BarRight is null)
            (BarLeft, BarCentre, BarRight) = ([.. BarItems.Simple.Left], [.. BarItems.Simple.Centre], [.. BarItems.Simple.Right]);
        var seen = new HashSet<string>();
        List<string> Clean(List<string>? ids) =>
            [.. (ids ?? []).Where(id => BarItems.Find(id) is { } item && (item.Repeatable || seen.Add(id)))];
        BarLeft = Clean(BarLeft);
        BarCentre = Clean(BarCentre);
        BarRight = Clean(BarRight);
        if (!seen.Contains(BarItems.Play)) BarCentre.Insert(BarCentre.Count / 2, BarItems.Play);
        if (!seen.Contains(BarItems.More)) BarRight.Add(BarItems.More);
        if (!seen.Contains(BarItems.Settings)) BarRight.Add(BarItems.Settings);
        if (BarBeforeClassic is { } saved)
        {
            // Only pieces it knows; putting it back makes it whole (NormalizeBar again).
            static List<string> Known(List<string>? ids) => [.. (ids ?? []).Where(id => BarItems.Find(id) is not null)];
            (saved.Left, saved.Centre, saved.Right) = (Known(saved.Left), Known(saved.Centre), Known(saved.Right));
        }
    }

    // Appearance
    /// <summary>The look of the app (ThemeRegistry in the app); an id it doesn't know falls back to the default.</summary>
    public string Theme { get; set; } = DefaultTheme;
    public const string DefaultTheme = "atlas";
    /// <summary>The interface's font family (an installed font's name); empty for the default, Inter.</summary>
    public string UiFont { get; set; } = "";

    // Playback
    public int SeekSeconds { get; set; } = 5;
    public int LongSeekSeconds { get; set; } = 60;
    /// <summary>Reopening a local file offers to carry on where it was left (a toast with a Resume button).</summary>
    public bool ResumePlayback { get; set; } = true;
    /// <summary>What a file opened while something plays does (<see cref="Settings.OpenMode"/>).</summary>
    public OpenMode OpenMode { get; set; } = OpenMode.Replace;

    // Torrents
    public int TorrentMetadataTimeoutSeconds { get; set; } = 90;
    public int TorrentListenPort { get; set; }
    public bool TorrentUpnp { get; set; } = true;

    /// <summary>What belongs to this machine rather than to the person: kept when settings come from another install.</summary>
    public static readonly IReadOnlySet<string> MachineSettings = new HashSet<string>
    {
        nameof(PreferHighPerformanceGpu), nameof(ExclusiveAudio), nameof(DisplayFps), nameof(TorrentListenPort),
    };

    /// <summary>
    /// Takes every setting from <paramref name="other"/> (another install's), except this
    /// machine's own (<see cref="MachineSettings"/>). Copied into this object rather than
    /// replacing it: both engines hold it.
    /// </summary>
    public void CopyFrom(PlayerSettings other)
    {
        foreach (var p in typeof(PlayerSettings).GetProperties())
        {
            if (!p.CanWrite || !p.CanRead || MachineSettings.Contains(p.Name)) continue;
            var value = p.GetValue(other);
            if (value is List<string> list) value = list.ToList();
            if (value is SavedBar bar) value = new SavedBar { Left = [.. bar.Left], Centre = [.. bar.Centre], Right = [.. bar.Right] };
            p.SetValue(this, value);
        }
        Normalize();
    }

    /// <summary>"#RRGGBB" in capitals for a colour written as #rgb, #rrggbb or rrggbb; else the default.</summary>
    public static string NormalColor(string? value, string fallback)
    {
        var v = (value ?? "").Trim().TrimStart('#');
        if (v.Length == 3) v = string.Concat(v.Select(c => $"{c}{c}"));
        return v.Length == 6 && v.All(Uri.IsHexDigit) ? "#" + v.ToUpperInvariant() : fallback;
    }

    /// <summary>What <see cref="HdrMode"/> amounts to on a display that is (or isn't) in HDR mode.</summary>
    public HdrMode EffectiveHdrMode(bool displayIsHdr) => HdrMode switch
    {
        HdrMode.Auto => displayIsHdr ? HdrMode.Passthrough : HdrMode.TonemapToSdr,
        var m => m,
    };

    /// <summary>Clamps values that may have been hand-edited into nonsense.</summary>
    public void Normalize()
    {
        // 1.5.0 made Balanced the default; whoever was on the old default (Auto) moves too.
        if (SettingsVersion < 2 && RenderQuality == RenderQuality.Auto) RenderQuality = RenderQuality.Balanced;
        // 1.7.0 made mobius the default curve; whoever was on the old default (spline) moves too.
        if (SettingsVersion < 3 && ToneMapping == "spline") ToneMapping = "mobius";
        // 1.8.0 made display sync opt-in, timed for the monitor's own rate; the old default (60) moves too.
        if (SettingsVersion < 4 && DisplayFps == 60) DisplayFps = 0;
        // 2.0.0-beta.5 made the bar's pieces movable: the old show-or-hide list becomes the bar's groups.
        if (SettingsVersion < 7 && HiddenControls is { } hidden) MigrateHiddenControls(hidden);
        // 2.0.0-beta.14: resume works now; it was an unused switch, off, until then.
        if (SettingsVersion < 8) ResumePlayback = true;
        // 2.0.0-beta.16 added the queue's button: a bar that is still one of the presets gets it where the preset has it.
        if (SettingsVersion < 9 && BarLeft is not null && BarCentre is not null && BarRight is not null
            && BarItems.BeforeQueue.FirstOrDefault(p => p.Before.SameAs(BarLeft, BarCentre, BarRight)) is { Now: { } now })
            (BarLeft, BarCentre, BarRight) = ([.. now.Left], [.. now.Centre], [.. now.Right]);
        HiddenControls = null;
        SettingsVersion = CurrentVersion;
        if (!ToneMappingCurves.Contains(ToneMapping)) ToneMapping = "mobius";
        HdrContrastRecovery = Math.Clamp(HdrContrastRecovery, 0, 2);
        if (!Enum.IsDefined(OpenMode)) OpenMode = OpenMode.Replace;
        Volume = Math.Clamp(Volume, 0, 150);
        NormalizeTargetDb = double.IsFinite(NormalizeTargetDb) ? Math.Clamp(Math.Round(NormalizeTargetDb, 1), MinNormalizeDb, 0) : DefaultNormalizeDb;
        if (AudioPassthrough) DownmixToStereo = false;
        SubtitleScale = Math.Clamp(SubtitleScale, 0.25, 4);
        SeekSeconds = Math.Clamp(SeekSeconds, 1, 600);
        DisplayFps = DisplayFps is 0 ? 0 : Math.Clamp(DisplayFps, 23, 500);
        StreamMaxHeight = Math.Clamp(StreamMaxHeight, 0, 4320);
        LongSeekSeconds = Math.Clamp(LongSeekSeconds, 1, 3600);
        TorrentMetadataTimeoutSeconds = Math.Clamp(TorrentMetadataTimeoutSeconds, 10, 600);
        TorrentListenPort = Math.Clamp(TorrentListenPort, 0, 65535);
        PreferredAudioLanguages ??= "";
        PreferredSubtitleLanguages ??= "";
        SubtitleFont = SubtitleFont?.Trim() ?? "";
        SubtitleColor = NormalColor(SubtitleColor, DefaultSubtitleColor);
        SubtitleBorderColor = NormalColor(SubtitleBorderColor, DefaultSubtitleBorderColor);
        SubtitleBorderSize = Math.Clamp(SubtitleBorderSize, 0, 10);
        SubtitleShadow = Math.Clamp(SubtitleShadow, 0, 10);
        SubtitleBackgroundOpacity = Math.Clamp(SubtitleBackgroundOpacity, 0, 1);
        SubtitlePosition = Math.Clamp(SubtitlePosition, 0, 150);
        NormalizeBar();
        GamutMapping = string.IsNullOrWhiteSpace(GamutMapping) ? "perceptual" : GamutMapping;
        Theme = string.IsNullOrWhiteSpace(Theme) ? DefaultTheme : Theme.Trim().ToLowerInvariant();
        UiFont = UiFont?.Trim() ?? "";
    }
}

/// <summary>A controls bar arrangement kept aside (<see cref="PlayerSettings.BarBeforeClassic"/>).</summary>
public sealed class SavedBar
{
    public List<string> Left { get; set; } = [];
    public List<string> Centre { get; set; } = [];
    public List<string> Right { get; set; } = [];
}
