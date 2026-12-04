using System.Windows;

namespace Fonzieplorer;

public partial class App : Application
{
    protected override void OnExit(ExitEventArgs e)
    {
        RemoteManager.DisconnectAll();
        RemoteManager.CleanTemp();
        base.OnExit(e);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // used by the uninstaller: give folders back to Windows Explorer, then quit without showing anything
        if (e.Args.Contains("--restore-default-explorer"))
        {
            try { DefaultExplorer.Disable(); } catch { }
            Shutdown(0);
            return;
        }

        // A folder from Windows ("default file explorer"): open it as a tab in the program that is already running.
        bool ownWindow = e.Args.Contains("--tab");
        string? folder = e.Args.FirstOrDefault(a => !a.StartsWith("--")) is { } a0 ? DefaultExplorer.NormalizeStartPath(a0) : null;
        if (!ownWindow && folder != null && SingleInstance.TryForward(folder))
        {
            Shutdown(0);
            return;
        }
        if (!ownWindow)
            SingleInstance.StartServer(path => Dispatcher.Invoke(() => (MainWindow as MainWindow)?.OpenPathFromOutside(path)));

        AppSettings.ShowHidden = Settings.Current.ShowHiddenDefault;
        ThemeManager.Apply(Settings.DarkMode);
        base.OnStartup(e);
    }
}
