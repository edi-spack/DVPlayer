using System.Buffers.Binary;
using System.Text;

namespace DVPlayer.Remux;

/// <summary>Writes ISO-BMFF (MP4) boxes, big-endian, with nested sizes filled in automatically.</summary>
internal sealed class BoxWriter
{
    private readonly MemoryStream _ms = new();
    private readonly byte[] _tmp = new byte[8];

    public long Position => _ms.Position;
    public byte[] ToArray() => _ms.ToArray();

    public void Box(string type, Action body)
    {
        long start = _ms.Position;
        U32(0);
        FourCC(type);
        body();
        Patch32(start, (uint)(_ms.Position - start));
    }

    public void FullBox(string type, byte version, uint flags, Action body) =>
        Box(type, () => { U32(((uint)version << 24) | (flags & 0xFFFFFF)); body(); });

    public void U8(int v) => _ms.WriteByte((byte)v);
    public void U16(int v) { BinaryPrimitives.WriteUInt16BigEndian(_tmp, (ushort)v); _ms.Write(_tmp, 0, 2); }
    public void U24(int v) { U8(v >> 16); U16(v & 0xFFFF); }
    public void U32(uint v) { BinaryPrimitives.WriteUInt32BigEndian(_tmp, v); _ms.Write(_tmp, 0, 4); }
    public void U32(long v) => U32((uint)v);
    public void I32(int v) => U32(unchecked((uint)v));
    public void U64(ulong v) { BinaryPrimitives.WriteUInt64BigEndian(_tmp, v); _ms.Write(_tmp, 0, 8); }
    public void U64(long v) => U64((ulong)v);
    public void Bytes(ReadOnlySpan<byte> b) => _ms.Write(b);
    public void Zeros(int n) { for (int i = 0; i < n; i++) _ms.WriteByte(0); }
    public void FourCC(string s) => _ms.Write(Encoding.ASCII.GetBytes(s), 0, 4);
    public void FourCC(uint v) => U32(v);

    public void Patch32(long at, uint value)
    {
        long here = _ms.Position;
        _ms.Position = at;
        U32(value);
        _ms.Position = here;
    }
}

/// <summary>Reads bits MSB-first.</summary>
internal ref struct BitReader
{
    private readonly ReadOnlySpan<byte> _b;
    private int _bit;

    public BitReader(ReadOnlySpan<byte> b) { _b = b; _bit = 0; }

    public int Read(int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++, _bit++)
        {
            int byteIndex = _bit >> 3;
            int bit = byteIndex < _b.Length ? (_b[byteIndex] >> (7 - (_bit & 7))) & 1 : 0;
            v = (v << 1) | bit;
        }
        return v;
    }

    public void Skip(int n) => _bit += n;
}

/// <summary>Writes bits MSB-first.</summary>
internal sealed class BitWriter
{
    private readonly List<byte> _bytes = new();
    private int _bit;

    public void Write(int value, int n)
    {
        for (int i = n - 1; i >= 0; i--, _bit++)
        {
            if ((_bit & 7) == 0) _bytes.Add(0);
            if (((value >> i) & 1) != 0) _bytes[^1] |= (byte)(0x80 >> (_bit & 7));
        }
    }

    public byte[] ToArray() => _bytes.ToArray();
}

/// <summary>Builds the MP4 decoder configuration boxes for the audio codecs the remuxer carries.</summary>
internal static class AudioConfig
{
    private static readonly int[] Ac3Rates = { 48000, 44100, 32000 };

