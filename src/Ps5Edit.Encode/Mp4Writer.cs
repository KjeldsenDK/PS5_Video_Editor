using System.Buffers.Binary;
using System.Text;

namespace Ps5Edit.Encode;

/// <summary>
/// Writes an MP4 with one video and at most one AAC track. Pictures and sound are appended as they come; the index goes to the front, into
/// space reserved beforehand, so that players and websites can start at once.
/// </summary>
internal sealed class Mp4Writer
{
    public sealed record Video(SdrCodec Codec, int Width, int Height, int RateNum, int RateDen, byte[] ParameterSets);

    private const int SoundRate = 48000, SoundFrame = 1024;
    private readonly FileStream _file;
    private readonly Video _video;
    private readonly long _indexStart, _mediaStart;
    // Pieces of consecutive samples ("chunks" in MP4 terms): file position and number of samples.
    private readonly List<(long Position, int Count)> _videoPieces = [], _soundPieces = [];
    private readonly List<int> _videoSizes = [], _soundSizes = [], _keyframes = [];
    private readonly List<long> _shown = [];   // display position per picture, in decoding order

    public long Frames => _videoSizes.Count;

    /// <param name="frames">Expected number of frames; decides how much space is reserved for the index.</param>
    public Mp4Writer(FileStream file, Video video, long frames, bool hasSound)
    {
        (_file, _video) = (file, video);
        byte[] type = Box("ftyp", w => w.Text("isom").U32(0x200).Text("isom").Text("iso2").Text(video.Codec == SdrCodec.H264 ? "avc1" : "hvc1").Text("mp41"));
        file.Write(type);
        // Upper bound: per frame 4 bytes size, 8 display offset, 4 keyframe list; per piece 8 position and 12 grouping; the same for the sound.
        double seconds = (double)frames * video.RateDen / video.RateNum;
        long reserve = 64 * 1024 + frames * 16 + (hasSound ? (long)(seconds * 47 * 4) : 0) + (long)(seconds + 100) * 80;
        _indexStart = type.Length;
        _mediaStart = _indexStart + reserve;
        file.Position = _mediaStart + 16;
    }

    /// <summary>Appends an independent piece of video. Its pictures are numbered from <paramref name="firstFrame"/> on, without gaps.</summary>
    public void Add(EncodedVideo v, long firstFrame)
    {
        if (firstFrame != Frames) throw new InvalidOperationException("The pieces of the video do not fit together.");
        _videoPieces.Add((_file.Position, v.Pictures.Count));
        _file.Write(v.Data.Span);
        foreach (var p in v.Pictures)
        {
            _videoSizes.Add(p.Size);
            _shown.Add(p.Frame);
            if (p.IsKey) _keyframes.Add(_videoSizes.Count);
        }
    }

    public void AddSound(IReadOnlyList<byte[]> frames)
    {
        if (frames.Count == 0) return;
        _soundPieces.Add((_file.Position, frames.Count));
        foreach (byte[] f in frames) { _file.Write(f); _soundSizes.Add(f.Length); }
    }

    /// <param name="soundSamples">Length of the sound at 48 kHz.</param>
    /// <param name="bitRate">Of the sound, in bits per second.</param>
    public void Finish(long soundSamples, int bitRate)
    {
        long end = _file.Position;
        byte[] index = Index(soundSamples, bitRate);
        long space = _mediaStart - _indexStart - index.Length;
        if (space is < 8 and not 0) throw new InvalidOperationException("The space reserved for the index was too small.");
        _file.Position = _indexStart;
        _file.Write(index);
        if (space > 0)
        {
            var free = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(free, (uint)space);
            "free"u8.CopyTo(free.AsSpan(4));
            _file.Write(free);
        }
        var media = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(media, 1);   // a 64-bit size follows
        "mdat"u8.CopyTo(media.AsSpan(4));
        BinaryPrimitives.WriteInt64BigEndian(media.AsSpan(8), end - _mediaStart);
        _file.Position = _mediaStart;
        _file.Write(media);
        _file.Position = end;
    }

    // ---- index ----

    private byte[] Index(long soundSamples, int bitRate)
    {
        uint scale = (uint)_video.RateNum;                              // movie time runs in units of the frame rate, so frames are exact
        long length = Frames * _video.RateDen;
        long soundLength = (long)Math.Round((double)soundSamples * scale / SoundRate);
        return Box("moov", w =>
        {
            w.Box("mvhd", b => b.U32(0x0100_0000).U64(0).U64(0).U32(scale).U64(Math.Max(length, soundLength)).U32(0x10000).U16(0x100).Zero(10).Matrix().Zero(24).U32(3));
            Track(w, 1, length, video: true, scale, Frames * _video.RateDen);
            if (_soundSizes.Count > 0) Track(w, 2, soundLength, video: false, SoundRate, (long)_soundSizes.Count * SoundFrame, bitRate);
        });
    }

