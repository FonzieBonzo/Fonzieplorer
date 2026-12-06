using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

/// <summary>Shows a crash report window when something goes wrong, with a button that sends the report to the website (index.php).
/// Three cases: an error in the program (window, then continue or quit), a fatal error on another thread (window, then quit), and a crash
/// that cannot be caught at all (a native crash, for instance in a shell extension of the right-click menu): the program keeps a marker file with
/// the latest actions while it runs; when the next start finds a marker of a process that is gone and Windows logged a crash of Fonzieplorer.exe
/// in that time, the report is shown then, with the data from the Windows event log (faulting module).</summary>
internal static class CrashReporter
{
    private const int MaxCrumbs = 40;
    private static readonly object Gate = new();
    private static readonly List<string> Crumbs = new();
    private static string? _marker, _header;
    private static int _showing;
    private static int _recent;
    private static DateTime _recentSince = DateTime.MinValue;

    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Fonzieplorer");

    internal enum Mode { Handled, Fatal, Previous }

    /// <summary>Remember what the program is doing (kept in memory and in the marker file, so a crash that cannot be caught can still be explained).
    /// Keep it free of personal data: no file or folder names.</summary>
    public static void Note(string what)
    {
        try
        {
            lock (Gate)
            {
                Crumbs.Add($"{DateTime.Now:HH:mm:ss.fff} {what}");
                if (Crumbs.Count > MaxCrumbs) Crumbs.RemoveAt(0);
                WriteMarker();
            }
        }
        catch { }
    }

