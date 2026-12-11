using Microsoft.UI.Xaml;

namespace DVPlayer;

public partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Unpackaged apps get their command line from the process, not from the launch arguments.
        var argv = Environment.GetCommandLineArgs();
        if (argv.Length >= 4 && argv[1] is "--remux" or "--mf-transcode" or "--verify" or "--probe" or "--info" or "--subs")
        {
            // Diagnostics (see RemuxTool), then quit.
            await Remux.RemuxTool.RunAsync(argv[1], argv[2], argv[3]);
            Exit();
            return;
        }
        Updates.CheckInBackground();
        _window = new MainWindow(argv.Length > 1 ? argv[1] : null);
        _window.Activate();
    }
}
