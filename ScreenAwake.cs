using System.Runtime.InteropServices;

namespace DVPlayer;

/// <summary>
/// Keeps the display on (no dimming, no screen saver, no sleep) while a video plays, in a window or in full screen, as
/// video players and browsers do; paused or stopped, Windows' normal timeouts apply again. One request for the
/// process, held by the UI thread: <c>SetThreadExecutionState</c> requests belong to the thread that makes them.
/// </summary>
internal static class ScreenAwake
{
    private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001, EsDisplayRequired = 0x00000002;

    private static bool _on;

    /// <summary>Call from the UI thread whenever playback starts or stops.</summary>
    public static void Set(bool on)
    {
        if (on == _on) return;
        _on = on;
        uint result = SetThreadExecutionState(on ? EsContinuous | EsSystemRequired | EsDisplayRequired : EsContinuous);
        AppLog.Write(result == 0 ? "screen: could not change the keep-awake request" : on ? "screen: kept on while playing" : "screen: normal timeouts again");
    }

    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
}
