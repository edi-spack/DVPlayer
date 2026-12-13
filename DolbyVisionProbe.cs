namespace DVPlayer;

/// <summary>
/// Looks for a Dolby Vision configuration record (dvcC / dvvC / dvwC) in an MKV or MP4 file
/// so the player can tell you what the file itself carries, independently of the decoder.
/// </summary>
internal static class DolbyVisionProbe
{
    public sealed record Result(int Profile, int Level, int Compatibility, bool HasEnhancementLayer)
    {
        public string Describe()
        {
            string p = Profile == 8 || Profile == 10 ? $"{Profile}.{Compatibility}" : Profile.ToString();
            string el = HasEnhancementLayer ? " (with enhancement layer)" : "";
            return $"Dolby Vision profile {p}{el}";
        }

        /// <summary>What a player without Dolby Vision shows: the backward-compatible base layer.</summary>
        public string BaseLayer => Profile switch
        {
            5 => "no compatible base layer (colours will look wrong)",
            10 when Compatibility == 0 => "no compatible base layer (colours will look wrong)",
            8 or 10 => Compatibility switch
            {
                1 => "HDR10 base layer",
                2 => "SDR base layer",
                4 => "HLG base layer",
                _ => "base layer",
            },
            _ => "HDR10 base layer",
        };
    }

    private const int ScanBytes = 8 * 1024 * 1024;

    public static Result? Probe(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // MP4: the record is in the header ("moov"), which may be anywhere and larger than the chunks scanned below.
            if (FindMoov(fs) is var (moovStart, moovSize))
                return Scan(ReadChunk(fs, moovStart, (int)moovSize));
            var head = ReadChunk(fs, 0, (int)Math.Min(ScanBytes, fs.Length));
            var r = Scan(head);
            if (r != null || fs.Length <= ScanBytes) return r;
            // MP4 files may keep their header ("moov") at the end.
            long start = Math.Max(ScanBytes, fs.Length - ScanBytes);
            return Scan(ReadChunk(fs, start, (int)(fs.Length - start)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Position and size of an MP4 file's moov box (by walking the top-level boxes), or null.</summary>
    private static (long, long)? FindMoov(FileStream fs)
    {
        if (ReadChunk(fs, 0, 8) is not { Length: 8 } first || first[4] != 'f' || first[5] != 't' || first[6] != 'y' || first[7] != 'p') return null;
        for (long p = 0; p + 8 <= fs.Length;)
        {
            var h = ReadChunk(fs, p, 16);
            if (h.Length < 8) return null;
            long size = (uint)(h[0] << 24 | h[1] << 16 | h[2] << 8 | h[3]);
            int header = 8;
            if (size == 1) { size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(8)); header = 16; }
            else if (size == 0) size = fs.Length - p;
            if (size < header) return null;
            if (h[4] == 'm' && h[5] == 'o' && h[6] == 'o' && h[7] == 'v')
                return size <= 256 << 20 ? (p, Math.Min(size, fs.Length - p)) : null;
            p += size;
        }
        return null;
    }

    private static byte[] ReadChunk(FileStream fs, long offset, int count)
    {
        var buf = new byte[count];
        fs.Seek(offset, SeekOrigin.Begin);
        int read = 0;
        while (read < count)
        {
            int n = fs.Read(buf, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return buf;
    }

    private static Result? Scan(byte[] b)
    {
        for (int i = 0; i + 4 < b.Length; i++)
        {
            if (b[i] != (byte)'d' || b[i + 1] != (byte)'v' || b[i + 3] != (byte)'C') continue;
            byte c = b[i + 2];
            if (c != (byte)'c' && c != (byte)'v' && c != (byte)'w') continue;

            // MP4: the record follows the box type directly.
            var r = Parse(b, i + 4);
            if (r != null) return r;

            // MKV: BlockAddIDType = 'dvcC', then BlockAddIDExtraData (ID 0x41ED) holds the record.
            for (int j = i + 4; j < Math.Min(b.Length - 3, i + 40); j++)
            {
                if (b[j] == 0x41 && b[j + 1] == 0xED)
                {
                    int sizeLen = VintLength(b[j + 2]);
                    if (sizeLen == 0) break;
                    r = Parse(b, j + 2 + sizeLen);
                    if (r != null) return r;
                }
            }
        }
        return null;
    }

    private static int VintLength(byte first)
    {
        for (int n = 1; n <= 8; n++)
            if ((first & (0x80 >> (n - 1))) != 0) return n;
        return 0;
    }

    private static Result? Parse(byte[] b, int o)
    {
        if (o + 5 > b.Length) return null;
        int major = b[o];
        if (major != 1 && major != 2) return null;
        int profile = b[o + 2] >> 1;
        int level = ((b[o + 2] & 1) << 5) | (b[o + 3] >> 3);
        bool rpu = (b[o + 3] & 0x04) != 0;
        bool el = (b[o + 3] & 0x02) != 0;
        bool bl = (b[o + 3] & 0x01) != 0;
        int compat = b[o + 4] >> 4;
        if (profile < 4 || profile > 10 || level < 1 || level > 13 || !rpu || !bl) return null;
        return new Result(profile, level, compat, el);
    }
}
