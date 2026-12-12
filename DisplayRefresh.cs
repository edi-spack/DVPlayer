using System.Runtime.InteropServices;

namespace DVPlayer;

/// <summary>
/// Matches the display's refresh rate to the video's frame rate (in full screen), so every picture is shown for the
/// same time: 23.976 fps at 23.976 Hz (or 47.952, 119.88 Hz...), 25 fps at 50 Hz, and so on. The change is temporary
/// (ChangeDisplaySettingsEx with CDS_FULLSCREEN, not saved) and Restore puts the desktop's mode back.
/// Windows lists a fractional rate by its whole part (23 Hz is 23.976 Hz, 59 Hz is 59.94 Hz); the exact rate is
/// read back from the display configuration (QueryDisplayConfig) to check what was set.
/// </summary>
internal static class DisplayRefresh
{
    private static readonly object Gate = new();
    private static string? _changed; // the display whose mode DV Player changed

    /// <summary>What happened, for the log and the info dialog.</summary>
    public static string State { get; private set; } = "not changed";

    /// <summary>
    /// The frame rate as a whole rate or a whole rate / 1.001 (the NTSC rates); null for other rates, which no
    /// refresh rate fits (variable frame rate, 23.5 fps...).
    /// </summary>
    public static (int Base, bool Ntsc)? Classify(double fps)
    {
        if (fps < 10 || fps > 300) return null;
        if (Math.Abs(fps - Math.Round(fps)) < 0.003) return ((int)Math.Round(fps), false);
        double up = fps * 1.001;
        if (Math.Abs(up - Math.Round(up)) < 0.003) return ((int)Math.Round(up), true);
        return null;
    }

    /// <summary>True if a refresh rate shows each picture of the video a whole number of times.</summary>
    public static bool Fits(double hz, double fps) => Math.Abs(hz / fps - Math.Round(hz / fps)) < 0.0015 && Math.Round(hz / fps) >= 1;

    /// <summary>
    /// True if a refresh rate is a multiple of the frame rate's NTSC twin (24 Hz for 23.976 fps, 59.94 Hz for 60 fps):
    /// 0.1% off, one picture repeated or skipped every 1000 pictures, far smoother than 3:2 pull-down.
    /// </summary>
    public static bool NearlyFits(double hz, double fps)
    {
        double r = hz / fps, k = Math.Round(r);
        return k >= 1 && Math.Abs(r - k) / k < 0.0012;
    }

    /// <summary>
    /// The listed refresh rate (whole Hz, as Windows lists them) to use for a video, among <paramref name="listed"/>:
    /// the smallest whole multiple of the frame rate; else, if <paramref name="nearly"/>, the smallest multiple of its
    /// NTSC twin (120 Hz for 23.976 fps); null if none is listed.
    /// </summary>
    public static int? Choose(double fps, IReadOnlyCollection<int> listed, bool nearly = false)
    {
        if (Classify(fps) is not { } c) return null;
        bool ntsc = c.Ntsc ^ nearly;
        for (int k = 1; c.Base * k <= 500; k++)
        {
            // 23.976 × 5 = 119.88 Hz is listed as 119; 24 × 5 = 120 Hz as 120.
            int want = ntsc ? (int)Math.Floor(c.Base * k / 1.001) : c.Base * k;
            if (listed.Contains(want)) return want;
        }
        return null;
    }

    /// <summary>Sets the refresh rate of the display that shows the window to fit the video. Returns what it did.</summary>
    public static string Match(IntPtr hwnd, double fps)
    {
        lock (Gate) return MatchLocked(hwnd, fps);
    }

