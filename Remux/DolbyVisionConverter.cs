using System.Runtime.InteropServices;

namespace DVPlayer.Remux;

/// <summary>
/// Turns Dolby Vision profile 7 (Blu-ray: HDR10 base layer + enhancement layer, which Windows' Dolby Vision plugin
/// can't compose) into profile 8.1, frame by frame: the enhancement layer NAL units (type 63) are dropped and each
/// RPU (type 62) is rewritten with libdovi (quietvoid's dovi_tool library, MIT), the same as <c>dovi_tool -m 2</c>.
/// With a minimal enhancement layer (MEL) nothing visible is lost; with a full one (FEL) its extra detail is,
/// but without the conversion Windows would show only the HDR10 base layer.
/// </summary>
internal static unsafe class DolbyVisionConverter
{
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "dovi");
    private static readonly object Gate = new();
    private static bool _tried, _loaded;
    private static delegate* unmanaged<byte*, nuint, IntPtr> _parse;
    private static delegate* unmanaged<IntPtr, IntPtr> _error;
    private static delegate* unmanaged<IntPtr, byte, int> _convert;
    private static delegate* unmanaged<IntPtr, Data*> _write;
    private static delegate* unmanaged<Data*, void> _freeData;
    private static delegate* unmanaged<IntPtr, void> _free;
    private static delegate* unmanaged<IntPtr, IntPtr> _header;
    private static delegate* unmanaged<IntPtr, void> _freeHeader;

    [StructLayout(LayoutKind.Sequential)]
    private struct Data { public byte* Ptr; public nuint Len; }

    /// <summary>Loads dovi\dovi.dll next to the app; false if it isn't there or can't be loaded.</summary>
    public static bool Available
    {
        get
        {
            lock (Gate)
            {
                if (_tried) return _loaded;
                _tried = true;
                try
                {
                    var lib = NativeLibrary.Load(Path.Combine(Folder, "dovi.dll"));
                    _parse = (delegate* unmanaged<byte*, nuint, IntPtr>)NativeLibrary.GetExport(lib, "dovi_parse_unspec62_nalu");
                    _error = (delegate* unmanaged<IntPtr, IntPtr>)NativeLibrary.GetExport(lib, "dovi_rpu_get_error");
                    _convert = (delegate* unmanaged<IntPtr, byte, int>)NativeLibrary.GetExport(lib, "dovi_convert_rpu_with_mode");
                    _write = (delegate* unmanaged<IntPtr, Data*>)NativeLibrary.GetExport(lib, "dovi_write_unspec62_nalu");
                    _freeData = (delegate* unmanaged<Data*, void>)NativeLibrary.GetExport(lib, "dovi_data_free");
                    _free = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(lib, "dovi_rpu_free");
                    _header = (delegate* unmanaged<IntPtr, IntPtr>)NativeLibrary.GetExport(lib, "dovi_rpu_get_header");
                    _freeHeader = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(lib, "dovi_rpu_free_header");
                    _loaded = true;
                }
                catch (Exception ex)
                {
                    AppLog.Write($"libdovi not available: {ex.Message}");
                }
                return _loaded;
            }
        }
    }

    /// <summary>The configuration record for the converted stream: profile 8, same level, BL + RPU, HDR10-compatible.</summary>
    public static byte[] Profile81Config(byte[] p7)
    {
        var dv = (byte[])p7.Clone();
        int level = ((dv[2] & 1) << 5) | (dv[3] >> 3);
        dv[2] = (byte)((8 << 1) | (level >> 5));
        dv[3] = (byte)(((level & 31) << 3) | 0b101); // rpu_present, no el_present, bl_present
        dv[4] = 1 << 4;                              // bl_signal_compatibility_id 1 (HDR10), no metadata compression
        return dv;
    }

    /// <summary>
    /// Rewrites one HEVC frame (NAL units with <paramref name="lengthSize"/>-byte length prefixes). Returns null if
    /// the frame has nothing to convert.
    /// </summary>
    public static byte[]? ConvertFrame(byte[] buf, int offset, int length, int lengthSize)
    {
        var output = new MemoryStream(length);
        bool changed = false;
        int p = offset, end = offset + length;
        while (p + lengthSize <= end)
        {
            int n = 0;
            for (int i = 0; i < lengthSize; i++) n = (n << 8) | buf[p + i];
            int nal = p + lengthSize;
            if (n <= 0 || nal + n > end) { output.Write(buf, p, end - p); break; } // malformed: keep the rest as is
            int type = (buf[nal] >> 1) & 63;
            if (type == 63) changed = true;                                     // enhancement layer
            else if (type == 62 && ConvertRpu(buf, nal, n) is { } rpu)
            {
                WriteLength(output, rpu.Length, lengthSize);
                output.Write(rpu);
                changed = true;
            }
            else output.Write(buf, p, lengthSize + n);
            p = nal + n;
        }
        return changed ? output.ToArray() : null;
    }

    /// <summary>"MEL" or "FEL" for a profile 7 frame's RPU, or null.</summary>
    public static string? EnhancementLayerType(byte[] buf, int offset, int length, int lengthSize)
    {
        int p = offset, end = offset + length;
        while (p + lengthSize <= end)
        {
            int n = 0;
            for (int i = 0; i < lengthSize; i++) n = (n << 8) | buf[p + i];
            int nal = p + lengthSize;
            if (n <= 0 || nal + n > end) break;
            if (((buf[nal] >> 1) & 63) == 62)
            {
                IntPtr rpu;
                fixed (byte* b = &buf[nal]) rpu = _parse(b, (nuint)n);
                try
                {
                    if (_error(rpu) != IntPtr.Zero) return null;
                    IntPtr header = _header(rpu);
                    if (header == IntPtr.Zero) return null;
                    // struct RpuDataHeader { uint8_t guessed_profile; const char *el_type; ... }
                    var el = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(header, IntPtr.Size));
                    _freeHeader(header);
                    return el;
                }
                finally { _free(rpu); }
            }
            p = nal + n;
        }
        return null;
    }

    private static byte[]? ConvertRpu(byte[] buf, int nal, int n)
    {
        IntPtr rpu;
        fixed (byte* b = &buf[nal]) rpu = _parse(b, (nuint)n);
        try
        {
            if (_error(rpu) != IntPtr.Zero || _convert(rpu, 2) != 0) { LogError(rpu); return null; }
            Data* data = _write(rpu);
            if (data == null || _error(rpu) != IntPtr.Zero) { LogError(rpu); if (data != null) _freeData(data); return null; }
            var result = new ReadOnlySpan<byte>(data->Ptr, (int)data->Len).ToArray();
            _freeData(data);
            return result;
        }
        finally { _free(rpu); }
    }

    private static int _errors;

    private static void LogError(IntPtr rpu)
    {
        if (Interlocked.Increment(ref _errors) > 10) return;
        IntPtr e = _error(rpu);
        AppLog.Write($"dovi: RPU left unchanged: {(e == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringUTF8(e))}");
    }

    private static void WriteLength(Stream s, int n, int size)
    {
        for (int i = size - 1; i >= 0; i--) s.WriteByte((byte)(n >> (8 * i)));
    }
}