    /// <summary>Kind of a file for the notes: only its extension, never the name.</summary>
    public static string Kind(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "?";
        if (path.StartsWith("sftp:", StringComparison.OrdinalIgnoreCase) || path.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase)) path = path.TrimEnd('/');
        string e = Path.GetExtension(path);
        return e.Length > 0 && e.Length <= 10 ? e.ToLowerInvariant() : "no extension";
    }

    private static void WriteMarker()
    {
        if (_marker == null || _header == null) return;
        File.WriteAllLines(_marker, new[] { _header }.Concat(Crumbs));
    }

    /// <summary>Normal end of the program: the marker goes away, so the next start does not think it crashed.</summary>
    public static void CleanExit()
    {
        try { if (_marker != null) File.Delete(_marker); } catch { }
        _marker = null;
    }

    public static void Start(Application app)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var p = Process.GetCurrentProcess();
            _marker = Path.Combine(Dir, $"running-{p.Id}.flag");
            _header = $"{p.Id}|{p.StartTime.ToUniversalTime():o}|{Updater.CurrentStamp ?? "development build"}";
            Note("Program started");
        }
        catch { }

        app.DispatcherUnhandledException += (_, e) => { e.Handled = true; Handle(e.Exception, fatal: false); };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Handle(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()), fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            var b = e.Exception.GetBaseException();
            Note($"Background task error: {b.GetType().Name}: {b.Message}");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanExit();
        app.SessionEnding += (_, _) => CleanExit();
    }

    private static void Handle(Exception ex, bool fatal)
    {
        if (Interlocked.Exchange(ref _showing, 1) == 1)
        {
            Note($"Another error while the report window was open: {ex.GetType().Name}");
            if (fatal) Thread.Sleep(Timeout.Infinite);   // the window on the other thread decides what happens
            return;
        }
        try
        {
            var now = DateTime.UtcNow;
            if ((now - _recentSince).TotalSeconds > 30) { _recent = 0; _recentSince = now; }
            _recent++;
            Note($"ERROR {ex.GetType().Name}");

            // Many errors in a row: do not offer to continue, the program is not in a good state
            var mode = fatal || _recent > 3 ? Mode.Fatal : Mode.Handled;
            string report = Build(fatal ? "Fatal error" : "Error in the program", ex.ToString(), null, null);
            bool cont = ShowWindow(mode, "Fonzieplorer ran into a problem", report);
            if (cont && mode == Mode.Handled) return;
        }
        catch { /* the report window itself failed: just stop */ }
        finally { Interlocked.Exchange(ref _showing, 0); }
        CleanExit();
        Environment.Exit(1);
    }

    /// <summary>Tools > Test crash report…: throws a harmless error on the UI thread, so the real report window (and Send) can be tried.</summary>
    public static void TestReport()
    {
        Application.Current.Dispatcher.BeginInvoke((Action)(() => throw new InvalidOperationException("Test error (Tools > Test crash report)")));
    }

    /// <summary>At startup: was the previous session ended by a crash that nobody could catch? Then show a report with what Windows logged.</summary>
    public static void CheckPreviousSession()
    {
        var app = Application.Current;
        Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(Dir)) return;
                string[]? bestLines = null;
                DateTime bestStart = default, bestWrite = DateTime.MinValue;
                foreach (string f in Directory.GetFiles(Dir, "running-*.flag"))
                {
                    if (string.Equals(f, _marker, StringComparison.OrdinalIgnoreCase)) continue;
                    string[] lines;
                    try { lines = File.ReadAllLines(f); } catch { continue; }
                    var h = lines.Length > 0 ? lines[0].Split('|') : Array.Empty<string>();
                    if (h.Length < 3 || !int.TryParse(h[0], out int pid) || !DateTime.TryParse(h[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var start))
                    { try { File.Delete(f); } catch { } continue; }
                    if (IsAlive(pid, start)) continue;   // another Fonzieplorer window that is still running
                    DateTime w = File.GetLastWriteTimeUtc(f);
                    try { File.Delete(f); } catch { }
                    if (w > bestWrite) { bestWrite = w; bestLines = lines; bestStart = start.ToUniversalTime(); }
                }
                if (bestLines == null) { Note("check: no old marker"); return; }

                // Only when Windows really logged a crash of this program: a killed process or a power failure is not worth a report
                string events = FindCrashEvents(bestStart);
                if (events.Length == 0) { Note("check: no matching event"); return; }

                string version = bestLines[0].Split('|')[2];
                string detail = "Windows event log (Application Error / .NET Runtime):\n" + events;
                string report = Build("The previous session ended unexpectedly", detail, bestLines.Skip(1), version);
                app?.Dispatcher.BeginInvoke(() =>
                {
                    try { ShowWindow(Mode.Previous, "Fonzieplorer closed unexpectedly last time", report); } catch (Exception ex) { Note("Crash window failed: " + ex); }
                });
            }
            catch (Exception ex) { Note("Crash check failed: " + ex.Message); }
        });
    }

    private static bool IsAlive(int pid, DateTime startUtc)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            return Math.Abs((p.StartTime.ToUniversalTime() - startUtc.ToUniversalTime()).TotalSeconds) < 5;
        }
        catch { return false; }
    }

    private static string FindCrashEvents(DateTime startUtc)
    {
        try
        {
            long ms = (long)(DateTime.UtcNow - startUtc).TotalMilliseconds + 120_000;
            var psi = new ProcessStartInfo("wevtutil.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            psi.ArgumentList.Add("qe");
            psi.ArgumentList.Add("Application");
            psi.ArgumentList.Add($"/q:*[System[(Provider[@Name='Application Error'] or Provider[@Name='.NET Runtime']) and TimeCreated[timediff(@SystemTime)<={ms}]]]");
            psi.ArgumentList.Add("/c:20");
            psi.ArgumentList.Add("/f:text");
            psi.ArgumentList.Add("/rd:true");
            using var p = Process.Start(psi);
            if (p == null) return "";
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } return ""; }
            string all = read.Result;
            var sb = new StringBuilder();
            int n = 0;
            foreach (string chunk in all.Split("Event[", StringSplitOptions.RemoveEmptyEntries))
            {
                if (!chunk.Contains("Fonzieplorer", StringComparison.OrdinalIgnoreCase)) continue;
                string c = chunk.Trim();
                sb.AppendLine("Event[" + (c.Length > 2500 ? c[..2500] + " ..." : c));
                sb.AppendLine();
                if (++n == 2) break;
            }
            return sb.ToString().Trim();
        }
        catch { return ""; }
    }

    private static string Build(string kind, string detail, IEnumerable<string>? crumbs, string? version)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Fonzieplorer crash report");
        sb.AppendLine($"Version: {version ?? Updater.CurrentStamp ?? "development build"}");
        sb.AppendLine($"Reported: {DateTime.Now:yyyy-MM-dd HH:mm:ss} local ({DateTime.UtcNow:HH:mm:ss} UTC)");
        sb.AppendLine($"System: {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"What: {kind}");
        sb.AppendLine();
        sb.AppendLine("Latest actions (oldest first):");
        List<string> list;
        if (crumbs != null) list = crumbs.ToList();
        else lock (Gate) list = Crumbs.ToList();
        if (list.Count == 0) sb.AppendLine("  (none recorded)");
        foreach (string c in list) sb.AppendLine("  " + c);
        sb.AppendLine();
        sb.AppendLine(detail);
        return Redact(sb.ToString());
    }

    /// <summary>Keep the name of the Windows user out of the report.</summary>
    private static string Redact(string s)
    {
        try
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (profile.Length > 3) s = s.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            string user = Environment.UserName;
            if (user.Length > 2) s = s.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        }
        catch { }
        return s;
    }

    /// <summary>Show the window on the UI thread if we are on it, otherwise on a thread of its own. True = the user chose to continue.</summary>
    private static bool ShowWindow(Mode mode, string headline, string report)
    {
        bool cont = false;
        void Run()
        {
            var w = new CrashWindow(mode, headline, report);
            w.ShowDialog();
            cont = w.Continue;
        }
        var app = Application.Current;
        if (app != null && app.Dispatcher.CheckAccess()) Run();
        else
        {
            var t = new Thread(() => { try { Run(); } catch { } });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
        }
        return cont;
    }

    private static readonly HttpClient Http = MakeClient();
    private static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Fonzieplorer-CrashReport");
        return c;
    }

    /// <summary>Send the report to index.php on the website. Returns null when it worked, otherwise a short error text.</summary>
    public static async Task<string?> SendAsync(string report, string note)
    {
        try
        {
            string url;
            try { url = Updater.BaseUrl + "index.php"; } catch { url = "https://easyfactuur.com/fonzieplorer/index.php"; }
            string text = (note.Trim().Length > 0 ? "Note from the user: " + Redact(note.Trim()) + "\n\n" : "") + report;
            if (text.Length > 150_000) text = text[..150_000];
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["crashreport"] = text,
                ["version"] = Updater.CurrentStamp ?? "development build"
            });
            using var resp = await Http.PostAsync(url, form);
            string body = (await resp.Content.ReadAsStringAsync()).Trim();
            if (resp.IsSuccessStatusCode && body.StartsWith("OK", StringComparison.Ordinal)) return null;
            return $"The website answered {(int)resp.StatusCode}.";
        }
        catch (Exception ex) { return "Could not reach the website: " + ex.Message; }
    }
}

