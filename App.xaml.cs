using Microsoft.UI.Xaml;

namespace DVPlayer;

public partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Unpackaged apps get their command line from the process, not from the launch arguments.
        var argv = Environment.GetCommandLineArgs();
        _window = new MainWindow(argv.Length > 1 ? argv[1] : null);
        _window.Activate();
    }
}
