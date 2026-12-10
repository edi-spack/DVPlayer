using System.Buffers.Binary;
using System.Text;

namespace DVPlayer.Remux;

/// <summary>Minimal EBML (Matroska) primitives: variable-length IDs and sizes, and typed element values.</summary>
internal static class Ebml
{
    public const long UnknownSize = -1;

    private static int VintLength(byte first)
    {
        for (int n = 1; n <= 8; n++)
            if ((first & (0x80 >> (n - 1))) != 0) return n;
        return 0;
    }

    /// <summary>Reads an element ID (marker bits kept, as IDs are written in the spec). Returns its length, 0 if invalid.</summary>
    public static int ReadId(ReadOnlySpan<byte> b, out uint id)
    {
        id = 0;
        if (b.Length == 0) return 0;
        int len = VintLength(b[0]);
        if (len == 0 || len > 4 || b.Length < len) return 0;
        for (int i = 0; i < len; i++) id = (id << 8) | b[i];
        return len;
    }

    /// <summary>Reads an element data size. Returns its length, 0 if invalid; size is <see cref="UnknownSize"/> when all value bits are 1.</summary>
    public static int ReadSize(ReadOnlySpan<byte> b, out long size)
    {
        size = 0;
        if (b.Length == 0) return 0;
        int len = VintLength(b[0]);
        if (len == 0 || b.Length < len) return 0;
        long mask = 0xFF >> len;
        long v = b[0] & mask;
        bool allOnes = v == mask;
        for (int i = 1; i < len; i++)
        {
            v = (v << 8) | b[i];
            if (b[i] != 0xFF) allOnes = false;
        }
        size = allOnes ? UnknownSize : v;
        return len;
    }

    public static ulong UInt(ReadOnlySpan<byte> b)
    {
        ulong v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    public static double Float(ReadOnlySpan<byte> b) => b.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(b),
        8 => BinaryPrimitives.ReadDoubleBigEndian(b),
        _ => 0,
    };

    public static string String(ReadOnlySpan<byte> b) => Encoding.UTF8.GetString(b).TrimEnd('\0');

    /// <summary>One element inside a buffer: its ID and where its data lies.</summary>
    public readonly record struct Element(uint Id, int DataStart, int DataLength, int HeaderStart)
    {
        public int End => DataStart + DataLength;
    }

    /// <summary>The child elements of buf[start..end). Unknown sizes extend to end; truncated elements are clipped.</summary>
    public static IEnumerable<Element> Children(byte[] buf, int start, int end)
    {
        int p = start;
        while (p < end)
        {
            int idLen = ReadId(buf.AsSpan(p, end - p), out uint id);
            if (idLen == 0) yield break;
            int sizeLen = ReadSize(buf.AsSpan(p + idLen, end - p - idLen), out long size);
            if (sizeLen == 0) yield break;
            int dataStart = p + idLen + sizeLen;
            long len = size == UnknownSize ? end - dataStart : Math.Min(size, end - dataStart);
            yield return new Element(id, dataStart, (int)len, p);
            p = dataStart + (int)len;
        }
    }

    public static ReadOnlySpan<byte> Data(byte[] buf, Element e) => buf.AsSpan(e.DataStart, e.DataLength);
}