/// <summary>The crash report window. Does not use the program's resources, so it also works on a thread of its own.</summary>
internal sealed class CrashWindow : Window
{
    private static readonly Brush Back = Frozen(Color.FromRgb(0x20, 0x20, 0x20));
    private static readonly Brush Panel = Frozen(Color.FromRgb(0x2B, 0x2B, 0x2B));
    private static readonly Brush Text = Frozen(Color.FromRgb(0xF0, 0xF0, 0xF0));
    private static readonly Brush Sub = Frozen(Color.FromRgb(0xA8, 0xA8, 0xA8));
    private static readonly Brush Line = Frozen(Color.FromRgb(0x44, 0x44, 0x44));
    private static readonly Brush Accent = Frozen(Color.FromRgb(0x2E, 0xA0, 0x43));
    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private readonly string _report;
    private readonly TextBox _note;
    private readonly TextBlock _status;
    private readonly Button _send;

    public bool Continue { get; private set; }

    public CrashWindow(CrashReporter.Mode mode, string headline, string report)
    {
        _report = report;
        Title = "Fonzieplorer";
        Width = 720; Height = 600; MinWidth = 520; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true; Loaded += (_, _) => Activate();
        Background = Back; Foreground = Text;
        SourceInitialized += (_, _) => { try { Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, true); } catch { } };

