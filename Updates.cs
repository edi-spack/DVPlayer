using Velopack;
using Velopack.Sources;

namespace DVPlayer;

/// <summary>
/// Keeps an installed DV Player up to date from the GitHub releases (see .github/workflows/build.yml). At startup it
/// checks for a newer release and downloads it in the background, without interrupting playback; when the window
/// closes, Velopack installs it, so the next start runs the new version. If the player is closed before the download
/// finishes, Velopack installs the downloaded version at the next start instead. A copy that wasn't installed (run
/// from publish\ or bin\) never updates. DVPLAYER_UPDATES=0 turns updates off.
/// </summary>
internal static class Updates
{
    private const string RepoUrl = "https://github.com/edi-spack/DVPlayer";
    private static UpdateManager? _manager;

    public static void CheckInBackground()
    {
        if (Environment.GetEnvironmentVariable("DVPLAYER_UPDATES") == "0") return;
        try
        {
            // Stable releases only: the FFmpeg build dependency is published as a pre-release.
            var manager = new UpdateManager(new GithubSource(RepoUrl, accessToken: null, prerelease: false));
            if (!manager.IsInstalled) return;
            _manager = manager;
            _ = Task.Run(async () =>
            {
                try
                {
                    var update = await manager.CheckForUpdatesAsync();
                    if (update == null) { AppLog.Write($"updates: {manager.CurrentVersion} is the newest"); return; }
                    AppLog.Write($"updates: downloading {update.TargetFullRelease.Version}");
                    await manager.DownloadUpdatesAsync(update);
                    AppLog.Write($"updates: {update.TargetFullRelease.Version} downloaded, installs when DV Player closes");
                }
                catch (Exception e) { AppLog.Write($"updates: {e.Message}"); } // offline, rate-limited, ...
            });
        }
        catch (Exception e) { AppLog.Write($"updates: {e.Message}"); }
    }

    /// <summary>Called as the window closes: Velopack waits for the process to exit, then installs a downloaded update.</summary>
    public static void InstallDownloadedOnExit()
    {
        try
        {
            if (_manager?.UpdatePendingRestart is { } update)
            {
                AppLog.Write($"updates: installing {update.Version} after exit");
                _manager.WaitExitThenApplyUpdates(update, silent: true, restart: false);
            }
        }
        catch (Exception e) { AppLog.Write($"updates: {e.Message}"); }
    }
}
