using AtlasPlayer.Core.Ripping.Cd;

namespace AtlasPlayer.Core.Tests;

/// <summary>The CUETools database's CRCs (2.0.0-beta.16): taken in one pass, at every shift.</summary>
public class CtdbTests
{
    private static uint Naive(byte[] disc, long fromFrame, long toFrame, int shift)
    {
        var from = (fromFrame + shift) * 4;
        var to = (toFrame + shift) * 4;
        return Crc32.Of(disc.AsSpan((int)from, (int)(to - from)));
    }

    [Fact]
    public void The_crcs_slide_to_what_reading_again_would_give()
    {
        var toc = TestDisc.Toc(30, 25, 33); // sectors; 10 at each end are left out
        var disc = TestDisc.Audio(88);
        var tracks = toc.AudioTracks.ToDictionary(t => t.Number, t => (Func<Stream>)(() =>
            new MemoryStream(disc, t.StartLba * CdToc.SectorBytes, toc.Sectors(t) * CdToc.SectorBytes)));
        var sums = Ctdb.Compute(toc, tracks);
        long end = 88 * 588, suffix = Ctdb.Prefix + end % Ctdb.Prefix;
        foreach (var shift in new[] { -Ctdb.DiscRange, -1234, -1, 0, 1, 777, Ctdb.DiscRange })
            Assert.Equal(Naive(disc, Ctdb.Prefix, end - suffix, shift), sums.DiscAt(shift));
        foreach (var shift in new[] { -Ctdb.TrackRange, -5, 0, 5, Ctdb.TrackRange })
        {
            Assert.Equal(Naive(disc, Ctdb.Prefix, 30 * 588, shift), sums.TrackAt(1, shift)); // track 1 without its first 10 sectors
            Assert.Equal(Naive(disc, 30 * 588, 55 * 588, shift), sums.TrackAt(2, shift));
            Assert.Equal(Naive(disc, 55 * 588, end - suffix, shift), sums.TrackAt(3, shift)); // the last without the disc's end
        }
        Assert.Null(sums.DiscAt(Ctdb.DiscRange + 1));

        // Some tracks only: no whole disc, and the tracks at their own place only.
        var some = Ctdb.Compute(toc, new Dictionary<int, Func<Stream>> { [2] = tracks[2] });
        Assert.Null(some.Disc);
        Assert.Equal(Naive(disc, 30 * 588, 55 * 588, 0), some.TrackAt(2, 0));
        Assert.Null(some.TrackAt(2, 1));
    }