    private void Track(Bytes w, uint id, long shownLength, bool video, uint scale, long mediaLength, int bitRate = 0)
    {
        // Decoding has to start before the first picture is shown, because some pictures are sent ahead of time.
        long reorder = 0;
        if (video) for (int i = 0; i < _shown.Count; i++) reorder = Math.Max(reorder, i - _shown[i]);
        // Windows' AAC encoder adds no silence in front (checked against the original sound), so for sound there is nothing to skip.
        long skip = reorder * _video.RateDen;

        w.Box("trak", t =>
        {
            t.Box("tkhd", b => b.U32(0x0100_0003).U64(0).U64(0).U32(id).U32(0).U64(shownLength).Zero(8).U16(0).U16(video ? 0 : 1).U16(video ? 0 : 0x100).U16(0).Matrix()
                .U32(video ? (uint)_video.Width << 16 : 0).U32(video ? (uint)_video.Height << 16 : 0));
            t.Box("edts", e => e.Box("elst", b => b.U32(0x0100_0000).U32(1).U64(shownLength).U64(skip).U32(0x10000)));
            t.Box("mdia", m =>
            {
                m.Box("mdhd", b => b.U32(0x0100_0000).U64(0).U64(0).U32(scale).U64(mediaLength).U16(0x55C4 /* undetermined language */).U16(0));
                m.Box("hdlr", b => b.U32(0).U32(0).Text(video ? "vide" : "soun").Zero(12).Text(video ? "Video\0" : "Sound\0"));
                m.Box("minf", i =>
                {
                    if (video) i.Box("vmhd", b => b.U32(1).Zero(8)); else i.Box("smhd", b => b.U32(0).U32(0));
                    i.Box("dinf", d => d.Box("dref", b => b.U32(0).U32(1).Box("url ", u => u.U32(1))));
                    i.Box("stbl", s =>
                    {
                        s.Box("stsd", b => { b.U32(0).U32(1); if (video) VideoEntry(b); else SoundEntry(b, bitRate); });
                        s.Box("stts", b => b.U32(0).U32(1).U32((uint)(video ? _videoSizes : _soundSizes).Count).U32(video ? (uint)_video.RateDen : SoundFrame));
                        if (video)
                        {
                            s.Box("stss", b => { b.U32(0).U32((uint)_keyframes.Count); foreach (int k in _keyframes) b.U32((uint)k); });
                            s.Box("ctts", b =>
                            {
                                var runs = Runs(_shown.Select((shown, i) => shown - i + reorder));
                                b.U32(0).U32((uint)runs.Count);
                                foreach (var (value, count) in runs) b.U32((uint)count).U32((uint)(value * _video.RateDen));
                            });
                        }
                        Samples(s, video ? _videoPieces : _soundPieces, video ? _videoSizes : _soundSizes);
                    });
                });
            });
        });
    }

    private static void Samples(Bytes s, List<(long Position, int Count)> pieces, List<int> sizes)
    {
        s.Box("stsc", b =>
        {
            var runs = Runs(pieces.Select(p => (long)p.Count));
            b.U32(0).U32((uint)runs.Count);
            uint piece = 1;
            foreach (var (count, repeat) in runs) { b.U32(piece).U32((uint)count).U32(1); piece += (uint)repeat; }
        });
        s.Box("stsz", b => { b.U32(0).U32(0).U32((uint)sizes.Count); foreach (int n in sizes) b.U32((uint)n); });
        s.Box("co64", b => { b.U32(0).U32((uint)pieces.Count); foreach (var (position, _) in pieces) b.U64(position); });
    }

    private static List<(long Value, int Count)> Runs(IEnumerable<long> values)
    {
        var res = new List<(long Value, int Count)>();
        foreach (long v in values)
            if (res.Count > 0 && res[^1].Value == v) res[^1] = (v, res[^1].Count + 1); else res.Add((v, 1));
        return res;
    }

