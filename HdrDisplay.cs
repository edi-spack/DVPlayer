using System.Runtime.InteropServices;

namespace DVPlayer;

/// <summary>
/// Reads and switches Windows' "Use HDR" setting for one display, through the documented
/// DisplayConfigGetDeviceInfo / DisplayConfigSetDeviceInfo advanced-colour calls (the same switch as in Settings).
/// Reading is harmless; switching is a display mode change (the screen goes black for a moment), so DV Player only
/// does it when the user asks, with playback paused.
/// </summary>
internal static class HdrDisplay
{
    /// <summary>
    /// The peak brightness in nits that the display showing most of the window reports (DXGI), if HDR is on for it;
    /// null if it is off, or the display reports no peak.
    /// </summary>
    public static double? HdrPeakNits(IntPtr hwnd)
    {
        try
        {
            IntPtr monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
                using (adapter)
                    for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                        using (output)
                        {
                            using var output6 = output.QueryInterfaceOrNull<Vortice.DXGI.IDXGIOutput6>();
                            if (output6 == null) continue;
                            var d = output6.Description1;
                            if (d.Monitor != monitor) continue;
                            return d.ColorSpace == Vortice.DXGI.ColorSpaceType.RgbFullG2084NoneP2020 && d.MaxLuminance > 50 ? d.MaxLuminance : null;
                        }
        }
        catch (Exception ex)
        {
            AppLog.Write($"display peak: {ex.Message}");
        }
        return null;
    }

    /// <summary>Whether the display showing most of the window supports HDR and has it on; null if unknown.</summary>
    public static (bool Supported, bool Enabled)? StateForWindow(IntPtr hwnd)
    {
        try
        {
            if (DeviceNameForWindow(hwnd) is not { } device || !FindTarget(device, out var adapter, out uint id)) return null;
            var info = new AdvancedColorInfo { Header = Header(GET_ADVANCED_COLOR_INFO, Marshal.SizeOf<AdvancedColorInfo>(), adapter, id) };
            if (DisplayConfigGetDeviceInfo(ref info) != 0) return null;
            return ((info.Value & 1) != 0, (info.Value & 2) != 0);
        }
        catch (Exception ex)
        {
            AppLog.Write($"HDR state unknown: {ex.Message}");
            return null;
        }
    }

    /// <summary>Turns HDR on for the display showing most of the window. True if it is on afterwards.</summary>
    public static bool EnableForWindow(IntPtr hwnd)
    {
        try
        {
            if (DeviceNameForWindow(hwnd) is not { } device || !FindTarget(device, out var adapter, out uint id)) return false;
            var state = new SetAdvancedColorState { Header = Header(SET_ADVANCED_COLOR_STATE, Marshal.SizeOf<SetAdvancedColorState>(), adapter, id), Value = 1 };
            int rc = DisplayConfigSetDeviceInfo(ref state);
            AppLog.Write($"HDR on for {device}: rc={rc}");
            return rc == 0 && StateForWindow(hwnd) is { Enabled: true };
        }
        catch (Exception ex)
        {
            AppLog.Write($"HDR switch failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The exact refresh rate of a display (e.g. 24000/1001 Hz), from its active path; null if unknown.</summary>
    public static double? ExactRefreshRate(string gdiDeviceName)
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0) return null;
            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return null;
            for (int i = 0; i < pathCount; i++)
            {
                var name = new SourceDeviceName { Header = Header(GET_SOURCE_NAME, Marshal.SizeOf<SourceDeviceName>(), paths[i].SourceAdapter, paths[i].SourceId) };
                if (DisplayConfigGetDeviceInfo(ref name) != 0) continue;
                if (!string.Equals(name.ViewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                return paths[i].RefreshDen > 0 ? paths[i].RefreshNum / (double)paths[i].RefreshDen : null;
            }
        }
        catch (Exception ex) { AppLog.Write($"refresh rate unknown: {ex.Message}"); }
        return null;
    }

    /// <summary>The GDI device name of the monitor that shows most of the window.</summary>
    public static string? DeviceNameForWindow(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) ? info.Device : null;
    }

    private static bool FindTarget(string gdiDeviceName, out Luid adapter, out uint id)
    {
        adapter = default;
        id = 0;
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0) return false;
        var paths = new PathInfo[pathCount];
        var modes = new ModeInfo[modeCount];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return false;

        for (int i = 0; i < pathCount; i++)
        {
            var name = new SourceDeviceName { Header = Header(GET_SOURCE_NAME, Marshal.SizeOf<SourceDeviceName>(), paths[i].SourceAdapter, paths[i].SourceId) };
            if (DisplayConfigGetDeviceInfo(ref name) != 0) continue;
            if (!string.Equals(name.ViewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;
            adapter = paths[i].TargetAdapter;
            id = paths[i].TargetId;
            return true;
        }
        return false;
    }

    // ---------------- interop ----------------

    private const uint QDC_ONLY_ACTIVE_PATHS = 2;
    private const int GET_SOURCE_NAME = 1, GET_ADVANCED_COLOR_INFO = 9, SET_ADVANCED_COLOR_STATE = 10;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader { public int Type; public int Size; public Luid Adapter; public uint Id; }

    private static DeviceInfoHeader Header(int type, int size, Luid adapter, uint id) =>
        new() { Type = type, Size = size, Adapter = adapter, Id = id };

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo // DISPLAYCONFIG_PATH_INFO, 72 bytes
    {
        public Luid SourceAdapter; public uint SourceId; public uint SourceModeIdx; public uint SourceFlags;
        public Luid TargetAdapter; public uint TargetId; public uint TargetModeIdx; public uint OutputTechnology;
        public uint Rotation; public uint Scaling; public uint RefreshNum; public uint RefreshDen;
        public uint ScanLineOrdering; public int TargetAvailable; public uint TargetFlags;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ModeInfo { public uint InfoType; public uint Id; public Luid Adapter; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdvancedColorInfo
    {
        public DeviceInfoHeader Header;
        public uint Value; // bit 0 supported, bit 1 enabled
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SetAdvancedColorState
    {
        public DeviceInfoHeader Header;
        public uint Value; // bit 0 enable
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public int MonitorLeft, MonitorTop, MonitorRight, MonitorBottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName info);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo info);
    [DllImport("user32.dll")] private static extern int DisplayConfigSetDeviceInfo(ref SetAdvancedColorState info);
}