    [Fact]
    public void A_rip_matches_the_databases_entries_at_its_shift()
    {
        var toc = TestDisc.Toc(30, 25, 33);
        var disc = TestDisc.Audio(88);
        var tracks = toc.AudioTracks.ToDictionary(t => t.Number, t => (Func<Stream>)(() =>
            new MemoryStream(disc, t.StartLba * CdToc.SectorBytes, toc.Sectors(t) * CdToc.SectorBytes)));
        var sums = Ctdb.Compute(toc, tracks);
        Assert.Equal("0:30:55:88", Ctdb.TocString(toc));
        string Hex(uint v) => v.ToString("x8");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ctdb xmlns="http://db.cuetools.net/ns/mmd-1.0#" xmlns:ext="http://musicbrainz.org/ns/ext#-2.0">
              <entry confidence="12" crc32="{Hex(sums.DiscAt(0)!.Value)}" id="1" npar="16" stride="5880" toc="0:30:55:88"
                     trackcrcs="{Hex(sums.TrackAt(1, 0)!.Value)} {Hex(sums.TrackAt(2, 0)!.Value)} {Hex(sums.TrackAt(3, 0)!.Value)}" />
              <entry confidence="3" crc32="{Hex(sums.DiscAt(-588)!.Value)}" id="2" stride="5880" toc="0:30:55:88" trackcrcs="0 0 0" />
              <entry confidence="2" crc32="deadbeef" id="3" stride="5880" toc="0:30:55:88"
                     trackcrcs="1 {Hex(sums.TrackAt(2, 0)!.Value)} 1" />
              <entry confidence="40" crc32="0" id="4" stride="5880" toc="0:31:55:88" trackcrcs="0 0 0" />
            </ctdb>
            """;
        var entries = Ctdb.Parse(xml);
        Assert.Equal(4, entries.Count);
        var r = Ctdb.Verify(entries, sums, toc);
        Assert.True(r.Found);
        Assert.Equal(17, r.Total); // another TOC's entry isn't this disc
        Assert.Equal(15, r.DiscConfidence); // the same rip, and another pressing 588 samples on
        Assert.Equal(0, r.Offset);
        Assert.Equal([15, 17, 15], r.Tracks.Select(t => t.Confidence)); // a damaged rip's good track 2 still counts
        Assert.False(Ctdb.Verify([], sums, toc).Found);
    }
}

/// <summary>Checking a rip already on disk (2.0.0-beta.16), and a rip's own CTDB check.</summary>
public class CdRipVerifierTests
{
    /// <summary>Answers AccurateRip with "not found" and the CUETools database with the given XML.</summary>
    private sealed class FakeDatabases(Func<string> ctdb) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.Host);
            return Task.FromResult(request.RequestUri.Host.Contains("cuetools")
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(ctdb()) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private static string Entry(Ctdb.Checksums sums, string toc, int confidence, int shift = 0) =>
        $"""<entry confidence="{confidence}" crc32="{sums.DiscAt(shift):x8}" id="1" stride="5880" toc="{toc}" trackcrcs="" />""";

    [Fact]
    public async Task A_rip_on_disk_is_checked_from_its_own_log_and_files()
    {
        // A WAV rip as the ripper writes it (its log has the TOC), then checked from the folder.
        var audio = TestDisc.Audio(90);
        var toc = TestDisc.Toc(30, 25, 35);
        using var drive = new ImageCdDrive(new MemoryStream(audio), toc);
        var root = TestEnvironment.TempDir();
        var ripper = new CdRipper(new HttpClient(), Path.Combine(root, "cache"));
        var expected = Ctdb.Compute(toc, toc.AudioTracks.ToDictionary(t => t.Number, t => (Func<Stream>)(() =>
            new MemoryStream(audio, t.StartLba * CdToc.SectorBytes, toc.Sectors(t) * CdToc.SectorBytes))));
        // The rip itself is checked with the database's entries for the disc, and says so in its log.
        var disc = new CdDisc(toc, drive.Identity, drive.Features, null, null, [], [], null, new Dictionary<int, int>())
        {
            Ctdb = Ctdb.Parse($"<ctdb>{Entry(expected, "0:30:55:90", 5)}{Entry(expected, "0:30:55:90", 2, shift: 300)}</ctdb>"),
        };
        var ripped = await ripper.RipAsync(drive, disc, new CdRipOptions
        {
            Tags = new AlbumTags { Album = "A", AlbumArtist = "B", Tracks = toc.AudioTracks.Select(t => new TrackTags(t.Number, $"S{t.Number}", "B")).ToList() },
            Format = CdRipFormat.Wav, OutputRoot = root, Offset = 0,
        });
        Assert.Equal(7, ripped.Ctdb!.DiscConfidence); // the other pressing's rip matches too, 300 samples on
        Assert.All(ripped.Tracks, t => Assert.Equal(7, t.Ctdb.Confidence));
        var log = File.ReadAllText(ripped.LogPath);
        Assert.Contains("CTDB: Accurately ripped (confidence 7/7)", log);
        Assert.Contains("[CTDB TOCID: 0:30:55:90] found", log);

        var db = new FakeDatabases(() => $"<ctdb xmlns=\"http://db.cuetools.net/ns/mmd-1.0#\">{Entry(expected, "0:30:55:90", 7)}</ctdb>");
        var r = await CdRipVerifier.VerifyAsync(root, new HttpClient(db), null, null);
        Assert.Equal(TocSource.Log, r.TocSource);
        Assert.Equal("0:30:55:90", Ctdb.TocString(r.Toc));
        Assert.True(r.AccurateRipAsked);
        Assert.False(r.InAccurateRip);
        Assert.Equal(7, r.Ctdb.DiscConfidence);
        Assert.All(r.Tracks, t => Assert.Equal(7, t.Ctdb.Confidence));
        Assert.Contains(db.Asked, h => h.Contains("accuraterip"));

        // Offline: nothing asked, nothing said either way.
        var offline = await CdRipVerifier.VerifyAsync(root, null, null, null);
        Assert.False(offline.Ctdb.Checked);
    }

    [Fact]
    public void The_toc_comes_from_the_log_else_the_cue_else_the_lengths()
    {
        const string eac = """
            TOC of the extracted CD

                 Track |   Start  |  Length  | Start sector | End sector
                ---------------------------------------------------------
                    1  |  0:00.00 |  5:39.20 |         0    |    25444
                    2  |  5:39.20 |  5:25.05 |     25445    |    49824
                    3  | 11:04.25 |  1:00.00 |     61225    |    65724

            Track  1
            """;
        var toc = CdRipVerifier.TocFromLog(eac, 2)!;
        Assert.Equal("0:25445:-61225:65725", Ctdb.TocString(toc)); // an Enhanced CD: the third is data
        Assert.Null(CdRipVerifier.TocFromLog("no TOC here", 2));

        var sheet = Playback.CueSheet.Parse(
        [
            "FILE \"01 One.flac\" WAVE", "  TRACK 01 AUDIO", "    INDEX 01 00:00:00",
            "FILE \"02 Two.flac\" WAVE", "  TRACK 02 AUDIO", "    INDEX 01 00:02:00", // a gap left at the start of its own file
        ]);
        var fromCue = CdRipVerifier.TocFromCue(sheet, ["/m/01 One.flac", "/m/02 Two.flac"], [1000, 2000])!;
        Assert.Equal("0:1150:3000", Ctdb.TocString(fromCue));
    }
}
