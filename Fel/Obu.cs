namespace DVPlayer.Fel;

/// <summary>
/// AV1 open bitstream units (AV1 specification, section 5.3), as Matroska and MP4 store them: a frame is one temporal
/// unit of OBUs with size fields, without its temporal delimiter.
/// </summary>
internal static class Obu
{
    public const int SequenceHeader = 1, TemporalDelimiter = 2, Metadata = 5;
    private const int MetadataItuTT35 = 4;

    /// <summary>A temporal delimiter OBU (type 2, with a size field of 0): where every temporal unit starts.</summary>
    public static readonly byte[] TemporalDelimiterObu = { 0x12, 0x00 };

    /// <summary>The OBUs of a frame: type, where the payload starts and its length. Stops at the first malformed one.</summary>
    public static IEnumerable<(int Type, int Payload, int Length)> Units(byte[] buf, int offset, int length)
    {
        int p = offset, end = offset + length;
        while (p < end)
        {
            byte header = buf[p];
            if ((header & 0x80) != 0) yield break; // obu_forbidden_bit
            int type = (header >> 3) & 15;
            bool extension = (header & 4) != 0, hasSize = (header & 2) != 0;
            int q = p + 1 + (extension ? 1 : 0);
            if (q > end) yield break;
            long size;
            if (hasSize)
            {
                if (!Leb128(buf, ref q, end, out size)) yield break;
            }
            else size = end - q; // the last OBU of a sample may leave out its size
            if (size < 0 || q + size > end) yield break;
            yield return (type, q, (int)size);
            p = q + (int)size;
        }
    }

    /// <summary>
    /// The Dolby Vision RPUs of a frame: the ITU-T T.35 payload of each metadata OBU that carries one, from the country
    /// code on (0xB5, provider code 0x003B, provider oriented code 0x00000800), as libdovi reads it.
    /// </summary>
    public static IEnumerable<(int Offset, int Length)> DolbyVisionRpus(byte[] buf, int offset, int length)
    {
        foreach (var (type, payload, size) in Units(buf, offset, length))
        {
            if (type != Metadata) continue;
            int q = payload, end = payload + size;
            if (!Leb128(buf, ref q, end, out long metadataType) || metadataType != MetadataItuTT35) continue;
            if (end - q >= 7 && buf[q] == 0xB5 && buf[q + 1] == 0x00 && buf[q + 2] == 0x3B
                && buf[q + 3] == 0x00 && buf[q + 4] == 0x00 && buf[q + 5] == 0x08 && buf[q + 6] == 0x00)
                yield return (q, end - q);
        }
    }

    /// <summary>True if the frame's first OBU (after any temporal delimiter) is a sequence header.</summary>
    public static bool StartsWithSequenceHeader(byte[] buf, int offset, int length)
    {
        foreach (var (type, _, _) in Units(buf, offset, length))
            if (type != TemporalDelimiter) return type == SequenceHeader;
        return false;
    }

    /// <summary>
    /// The chroma sample position of an AV1 configuration record (av1C), as an H.273 chroma sample location type:
    /// colocated (2: top left) or vertical / unknown (0: left, the usual position for 4:2:0).
    /// </summary>
    public static int ChromaLocation(byte[]? av1C) => av1C is { Length: >= 4 } && (av1C[2] & 3) == 2 ? 2 : 0;

    private static bool Leb128(byte[] buf, ref int p, int end, out long value)
    {
        value = 0;
        for (int i = 0; i < 8; i++)
        {
            if (p >= end) return false;
            byte b = buf[p++];
            value |= (long)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }
}
