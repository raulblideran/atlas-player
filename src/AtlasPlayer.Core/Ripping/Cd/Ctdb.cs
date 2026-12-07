using System.Globalization;
using System.Xml.Linq;

namespace AtlasPlayer.Core.Ripping.Cd;

/// <summary>One rip of a disc the CUETools database knows: the whole disc's CRC, each track's, and how many submitted it.</summary>
public sealed record CtdbEntry(long Id, uint Crc, int Confidence, int Stride, string Toc, IReadOnlyList<uint> TrackCrcs);

/// <summary>A track checked against the CUETools database: how many rips match it, of how many there are.</summary>
public sealed record CtdbTrackResult(int Confidence, int Total)
{
    public bool InDatabase => Total > 0;
    public bool Accurate => Confidence > 0;
    public static readonly CtdbTrackResult NotInDatabase = new(0, 0);
    public static readonly CtdbTrackResult NotChecked = new(0, -1);
    public bool Checked => Total >= 0;
}

/// <param name="Found">The database has the disc (this TOC).</param>
/// <param name="DiscConfidence">Rips whose whole-disc CRC matches this one's.</param>
/// <param name="Offset">The shift, in samples, the whole disc matched at (0 for the same pressing and offset).</param>
public sealed record CtdbResult(bool Found, int Total, int DiscConfidence, int? Offset, IReadOnlyList<CtdbTrackResult> Tracks)
{
    public static CtdbResult NotChecked(int tracks) => new(false, -1, 0, null, Enumerable.Repeat(CtdbTrackResult.NotChecked, tracks).ToList());
    public bool Checked => Total >= 0;
}

/// <summary>
/// The CUETools database (CTDB, db.cuetools.net), verify only: like AccurateRip, other people's
/// rips of the same disc, here as plain CRC32s (zlib's) of the 16-bit stereo audio. The whole
/// disc's leaves out 5880 samples (10 sectors) at the start and 5880 to 11759 at the end (the
/// rest of the disc's length over 10 sectors); each track's covers it, track 1 and the last
/// trimmed as the disc's is. Rips of another pressing (or an uncorrected drive) are the same audio
/// shifted a little: the CRCs are taken at every shift up to 5879 samples either way (2939 for a
/// track, as CUETools does), in one pass, by sliding the window rather than reading again.
/// Worked out from CUETools' sources (Grigory Chudov, GPL; CUETools.CTDB, CUETools.AccurateRip).
/// </summary>
public static class Ctdb
{
    public const int FramesPerSector = 588;
    /// <summary>Samples left out at the disc's start (10 sectors).</summary>
    public const int Prefix = 10 * FramesPerSector;
    /// <summary>How far a whole disc's match is looked for, either way, in samples.</summary>
    public const int DiscRange = Prefix - 1;
    /// <summary>How far a track's match is looked for, either way, in samples.</summary>
    public const int TrackRange = 5 * FramesPerSector - 1;
    public const string Server = "http://db.cuetools.net";

    /// <summary>The TOC as CTDB keys discs: each track's start (LBA), data tracks marked '-', then the lead-out.</summary>
    public static string TocString(CdToc toc) =>
        string.Join(':', toc.Tracks.Select(t => (t.IsAudio ? "" : "-") + t.StartLba.ToString(CultureInfo.InvariantCulture)))
        + ":" + toc.LeadOutLba.ToString(CultureInfo.InvariantCulture);

