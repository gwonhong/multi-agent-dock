using AgentDock.Core;
using Microsoft.UI.Xaml;

namespace AgentDock.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            try
            {
                File.AppendAllText(Path.Combine(AgentDockPaths.Default.LogsDir, "app.log"), $"{DateTime.Now:O} unhandled: {e.Exception}{Environment.NewLine}");
            }
            catch { }
        };
    }

    /// <summary>Shared services (DB migrated on first use).</summary>
    public static WorkspaceService Services { get; } = new(AgentDockPaths.Default);

    public static MainWindow? MainWindow { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = MainWindow = new MainWindow();
        _window.Activate();
    }
}
