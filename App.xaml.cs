using System.Windows;

namespace Fonzieplorer;

public partial class App : Application
{
    protected override void OnExit(ExitEventArgs e)
    {
        RemoteManager.DisconnectAll();
        RemoteManager.CleanTemp();
        CrashReporter.CleanExit();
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

        CrashReporter.Start(this);
        AppSettings.ShowHidden = Settings.Current.ShowHiddenDefault;
        ThemeManager.Apply(Settings.DarkMode);
        base.OnStartup(e);
        CrashReporter.CheckPreviousSession();

        // for testing the crash report window (not mentioned anywhere in the program)
        if (e.Args.Contains("--crash-test"))
            Dispatcher.BeginInvoke((Action)(() => throw new InvalidOperationException("Test error (--crash-test)")), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (e.Args.Contains("--crash-test-native"))
            Dispatcher.BeginInvoke((Action)(() => { CrashReporter.Note("Uncatchable crash test"); Environment.FailFast("Fonzieplorer crash test (--crash-test-native)"); }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }
}