    public static async Task<IReadOnlyList<CtdbEntry>> LookupAsync(HttpClient http, CdToc toc, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"{Server}/lookup2.php?version=3&ctdb=1&fuzzy=0&metadata=none&toc={TocString(toc)}", ct)
            .ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    /// <summary>The lookup's entries (&lt;ctdb&gt;&lt;entry crc32="…" confidence="…" trackcrcs="…" toc="…"/&gt;…).</summary>
    public static IReadOnlyList<CtdbEntry> Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException e) { throw new InvalidDataException("the CUETools database's answer isn't XML", e); }
        var list = new List<CtdbEntry>();
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "entry"))
        {
            string? A(string name) => e.Attribute(name)?.Value;
            if (A("toc") is not { } toc || !uint.TryParse(A("crc32"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var crc)) continue;
            var tracks = (A("trackcrcs") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(h => uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c) ? c : 0u).ToList();
            list.Add(new CtdbEntry(
                long.TryParse(A("id"), CultureInfo.InvariantCulture, out var id) ? id : 0,
                crc,
                int.TryParse(A("confidence"), CultureInfo.InvariantCulture, out var conf) ? conf : 0,
                int.TryParse(A("stride"), CultureInfo.InvariantCulture, out var stride) ? stride : Prefix,
                toc, tracks));
        }
        return list;
    }

    // ---- The CRCs ------------------------------------------------------------------------------

    /// <summary>
    /// The disc's CRCs at every shift: [o + range] for a shift of o samples. The whole disc's is
    /// null unless every audio track was there; a track's covers only the shift 0 when its
    /// neighbours weren't.
    /// </summary>
    public sealed record Checksums(uint[]? Disc, IReadOnlyDictionary<int, uint[]> Tracks, int DiscRange, IReadOnlyDictionary<int, int> TrackRanges)
    {
        public uint? DiscAt(int shift) => Disc is { } d && Math.Abs(shift) <= DiscRange ? d[shift + DiscRange] : null;
        public uint? TrackAt(int track, int shift) =>
            Tracks.TryGetValue(track, out var t) && Math.Abs(shift) <= TrackRanges[track] ? t[shift + TrackRanges[track]] : null;
    }

    /// <summary>
    /// Reads the tracks' audio (16-bit stereo PCM, little-endian; each audio track's from its start
    /// to the next's, as the TOC has it) once and takes every CRC from it.
    /// </summary>
    /// <param name="audio">Each audio track's PCM by its number; tracks not ripped are left out.</param>
    public static Checksums Compute(CdToc toc, IReadOnlyDictionary<int, Func<Stream>> audio, CancellationToken ct = default)
    {
        var tracks = toc.AudioTracks.ToList();
        var first = tracks[0].StartLba;
        long Frame(int lba) => (long)(lba - first) * FramesPerSector;
        var starts = tracks.Select(t => Frame(t.StartLba)).ToList();
        var end = Frame(toc.EndLba(tracks[^1]));
        var suffix = Prefix + (int)(end % Prefix);
        var whole = tracks.All(t => audio.ContainsKey(t.Number));
        var windows = new List<Window>();

        Window? disc = null;
        if (whole && end - suffix - Prefix > 0) windows.Add(disc = new Window(Prefix, end - suffix, DiscRange));
        var perTrack = new Dictionary<int, Window>();
        for (var i = 0; i < tracks.Count; i++)
        {
            var n = tracks[i].Number;
            if (!audio.ContainsKey(n)) continue;
            var from = i == 0 ? Prefix : starts[i];
            var to = i == tracks.Count - 1 ? end - suffix : starts[i + 1];
            if (to <= from) continue;
            // A shift reaches into the neighbours: only when they were ripped too.
            var range = (i == 0 || audio.ContainsKey(tracks[i - 1].Number)) && (i == tracks.Count - 1 || audio.ContainsKey(tracks[i + 1].Number))
                ? TrackRange : 0;
            windows.Add(perTrack[n] = new Window(from, to, range));
        }

        var buffer = new byte[1 << 20];
        foreach (var (track, i) in tracks.Select((t, i) => (t, i)))
        {
            if (!audio.TryGetValue(track.Number, out var open)) continue;
            var position = starts[i] * 4;
            var length = (toc.EndLba(track) - track.StartLba) * (long)FramesPerSector * 4;
            using var stream = open();
            long done = 0;
            while (done < length)
            {
                ct.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length - done));
                if (read <= 0) break;
                foreach (var w in windows) w.Feed(buffer.AsSpan(0, read), position + done);
                done += read;
            }
            if (done < length) // a file shorter than its track: silence, as a short read would be
            {
                Array.Clear(buffer);
                while (done < length)
                {
                    var n = (int)Math.Min(buffer.Length, length - done);
                    foreach (var w in windows) w.Feed(buffer.AsSpan(0, n), position + done);
                    done += n;
                }
            }
        }
        return new Checksums(disc?.Finish(), perTrack.ToDictionary(p => p.Key, p => p.Value.Finish()), DiscRange,
            perTrack.ToDictionary(p => p.Key, p => p.Value.Range));
    }

    /// <summary>
    /// A stretch of the disc whose CRC is wanted at every shift within ±<see cref="Range"/>
    /// samples: its CRC at the first shift, and the bytes that come in and go out as it slides.
    /// </summary>
    private sealed class Window
    {
        public int Range { get; }
        private readonly long _start, _length; // bytes, at the first shift
        private readonly byte[] _out, _in;
        private uint _raw;

        public Window(long fromFrame, long toFrame, int range)
        {
            Range = range;
            _start = (fromFrame - range) * 4;
            _length = (toFrame - fromFrame) * 4;
            _out = new byte[2 * range * 4];
            _in = new byte[2 * range * 4];
        }

        public void Feed(ReadOnlySpan<byte> data, long at)
        {
            Copy(data, at, _start, _out);
            Copy(data, at, _start + _length, _in);
            var from = Math.Max(at, _start);
            var to = Math.Min(at + data.Length, _start + _length);
            if (from < to) _raw = Crc32.Update(_raw, data[(int)(from - at)..(int)(to - at)]);
        }

        private static void Copy(ReadOnlySpan<byte> data, long at, long target, byte[] into)
        {
            var from = Math.Max(at, target);
            var to = Math.Min(at + data.Length, target + into.Length);
            if (from < to) data[(int)(from - at)..(int)(to - at)].CopyTo(into.AsSpan((int)(from - target)));
        }

        public uint[] Finish()
        {
            var result = new uint[2 * Range + 1];
            var conditioning = Crc32.ZeroShift(0xFFFFFFFF, _length) ^ 0xFFFFFFFF;
            var outgoing = Crc32.OutgoingTable(_length);
            var raw = _raw;
            result[0] = raw ^ conditioning;
            for (var i = 0; i < _out.Length; i++)
            {
                raw ^= outgoing[_out[i]];
                raw = Crc32.Update(raw, _in[i]);
                if ((i & 3) == 3) result[(i >> 2) + 1] = raw ^ conditioning;
            }
            return result;
        }
    }

    // ---- Matching --------------------------------------------------------------------------------

    /// <summary>
    /// The rip against the database's entries for its TOC: a whole-disc match counts for every
    /// track (at the shift it was found at); otherwise each track is matched on its own.
    /// </summary>
    public static CtdbResult Verify(IReadOnlyList<CtdbEntry> entries, Checksums sums, CdToc toc)
    {
        var tocString = TocString(toc);
        var tracks = toc.AudioTracks.Select(t => t.Number).ToList();
        var ours = entries.Where(e => e.Toc == tocString && e.Stride == Prefix).ToList();
        var total = ours.Sum(e => e.Confidence);
        if (ours.Count == 0) return new CtdbResult(false, 0, 0, null, tracks.Select(_ => CtdbTrackResult.NotInDatabase).ToList());
        var confidence = new int[tracks.Count];
        int discConfidence = 0;
        int? offset = null;
        foreach (var e in ours)
        {
            int? matched = sums.Disc is null ? null : Shifts(DiscRange).Cast<int?>().FirstOrDefault(o => sums.DiscAt(o!.Value) == e.Crc);
            if (matched is { } o)
            {
                discConfidence += e.Confidence;
                offset ??= o;
                for (var i = 0; i < tracks.Count; i++) confidence[i] += e.Confidence;
                continue;
            }
            if (e.TrackCrcs.Count != tracks.Count) continue;
            for (var i = 0; i < tracks.Count; i++)
                if (Shifts(TrackRange).Any(s => sums.TrackAt(tracks[i], s) == e.TrackCrcs[i])) confidence[i] += e.Confidence;
        }
        return new CtdbResult(true, total, discConfidence, offset,
            tracks.Select((n, i) => sums.Tracks.ContainsKey(n) ? new CtdbTrackResult(confidence[i], total) : CtdbTrackResult.NotChecked).ToList());
    }

    /// <summary>0 first, then ±1, ±2… out to the range.</summary>
    private static IEnumerable<int> Shifts(int range)
    {
        yield return 0;
        for (var o = 1; o <= range; o++)
        {
            yield return o;
            yield return -o;
        }
    }
}

