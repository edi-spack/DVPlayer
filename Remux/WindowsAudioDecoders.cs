using System.Runtime.InteropServices;

namespace DVPlayer.Remux;

/// <summary>
/// Asks Media Foundation whether this PC has a decoder that turns a format into PCM. Windows lists DTS and TrueHD
/// "IEC-61937 converters" that only pack the bitstream for an AV receiver (HDMI / S/PDIF); those don't count.
/// </summary>
internal static class WindowsAudioDecoders
{
    private static readonly Guid AudioDecoderCategory = new("9ea73fb4-ef7a-4559-8d5d-719d8f0426c7");
    private static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid Float = new("00000003-0000-0010-8000-00aa00389b71");

    private static readonly Guid[] Dts =
    {
        new("00002001-0000-0010-8000-00aa00389b71"), // MFAudioFormat_DTS (WAVE_FORMAT_DTS)
        new("e06d8033-db46-11cf-b4d1-00805f6cbbea"), // MEDIASUBTYPE_DTS
        new("a2e58eb7-0fa9-48bb-a40c-fa0e156d0645"), // MFAudioFormat_DTS_RAW
        new("a2e58eb7-0fa9-48bb-a40c-fa0e156d0646"), // MFAudioFormat_DTS_HD
        new("a2e58eb7-0fa9-48bb-a40c-fa0e156d0647"), // MFAudioFormat_DTS_XLL
        new("a61ac364-ad0e-4744-89ff-213ce0df8804"),
        new("c2fe6f0a-4e3c-4df1-9b60-50863091e4b9"),
    };

    private static readonly Guid[] TrueHd = { new("eb27cec4-163e-4ca3-8b74-8e25f91b517e") }; // Dolby TrueHD / MLP

    private static readonly Dictionary<string, bool> Cache = new();

    /// <summary>True if Windows can decode the Matroska audio codec to PCM.</summary>
    public static bool CanDecode(string codecId)
    {
        var subtypes = codecId.StartsWith("A_DTS", StringComparison.Ordinal) ? Dts
            : codecId is "A_TRUEHD" or "A_MLP" ? TrueHd : null;
        if (subtypes == null) return false;
        lock (Cache)
        {
            if (Cache.TryGetValue(codecId, out bool known)) return known;
            bool found = false;
            try
            {
                MFStartup(0x00020070, 1);
                foreach (var subtype in subtypes)
                    foreach (var output in new[] { Pcm, Float })
                        found |= Count(subtype, output) > 0;
            }
            catch (Exception ex) { AppLog.Write($"decoder check failed: {ex.Message}"); }
            AppLog.Write($"Windows {(found ? "has" : "has no")} decoder for {codecId}");
            return Cache[codecId] = found;
        }
    }

    private static int Count(Guid subtype, Guid output)
    {
        var input = new TypeInfo { Major = MediaTypeAudio, Sub = subtype };
        var outType = new TypeInfo { Major = MediaTypeAudio, Sub = output };
        if (MFTEnumEx(AudioDecoderCategory, 0x3F, ref input, ref outType, out IntPtr activates, out int count) < 0) return 0;
        for (int i = 0; i < count; i++) Marshal.Release(Marshal.ReadIntPtr(activates, i * IntPtr.Size));
        if (activates != IntPtr.Zero) Marshal.FreeCoTaskMem(activates);
        return count;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TypeInfo { public Guid Major, Sub; }

    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll")]
    private static extern int MFTEnumEx(Guid category, int flags, ref TypeInfo input, ref TypeInfo output, out IntPtr activates, out int count);
}
