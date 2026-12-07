using System.Buffers.Binary;
using System.Diagnostics;

namespace AtlasPlayer.Core.Ripping.Cd;

/// <summary>
/// A ripped track's audio as CD audio again (16-bit stereo PCM, little-endian, 44.1 kHz), for
/// checking it against AccurateRip and the CUETools database: a WAV's data as it is, a FLAC
/// through flac, anything else through FFmpeg.
/// </summary>
public static class RipAudio
{
    public static Stream OpenPcm(string path, string? flac, string? ffmpeg)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) && OpenWav(path) is { } wav) return wav;
        if (ext.Equals(".flac", StringComparison.OrdinalIgnoreCase) && flac is not null)
            return Decode(flac, ["-d", "-c", "-s", "--force-raw-format", "--endian=little", "--sign=signed", path]);
        if (ffmpeg is null) throw new InvalidOperationException($"{Path.GetFileName(path)} can't be read: FFmpeg isn't installed");
        return Decode(ffmpeg, ["-v", "error", "-nostdin", "-i", path, "-map", "0:a:0", "-f", "s16le", "-ac", "2", "-ar", "44100", "-"]);
    }

    /// <summary>A 16-bit stereo WAV's samples (its "data" chunk); null for any other WAV.</summary>
    internal static Stream? OpenWav(string path)
    {
        var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        try
        {
            Span<byte> head = stackalloc byte[12];
            if (s.Read(head) != 12 || !head[..4].SequenceEqual("RIFF"u8) || !head[8..12].SequenceEqual("WAVE"u8)) { s.Dispose(); return null; }
            Span<byte> chunk = stackalloc byte[8];
            var pcm = false;
            while (s.Read(chunk) == 8)
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                if (chunk[..4].SequenceEqual("fmt "u8))
                {
                    var fmt = new byte[size];
                    s.ReadExactly(fmt);
                    var format = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                    pcm = format is 1 or 0xFFFE && BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2)) == 2
                          && BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(4)) == 44100 && BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14)) == 16;
                    if ((size & 1) != 0) s.Seek(1, SeekOrigin.Current);
                    continue;
                }
                if (chunk[..4].SequenceEqual("data"u8))
                {
                    if (pcm) return s;
                    break;
                }
                s.Seek(size + (size & 1), SeekOrigin.Current);
            }
            s.Dispose();
            return null;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    private static Stream Decode(string tool, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        Process process;
        try { process = Process.Start(info) ?? throw new IOException($"{Path.GetFileName(tool)} didn't start"); }
        catch (System.ComponentModel.Win32Exception e) { throw new IOException($"{Path.GetFileName(tool)} didn't start: {e.Message}", e); }
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return new ProcessOutput(process);
    }

    /// <summary>A decoder's output; disposing it stops the decoder if it's still going.</summary>
    private sealed class ProcessOutput(Process process) : Stream
    {
        private readonly Stream _out = process.StandardOutput.BaseStream;
        public override int Read(byte[] buffer, int offset, int count) => _out.Read(buffer, offset, count);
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
            if (disposing)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                _out.Dispose();
                process.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