/// <summary>zlib's CRC32 (reflected 0xEDB88320), with what sliding a window needs.</summary>
internal static class Crc32
{
    private static readonly uint[] Table = Make();

    private static uint[] Make()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    /// <summary>The register after these bytes, no conditioning (start from 0, or a register).</summary>
    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = (crc >> 8) ^ Table[(byte)(crc ^ b)];
        return crc;
    }

    public static uint Update(uint crc, byte b) => (crc >> 8) ^ Table[(byte)(crc ^ b)];

    /// <summary>The standard CRC32 of the bytes.</summary>
    public static uint Of(ReadOnlySpan<byte> data) => Update(0xFFFFFFFF, data) ^ 0xFFFFFFFF;

    /// <summary>The register after <paramref name="zeros"/> zero bytes more (a matrix power: no reading).</summary>
    public static uint ZeroShift(uint crc, long zeros) => Apply(Power(zeros), crc);

    /// <summary>For each byte, what it adds to a register while it's <paramref name="length"/> bytes from the end.</summary>
    public static uint[] OutgoingTable(long length)
    {
        var shift = Power(length - 1);
        var t = new uint[256];
        for (var b = 0; b < 256; b++) t[b] = Apply(shift, Table[b]);
        return t;
    }

    // 32×32 matrices over GF(2), a column per bit of the register.
    private static uint Apply(uint[] m, uint v)
    {
        uint r = 0;
        for (var i = 0; v != 0; i++, v >>= 1)
            if ((v & 1) != 0) r ^= m[i];
        return r;
    }

    private static uint[] Compose(uint[] a, uint[] b)
    {
        var r = new uint[32];
        for (var i = 0; i < 32; i++) r[i] = Apply(a, b[i]);
        return r;
    }

    private static uint[] Power(long zeros)
    {
        var result = new uint[32];
        for (var i = 0; i < 32; i++) result[i] = 1u << i;
        var one = new uint[32];
        for (var i = 0; i < 32; i++) one[i] = Update(1u << i, (byte)0);
        for (var n = zeros; n > 0; n >>= 1)
        {
            if ((n & 1) != 0) result = Compose(one, result);
            one = Compose(one, one);
        }
        return result;
    }
}