    private void VideoEntry(Bytes w)
    {
        bool h264 = _video.Codec == SdrCodec.H264;
        w.Box(h264 ? "avc1" : "hvc1", b =>
        {
            b.Zero(6).U16(1).Zero(16).U16(_video.Width).U16(_video.Height).U32(0x48_0000).U32(0x48_0000).U32(0).U16(1).Zero(32).U16(24).U16(0xFFFF);
            var sets = new List<byte[]>();
            foreach (var unit in EncodedVideo.Units(_video.ParameterSets)) sets.Add(unit.ToArray());
            if (h264) b.Box("avcC", c => AvcConfig(c, sets)); else b.Box("hvcC", c => HevcConfig(c, sets));
            b.Box("colr", c => c.Text("nclx").U16(1).U16(1).U16(1).U8(0));   // BT.709, limited range
            b.Box("pasp", c => c.U32(1).U32(1));
        });
    }

    private static void AvcConfig(Bytes w, List<byte[]> sets)
    {
        byte[] sps = sets.First(s => (s[0] & 31) == 7), pps = sets.First(s => (s[0] & 31) == 8);
        w.U8(1).U8(sps[1]).U8(sps[2]).U8(sps[3]).U8(0xFC | 3).U8(0xE0 | 1).U16(sps.Length).Raw(sps).U8(1).U16(pps.Length).Raw(pps);
        w.U8(0xFC | 1).U8(0xF8).U8(0xF8).U8(0);   // 4:2:0, 8 bits
    }

    private void HevcConfig(Bytes w, List<byte[]> sets)
    {
        const int vps = 32, sps = 33, pps = 34;
        byte[] Of(int type) => sets.First(s => (s[0] >> 1 & 63) == type);
        // The profile and level sit at the same place in every SPS: after the 2-byte header and one byte of ids.
        byte[] plain = WithoutEscapes(Of(sps));
        int depth = _video.Codec == SdrCodec.H265_10bit ? 2 : 0;
        w.U8(1).Raw(plain.AsSpan(3, 12)).U16(0xF000).U8(0xFC).U8(0xFC | 1).U8(0xF8 | depth).U8(0xF8 | depth).U16(0).U8(1 << 3 | (plain[2] & 1) << 2 | 3).U8(3);
        foreach (int type in new[] { vps, sps, pps }) { byte[] s = Of(type); w.U8(0x80 | type).U16(1).U16(s.Length).Raw(s); }
    }

    /// <summary>Removes the 03 bytes that keep start codes from appearing inside a unit.</summary>
    private static byte[] WithoutEscapes(byte[] unit)
    {
        var res = new List<byte>(unit.Length);
        int zeros = 0;
        foreach (byte b in unit)
        {
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            zeros = b == 0 ? zeros + 1 : 0;
            res.Add(b);
        }
        return [.. res];
    }

    private void SoundEntry(Bytes w, int bitRate) => w.Box("mp4a", b =>
    {
        b.Zero(6).U16(1).Zero(8).U16(2).U16(16).U32(0).U32((uint)SoundRate << 16);
        // Elementary stream descriptor for AAC-LC, 48 kHz, stereo. All lengths are below 128, so one byte each.
        b.Box("esds", d => d.U32(0).U8(3).U8(25).U16(0).U8(0)
            .U8(4).U8(17).U8(0x40).U8(0x15).U8(0).U16(0x1800).U32((uint)bitRate).U32((uint)bitRate).U8(5).U8(2).U16(0x1190)
            .U8(6).U8(1).U8(2));
    });

    private static byte[] Box(string type, Action<Bytes> content) => new Bytes().Box(type, content).ToArray();

    /// <summary>Big-endian byte builder.</summary>
    private sealed class Bytes
    {
        private readonly MemoryStream _s = new();
        public Bytes U8(int v) { _s.WriteByte((byte)v); return this; }
        public Bytes U16(int v) => U8(v >> 8).U8(v);
        public Bytes U32(uint v) => U16((int)(v >> 16)).U16((int)v);
        public Bytes U64(long v) => U32((uint)(v >> 32)).U32((uint)v);
        public Bytes Text(string s) => Raw(Encoding.ASCII.GetBytes(s));
        public Bytes Raw(ReadOnlySpan<byte> d) { _s.Write(d); return this; }
        public Bytes Zero(int n) => Raw(new byte[n]);
        /// <summary>The "no rotation" matrix.</summary>
        public Bytes Matrix() => U32(0x10000).Zero(12).U32(0x10000).Zero(12).U32(0x4000_0000);
        public Bytes Box(string type, Action<Bytes> content)
        {
            long at = _s.Position;
            U32(0).Text(type);
            content(this);
            long end = _s.Position;
            _s.Position = at;
            U32((uint)(end - at));
            _s.Position = end;
            return this;
        }
        public byte[] ToArray() => _s.ToArray();
    }
}