    private static string MatchLocked(IntPtr hwnd, double fps)
    {
        try
        {
            if (HdrDisplay.DeviceNameForWindow(hwnd) is not { } device) return State = "display unknown";
            if (_changed != null && !string.Equals(_changed, device, StringComparison.OrdinalIgnoreCase)) RestoreLocked();
            var current = NewDevMode();
            if (!EnumDisplaySettingsEx(device, ENUM_CURRENT_SETTINGS, ref current, 0)) return State = "display mode unknown";
            double? exact = HdrDisplay.ExactRefreshRate(device);
            string video = $"{fps:0.###} fps";
            if (Classify(fps) == null) return State = $"left at {Hz(exact, current)}: no refresh rate fits {video}";
            if (exact is { } now && Fits(now, fps)) return State = $"left at {now:0.###} Hz, which fits {video}";

            // The modes of the current resolution and colour depth, progressive.
            var listed = new HashSet<int>();
            var m = NewDevMode();
            for (int i = 0; EnumDisplaySettingsEx(device, i, ref m, 0); i++)
                if (m.PelsWidth == current.PelsWidth && m.PelsHeight == current.PelsHeight && m.BitsPerPel == current.BitsPerPel
                    && (m.DisplayFlags & DM_INTERLACED) == 0 && m.DisplayFrequency > 1)
                    listed.Add((int)m.DisplayFrequency);
            int? rate = Choose(fps, listed);
            string note = "";
            if (rate == null)
            {
                // No exact multiple: one 0.1% off (one picture repeated about every 40 s at 24 fps), unless the
                // display is already at such a rate.
                if (exact is { } now2 && NearlyFits(now2, fps))
                    return State = $"left at {now2:0.###} Hz, which nearly fits {video} (the display offers no exact multiple)";
                rate = Choose(fps, listed, nearly: true);
                note = " (nearly: the display offers no exact multiple; one picture in 1000 is repeated or skipped)";
            }
            if (rate == null)
                return State = $"left at {Hz(exact, current)}: the display offers no rate that fits {video} (offers {string.Join(", ", listed.Order())} Hz)";
            if (rate == current.DisplayFrequency && exact == null) return State = $"left at {rate} Hz";

            var target = current;
            target.DisplayFrequency = (uint)rate.Value;
            target.Fields = DM_DISPLAYFREQUENCY | DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL;
            int rc = ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, CDS_FULLSCREEN, IntPtr.Zero);
            if (rc != 0) return State = $"left at {Hz(exact, current)}: switching to {rate} Hz failed ({rc})";
            _changed = device;
            double? after = HdrDisplay.ExactRefreshRate(device);
            State = $"{Hz(exact, current)} → {Hz(after, target)} for {video}" +
                    (note.Length > 0 ? note : after is { } a && !Fits(a, fps) ? " (the display's exact rate doesn't fit)" : "");
            return State;
        }
        catch (Exception ex)
        {
            return State = $"not changed: {ex.Message}";
        }
    }

    /// <summary>Puts back the mode of the display whose refresh rate was changed (the desktop's, from the registry).</summary>
    public static void Restore()
    {
        lock (Gate) RestoreLocked();
    }

    private static void RestoreLocked()
    {
        if (_changed is not { } device) return;
        _changed = null;
        try
        {
            int rc = ChangeDisplaySettingsEx(device, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            double? now = HdrDisplay.ExactRefreshRate(device);
            State = $"restored to {(now is { } n ? $"{n:0.###} Hz" : "the desktop's rate")}";
            AppLog.Write($"refresh rate: {State} (rc={rc})");
        }
        catch (Exception ex) { AppLog.Write($"refresh rate: restore failed: {ex.Message}"); }
    }

    private static string Hz(double? exact, DevMode m) => exact is { } e ? $"{e:0.###} Hz" : $"{m.DisplayFrequency} Hz";

    // ---------------- interop ----------------

    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint CDS_FULLSCREEN = 4, DM_INTERLACED = 2;
    private const uint DM_BITSPERPEL = 0x40000, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;

    private static DevMode NewDevMode() => new() { Size = (ushort)Marshal.SizeOf<DevMode>() };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode // DEVMODEW, display fields
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string device, int mode, ref DevMode devMode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, ref DevMode devMode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, IntPtr devMode, IntPtr hwnd, uint flags, IntPtr param);
}
