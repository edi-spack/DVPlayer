namespace DVPlayer;

/// <summary>Opt-in diagnostics: set DVPLAYER_LOG=1 to write %TEMP%\DVPlayer.log.</summary>
internal static class AppLog
{
    private static readonly string? LogPath =
        Environment.GetEnvironmentVariable("DVPLAYER_LOG") == "1" ? Path.Combine(Path.GetTempPath(), "DVPlayer.log") : null;

    public static void Write(string message)
    {
        if (LogPath == null) return;
        try { File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"); } catch { }
    }
}
