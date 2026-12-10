using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace DVPlayer.Remux;

/// <summary>
/// One image subtitle event from a remuxed MKV. Render draws the picture when it is needed (null for an event that
/// clears the screen); only the compressed image data and the palette are kept until then.
/// </summary>
internal sealed record RemuxImageCue(TimeSpan Start, TimeSpan? End, SizeInt32 Canvas, RectInt32 Bounds, Func<SoftwareBitmap?>? Render);

internal static class SubtitleBitmap
{
    /// <summary>Turns palette indices into a premultiplied BGRA SoftwareBitmap.</summary>
    public static SoftwareBitmap? FromIndices(byte[] indices, int width, int height, uint[] palette)
    {
        if (width <= 0 || height <= 0) return null;
        var px = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            uint c = palette[indices[i]];
            px[i * 4] = (byte)c;
            px[i * 4 + 1] = (byte)(c >> 8);
            px[i * 4 + 2] = (byte)(c >> 16);
            px[i * 4 + 3] = (byte)(c >> 24);
        }
        return SoftwareBitmap.CreateCopyFromBuffer(px.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
    }

    /// <summary>Premultiplied pixels packed as 0xAARRGGBB into a BGRA SoftwareBitmap.</summary>
    public static SoftwareBitmap? FromBgra(uint[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var bytes = new byte[pixels.Length * 4];
        Buffer.BlockCopy(pixels, 0, bytes, 0, bytes.Length); // little-endian: B, G, R, A
        return SoftwareBitmap.CreateCopyFromBuffer(bytes.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
    }

    /// <summary>A premultiplied BGRA value packed as 0xAARRGGBB.</summary>
    public static uint Premultiplied(int r, int g, int b, int a)
    {
        r = Math.Clamp(r, 0, 255) * a / 255;
        g = Math.Clamp(g, 0, 255) * a / 255;
        b = Math.Clamp(b, 0, 255) * a / 255;
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }
}

/// <summary>
/// Blu-ray PGS subtitles (S_HDMV/PGS). In Matroska each block holds one display set: a sequence of segments
/// (presentation composition, windows, palettes, objects, end). Objects and palettes stay valid for the rest of an
/// epoch, so later display sets can reuse them.
/// </summary>
internal sealed class PgsDecoder
{
    private sealed record PgsObject(int Width, int Height, byte[] Rle);
    private sealed record Placement(int ObjectId, int X, int Y, bool Cropped, int CropX, int CropY, int CropW, int CropH);

    private readonly Dictionary<int, uint[]> _palettes = new();
    private readonly Dictionary<int, PgsObject> _objects = new();
    private readonly Dictionary<int, (int Width, int Height, MemoryStream Data)> _partial = new();
    private int _width = 1920, _height = 1080, _paletteId;
    private List<Placement> _placements = new();

    public List<RemuxImageCue> Feed(ReadOnlySpan<byte> data, TimeSpan start, TimeSpan? duration)
    {
        var cues = new List<RemuxImageCue>();
        int p = 0;
        while (p + 3 <= data.Length)
        {
            int type = data[p], size = (data[p + 1] << 8) | data[p + 2];
            p += 3;
            if (p + size > data.Length) break;
            var seg = data.Slice(p, size);
            p += size;
            switch (type)
            {
                case 0x16: ParseComposition(seg); break;
                case 0x14: ParsePalette(seg); break;
                case 0x15: ParseObject(seg); break;
                case 0x80: cues.Add(Compose(start, duration)); break;
            }
        }
        return cues;
    }

    private void ParseComposition(ReadOnlySpan<byte> s)
    {
        if (s.Length < 11) return;
        _width = (s[0] << 8) | s[1];
        _height = (s[2] << 8) | s[3];
        int state = s[7];
        _paletteId = s[9];
        int count = s[10];
        if ((state & 0x80) != 0) // epoch start: everything is defined anew
        {
            _palettes.Clear();
            _objects.Clear();
            _partial.Clear();
        }
        var list = new List<Placement>();
        int o = 11;
        for (int i = 0; i < count && o + 8 <= s.Length; i++)
        {
            int id = (s[o] << 8) | s[o + 1];
            bool cropped = (s[o + 3] & 0x80) != 0;
            int x = (s[o + 4] << 8) | s[o + 5], y = (s[o + 6] << 8) | s[o + 7];
            o += 8;
            int cx = 0, cy = 0, cw = 0, ch = 0;
            if (cropped && o + 8 <= s.Length)
            {
                cx = (s[o] << 8) | s[o + 1]; cy = (s[o + 2] << 8) | s[o + 3];
                cw = (s[o + 4] << 8) | s[o + 5]; ch = (s[o + 6] << 8) | s[o + 7];
                o += 8;
            }
            list.Add(new Placement(id, x, y, cropped, cx, cy, cw, ch));
        }
        _placements = list;
    }

    private void ParsePalette(ReadOnlySpan<byte> s)
    {
        if (s.Length < 2) return;
        var palette = new uint[256];
        for (int o = 2; o + 5 <= s.Length; o += 5)
        {
            int index = s[o], y = s[o + 1], cr = s[o + 2], cb = s[o + 3], a = s[o + 4];
            // BT.709, limited range (Blu-ray)
            double yy = 1.164 * (y - 16);
            int r = (int)Math.Round(yy + 1.793 * (cr - 128));
            int g = (int)Math.Round(yy - 0.213 * (cb - 128) - 0.533 * (cr - 128));
            int b = (int)Math.Round(yy + 2.112 * (cb - 128));
            palette[index] = SubtitleBitmap.Premultiplied(r, g, b, a);
        }
        _palettes[s[0]] = palette;
    }

    private void ParseObject(ReadOnlySpan<byte> s)
    {
        if (s.Length < 4) return;
        int id = (s[0] << 8) | s[1];
        int flags = s[3];
        var rest = s[4..];
        if ((flags & 0x80) != 0) // first fragment: data length (3 bytes), width, height
        {
            if (rest.Length < 7) return;
            int w = (rest[3] << 8) | rest[4], h = (rest[5] << 8) | rest[6];
            var ms = new MemoryStream();
            ms.Write(rest[7..]);
            _partial[id] = (w, h, ms);
        }
        else if (_partial.TryGetValue(id, out var part)) part.Data.Write(rest);
        if ((flags & 0x40) != 0 && _partial.Remove(id, out var done)) // last fragment
            _objects[id] = new PgsObject(done.Width, done.Height, done.Data.ToArray());
    }

    private RemuxImageCue Compose(TimeSpan start, TimeSpan? duration)
    {
        var canvas = new SizeInt32(_width, _height);
        var parts = new List<(PgsObject Obj, Placement At)>();
        foreach (var pl in _placements)
            if (_objects.TryGetValue(pl.ObjectId, out var obj)) parts.Add((obj, pl));
        if (parts.Count == 0 || !_palettes.TryGetValue(_paletteId, out var palette))
            return new RemuxImageCue(start, null, canvas, default, null); // clears the screen

        // Bounding box of everything shown.
        int left = int.MaxValue, top = int.MaxValue, right = 0, bottom = 0;
        foreach (var (obj, at) in parts)
        {
            int w = at.Cropped ? at.CropW : obj.Width, h = at.Cropped ? at.CropH : obj.Height;
            left = Math.Min(left, at.X); top = Math.Min(top, at.Y);
            right = Math.Max(right, at.X + w); bottom = Math.Max(bottom, at.Y + h);
        }
        var bounds = new RectInt32(left, top, right - left, bottom - top);
        var pal = (uint[])palette.Clone();
        var snapshot = parts.ToArray();
        return new RemuxImageCue(start, duration > TimeSpan.Zero ? start + duration : null, canvas, bounds, () =>
        {
            var px = new uint[bounds.Width * bounds.Height]; // transparent where no object is drawn
            foreach (var (obj, at) in snapshot)
            {
                var src = DecodeRle(obj.Rle, obj.Width, obj.Height);
                int cx = at.Cropped ? at.CropX : 0, cy = at.Cropped ? at.CropY : 0;
                int w = at.Cropped ? at.CropW : obj.Width, h = at.Cropped ? at.CropH : obj.Height;
                for (int y = 0; y < h; y++)
                {
                    int sy = cy + y, dy = at.Y - top + y;
                    if (sy >= obj.Height || dy >= bounds.Height) break;
                    for (int x = 0; x < w; x++)
                    {
                        int sx = cx + x, dx = at.X - left + x;
                        if (sx >= obj.Width || dx >= bounds.Width) break;
                        px[dy * bounds.Width + dx] = pal[src[sy * obj.Width + sx]];
                    }
                }
            }
            return SubtitleBitmap.FromBgra(px, bounds.Width, bounds.Height);
        });
    }

    /// <summary>PGS run-length coding: one byte per pixel, or 0 followed by a run length (and colour).</summary>
    private static byte[] DecodeRle(byte[] rle, int width, int height)
    {
        var px = new byte[width * height];
        int p = 0, x = 0, y = 0;
        while (p < rle.Length && y < height)
        {
            int b = rle[p++];
            int length, color;
            if (b != 0) { length = 1; color = b; }
            else
            {
                if (p >= rle.Length) break;
                int f = rle[p++];
                if (f == 0) { x = 0; y++; continue; } // end of line
                length = f & 0x3F;
                if ((f & 0x40) != 0 && p < rle.Length) length = (length << 8) | rle[p++];
                color = (f & 0x80) != 0 && p < rle.Length ? rle[p++] : 0;
            }
            for (int i = 0; i < length && x < width; i++, x++) px[y * width + x] = (byte)color;
        }
        return px;
    }
}

/// <summary>
/// DVD subtitles (S_VOBSUB): each block is one SPU packet (2-bit run-length coded, interlaced bitmap and control
/// commands). The 16-colour palette and the frame size come from the track's CodecPrivate (.idx text).
/// </summary>
internal sealed class VobSubDecoder
{
    private readonly uint[] _rgb = new uint[16]; // 0x00RRGGBB
    private readonly SizeInt32 _canvas = new(720, 480);

    public VobSubDecoder(byte[]? codecPrivate)
    {
        if (codecPrivate == null) return;
        foreach (var raw in System.Text.Encoding.UTF8.GetString(codecPrivate).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("size:", StringComparison.OrdinalIgnoreCase))
            {
                var wh = line[5..].Trim().Split('x');
                if (wh.Length == 2 && int.TryParse(wh[0], out int w) && int.TryParse(wh[1], out int h)) _canvas = new SizeInt32(w, h);
            }
            else if (line.StartsWith("palette:", StringComparison.OrdinalIgnoreCase))
            {
                var colors = line[8..].Split(',');
                for (int i = 0; i < colors.Length && i < 16; i++)
                    uint.TryParse(colors[i].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _rgb[i]);
            }
        }
    }

    private static readonly TimeSpan DelayUnit = TimeSpan.FromTicks(1024 * 10_000_000L / 90000);

    public List<RemuxImageCue> Feed(ReadOnlySpan<byte> d, TimeSpan blockStart)
    {
        var cues = new List<RemuxImageCue>();
        if (d.Length < 4) return cues;
        int size = (d[0] << 8) | d[1], dcsq = (d[2] << 8) | d[3];
        if (size > d.Length) size = d.Length;
        var data = d[..size].ToArray();

        TimeSpan? show = null, hide = null;
        int x1 = 0, x2 = -1, y1 = 0, y2 = -1, top = 0, bottom = 0;
        int[] colorIndex = { 0, 1, 2, 3 }, alpha = { 0, 15, 15, 15 };
        int o = dcsq;
        for (int guard = 0; guard < 64 && o + 4 <= size; guard++)
        {
            int delay = (data[o] << 8) | data[o + 1], next = (data[o + 2] << 8) | data[o + 3];
            int c = o + 4;
            while (c < size)
            {
                int cmd = data[c++];
                if (cmd == 0xFF) break;
                switch (cmd)
                {
                    case 0x00: case 0x01: show ??= blockStart + DelayUnit * delay; break;
                    case 0x02: hide = blockStart + DelayUnit * delay; break;
                    case 0x03 when c + 2 <= size:
                        colorIndex = new[] { data[c + 1] & 0xF, data[c + 1] >> 4, data[c] & 0xF, data[c] >> 4 };
                        c += 2; break;
                    case 0x04 when c + 2 <= size:
                        alpha = new[] { data[c + 1] & 0xF, data[c + 1] >> 4, data[c] & 0xF, data[c] >> 4 };
                        c += 2; break;
                    case 0x05 when c + 6 <= size:
                        x1 = (data[c] << 4) | (data[c + 1] >> 4); x2 = ((data[c + 1] & 0xF) << 8) | data[c + 2];
                        y1 = (data[c + 3] << 4) | (data[c + 4] >> 4); y2 = ((data[c + 4] & 0xF) << 8) | data[c + 5];
                        c += 6; break;
                    case 0x06 when c + 4 <= size:
                        top = (data[c] << 8) | data[c + 1]; bottom = (data[c + 2] << 8) | data[c + 3];
                        c += 4; break;
                    default: c = size; break; // unknown command: stop
                }
            }
            if (next == o) break;
            o = next;
        }
        if (show == null || x2 < x1 || y2 < y1) return cues;

        int width = x2 - x1 + 1, height = y2 - y1 + 1;
        var palette = new uint[256];
        for (int i = 0; i < 4; i++)
        {
            uint rgb = _rgb[colorIndex[i]];
            palette[i] = SubtitleBitmap.Premultiplied((int)(rgb >> 16) & 0xFF, (int)(rgb >> 8) & 0xFF, (int)rgb & 0xFF, alpha[i] * 17);
        }
        int topField = top, bottomField = bottom;
        var bounds = new RectInt32(x1, y1, width, height);
        cues.Add(new RemuxImageCue(show.Value, hide, _canvas, bounds, () =>
        {
            var px = new byte[width * height];
            DecodeField(data, topField, px, width, height, 0);
            DecodeField(data, bottomField, px, width, height, 1);
            return SubtitleBitmap.FromIndices(px, width, height, palette);
        }));
        return cues;
    }

    /// <summary>Decodes every other line (one field) of the 2-bit run-length coded bitmap.</summary>
    private static void DecodeField(byte[] data, int offset, byte[] px, int width, int height, int firstLine)
    {
        int nibble = offset * 2;
        int Next() { int b = nibble / 2 < data.Length ? data[nibble / 2] : 0; int v = (nibble & 1) == 0 ? b >> 4 : b & 0xF; nibble++; return v; }
        for (int y = firstLine; y < height; y += 2)
        {
            int x = 0;
            while (x < width)
            {
                int code = Next();
                if (code < 0x4)
                {
                    code = (code << 4) | Next();
                    if (code < 0x10)
                    {
                        code = (code << 4) | Next();
                        if (code < 0x40) code = (code << 4) | Next();
                    }
                }
                int color = code & 3, length = code >> 2;
                if (length == 0) length = width - x; // to the end of the line
                for (int i = 0; i < length && x < width; i++, x++) px[y * width + x] = (byte)color;
                if (nibble / 2 >= data.Length) return;
            }
            if ((nibble & 1) != 0) nibble++; // lines start on a byte boundary
        }
    }
}