        var grid = new Grid { Margin = new Thickness(20, 16, 20, 16) };
        for (int i = 0; i < 6; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

        var head = new TextBlock { Text = headline, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Text };
        grid.Children.Add(head);

        var info = new TextBlock
        {
            Margin = new Thickness(0, 6, 0, 10), TextWrapping = TextWrapping.Wrap, Foreground = Sub,
            Text = "This is what went wrong and where. You can help fix it by sending this report to the developer. Only the text below is sent: " +
                   "no files, and no names of your files or folders."
        };
        Grid.SetRow(info, 1);
        grid.Children.Add(info);

        var box = new TextBox
        {
            Text = report, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12,
            Background = Panel, Foreground = Text, BorderBrush = Line, Padding = new Thickness(8), VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap
        };
        Grid.SetRow(box, 2);
        grid.Children.Add(box);

        var noteLabel = new TextBlock { Text = "What were you doing? (optional)", Margin = new Thickness(0, 12, 0, 4), Foreground = Sub };
        Grid.SetRow(noteLabel, 3);
        grid.Children.Add(noteLabel);

        _note = new TextBox
        {
            Height = 52, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Panel, Foreground = Text, BorderBrush = Line, CaretBrush = Text, Padding = new Thickness(6, 4, 6, 4)
        };
        Grid.SetRow(_note, 4);
        grid.Children.Add(_note);

        _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Sub, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
        var bottom = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(right, Dock.Right);

        _send = MakeButton("Send to the developer", true);
        _send.Click += async (_, _) => await SendClick();
        var copy = MakeButton("Copy", false);
        copy.Click += (_, _) => { try { Clipboard.SetText(_report); _status.Text = "Copied to the clipboard."; } catch { _status.Text = "Could not copy."; } };
        right.Children.Add(_send);
        right.Children.Add(copy);

        if (mode == CrashReporter.Mode.Handled)
        {
            var cont = MakeButton("Continue", false);
            cont.Click += (_, _) => { Continue = true; Close(); };
            var quit = MakeButton("Quit program", false);
            quit.Click += (_, _) => { Continue = false; Close(); };
            right.Children.Add(cont);
            right.Children.Add(quit);
        }
        else
        {
            var close = MakeButton(mode == CrashReporter.Mode.Fatal ? "Quit program" : "Close", false);
            close.Click += (_, _) => Close();
            right.Children.Add(close);
        }

        bottom.Children.Add(right);
        bottom.Children.Add(_status);
        Grid.SetRow(bottom, 5);
        grid.Children.Add(bottom);

        Content = grid;
    }

    private static Button MakeButton(string text, bool primary) => new()
    {
        Content = text, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0), MinWidth = 70,
        Background = primary ? Accent : Panel, Foreground = Text, BorderBrush = primary ? Accent : Line, IsDefault = primary
    };

    private async Task SendClick()
    {
        _send.IsEnabled = false;
        _status.Foreground = Sub;
        _status.Text = "Sending...";
        string? err = await CrashReporter.SendAsync(_report, _note.Text);
        if (err == null)
        {
            _status.Foreground = Accent;
            _status.Text = "Sent. Thank you!";
        }
        else
        {
            _status.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x80));
            _status.Text = err + " You can try again, or use Copy and mail it.";
            _send.IsEnabled = true;
        }
    }
}