    /// <summary>'dac3' payload from the first AC-3 frame. Samples per frame: 1536.</summary>
    public static byte[]? Dac3(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 8 || frame[0] != 0x0B || frame[1] != 0x77) return null;
        var r = new BitReader(frame);
        r.Skip(32); // syncword, crc1
        int fscod = r.Read(2), frmsizecod = r.Read(6), bsid = r.Read(5), bsmod = r.Read(3), acmod = r.Read(3);
        if ((acmod & 1) != 0 && acmod != 1) r.Skip(2); // cmixlev
        if ((acmod & 4) != 0) r.Skip(2);               // surmixlev
        if (acmod == 2) r.Skip(2);                      // dsurmod
        int lfeon = r.Read(1);
        var w = new BitWriter();
        w.Write(fscod, 2); w.Write(bsid, 5); w.Write(bsmod, 3); w.Write(acmod, 3); w.Write(lfeon, 1);
        w.Write(frmsizecod >> 1, 5); w.Write(0, 5);
        return w.ToArray();
    }

    private record struct Eac3Frame(int StreamType, int SubstreamId, int Size, int Fscod, int SampleRate, int Blocks, int Acmod, int Lfeon, int Bsid, int ChanMap);

    private static Eac3Frame? ParseEac3(ReadOnlySpan<byte> f)
    {
        if (f.Length < 6 || f[0] != 0x0B || f[1] != 0x77) return null;
        var r = new BitReader(f);
        r.Skip(16);
        int strmtyp = r.Read(2), substreamid = r.Read(3), frmsiz = r.Read(11), fscod = r.Read(2);
        int blocks, rate;
        if (fscod == 3)
        {
            int fscod2 = r.Read(2);
            if (fscod2 == 3) return null;
            rate = Ac3Rates[fscod2] / 2;
            blocks = 6;
        }
        else
        {
            int numblkscod = r.Read(2);
            blocks = numblkscod switch { 0 => 1, 1 => 2, 2 => 3, _ => 6 };
            rate = Ac3Rates[fscod];
        }
        int acmod = r.Read(3), lfeon = r.Read(1), bsid = r.Read(5);
        r.Skip(5);                       // dialnorm
        if (r.Read(1) == 1) r.Skip(8);   // compre, compr
        if (acmod == 0)
        {
            r.Skip(5);                   // dialnorm2
            if (r.Read(1) == 1) r.Skip(8);
        }
        int chanmap = 0;
        if (strmtyp == 1 && r.Read(1) == 1) chanmap = r.Read(16);
        return new Eac3Frame(strmtyp, substreamid, (frmsiz + 1) * 2, fscod, rate, blocks, acmod, lfeon, bsid, chanmap);
    }

    /// <summary>Samples per E-AC-3 frame (256 per audio block), from the first frame.</summary>
    public static int Eac3SamplesPerFrame(ReadOnlySpan<byte> frame) => (ParseEac3(frame)?.Blocks ?? 6) * 256;

    /// <summary>'dec3' payload from the first E-AC-3 access unit (an independent substream plus its dependents).</summary>
    public static byte[]? Dec3(ReadOnlySpan<byte> unit)
    {
        var frames = new List<Eac3Frame>();
        int p = 0;
        while (p + 6 <= unit.Length)
        {
            var f = ParseEac3(unit[p..]);
            if (f == null || f.Value.Size <= 0) break;
            if (frames.Count > 0 && f.Value.StreamType != 1) break; // the next independent frame
            frames.Add(f.Value);
            p += f.Value.Size;
        }
        if (frames.Count == 0) return null;
        var ind = frames[0];
        int bytes = frames.Sum(f => f.Size);
        int dataRate = (int)Math.Round(bytes * 8.0 * ind.SampleRate / (ind.Blocks * 256) / 1000);

        var deps = frames.Skip(1).ToList();
        // chan_loc: Lc/Rc, Lrs/Rrs, Cs, Ts, Lsd/Rsd, Lw/Rw, Lvh/Rvh, Cvh, LFE2 = chanmap bits 5..12 and 14 (bit 0 = MSB).
        int chanLoc = 0;
        foreach (var d in deps)
        {
            int m = d.ChanMap;
            for (int bit = 5; bit <= 12; bit++)
                if ((m & (0x8000 >> bit)) != 0) chanLoc |= 1 << (8 - (bit - 5));
            if ((m & (0x8000 >> 14)) != 0) chanLoc |= 1;
        }

        var w = new BitWriter();
        w.Write(Math.Min(dataRate, 8191), 13);
        w.Write(0, 3); // num_ind_sub - 1
        w.Write(ind.Fscod, 2); w.Write(ind.Bsid, 5); w.Write(0, 1); w.Write(0, 1); // reserved, asvc
        w.Write(0, 3); // bsmod: lies deep in the frame header; 0 = main audio, complete
        w.Write(ind.Acmod, 3); w.Write(ind.Lfeon, 1); w.Write(0, 3);
        w.Write(deps.Count, 4);
        if (deps.Count > 0) w.Write(chanLoc, 9); else w.Write(0, 1);
        return w.ToArray();
    }

    private static readonly int[] AacRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

    /// <summary>An AudioSpecificConfig for old-style A_AAC/MPEG4/... tracks that have no CodecPrivate.</summary>
    public static byte[] AacConfig(string codecId, double sampleRate, int channels)
    {
        int objectType = codecId.EndsWith("/MAIN") ? 1 : codecId.EndsWith("/SSR") ? 3 : codecId.EndsWith("/LTP") ? 4 : 2;
        int index = Array.FindIndex(AacRates, r => Math.Abs(r - sampleRate) < 1);
        if (index < 0) index = 4;
        var w = new BitWriter();
        w.Write(objectType, 5); w.Write(index, 4); w.Write(Math.Clamp(channels, 0, 7), 4); w.Write(0, 3);
        return w.ToArray();
    }
}
