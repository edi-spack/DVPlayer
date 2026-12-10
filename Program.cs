using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Velopack;

namespace DVPlayer;

public static class Program
{
    [STAThread]
    private static void Main()
    {
        // Velopack first: when Setup.exe or the uninstaller starts the app with its hook arguments,
        // the hook runs here and the process exits before any window appears.
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => FileAssociations.Register())
            .OnAfterUpdateFastCallback(_ => FileAssociations.Register()) // the exe path can change with a new version
            .OnBeforeUninstallFastCallback(_ => FileAssociations.Unregister())
            .Run();

        // What the generated WinUI Main does.
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
    }
}

/// <summary>
/// Adds DV Player to "Open with" for video files, and to Settings > Default apps, for the current user.
/// It never takes over the default player; the user chooses that in Windows.
/// </summary>
internal static class FileAssociations
{
    private const string ProgId = "DVPlayer.Video";
    private const string AppKey = @"Software\DVPlayer";
    private const string ExeKey = @"Software\Classes\Applications\DVPlayer.exe";

    public static void Register()
    {
        string exe = Environment.ProcessPath!;
        string open = $"\"{exe}\" \"%1\"";
        var hkcu = Registry.CurrentUser;

        using (var prog = hkcu.CreateSubKey($@"Software\Classes\{ProgId}"))
        {
            prog.SetValue("", "Video (DV Player)");
            using (var icon = prog.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{exe}\",0");
            using (var command = prog.CreateSubKey(@"shell\open\command")) command.SetValue("", open);
        }
        using (var app = hkcu.CreateSubKey(ExeKey))
        {
            app.SetValue("FriendlyAppName", "DV Player");
            using (var command = app.CreateSubKey(@"shell\open\command")) command.SetValue("", open);
            using var types = app.CreateSubKey("SupportedTypes");
            foreach (var ext in MainWindow.VideoExtensions) types.SetValue(ext, "");
        }
        using (var capabilities = hkcu.CreateSubKey($@"{AppKey}\Capabilities"))
        {
            capabilities.SetValue("ApplicationName", "DV Player");
            capabilities.SetValue("ApplicationDescription", "Plays Dolby Vision and HDR video from MKV and MP4 files.");
            using var types = capabilities.CreateSubKey("FileAssociations");
            foreach (var ext in MainWindow.VideoExtensions) types.SetValue(ext, ProgId);
        }
        using (var registered = hkcu.CreateSubKey(@"Software\RegisteredApplications"))
            registered.SetValue("DV Player", $@"{AppKey}\Capabilities");
        foreach (var ext in MainWindow.VideoExtensions)
            using (var openWith = hkcu.CreateSubKey($@"Software\Classes\{ext}\OpenWithProgids"))
                openWith.SetValue(ProgId, "");

        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED: Explorer re-reads the menus
    }

    public static void Unregister()
    {
        var hkcu = Registry.CurrentUser;
        hkcu.DeleteSubKeyTree($@"Software\Classes\{ProgId}", false);
        hkcu.DeleteSubKeyTree(ExeKey, false);
        hkcu.DeleteSubKeyTree(AppKey, false);
        using (var registered = hkcu.OpenSubKey(@"Software\RegisteredApplications", true))
            registered?.DeleteValue("DV Player", false);
        foreach (var ext in MainWindow.VideoExtensions)
            using (var openWith = hkcu.OpenSubKey($@"Software\Classes\{ext}\OpenWithProgids", true))
                openWith?.DeleteValue(ProgId, false);

        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
