using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TabInfo> _tabs = new();
    private ExplorerView? PrimaryView => (Tabs.SelectedItem as TabInfo)?.View;
    private ExplorerView? _secondary;
    private bool _secondaryActive;
    private ExplorerView? Current => _secondaryActive && _secondary != null ? _secondary : PrimaryView;

    private static string? GetArg(string name)
    {
        var a = Environment.GetCommandLineArgs();
        for (int i = 1; i < a.Length - 1; i++)
            if (string.Equals(a[i], name, StringComparison.OrdinalIgnoreCase)) return a[i + 1];
        return null;
    }

    private bool _noPersist;

    public MainWindow()
    {
        InitializeComponent();
        PreviewMouseDown += CloseSuggestOnOutsideClick;
        string? pos = GetArg("--pos");
        if (pos != null)
        {
            var xy = pos.Split(',');
            if (xy.Length == 2 && double.TryParse(xy[0], out double px) && double.TryParse(xy[1], out double py))
            {
                double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = Math.Max(0, px / scale - 60);
                Top = Math.Max(0, py / scale - 20);
            }
        }
        Tabs.ItemsSource = _tabs;
        Settings.FavoritesChanged += UpdateFavButton;
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);
        PreviewBtn.IsChecked = Settings.PreviewVisible;
        DetailsBtn.IsChecked = Settings.Current.DetailsVisible;
        ShellButtons.Visibility = Settings.Current.ShowShellButtons ? Visibility.Visible : Visibility.Collapsed;
        HiddenBtn.IsChecked = AppSettings.ShowHidden;
        FontSize = Settings.Current.FontSize;
        UndoManager.Changed += UpdateUndoButtons;
        UpdateUndoButtons();
        ThemeManager.Changed += OnThemeChanged;
        OnThemeChanged();
        Loaded += (_, _) =>
        {
            Tabs.ApplyTemplate();
            if (Tabs.Template.FindName("AddTabButton", Tabs) is Button add)
                add.Click += (_, _) => NewTab(NewTabPath());

            if (Tabs.Template.FindName("TabScroll", Tabs) is ScrollViewer sv)
            {
                _tabScroll = sv;
                sv.PreviewMouseWheel += (_, e) =>
                {
                    sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
                    e.Handled = true;
                };
                Tabs.SizeChanged += (_, _) => FitTabScroll();
                FitTabScroll();
            }

            RestoreTabs();
            StartUpdateChecks();
        };
        Closing += (_, _) => { PersistTabs(); Current?.CaptureColumnWidths(); };
    }

    // ───────────────────────── Updates ─────────────────────────

    private Updater.Offer? _offer;
    private bool _updateLoopStarted;

    /// <summary>
    /// Background check for a newer version on the website: at most once every 2 hours (also across restarts), on a thread of its own so the
    /// start of the program is not slowed down. A newer version shows the green Update button; nothing pops up.
    /// </summary>
    private void StartUpdateChecks()
    {
        // not in a window that was made by dragging a tab out of another window
        if (_updateLoopStarted || GetArg("--tab") != null) return;
        _updateLoopStarted = true;
        var d = Settings.Current;
        if (d.CheckUpdates && d.PendingUpdateStamp != "" && d.PendingUpdateSha != "")
        {
            // an update found earlier: show the button at once, without waiting for the network
            var pending = new Updater.Offer(d.PendingUpdateStamp, d.PendingUpdateSha);
            if (Updater.IsNewer(pending)) ShowUpdateButton(pending);
        }
        _ = Task.Run(UpdateLoop);
    }

    private async Task UpdateLoop()
    {
        await Task.Delay(TimeSpan.FromSeconds(4)); // the program is up first
        while (true)
        {
            var wait = TimeSpan.FromMinutes(5);
            var d = Settings.Current;
            if (d.CheckUpdates)
            {
                var due = d.LastUpdateCheck + Updater.CheckInterval - DateTime.UtcNow;
                if (due <= TimeSpan.Zero)
                {
                    bool ok = await CheckOnceAsync();
                    wait = ok ? Updater.CheckInterval : TimeSpan.FromMinutes(15); // no network: try again sooner
                }
                else wait = due < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : due;
            }
            await Task.Delay(wait);
        }
    }

    /// <summary>One look at the website. Returns false when the website could not be reached.</summary>
    private async Task<bool> CheckOnceAsync()
    {
        var (offer, error) = await Updater.FetchLatestAsync(); // network on the calling (background) thread
        if (error != null || offer == null) return false;
        await Dispatcher.InvokeAsync(() =>
        {
            bool newer = Updater.IsNewer(offer);
            Settings.Update(s =>
            {
                s.LastUpdateCheck = DateTime.UtcNow;
                s.PendingUpdateStamp = newer ? offer.Stamp : "";
                s.PendingUpdateSha = newer ? offer.Sha256 : "";
            });
            if (newer) ShowUpdateButton(offer); else HideUpdateButton();
        });
        return true;
    }

    private void ShowUpdateButton(Updater.Offer offer)
    {
        _offer = offer;
        UpdateBtn.Content = "Update";
        UpdateBtn.IsEnabled = true;
        UpdateBtn.Visibility = Visibility.Visible;
    }

    private void HideUpdateButton()
    {
        _offer = null;
        UpdateBtn.Visibility = Visibility.Collapsed;
    }

    /// <summary>Tools > Check for updates…: ask the website right now (ignores the 2-hour limit).</summary>
    private async Task CheckForUpdateNowAsync()
    {
        var (offer, error) = await Updater.FetchLatestAsync();
        if (error != null || offer == null)
        {
            MessageBox.Show(this, "Couldn't check for updates.\n\n" + error, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        bool newer = Updater.IsNewer(offer);
        Settings.Update(s =>
        {
            s.LastUpdateCheck = DateTime.UtcNow;
            s.PendingUpdateStamp = newer ? offer.Stamp : "";
            s.PendingUpdateSha = newer ? offer.Sha256 : "";
        });
        if (newer)
        {
            ShowUpdateButton(offer);
            MessageBox.Show(this, "A newer version is available. Click the green Update button at the top right to install it.", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            HideUpdateButton();
            MessageBox.Show(this, "You have the latest version.", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void UpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        var offer = _offer;
        if (offer == null) return;
        UpdateBtn.IsEnabled = false;
        UpdateBtn.Content = "Downloading…";
        try
        {
            var progress = new Progress<double>(p => UpdateBtn.Content = $"Downloading {p:0}%");
            await Updater.DownloadAndStartAsync(offer, progress);
            UpdateBtn.Content = "Installing…";
            Application.Current.Shutdown(); // the installer replaces the files; the program starts again by itself afterwards
        }
        catch (Exception ex)
        {
            UpdateBtn.Content = "Update";
            UpdateBtn.IsEnabled = true;
            MessageBox.Show(this, "Couldn't download or start the update.\n\n" + ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────────────────── Tabbladen ─────────────────────────

    private void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object s, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWin_Click(object s, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? s, EventArgs e)
    {
        bool max = WindowState == WindowState.Maximized;
        // A maximized window with a custom frame overshoots the screen by the (invisible) resize border.
        Root.Margin = max ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        MaxBtn.Content = max ? "\uE923" : "\uE922";
    }

    private void OnThemeChanged()
    {
        bool dark = Settings.DarkMode;
        ThemeBtn.Tag = dark ? "\uE706" : "\uE708";
        ThemeBtn.ToolTip = dark ? "Switch to light mode" : "Switch to dark mode";
        var h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero) Native.UseDarkTitleBar(h, dark);
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        Settings.SetDarkMode(!Settings.DarkMode);
        ThemeManager.Apply(Settings.DarkMode);
    }

    // ───────────────────────── Breadcrumb ─────────────────────────

    private void Crumbs_MouseUp(object sender, MouseButtonEventArgs e)
    {
        AddressBox.Focus();
        Keyboard.Focus(AddressBox);
    }

    private void AddCrumb(string text, string path)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("CrumbButton"), ToolTip = path == "" ? "This PC" : path };
        b.Click += (_, _) => Current?.Navigate(path);
        CrumbPanel.Children.Add(b);
    }

    private void AddSeparator(string parentPath)
    {
        var b = new Button
        {
            Content = "\uE76C",
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 9,
            Width = 12,
            Style = (Style)FindResource("CrumbButton"),
            Padding = new Thickness(0),
            ToolTip = "Show folders"
        };
        b.Click += (_, _) => ShowSubfolders(b, parentPath);
        CrumbPanel.Children.Add(b);
    }

    private void BuildRemoteCrumbs(string path)
    {
        var (name, rp) = RemoteManager.Split(path);
        string scheme = path[..path.IndexOf("://", StringComparison.Ordinal)];
        string cur = $"{scheme}://{name}/";
        AddSeparator("");
        AddCrumb(name, cur);
        foreach (var seg in rp.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            AddSeparator(cur);
            cur = RemoteManager.Combine(cur, seg);
            AddCrumb(seg, cur);
        }
        Dispatcher.BeginInvoke(() => CrumbScroll.ScrollToRightEnd(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async void ShowRemoteSubfolders(Button anchor, string parentUrl)
    {
        try
        {
            var list = (await RemoteManager.ListAsync(parentUrl)).Where(e => e.IsDir).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).Take(200).ToList();
            var items = list.Select(e => (e.Name, (Action)(() => Current?.Navigate(RemoteManager.Combine(parentUrl, e.Name))))).ToList();
            if (items.Count == 0) items.Add(("(no folders)", () => { }));
            ShowMenu(anchor, items.ToArray());
        }
        catch (Exception ex) { MessageBox.Show(this, RemoteDialog.Describe(ex), "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ShowSubfolders(Button anchor, string parentPath)
    {
        if (RemoteManager.IsRemote(parentPath)) { ShowRemoteSubfolders(anchor, parentPath); return; }
        var entries = new List<(string Text, Action Do)>();
        try
        {
            if (parentPath == "")
                foreach (var d in DriveInfo.GetDrives()) entries.Add((d.Name, () => Current?.Navigate(d.Name)));
            else
            {
                var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = AppSettings.ShowHidden ? 0 : FileAttributes.Hidden | FileAttributes.System };
                foreach (var dir in new DirectoryInfo(parentPath).EnumerateDirectories("*", opts).Take(200))
                {
                    string full = dir.FullName;
                    entries.Add((dir.Name, () => Current?.Navigate(full)));
                }
            }
        }
        catch { }
        if (entries.Count == 0) entries.Add(("(no folders)", () => { }));
        ShowMenu(anchor, entries.ToArray());
    }

    private void BuildCrumbs(string path)
    {
        CrumbPanel.Children.Clear();
        AddCrumb("This PC", "");
        if (RemoteManager.IsRemote(path)) { BuildRemoteCrumbs(path); return; }
        if (path != "")
        {
            string root = Path.GetPathRoot(path) ?? "";
            if (root != "")
            {
                AddSeparator("");
                AddCrumb(root.StartsWith(@"\\") || ShellInfo.IsNetwork(root) ? root.TrimEnd('\\') : ShellInfo.DisplayName(root), root);
                string cur = root;
                foreach (var seg in path.Substring(root.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    AddSeparator(cur);
                    cur = Path.Combine(cur, seg);
                    AddCrumb(seg, cur);
                }
            }
        }
        Dispatcher.BeginInvoke(() => CrumbScroll.ScrollToRightEnd(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private ScrollViewer? _tabScroll;

    /// <summary>Tab strip scrolls when the tabs don't fit; the + button stays visible next to it.</summary>
    private void FitTabScroll()
    {
        if (_tabScroll != null) _tabScroll.MaxWidth = Math.Max(100, Tabs.ActualWidth - 60);
    }

    private void RestoreTabs()
    {
        string? tabArg = GetArg("--tab");
        if (tabArg != null)
        {
            // a window of its own (torn-off tab, or an administrator window): don't touch the saved tabs
            _noPersist = true;
            NewTab(tabArg);
            return;
        }
        string[] args = Environment.GetCommandLineArgs();
        bool wantDual = Settings.Current.DualPane;
        string secondaryPath = Settings.Current.SecondaryPath;
        var saved = Settings.Current.RestoreTabs
            ? Settings.SavedTabs.Where(p => p == "" || Directory.Exists(p)).ToList()
            : new List<string>();
        int selected = Math.Min(Settings.SavedSelectedTab, saved.Count - 1);

        _restoring = true;
        foreach (var p in saved) NewTab(p);
        string? startArg = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
        if (startArg != null) NewTab(DefaultExplorer.NormalizeStartPath(startArg));
        else if (_tabs.Count == 0) NewTab(StartFolder());
        else Tabs.SelectedIndex = Math.Max(0, selected);
        _restoring = false;
        PersistTabs();
        if (wantDual) SetDual(true, secondaryPath.Length > 0 && Directory.Exists(secondaryPath) ? secondaryPath : null);
    }

    /// <summary>A folder handed over by another Fonzieplorer process (Windows opened it): a new tab, window to the front.</summary>
    public void OpenPathFromOutside(string path)
    {
        if (!Directory.Exists(path)) return;
        NewTab(path);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;   // makes sure it really comes to the front
    }

    private static string StartFolder()
    {
        string s = Settings.Current.StartFolder;
        return !string.IsNullOrWhiteSpace(s) && Directory.Exists(s) ? s : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    private string NewTabPath() => Settings.Current.NewTabMode switch
    {
        1 => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        2 => Current?.CurrentPath ?? "",
        _ => ""
    };

    private bool _restoring;

    private void PersistTabs()
    {
        if (_noPersist || _restoring || _tabs.Count == 0) return;
        Settings.SaveTabs(_tabs.Select(t => t.View.CurrentPath), Math.Max(0, Tabs.SelectedIndex));
        Settings.Update(d => { d.DualPane = _secondary != null; if (_secondary != null) d.SecondaryPath = _secondary.CurrentPath; });
    }

    private void NewTab(string path)
    {
        CrashReporter.Note("New tab");
        var view = new ExplorerView();
        var info = new TabInfo { View = view, Title = "Loading…" };
        view.Navigated += v =>
        {
            info.Title = v.Title;
            info.Icon = v.TabIcon;
            if (Current == v) UpdateNav();
            PersistTabs();
        };
        view.SelectionStateChanged += v => { if (Current == v) UpdateButtons(); };
        view.OpenInNewTab += NewTab;
        view.RemoteAdminRequested += OnRemoteAdmin;
        view.PreviewMaximizedChanged += _ => ApplyFullscreenPreview();
        view.PreviewMouseDown += (_, _) => SetActivePane(view);
        view.GotKeyboardFocus += (_, _) => SetActivePane(view);
        _tabs.Add(info);
        Tabs.SelectedItem = info;
        view.Navigate(path);
        PersistTabs();
    }

    private void CloseTab(TabInfo info)
    {
        CrashReporter.Note("Close tab");
        int idx = _tabs.IndexOf(info);
        if (idx < 0) return;
        _tabs.Remove(info);
        info.View.Close();
        PersistTabs();
        if (_tabs.Count == 0) { Close(); return; }
        Tabs.SelectedIndex = Math.Min(idx, _tabs.Count - 1);
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TabInfo info) CloseTab(info);
        e.Handled = true;
    }

    // ───────────────────────── Tab drag: reorder or tear off ─────────────────────────

    private TabInfo? _dragTab;
    private Point _dragStart;

    private static T? FindUp<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void Tabs_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragTab = null;
        var d = e.OriginalSource as DependencyObject;
        if (FindUp<Button>(d) != null) return;
        if (FindUp<TabItem>(d)?.DataContext is TabInfo info)
        {
            _dragTab = info;
            _dragStart = e.GetPosition(Tabs);
            // keep receiving mouse moves even when a fast drag leaves the tab bar (otherwise the drag never starts)
            Mouse.Capture(Tabs, CaptureMode.SubTree);
        }
    }

    private void EndTabDrag()
    {
        _dragTab = null;
        if (Mouse.Captured == Tabs) Mouse.Capture(null);
    }

    private void Tabs_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTab == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(Tabs);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var info = _dragTab;
        EndTabDrag();
        var eff = DragDrop.DoDragDrop(Tabs, new DataObject("FonzieTab", info), DragDropEffects.Move);
        TearOff(info);
    }

    private void Tabs_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("FonzieTab") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Tabs_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("FonzieTab")) return;
        e.Handled = true;
        var info = (TabInfo)e.Data.GetData("FonzieTab");
        int oldIdx = _tabs.IndexOf(info);
        int newIdx = FindUp<TabItem>(e.OriginalSource as DependencyObject)?.DataContext is TabInfo t ? _tabs.IndexOf(t) : _tabs.Count - 1;
        if (oldIdx < 0 || newIdx < 0 || oldIdx == newIdx) return;
        _tabs.Move(oldIdx, newIdx);
        Tabs.SelectedItem = info;
        PersistTabs();
    }

    private void TabMenu(TabInfo info, FrameworkElement anchor)
    {
        var items = new List<(string, Action)>
        {
            ("Duplicate tab", () => NewTab(info.View.CurrentPath)),
            ("Move to new window", () => { if (_tabs.Count > 1) OpenInNewWindow(info, null); }),
            ("Close other tabs", () => { foreach (var t in _tabs.Where(t => t != info).ToList()) CloseTab(t); }),
            ("Close tab", () => CloseTab(info)),
        };
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (text, act) in items)
        {
            var mi = new MenuItem { Header = text, IsEnabled = !(text == "Move to new window" && _tabs.Count < 2) };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private void OpenInNewWindow(TabInfo info, Native.POINT? at)
    {
        if (_tabs.Count < 2) return;
        string path = info.View.CurrentPath;
        string arg = path == "" ? "This PC" : path.TrimEnd('\\');
        string pos = at is Native.POINT p ? $" --pos {p.X},{p.Y}" : "";
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? "", $"--tab \"{arg}\"{pos}") { UseShellExecute = true });
            CloseTab(info);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    /// <summary>The tab was dropped outside the tab bar: open it in a window of its own.</summary>
    private void TearOff(TabInfo info)
    {
        if (_tabs.Count < 2) return;
        Native.GetCursorPos(out var pt);
        var tl = Tabs.PointToScreen(new Point(0, 0));
        var br = Tabs.PointToScreen(new Point(Tabs.ActualWidth, Tabs.ActualHeight));
        if (pt.X >= tl.X - 20 && pt.X <= br.X + 20 && pt.Y >= tl.Y - 30 && pt.Y <= br.Y + 30) return; // still on the tab bar
        OpenInNewWindow(info, pt);
    }

    private void Tabs_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // the menu opens on mouse-up (a menu opened on mouse-down is closed again by that mouse-up)
        if (FindUp<TabItem>(e.OriginalSource as DependencyObject) is { DataContext: TabInfo })
            e.Handled = true;
    }

    private void Tabs_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) EndTabDrag();
        if (e.ChangedButton == MouseButton.Right && FindUp<TabItem>(e.OriginalSource as DependencyObject) is { DataContext: TabInfo rti } tabItem)
        {
            e.Handled = true;
            TabMenu(rti, tabItem);
            return;
        }
        if (e.ChangedButton != MouseButton.Middle) return;
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null && d is not TabItem)
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        if (d is TabItem ti && ti.DataContext is TabInfo info) { CloseTab(info); e.Handled = true; }
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs) return;
        _secondaryActive = false;
        ViewHost.Content = PrimaryView;
        ApplyFullscreenPreview();
        UpdateActiveHighlight();
        UpdateNav();
        PersistTabs();
        if (Tabs.SelectedItem != null)
            Dispatcher.BeginInvoke(() => (Tabs.ItemContainerGenerator.ContainerFromItem(Tabs.SelectedItem) as TabItem)?.BringIntoView(),
                System.Windows.Threading.DispatcherPriority.Loaded);
        Current?.FocusList();
    }

    // ───────────────────────── Dual pane ─────────────────────────

    private void SetActivePane(ExplorerView v)
    {
        bool sec = v == _secondary;
        if (sec == _secondaryActive) return;
        _secondaryActive = sec;
        UpdateActiveHighlight();
        UpdateNav();
    }

    private void UpdateActiveHighlight()
    {
        void Hi(ExplorerView? v, bool active)
        {
            if (v == null) return;
            if (_secondary != null && active) v.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
            else { v.ClearValue(Control.BorderBrushProperty); v.BorderBrush = Brushes.Transparent; }
        }
        foreach (var t in _tabs) Hi(t.View, t.View == PrimaryView && !_secondaryActive);
        Hi(_secondary, _secondaryActive);
    }

    private void Dual_Click(object sender, RoutedEventArgs e) => SetDual(DualBtn.IsChecked == true);

    private void SetDual(bool on, string? path = null)
    {
        DualBtn.IsChecked = on;
        if (on && _secondary == null)
        {
            var v = new ExplorerView();
            v.SetPreviewVisible(false);
            v.SetSidebarVisible(false);
            v.Navigated += x => { if (Current == x) UpdateNav(); PersistTabs(); };
            v.SelectionStateChanged += x => { if (Current == x) UpdateButtons(); };
            v.OpenInNewTab += NewTab;
            v.RemoteAdminRequested += OnRemoteAdmin;
            v.PreviewMouseDown += (_, _) => SetActivePane(v);
            v.GotKeyboardFocus += (_, _) => SetActivePane(v);
            _secondary = v;
            SecondHost.Content = v;
            SecondCol.Width = new GridLength(1, GridUnitType.Star);
            PaneSplitter.Visibility = Visibility.Visible;
            v.Navigate(path ?? PrimaryView?.CurrentPath ?? "");
        }
        else if (!on && _secondary != null)
        {
            _secondary.Close();
            SecondHost.Content = null;
            _secondary = null;
            SecondCol.Width = new GridLength(0);
            PaneSplitter.Visibility = Visibility.Collapsed;
            _secondaryActive = false;
            UpdateNav();
        }
        UpdateActiveHighlight();
        PersistTabs();
    }

    public void ApplySettings()
    {
        ShellButtons.Visibility = Settings.Current.ShowShellButtons ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in _tabs) t.View.SetViewMode(Settings.Current.ViewMode);
        _secondary?.SetViewMode(Settings.Current.ViewMode);
    }

    // ───────────────────────── Tools ─────────────────────────

    private void OpenVsCode()
    {
        try { Process.Start(new ProcessStartInfo("cmd.exe", $"/c code \"{WorkDir()}\"") { UseShellExecute = false, CreateNoWindow = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OpenWith()
    {
        var sel = Current?.GetSelectedPaths();
        if (sel == null || sel.Count != 1 || Directory.Exists(sel[0]))
        {
            MessageBox.Show(this, "Select one file first.", "Open with", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        RunTool("rundll32.exe", $"shell32.dll,OpenAs_RunDLL \"{sel[0]}\"");
    }

    private void CopyPath()
    {
        var sel = Current?.GetSelectedPaths();
        string text = sel is { Count: > 0 } ? string.Join("\r\n", sel) : (Current?.CurrentPath ?? "");
        if (text == "") return;
        try { Clipboard.SetText(text); } catch { }
    }

    internal void RefreshSidebars()
    {
        foreach (var t in _tabs) t.View.RefreshSidebar();
        _secondary?.RefreshSidebar();
    }

    private void OnRemoteAdmin(string action, RemoteProfile? p)
    {
        if (action == "delete" && p != null)
        {
            var r = MessageBox.Show(this, $"Delete the connection '{p.Name}'?\n\nThe saved login is removed from this PC. Files on the server are not touched.",
                "Delete connection", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (r != MessageBoxResult.Yes) return;
            RemoteManager.Disconnect(p.Name);
            Settings.Update(d => d.Remotes.Remove(p));
            RefreshSidebars();
            return;
        }
        var dlg = new RemoteDialog(action == "edit" ? p : null) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;
        var res = dlg.Result;
        if (p != null) RemoteManager.Disconnect(p.Name);
        Settings.Update(d =>
        {
            int i = p == null ? -1 : d.Remotes.IndexOf(p);
            if (i >= 0) d.Remotes[i] = res; else d.Remotes.Add(res);
        });
        RefreshSidebars();
    }

    private void TransferToOther(bool move)
    {
        var src = Current;
        var dst = src == _secondary ? PrimaryView : _secondary;
        if (src == null || dst == null || dst.CurrentPath == "") return;
        var paths = src.GetSelectedPaths();
        if (paths.Count == 0) return;
        dst.TransferInto(paths, dst.CurrentPath, move);
        src.Refresh();
    }

    private void Tools_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<(string, Action)>
        {
            ("Keyboard shortcuts (F1)", () => new ShortcutsWindow { Owner = this }.Show()),
            ("Open folder in VS Code", OpenVsCode),
            ("Open selected file with…", OpenWith),
            ("Copy path", CopyPath),
        };
        if (_secondary != null)
        {
            items.Add(("Copy selection to other pane", () => TransferToOther(false)));
            items.Add(("Move selection to other pane", () => TransferToOther(true)));
        }
        items.Add(("Info", () => new AboutWindow { Owner = this }.ShowDialog()));
        items.Add(("Check for updates…", () => _ = CheckForUpdateNowAsync()));
        items.Add(("Settings…", () => { new SettingsWindow { Owner = this }.ShowDialog(); }));
        ShowMenu((Button)sender, items.ToArray());
    }

    // ───────────────────────── Status van knoppen ─────────────────────────

    private void UpdateNav()
    {
        var v = Current;
        if (v == null) return;
        SyncSearchBox();
        _suppressSuggest = true;
        AddressBox.Text = v.IsThisPc ? "This PC" : v.CurrentPath;
        _suppressSuggest = false;
        UpdateFavButton();
        BuildCrumbs(v.CurrentPath);
        BackBtn.IsEnabled = v.CanBack;
        FwdBtn.IsEnabled = v.CanForward;
        UpBtn.IsEnabled = v.CanUp;
        Title = v.Title + " - Fonzieplorer";
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var v = Current;
        if (v == null) return;
        int n = v.SelectedCount;
        NewFolderBtn.IsEnabled = !v.IsThisPc;
        PasteBtn.IsEnabled = !v.IsThisPc;
        CutBtn.IsEnabled = CopyBtn.IsEnabled = DeleteBtn.IsEnabled = n > 0;
        RenameBtn.IsEnabled = n == 1;
    }

    // ───────────────────────── Navigatie ─────────────────────────

    private void Back_Click(object s, RoutedEventArgs e) => Current?.GoBack();
    private void Forward_Click(object s, RoutedEventArgs e) => Current?.GoForward();
    private void Up_Click(object s, RoutedEventArgs e) => Current?.GoUp();
    private void Refresh_Click(object s, RoutedEventArgs e) => Current?.Refresh();

    private bool _suppressSuggest;

    private void AddressBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        Crumbs.Visibility = Visibility.Collapsed;
        AddressBox.SelectAll();
        ShowSuggestions(false);
    }

    /// <summary>Klik ergens anders in het venster = history inklappen (zoals Esc), ook op niet-focusbare plekken.</summary>
    private void CloseSuggestOnOutsideClick(object sender, MouseButtonEventArgs e)
    {
        if (!SuggestPopup.IsOpen && !AddressBox.IsKeyboardFocusWithin) return;
        for (DependencyObject? d = e.OriginalSource as DependencyObject; d != null;
             d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d == AddressBox || d == SuggestList) return;
        SuggestPopup.IsOpen = false;
        if (AddressBox.IsKeyboardFocusWithin) Keyboard.ClearFocus();
    }

    private void AddressBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SuggestPopup.IsOpen = false;
        Crumbs.Visibility = Visibility.Visible;
    }

    private void AddressBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressSuggest && AddressBox.IsKeyboardFocused) ShowSuggestions(true);
    }

    /// <summary>Laatste 10 paden (zonder dubbelen); bij typen gefilterd op de getypte tekst.</summary>
    private void ShowSuggestions(bool filter)
    {
        string text = AddressBox.Text.Trim();
        var items = Settings.Recent
            .Where(p => !filter || text.Length == 0 || p.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Take(10).ToList();
        SuggestList.ItemsSource = items;
        SuggestList.SelectedIndex = -1;
        SuggestPopup.IsOpen = items.Count > 0;
    }

    private void SuggestList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListBoxItem)
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        if (d is ListBoxItem { Content: string path })
        {
            SuggestPopup.IsOpen = false;
            Current?.Navigate(path);
            Current?.FocusList();
        }
    }

    private void AddressBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((e.Key == Key.Down || e.Key == Key.Up) && SuggestPopup.IsOpen && SuggestList.Items.Count > 0)
        {
            int n = SuggestList.Items.Count;
            int i = SuggestList.SelectedIndex;
            i = e.Key == Key.Down ? (i + 1) % n : (i <= 0 ? n - 1 : i - 1);
            SuggestList.SelectedIndex = i;
            _suppressSuggest = true;
            AddressBox.Text = (string)SuggestList.SelectedItem;
            AddressBox.CaretIndex = AddressBox.Text.Length;
            _suppressSuggest = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Down && !SuggestPopup.IsOpen)
        {
            ShowSuggestions(false);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            SuggestPopup.IsOpen = false;
            Current?.Navigate(AddressBox.Text);
            Current?.FocusList();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (SuggestPopup.IsOpen) { SuggestPopup.IsOpen = false; e.Handled = true; return; }
            UpdateNav();
            Current?.FocusList();
            e.Handled = true;
        }
    }

    private void Fav_Click(object sender, RoutedEventArgs e)
    {
        var p = Current?.CurrentPath;
        if (!string.IsNullOrEmpty(p)) Settings.ToggleFavorite(p);
    }

    private void UpdateFavButton()
    {
        string p = Current?.CurrentPath ?? "";
        bool fav = Settings.IsFavorite(p);
        FavBtn.Tag = fav ? "" : "";
        FavBtn.ToolTip = fav ? "Remove from favorites" : "Add this folder to favorites";
        FavBtn.IsEnabled = p != "";
    }

    // If the focus is not inside a folder view (e.g. right after a refresh), still handle its shortcuts.
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.OriginalSource is TextBox) return;
        Current?.ProcessKey(e);
    }

    /// <summary>While the preview fills the window, the navigation and command bars are hidden too.</summary>
    private void ApplyFullscreenPreview()
    {
        var vis = PrimaryView?.PreviewMaximized == true ? Visibility.Collapsed : Visibility.Visible;
        NavBar.Visibility = vis;
        CmdBar.Visibility = vis;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && PrimaryView?.PreviewMaximized == true && Keyboard.FocusedElement is not TextBox)
        {
            PrimaryView.SetPreviewMaximized(false);
            e.Handled = true;
            return;
        }
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.F1) new ShortcutsWindow { Owner = this }.Show();
        else if (ctrl && key == Key.T) NewTab(NewTabPath());
        else if (ctrl && key == Key.W) { if (Tabs.SelectedItem is TabInfo t) CloseTab(t); }
        else if ((ctrl && key == Key.L) || (alt && key == Key.D)) AddressBox.Focus();
        else if (ctrl && key == Key.Tab)
        {
            if (_tabs.Count > 1)
            {
                int d = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
                Tabs.SelectedIndex = (Tabs.SelectedIndex + d + _tabs.Count) % _tabs.Count;
            }
        }
        else if (ctrl && key == Key.F) { SearchBox.Focus(); SearchBox.SelectAll(); }
        else if (ctrl && key == Key.H) { HiddenBtn.IsChecked = !HiddenBtn.IsChecked; Hidden_Click(HiddenBtn, e); }
        else return;
        e.Handled = true;
    }

    // ───────────────────────── Opdrachten ─────────────────────────

    private void NewFolder_Click(object s, RoutedEventArgs e) => Current?.NewFolder();
    private void Cut_Click(object s, RoutedEventArgs e) => Current?.CutSelected();
    private void Copy_Click(object s, RoutedEventArgs e) => Current?.CopySelected();
    private void Paste_Click(object s, RoutedEventArgs e) => Current?.Paste();
    private void Rename_Click(object s, RoutedEventArgs e) => Current?.BeginRename();
    private void Delete_Click(object s, RoutedEventArgs e) => Current?.DeleteSelected(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    private void Undo_Click(object s, RoutedEventArgs e) => Current?.UndoLast();
    private void Redo_Click(object s, RoutedEventArgs e) => Current?.RedoLast();

    private void UpdateUndoButtons()
    {
        UndoBtn.IsEnabled = UndoManager.CanUndo;
        RedoBtn.IsEnabled = UndoManager.CanRedo;
        UndoBtn.ToolTip = UndoManager.CanUndo ? $"Undo {UndoManager.UndoText} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        RedoBtn.ToolTip = UndoManager.CanRedo ? $"Redo {UndoManager.RedoText} (Ctrl+Y)" : "Redo (Ctrl+Y)";
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        bool on = DetailsBtn.IsChecked == true;
        Settings.Update(d => d.DetailsVisible = on);
        foreach (var t in _tabs) t.View.SetDetailsVisible(on);
        _secondary?.SetDetailsVisible(on);
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        bool on = PreviewBtn.IsChecked == true;
        Settings.SetPreviewVisible(on);
        foreach (var t in _tabs) t.View.SetPreviewVisible(on);
    }

    // ───────────────────────── Search ─────────────────────────

    private bool _suppressSearch;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_suppressSearch) Current?.SetFilter(SearchBox.Text);
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Current?.SearchSubfolders(SearchBox.Text); Current?.FocusList(); e.Handled = true; }
        else if (e.Key == Key.Escape) { SearchBox.Clear(); Current?.FocusList(); e.Handled = true; }
    }

    private void SyncSearchBox()
    {
        _suppressSearch = true;
        SearchBox.Text = Current?.Filter ?? "";
        _suppressSearch = false;
    }

    // ───────────────────────── View ─────────────────────────

    private void SetViewMode(int mode)
    {
        CrashReporter.Note("Switch view mode to " + mode + " (toolbar)");
        Settings.SetViewMode(mode);
        foreach (var t in _tabs) t.View.SetViewMode(mode);
    }

    private void View_Click(object sender, RoutedEventArgs e)
    {
        int m = Settings.ViewMode;
        string Mark(bool on) => on ? "✓  " : "     ";
        ShowMenu((Button)sender,
            (Mark(m == 0) + "Details", () => SetViewMode(0)),
            (Mark(m == 1) + "Medium icons", () => SetViewMode(1)),
            (Mark(m == 2) + "Large icons", () => SetViewMode(2)),
            ("Sort by name", () => Current?.SortBy("Name")),
            ("Sort by date modified", () => Current?.SortBy("Modified")),
            ("Sort by date created", () => Current?.SortBy("Created")),
            ("Sort by type", () => Current?.SortBy("Type")),
            ("Sort by size (calculates folder sizes)", () => Current?.SortBy("Size")),
            ("Calculate folder sizes", () => Current?.CalcFolderSizes()));
    }

    private void Hidden_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.ShowHidden = HiddenBtn.IsChecked == true;
        foreach (var t in _tabs) t.View.Refresh();
    }

    // ───────────────────────── CMD / PowerShell / Pc ─────────────────────────

    private string WorkDir()
    {
        string p = Current?.CurrentPath ?? "";
        return p != "" && Directory.Exists(p) ? p : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private void Launch(string exe, bool admin)
    {
        try
        {
            string dir = WorkDir();
            // An elevated process ignores the working directory (it starts in System32), so go to the folder explicitly.
            string args = exe.StartsWith("cmd", StringComparison.OrdinalIgnoreCase)
                ? $"/K pushd \"{dir}\""
                : $"-NoExit -Command \"Set-Location -LiteralPath '{dir.Replace("'", "''")}'\"";
            var psi = new ProcessStartInfo(exe, args) { WorkingDirectory = dir, UseShellExecute = true };
            if (admin) psi.Verb = "runas";
            Process.Start(psi);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { /* UAC geannuleerd */ }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Cmd_Click(object s, RoutedEventArgs e) => Launch("cmd.exe", false);
    private void Ps_Click(object s, RoutedEventArgs e) => Launch("powershell.exe", false);

    private void ShowMenu(Button anchor, params (string Text, Action Do)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (text, act) in items)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private void WinExplorer_Click(object s, RoutedEventArgs e)
    {
        string p = Current?.CurrentPath ?? "";
        RunTool("explorer.exe", p != "" ? "\"" + p + "\"" : "shell:MyComputerFolder");
    }

    private void RunTool(string exe, string args)
    {
        try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void System_Click(object sender, RoutedEventArgs e) =>
        ShowMenu((Button)sender,
            ("Add/remove programs", () => RunTool("control.exe", "appwiz.cpl")),
            ("Hardware properties", () => RunTool("control.exe", "sysdm.cpl,,2")),
            ("Network adapter properties", () => RunTool("control.exe", "ncpa.cpl")));

    private void Admin_Click(object sender, RoutedEventArgs e) =>
        ShowMenu((Button)sender,
            ("Command Prompt (CMD) as administrator", () => Launch("cmd.exe", true)),
            ("PowerShell as administrator", () => Launch("powershell.exe", true)));

    private void Power_Click(object sender, RoutedEventArgs e) =>
        ShowMenu((Button)sender,
            ("Shut down PC", () => ConfirmPower("shut down", "/s /t 0")),
            ("Restart PC", () => ConfirmPower("restart", "/r /t 0")));

    private void ConfirmPower(string what, string args)
    {
        var r = MessageBox.Show(this, $"Are you sure you want to {what} the PC?\nUnsaved work may be lost.",
            $"{char.ToUpper(what[0])}{what[1..]} PC", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (r != MessageBoxResult.Yes) return;
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", args) { CreateNoWindow = true, UseShellExecute = false });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
