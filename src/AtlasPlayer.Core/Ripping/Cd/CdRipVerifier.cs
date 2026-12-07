using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using AtlasPlayer.Core.Playback;

namespace AtlasPlayer.Core.Ripping.Cd;

/// <summary>Where a rip's TOC came from, for checking it: its log, its cue sheet, or the files' lengths.</summary>
public enum TocSource { Log, CueSheet, FileLengths }

public sealed record VerifiedTrack(int Number, string File, AccurateRipResult AccurateRip, CtdbTrackResult Ctdb);

/// <param name="AccurateRipAsked">AccurateRip answered (whether or not it knows the disc).</param>
public sealed record CdVerifyResult(string Folder, CdToc Toc, TocSource TocSource, IReadOnlyList<VerifiedTrack> Tracks, bool AccurateRipAsked,
    bool InAccurateRip, CtdbResult Ctdb);

/// <summary>
/// Checks a CD rip already on disk (a file per track: FLAC, WAV, or anything FFmpeg reads) against
/// AccurateRip and the CUETools database, as a rip is checked: the disc's TOC from the rip's log
/// (EAC's "TOC of the extracted CD", which Atlas Player writes too), else from its cue sheet and
/// the files' lengths, else from the lengths alone (right for most discs: no data track).
/// </summary>
public static class CdRipVerifier
{
    public static async Task<CdVerifyResult> VerifyAsync(string folder, HttpClient? http, string? flac, string? ffmpeg,
        IProgress<RipProgress>? progress = null, CancellationToken ct = default)
    {
        var files = FolderMedia.Playlist(folder).Where(FolderMedia.IsAudio)
            .Where(f => string.Equals(Path.GetDirectoryName(f), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.Ordinal))
            .ToList();
        if (files.Count == 0) throw new InvalidDataException("there are no audio files in this folder");
        progress?.Report(new RipProgress("Reading the rip's TOC", 0, 0, 0));
        var (toc, source) = await Task.Run(() => FindToc(folder, files, flac, ffmpeg), ct).ConfigureAwait(false);
        var audio = toc.AudioTracks.ToList();
        if (audio.Count != files.Count)
            throw new InvalidDataException($"the rip's TOC has {audio.Count} audio tracks but the folder {files.Count} audio files");

        IReadOnlyList<AccurateRipPressing> pressings = [];
        IReadOnlyList<CtdbEntry>? entries = null;
        var arAsked = false;
        if (http is not null)
        {
            progress?.Report(new RipProgress("Asking AccurateRip and the CUETools database", 0, 0, 0));
            try
            {
                pressings = await AccurateRip.FetchAsync(http, toc, ct).ConfigureAwait(false);
                arAsked = true;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested) { }
            try { entries = await Ctdb.LookupAsync(http, toc, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or InvalidDataException
                                          && !ct.IsCancellationRequested) { }
        }

        // One read of each file for both: AccurateRip's sums and the CUETools database's CRCs.
        var sums = audio.Select((t, i) => new TrackChecksums((long)toc.Sectors(t) * CdToc.SamplesPerSector, i == 0, i == audio.Count - 1)).ToList();
        var done = 0;
        var streams = audio.Select((t, i) => (t.Number, Open: (Func<Stream>)(() =>
        {
            progress?.Report(new RipProgress($"Reading {Path.GetFileName(files[i])}", 0, 0, done++ / (double)audio.Count));
            return new SummingStream(RipAudio.OpenPcm(files[i], flac, ffmpeg), sums[i]);
        }))).ToDictionary(x => x.Number, x => x.Open);
        var crcs = await Task.Run(() => Ctdb.Compute(toc, streams, ct), ct).ConfigureAwait(false);
        var ctdb = entries is null ? CtdbResult.NotChecked(audio.Count) : Ctdb.Verify(entries, crcs, toc);

        var tracks = audio.Select((t, i) => new VerifiedTrack(t.Number, files[i],
            arAsked ? AccurateRip.Verify(pressings, i, sums[i].AccurateRipV1, sums[i].AccurateRipV2) : AccurateRipResult.NotInDatabase,
            ctdb.Tracks[i])).ToList();
        return new CdVerifyResult(folder, toc, source, tracks, arAsked, pressings.Count > 0, ctdb);
    }

    /// <summary>The TOC: from the log, else the cue sheet and the files' lengths, else the lengths alone.</summary>
    internal static (CdToc Toc, TocSource Source) FindToc(string folder, IReadOnlyList<string> files, string? flac, string? ffmpeg)
    {
        foreach (var log in Directory.EnumerateFiles(folder, "*.log").Order(StringComparer.Ordinal))
            if (TocFromLog(CueSheet.Decode(File.ReadAllBytes(log)), files.Count) is { } fromLog) return (fromLog, TocSource.Log);
        var lengths = files.Select(f => Sectors(f, flac, ffmpeg)).ToList();
        foreach (var cue in Directory.EnumerateFiles(folder, "*.cue").Order(StringComparer.Ordinal))
            if (TocFromCue(CueSheet.Read(cue), files, lengths) is { } fromCue) return (fromCue, TocSource.CueSheet);
        var tracks = new List<CdTrack>();
        var at = 0;
        for (var i = 0; i < lengths.Count; i++)
        {
            tracks.Add(new CdTrack(i + 1, at, true));
            at += lengths[i];
        }
        return (new CdToc(tracks, at), TocSource.FileLengths);
    }

    private static readonly Regex TocLine = new(@"^\s*(\d+)\s*\|\s*[\d:.]+\s*\|\s*[\d:.]+\s*\|\s*(\d+)\s*\|\s*(\d+)", RegexOptions.Compiled);

    /// <summary>
    /// "TOC of the extracted CD" (EAC's layout, and Atlas Player's): each track's start and end
    /// sector. Tracks past the audio files are data (an Enhanced CD's last).
    /// </summary>
    internal static CdToc? TocFromLog(string text, int audioFiles)
    {
        var at = text.IndexOf("TOC of the extracted CD", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var rows = new List<(int Number, int Start, int End, bool Data)>();
        foreach (var raw in text[at..].Split('\n').Skip(1))
        {
            var line = raw.TrimEnd('\r');
            if (TocLine.Match(line) is { Success: true } m)
                rows.Add((int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), line.Contains("(data)", StringComparison.OrdinalIgnoreCase)));
            else if (rows.Count > 0 && !line.TrimStart().StartsWith('-')) break;
        }
        if (rows.Count < audioFiles || rows.Count == 0) return null;
        var tracks = rows.Select((r, i) => new CdTrack(r.Number, r.Start, !r.Data && i < audioFiles)).ToList();
        return new CdToc(tracks, rows[^1].End + 1);
    }

    /// <summary>A sheet with a FILE per track: each track starts where its INDEX 01 is, after the files before it.</summary>
    internal static CdToc? TocFromCue(CueSheet.Sheet sheet, IReadOnlyList<string> files, IReadOnlyList<int> lengths)
    {
        if (sheet.Tracks.Count != files.Count) return null;
        var names = files.Select(Path.GetFileName).ToList();
        var tracks = new List<CdTrack>();
        var fileStart = 0;
        for (var i = 0; i < sheet.Tracks.Count; i++)
        {
            if (!string.Equals(Path.GetFileName(sheet.Tracks[i].File), names[i], StringComparison.OrdinalIgnoreCase)) return null;
            tracks.Add(new CdTrack(i + 1, fileStart + (int)Math.Round(sheet.Tracks[i].Start * CdToc.SectorsPerSecond), true));
            fileStart += lengths[i];
        }
        return new CdToc(tracks, fileStart);
    }

    /// <summary>A file's length in sectors: a WAV's data, a FLAC's STREAMINFO, else decoded and counted.</summary>
    internal static int Sectors(string path, string? flac, string? ffmpeg)
    {
        long samples = -1;
        if (Path.GetExtension(path).Equals(".flac", StringComparison.OrdinalIgnoreCase)) samples = FlacSamples(path) ?? -1;
        if (samples < 0)
        {
            using var pcm = RipAudio.OpenPcm(path, flac, ffmpeg);
            var buffer = new byte[1 << 20];
            long bytes = 0;
            for (int n; (n = pcm.Read(buffer, 0, buffer.Length)) > 0;) bytes += n;
            samples = bytes / 4;
        }
        return (int)((samples + CdToc.SamplesPerSector - 1) / CdToc.SamplesPerSector);
    }

    /// <summary>A FLAC's total samples (STREAMINFO); null if it doesn't say.</summary>
    internal static long? FlacSamples(string path)
    {
        using var s = File.OpenRead(path);
        Span<byte> head = stackalloc byte[4 + 4 + 34];
        if (s.Read(head) != head.Length || !head[..4].SequenceEqual("fLaC"u8) || (head[4] & 0x7F) != 0) return null;
        var info = head[8..];
        // 20 bits sample rate, 3 channels-1, 5 bits-1, 36 bits total samples, from byte 10 of STREAMINFO.
        var total = ((long)(info[13] & 0x0F) << 32) | BinaryPrimitives.ReadUInt32BigEndian(info[14..18]);
        return total > 0 ? total : null;
    }

    /// <summary>The audio as it's read, summed for AccurateRip on the way (whole samples at a time).</summary>
    private sealed class SummingStream(Stream inner, TrackChecksums sums) : Stream
    {
        private readonly byte[] _carry = new byte[4];
        private int _carried;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            var span = buffer.AsSpan(offset, n);
            if (_carried > 0)
            {
                var take = Math.Min(4 - _carried, span.Length);
                span[..take].CopyTo(_carry.AsSpan(_carried));
                _carried += take;
                span = span[take..];
                if (_carried == 4) { sums.Add(_carry); _carried = 0; }
            }
            var whole = span.Length & ~3;
            if (whole > 0) sums.Add(span[..whole]);
            span[whole..].CopyTo(_carry);
            _carried += span.Length - whole;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
