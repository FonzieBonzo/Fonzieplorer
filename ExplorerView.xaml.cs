using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Fonzieplorer;

public partial class ExplorerView : UserControl
{
    private record LoadResult(List<FileItem> Items, string Free);

    private const string DummyTag = "<dummy>";

    private readonly List<string> _history = new();
    private int _pos = -1;
    private int _loadId;
    private List<FileItem> _items = new();
    private string _sortKey = "Name";
    private bool _sortDesc;
    private readonly Dictionary<string, ColHeader> _headers = new();
    private FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _refreshTimer;

    public string CurrentPath { get; private set; } = "";
    public string Title { get; private set; } = "This PC";
    public ImageSource? TabIcon { get; private set; }
    public bool CanBack => _pos > 0;
    public bool CanForward => _pos < _history.Count - 1;
    public bool CanUp => CurrentPath != "";
    public bool IsThisPc => CurrentPath == "";
    public int SelectedCount => List.SelectedItems.Count;

    /// <summary>Pad/titel/geschiedenis is gewijzigd.</summary>
    public event Action<ExplorerView>? Navigated;
    /// <summary>Selectie is gewijzigd.</summary>
    public event Action<ExplorerView>? SelectionStateChanged;
    public event Action<string>? OpenInNewTab;

    /// <summary>Rebuild the sidebar (after connecting a network drive).</summary>
    public void RefreshSidebar() => BuildSidebar();

    public ExplorerView()
    {
        InitializeComponent();

        _headers["Name"] = new ColHeader { Key = "Name", Title = "Name" };
        _headers["Modified"] = new ColHeader { Key = "Modified", Title = "Date modified" };
        _headers["Type"] = new ColHeader { Key = "Type", Title = "Type" };
        _headers["Size"] = new ColHeader { Key = "Size", Title = "Size" };
        ColName.Header = _headers["Name"];
        ColDate.Header = _headers["Modified"];
        ColType.Header = _headers["Type"];
        ColSize.Header = _headers["Size"];
        _headers["Created"] = new ColHeader { Key = "Created", Title = "Date created" };
        ColCreated.Header = _headers["Created"];
        _gridView = DetailsView;
        UpdateArrows();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _refreshTimer.Tick += (_, _) =>
        {
            if (_items.Any(i => i.IsEditing)) return; // keep the timer running; don't cancel a rename in progress
            _refreshTimer.Stop(); Refresh();
        };

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _previewTimer.Tick += (_, _) => { _previewTimer.Stop(); UpdatePreview(); };

        BuildSidebar();
        Settings.FavoritesChanged += RefreshFavorites;
        SetPreviewVisible(Settings.PreviewVisible);
        SetDetailsVisible(Settings.Current.DetailsVisible);
        InitHover();
        Preview.FullscreenToggleRequested += () => SetPreviewMaximized(!PreviewMaximized);
        Settings.ColumnsChanged += ApplyColumns;
        _viewMode = Settings.ViewMode;
        ApplyColumns();
    }

    public void FocusList() => List.Focus();

    private bool _sidebarOn = true;

    public void SetSidebarVisible(bool on)
    {
        _sidebarOn = on;
        SidebarCol.MinWidth = on ? 120 : 0;
        SidebarCol.Width = on ? new GridLength(230) : new GridLength(0);
        SidebarSplitter.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    // ───────────────────────── Preview pane ─────────────────────────

    private readonly DispatcherTimer _previewTimer;
    private bool _previewOn;

    public bool PreviewMaximized { get; private set; }
    public event Action<bool>? PreviewMaximizedChanged;
    private double _normalPreviewWidth = 380;

    /// <summary>Let the preview fill the whole view (the list and the sidebar are hidden); the main window hides its toolbars too.</summary>
    public void SetPreviewMaximized(bool on)
    {
        if (on && !_previewOn) return;
        if (on == PreviewMaximized) return;
        PreviewMaximized = on;
        if (on)
        {
            if (PreviewCol.ActualWidth > 100) _normalPreviewWidth = PreviewCol.ActualWidth;
            Tree.Visibility = Visibility.Collapsed;
            SidebarSplitter.Visibility = Visibility.Collapsed;
            SidebarCol.MinWidth = 0; SidebarCol.Width = new GridLength(0);
            ListPane.Visibility = Visibility.Collapsed;
            ListCol.Width = new GridLength(0);
            PreviewSplitter.Visibility = Visibility.Collapsed;
            PreviewCol.MinWidth = 0;
            PreviewCol.Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            Tree.Visibility = Visibility.Visible;
            ListPane.Visibility = Visibility.Visible;
            ListCol.Width = new GridLength(1, GridUnitType.Star);
            SetSidebarVisible(_sidebarOn);
            Tree.Visibility = _sidebarOn ? Visibility.Visible : Visibility.Collapsed;
            PreviewSplitter.Visibility = Visibility.Visible;
            PreviewCol.MinWidth = 200;
            PreviewCol.Width = new GridLength(_normalPreviewWidth);
        }
        Preview.SetFullscreen(on);
        PreviewMaximizedChanged?.Invoke(on);
        if (!on) List.Focus();
    }

    public void SetPreviewVisible(bool on)
    {
        if (!on && PreviewMaximized) SetPreviewMaximized(false);
        _previewOn = on;
        PreviewSplitter.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        PreviewCol.MinWidth = on ? 200 : 0;
        PreviewCol.Width = on ? new GridLength(380) : new GridLength(0);
        if (on) UpdatePreview(); else Preview.Clear();
    }

    private void UpdatePreview()
    {
        if (!_previewOn) return;
        if (List.SelectedItems.Count == 1 && List.SelectedItem is FileItem { IsDirectory: false } f)
        { if (IsRemote(f.FullPath)) _ = RemotePreviewAsync(f); else _ = Preview.ShowAsync(f.FullPath); }
        else
            Preview.Clear();
    }

    public void Close()
    {
        Settings.FavoritesChanged -= RefreshFavorites;
        Settings.ColumnsChanged -= ApplyColumns;
        _searchCts?.Cancel();
        _refreshTimer.Stop();
        _previewTimer.Stop();
        _watcher?.Dispose();
        _watcher = null;
        _loadId++;
    }

    // ───────────────────────── Navigatie ─────────────────────────

    public async void Navigate(string? input, bool push = true, bool trusted = false) => await NavigateAsync(input, push, trusted);

    private static string Normalize(string? input)
    {
        string s = (input ?? "").Trim().Trim('"');
        if (s.Length == 0 || s.Equals("Deze pc", StringComparison.OrdinalIgnoreCase)
            || s.Equals("This PC", StringComparison.OrdinalIgnoreCase)) return "";
        if (RemoteManager.IsRemote(s)) return RemoteManager.Normalize(s);
        s = Environment.ExpandEnvironmentVariables(s);
        if (s.Length == 2 && s[1] == ':') s += "\\";
        try { s = Path.GetFullPath(s); } catch { }
        return s;
    }

    public async Task NavigateAsync(string? input, bool push = true, bool trusted = false)
    {
        CrashReporter.Note("Navigate to " + (input != null && (input.StartsWith("sftp:", StringComparison.OrdinalIgnoreCase) || input.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase)) ? "an FTP/SFTP location" : "a folder"));
        Cursor = Cursors.AppStarting;
        try { await NavigateCoreAsync(input, push, trusted); }
        finally { Cursor = null; }
    }

    private async Task NavigateCoreAsync(string? input, bool push, bool trusted)
    {
        string path = Normalize(input);
        if (IsRemote(path)) trusted = true;
        if (path != "" && !trusted)
        {
            var existsTask = Task.Run(() => (Directory.Exists(path), File.Exists(path)));
            if (await Task.WhenAny(existsTask, Task.Delay(8000)) != existsTask)
            {
                MessageBox.Show(Window.GetWindow(this), $"'{path}' isn't responding. If this is a network location, check that the computer or share is online.",
                    "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
                Navigated?.Invoke(this);
                return;
            }
            var (isDir, isFile) = existsTask.Result;
            if (isFile) { OpenFile(path); Navigated?.Invoke(this); return; }
            if (!isDir)
            {
                MessageBox.Show(Window.GetWindow(this), $"Windows can't find '{path}'. Check the spelling and try again.",
                    "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
                Navigated?.Invoke(this);
                return;
            }
        }

        // Update the screen first (tab, address bar, buttons, empty list + "Loading..."),
        // and only then read the files.
        string prevPath = CurrentPath;
        var prevHistory = new List<string>(_history);
        int prevPos = _pos;

        if (push)
        {
            if (_pos < _history.Count - 1) _history.RemoveRange(_pos + 1, _history.Count - _pos - 1);
            if (_history.Count == 0 || !string.Equals(_history[^1], path, StringComparison.OrdinalIgnoreCase))
                _history.Add(path);
            _pos = _history.Count - 1;
        }
        CurrentPath = path;
        UpdateTitle();
        _refreshTimer.Stop();
        SetupWatcher();
        _searchCts?.Cancel();
        _searchMode = false;
        Filter = "";
        _items = new List<FileItem>();
        List.ItemsSource = null;
        EmptyText.Visibility = Visibility.Collapsed;
        FreeText.Text = "";
        StatusText.Text = "Loading…";
        Navigated?.Invoke(this);
        await Dispatcher.Yield(DispatcherPriority.Render);

        int expected = _loadId + 1;
        if (await LoadAsync(path, false)) return;
        if (_loadId != expected) return; // superseded by a newer navigation

        // Loading failed: go back to where we were.
        _history.Clear(); _history.AddRange(prevHistory); _pos = prevPos;
        CurrentPath = prevPath;
        UpdateTitle();
        SetupWatcher();
        Navigated?.Invoke(this);
        _ = LoadAsync(prevPath, false);
    }

    public void GoBack() { if (CanBack) { _pos--; Navigate(_history[_pos], false); } }
    public void GoForward() { if (CanForward) { _pos++; Navigate(_history[_pos], false); } }

    public void GoUp()
    {
        if (CurrentPath == "") return;
        if (IsRemote(CurrentPath)) { Navigate(RemoteManager.Parent(CurrentPath) ?? ""); return; }
        // Wortel van een schijf -> Deze pc
        string? up = Path.GetDirectoryName(CurrentPath.TrimEnd('\\'));
        Navigate(string.IsNullOrEmpty(up) ? "" : up);
    }

    public void Refresh() { if (!_searchMode) _ = LoadAsync(CurrentPath, true); }

    private void UpdateTitle()
    {
        if (CurrentPath == "")
        {
            Title = "This PC";
            TabIcon = ShellInfo.Real("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}").Icon ?? ShellInfo.Folder().Icon;
        }
        else if (IsRemote(CurrentPath))
        {
            Title = RemoteManager.DisplayName(CurrentPath);
            TabIcon = ShellInfo.Folder().Icon;
        }
        else
        {
            string trimmed = CurrentPath.TrimEnd('\\');
            bool root = Path.GetPathRoot(CurrentPath)?.TrimEnd('\\') == trimmed;
            if (ShellInfo.IsNetwork(CurrentPath))
            {
                // never ask the shell about a network path on the UI thread: it can take seconds
                Title = root ? trimmed : Path.GetFileName(trimmed);
                TabIcon = ShellInfo.Folder().Icon;
            }
            else
            {
                Title = ShellInfo.DisplayName(CurrentPath);
                TabIcon = root ? ShellInfo.Real(CurrentPath).Icon : ShellInfo.Folder().Icon;
            }
        }
    }

    private int _watchGen;

    private void SetupWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
        int gen = ++_watchGen;
        string path = CurrentPath;
        if (path == "" || IsRemote(path)) return;
        // creating a watcher opens the folder; on a network drive that can take seconds, so do it off the UI thread
        _ = Task.Run(() =>
        {
            FileSystemWatcher? w = null;
            try
            {
                w = new FileSystemWatcher(path)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                    EnableRaisingEvents = true
                };
                void Kick(object? s, EventArgs e) => Dispatcher.BeginInvoke(() => { _refreshTimer.Stop(); _refreshTimer.Start(); });
                w.Created += Kick; w.Deleted += Kick; w.Changed += Kick; w.Renamed += Kick;
            }
            catch { w?.Dispose(); return; }
            Dispatcher.BeginInvoke(() =>
            {
                if (gen != _watchGen) { w.Dispose(); return; }
                _watcher?.Dispose();
                _watcher = w;
            });
        });
    }

    // ───────────────────────── Laden ─────────────────────────

    private static LoadResult LoadDir(string path, bool showHidden)
    {
        var di = new DirectoryInfo(path);
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = showHidden ? (FileAttributes)0 : FileAttributes.Hidden | FileAttributes.System
        };
        var list = new List<FileItem>();
        foreach (var fi in di.EnumerateFileSystemInfos("*", opts))
        {
            bool dir = (fi.Attributes & FileAttributes.Directory) != 0;
            long? size = null;
            DateTime? mod = null, cre = null;
            try { if (!dir && fi is FileInfo f) size = f.Length; } catch { }
            try { mod = fi.LastWriteTime; cre = fi.CreationTime; } catch { }
            list.Add(new FileItem { Name = fi.Name, FullPath = fi.FullName, IsDirectory = dir, Modified = mod, Created = cre, Size = size });
        }

        string free = "";
        try
        {
            string? root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\"))
                free = "Available disk space: " + FileItem.FormatBytes(new DriveInfo(root).AvailableFreeSpace);
        }
        catch { }
        return new LoadResult(list, free);
    }

    private static LoadResult LoadDrives()
    {
        var list = new List<FileItem>();
        foreach (var d in DriveInfo.GetDrives())
        {
            long? total = null; string? over = null;
            try
            {
                if (d.IsReady)
                {
                    total = d.TotalSize;
                    over = $"{FileItem.FormatBytes(d.AvailableFreeSpace)} free of {FileItem.FormatBytes(d.TotalSize)}";
                }
            }
            catch { }
            list.Add(new FileItem { Name = d.Name, FullPath = d.Name, IsDirectory = true, IsDrive = true, Size = total, SizeOverride = over ?? "Not available" });
        }
        return new LoadResult(list, "");
    }

    private async Task<bool> LoadAsync(string path, bool preserve)
    {
        int id = ++_loadId;
        LoadResult res;
        if (!preserve) StatusText.Text = "Loading…";
        bool showHidden = AppSettings.ShowHidden;
        try
        {
            res = IsRemote(path) ? await LoadRemoteAsync(path) : await Task.Run(() => path == "" ? LoadDrives() : LoadDir(path, showHidden));
        }
        catch (UnauthorizedAccessException)
        {
            if (!preserve)
                ErrorHelper.ShowDenied(Window.GetWindow(this), $"Can't open '{path}'.", path);
            return false;
        }
        catch (Exception ex)
        {
            if (!preserve)
                MessageBox.Show(Window.GetWindow(this), ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (id != _loadId) return false;

        return await ShowItemsAsync(res.Items, res.Free, preserve, id);
    }

    private async Task<bool> ShowItemsAsync(List<FileItem> items, string free, bool preserve, int id)
    {
        bool hadFocus = preserve && List.IsKeyboardFocusWithin;
        var selected = preserve ? List.SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var sv = preserve ? FindChild<ScrollViewer>(List) : null;
        double offset = sv?.VerticalOffset ?? 0;

        // 1) Drives (few) get their real shell info on the UI thread.
        foreach (var it in items.Where(i => i.IsDrive))
        {
            var e = ShellInfo.Real(it.FullPath);
            it.Icon = e.Icon; it.TypeName = e.Type; it.Name = e.Display;
        }

        // 2) Resolve icon/type once per distinct extension (UI thread, cached and cheap).
        var exts = await Task.Run(() => items.Where(i => !i.IsDirectory && !i.IsDrive)
            .Select(i => Path.GetExtension(i.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        if (id != _loadId) return false;
        var folder = ShellInfo.Folder();
        var extInfo = new Dictionary<string, ShellInfo.Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in exts) extInfo[x] = ShellInfo.ForExtension("file" + x);

        // 3) Assign + filter + sort on a background thread so the UI never freezes.
        string key = _sortKey; bool desc = _sortDesc; string filter = Filter;
        var sorted = await Task.Run(() =>
        {
            foreach (var it in items)
            {
                if (it.IsDrive) continue;
                if (it.IsDirectory) { it.Icon = folder.Icon; it.TypeName = folder.Type; }
                else
                {
                    var e = extInfo[Path.GetExtension(it.Name)];
                    it.Icon = e.Icon; it.TypeName = e.Type;
                }
            }
            var l = string.IsNullOrEmpty(filter) ? new List<FileItem>(items)
                : items.Where(i => i.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
            l.Sort(MakeComparer(key, desc));
            return l;
        });
        if (id != _loadId) return false;

        _items = items;
        ApplyEffectiveMode(sorted.Count);
        List.ItemsSource = sorted;
        UpdateArrows();

        if (selected != null && selected.Count > 0)
            foreach (var it in sorted.Where(i => selected.Contains(i.FullPath))) List.SelectedItems.Add(it);
        if (preserve && sv != null)
        {
            List.UpdateLayout();
            sv.ScrollToVerticalOffset(offset);
        }

        if (hadFocus)
            _ = Dispatcher.BeginInvoke(() => { if (!List.IsKeyboardFocusWithin) List.Focus(); }, DispatcherPriority.Loaded);

        EmptyText.Text = _searchMode ? "No results." : "This folder is empty.";
        EmptyText.Visibility = sorted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FreeText.Text = free;
        UpdateStatus();

        // 4) Exe/lnk/ico files get their own icon, in small low-priority chunks; thumbnails in the icon views.
        _ = LoadOwnIconsAsync(sorted.Where(i => !i.IsDirectory && !IsRemote(i.FullPath) && ShellInfo.NeedsOwnIcon(i.Name)).ToList(), id);
        if (_effMode > 0) _ = LoadThumbsAsync(sorted, _effMode == 1 ? 96 : 192, id);
        return true;
    }

    // ───────────────────────── Search / filter ─────────────────────────

    private CancellationTokenSource? _searchCts;
    private bool _searchMode;
    public string Filter { get; private set; } = "";

    /// <summary>Live filter on the names in the list.</summary>
    public void SetFilter(string text)
    {
        Filter = text ?? "";
        if (_searchMode && Filter == "") { _searchMode = false; Refresh(); return; }
        _ = ApplySortAsync();
    }

    /// <summary>Search the current folder and all subfolders (Enter in the search box).</summary>
    public async void SearchSubfolders(string text)
    {
        if (CurrentPath == "" || string.IsNullOrWhiteSpace(text)) return;
        if (RemoteNotSupported("Searching subfolders")) return;
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var tok = cts.Token;
        int id = ++_loadId;
        string root = CurrentPath;
        bool hidden = AppSettings.ShowHidden;
        _searchMode = true;
        Filter = "";
        StatusText.Text = "Searching…";
        List.ItemsSource = null;
        EmptyText.Visibility = Visibility.Collapsed;
        Mouse.OverrideCursor = Cursors.Wait;     // hourglass for the whole window while searching
        try
        {
        List<FileItem> results;
        try
        {
            results = await Task.Run(() =>
            {
                var opts = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive,
                    AttributesToSkip = hidden ? (FileAttributes)0 : FileAttributes.Hidden | FileAttributes.System
                };
                var list = new List<FileItem>();
                foreach (var fi in new DirectoryInfo(root).EnumerateFileSystemInfos("*" + text + "*", opts))
                {
                    if (tok.IsCancellationRequested) break;
                    bool dir = (fi.Attributes & FileAttributes.Directory) != 0;
                    long? size = null; DateTime? mod = null, cre = null;
                    try { if (!dir && fi is FileInfo f) size = f.Length; } catch { }
                    try { mod = fi.LastWriteTime; cre = fi.CreationTime; } catch { }
                    list.Add(new FileItem
                    {
                        Name = fi.Name, Display = Path.GetRelativePath(root, fi.FullName), FullPath = fi.FullName,
                        IsDirectory = dir, Modified = mod, Created = cre, Size = size
                    });
                    if (list.Count >= 5000) break;
                }
                return list;
            }, tok);
        }
        catch (OperationCanceledException) { return; }
        if (tok.IsCancellationRequested || id != _loadId) return;
        await ShowItemsAsync(results, results.Count >= 5000 ? "Showing the first 5,000 results" : "", false, id);
        }
        finally
        {
            if (_searchCts == cts) Mouse.OverrideCursor = null;
        }
    }

    // ───────────────────────── View modes / thumbnails ─────────────────────────

    private readonly GridView _gridView;
    private int _viewMode;      // 0 = details, 1 = medium icons, 2 = large icons
    private int _effMode;       // what is actually shown (icon views are limited to 3000 items)
    private int _thumbGen;

    public void SetViewMode(int mode)
    {
        CrashReporter.Note("Switch view mode to " + mode);
        _viewMode = mode;
        int count = (List.ItemsSource as System.Collections.ICollection)?.Count ?? 0;
        ApplyEffectiveMode(count);
        if (_effMode > 0 && List.ItemsSource is List<FileItem> l) _ = LoadThumbsAsync(l, _effMode == 1 ? 96 : 192, _loadId);
    }

    private void ApplyEffectiveMode(int count)
    {
        int eff = _viewMode;
        if (eff == _effMode) return;
        _effMode = eff;
        if (eff == 0)
        {
            List.ClearValue(ItemsControl.ItemsPanelProperty);
            List.ClearValue(ItemsControl.ItemTemplateProperty);
            List.ClearValue(ItemsControl.ItemContainerStyleProperty);
            List.View = _gridView;
            ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Auto);
        }
        else
        {
            List.View = null;
            List.ItemsPanel = (ItemsPanelTemplate)FindResource(eff == 1 ? "WrapMedium" : "WrapLarge");
            List.ItemTemplate = (DataTemplate)FindResource(eff == 1 ? "MediumTemplate" : "LargeTemplate");
            List.ItemContainerStyle = (Style)FindResource("IconItemStyle");
            ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentStack<FileItem> _thumbStack = new();
    private int _thumbWorkers;
    private int _thumbPx = 96;

    /// <summary>Thumbnails are loaded on demand: only for items that are actually shown, newest request first.</summary>
    private Task LoadThumbsAsync(List<FileItem> list, int size, int id)
    {
        _thumbGen++;
        _thumbStack.Clear();
        bool reset = size != _thumbPx;
        _thumbPx = size;
        foreach (var it in list)
        {
            it.ThumbRequest = RequestThumb;
            if (reset) it.ResetThumb(); else it.RearmThumb();
        }
        return Task.CompletedTask;
    }

    private void RequestThumb(FileItem item)
    {
        if (IsRemote(item.FullPath)) return;
        _thumbStack.Push(item);
        while (Volatile.Read(ref _thumbWorkers) < 4)
        {
            Interlocked.Increment(ref _thumbWorkers);
            int gen = _thumbGen;
            _ = Task.Run(() =>
            {
                try
                {
                    while (gen == _thumbGen && _thumbStack.TryPop(out var it))
                    {
                        // 3D models: our own picture (cached in %LocalAppData%); everything else: the Windows thumbnail
                        var t = ModelThumbnails.Get(it.FullPath, _thumbPx) ?? Thumbnails.Get(it.FullPath, _thumbPx);
                        if (t != null && gen == _thumbGen) it.Thumb = t;
                    }
                }
                finally { Interlocked.Decrement(ref _thumbWorkers); }
            });
        }
    }

    // ───────────────────────── Columns ─────────────────────────

    private void ApplyColumns()
    {
        CaptureColumnWidths();
        var all = new (string Key, GridViewColumn Col, double Def)[]
        {
            ("Name", ColName, 320), ("Modified", ColDate, 150), ("Created", ColCreated, 150), ("Type", ColType, 140), ("Size", ColSize, 130)
        };
        _gridView.Columns.Clear();
        foreach (var (key, col, def) in all)
        {
            if (key != "Name" && !Settings.IsColumnVisible(key)) continue;
            col.Width = Settings.ColumnWidth(key, def);
            _gridView.Columns.Add(col);
        }
    }

    /// <summary>Remember the current column widths (called when columns change and when the window closes).</summary>
    public void CaptureColumnWidths()
    {
        if (_gridView.Columns.Count == 0) return;
        var w = new Dictionary<string, double>();
        foreach (var c in _gridView.Columns)
            if (c.Header is ColHeader h && c.ActualWidth > 20) w[h.Key] = c.ActualWidth;
        if (w.Count > 0) Settings.SetColumnWidths(w);
    }

    private void ShowColumnMenu()
    {
        var menu = new ContextMenu();
        foreach (var key in new[] { "Modified", "Created", "Type", "Size" })
        {
            bool vis = Settings.IsColumnVisible(key);
            var mi = new MenuItem { Header = (vis ? "✓   " : "      ") + _headers[key].Title };
            string k = key;
            mi.Click += (_, _) => Settings.SetColumnVisible(k, !vis);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    public void SortBy(string key, bool? desc = null)
    {
        if (desc != null) { _sortKey = key; _sortDesc = desc.Value; }
        else if (_sortKey == key) _sortDesc = !_sortDesc;
        else { _sortKey = key; _sortDesc = key == "Modified" || key == "Created"; }
        if (key == "Size" && _items.Any(i => i.IsDirectory && !i.IsDrive && !i.SizeKnown)) CalcFolderSizes();
        _ = ApplySortAsync();
    }

    // ───────────────────────── Folder sizes ─────────────────────────

    public async void CalcFolderSizes()
    {
        if (IsRemoteView) return;
        var dirs = _items.Where(i => i.IsDirectory && !i.IsDrive && !i.SizeKnown).ToList();
        if (dirs.Count == 0) return;
        int id = _loadId;
        StatusText.Text = "Calculating folder sizes…";
        using var sem = new SemaphoreSlim(3);
        var tasks = dirs.Select(async d =>
        {
            await sem.WaitAsync();
            try
            {
                long total = await Task.Run(() => DirSize(d.FullPath));
                if (id == _loadId) { d.Size = total; d.SizeKnown = true; }
            }
            finally { sem.Release(); }
        }).ToList();
        await Task.WhenAll(tasks);
        if (id != _loadId) return;
        if (_sortKey == "Size") await ApplySortAsync();
        UpdateStatus();
    }

    private static long DirSize(string path)
    {
        long total = 0;
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", opts))
            {
                try { total += f.Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private async Task LoadOwnIconsAsync(List<FileItem> list, int id)
    {
        // SVG files: a small picture of the drawing (drawn in the background, a few at a time; not on network drives)
        var svgs = list.Where(f => (ModelThumbnails.IsSvg(Path.GetExtension(f.Name)) || CadFiles.Is(Path.GetExtension(f.Name))) && !ShellInfo.IsNetwork(f.FullPath)).ToList();
        list = list.Where(f => !svgs.Contains(f)).ToList();
        if (svgs.Count > 0)
            _ = Task.Run(async () =>
            {
                await Parallel.ForEachAsync(svgs, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (f, _) =>
                {
                    if (id != _loadId) return;
                    var img = ModelThumbnails.Get(f.FullPath, 32);
                    if (img != null && id == _loadId) await Dispatcher.InvokeAsync(() => f.Icon = img, DispatcherPriority.Background);
                });
            });

        for (int i = 0; i < list.Count; i += 8)
        {
            int from = i;
            await Dispatcher.InvokeAsync(() =>
            {
                if (id != _loadId) return;
                for (int j = from; j < Math.Min(from + 8, list.Count); j++)
                {
                    var e = ShellInfo.Real(list[j].FullPath);
                    if (e.Icon != null) list[j].Icon = e.Icon;
                }
            }, DispatcherPriority.Background);
            if (id != _loadId) return;
        }
    }

    // ───────────────────────── Sorteren ─────────────────────────

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader h || h.Column?.Header is not ColHeader c) return;
        SortBy(c.Key);
    }

    private void UpdateArrows()
    {
        foreach (var h in _headers.Values)
            h.Arrow = h.Key == _sortKey ? (_sortDesc ? "" : "") : "";
    }

    private static Comparison<FileItem> MakeComparer(string sortKey, bool sortDesc) => (a, b) =>
    {
        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
        if (a.IsDrive && b.IsDrive && sortKey == "Name")
            return sortDesc ? -string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase)
                            : string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase);
        int r = sortKey switch
        {
            "Modified" => Nullable.Compare(a.Modified, b.Modified),
            "Created" => Nullable.Compare(a.Created, b.Created),
            "Type" => string.Compare(a.TypeName, b.TypeName, StringComparison.CurrentCultureIgnoreCase),
            "Size" => Nullable.Compare(a.Size, b.Size),
            _ => Native.StrCmpLogicalW(a.Name, b.Name)
        };
        if (r == 0 && sortKey != "Name") r = Native.StrCmpLogicalW(a.Name, b.Name);
        return sortDesc ? -r : r;
    };

    private async Task ApplySortAsync()
    {
        int id = _loadId;
        string key = _sortKey; bool desc = _sortDesc;
        var items = _items;
        string filter = Filter;
        var keep = List.SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        UpdateArrows();
        var sorted = await Task.Run(() =>
        {
            var l = string.IsNullOrEmpty(filter) ? new List<FileItem>(items)
                : items.Where(i => i.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
            l.Sort(MakeComparer(key, desc));
            return l;
        });
        if (id != _loadId || key != _sortKey || desc != _sortDesc || filter != Filter) return;
        ApplyEffectiveMode(sorted.Count);
        List.ItemsSource = sorted;
        foreach (var it in sorted.Where(i => keep.Contains(i.FullPath))) List.SelectedItems.Add(it);
        EmptyText.Visibility = sorted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatus();
        if (_effMode > 0) _ = LoadThumbsAsync(sorted, _effMode == 1 ? 96 : 192, id);
    }

    // ───────────────────────── Status ─────────────────────────

    private static string Count(int n) => n == 1 ? "1 item" : $"{n} items";

    private void UpdateStatus()
    {
        int visible = (List.ItemsSource as System.Collections.ICollection)?.Count ?? _items.Count;
        string s = Count(visible) + (_searchMode ? " found" : "");
        var sel = List.SelectedItems.Cast<FileItem>().ToList();
        if (sel.Count > 0)
        {
            s += $"   |   {sel.Count} {(sel.Count == 1 ? "item" : "items")} selected";
            var files = sel.Where(i => !i.IsDirectory && i.Size != null).ToList();
            if (files.Count > 0 && files.Count == sel.Count) s += "   " + FileItem.FormatBytes(files.Sum(i => i.Size!.Value));
        }
        StatusText.Text = s;
        ScheduleDetails();
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateStatus();
        if (_previewOn) { _previewTimer.Stop(); _previewTimer.Start(); }
        SelectionStateChanged?.Invoke(this);
    }

    // ───────────────────────── Openen ─────────────────────────

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (InTextBox(e.OriginalSource)) return; // double-click in the rename box selects a word
        if (FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) == null) return;
        OpenSelected();
    }

    public void OpenSelected()
    {
        CrashReporter.Note("Open selected item(s): " + List.SelectedItems.Count + (List.SelectedItem is FileItem fi0 ? " (" + (fi0.IsDirectory ? "folder" : CrashReporter.Kind(fi0.FullPath)) + ")" : ""));
        if (List.SelectedItems.Count == 0) return;
        if (List.SelectedItems.Count == 1)
        {
            var it = (FileItem)List.SelectedItem;
            if (it.IsDrive && it.SizeOverride == "Not available")
            {
                MessageBox.Show(Window.GetWindow(this), $"Drive {it.FullPath.TrimEnd('\\')} isn't available. If it is a network drive, check that the computer or share is online.",
                    "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (it.IsDirectory) Navigate(it.FullPath, true, true); else OpenFile(it.FullPath);
            return;
        }
        foreach (FileItem it in List.SelectedItems.Cast<FileItem>().Where(i => !i.IsDirectory).ToList()) OpenFile(it.FullPath);
    }

    private void OpenFile(string path)
    {
        if (IsRemote(path)) { _ = RemoteOpenAsync(path); return; }
        try
        {
            MarkUsed();
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" });
        }
        catch (Exception ex)
        {
            ErrorHelper.Show(Window.GetWindow(this), $"Couldn't open '{path}'.", ex, Path.GetDirectoryName(path));
        }
    }

    // ───────────────────────── File actions ─────────────────────────

    private IntPtr Hwnd => FileOps.MainHwnd;
    public List<string> GetSelectedPaths() => SelectedPaths();
    private List<string> SelectedPaths() => List.SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToList();

    private void MarkUsed() { if (CurrentPath != "") Settings.AddRecent(CurrentPath); }

    private void AfterAction() => Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Background);

    public void CopySelected() { if (IsRemoteView) { RemoteCopyToClip(false); return; } var p = SelectedPaths(); if (p.Count > 0) { FileOps.SetClipboard(p, false); MarkUsed(); } }
    public void CutSelected() { if (IsRemoteView) { RemoteCopyToClip(true); return; } var p = SelectedPaths(); if (p.Count > 0) { FileOps.SetClipboard(p, true); MarkUsed(); } }

    public void Paste(string? intoFolder = null)
    {
        CrashReporter.Note("Paste");
        string dest = intoFolder ?? CurrentPath;
        if (dest == "") return;
        if (TryPasteRemoteClip(dest)) return;
        var clip = FileOps.GetClipboard();
        if (clip == null) { if (!IsRemote(dest)) PasteClipboardImage(dest); return; }
        TransferInto(clip.Value.Paths, dest, clip.Value.Cut);
        if (clip.Value.Cut) { try { Clipboard.Clear(); } catch { } }
    }

    /// <summary>Used by paste and drag &amp; drop: copy/move with shell dialogs, and an undo entry.</summary>
    public void TransferInto(IReadOnlyList<string> sources, string destDir, bool move)
    {
        if (destDir != "" && (IsRemote(destDir) || sources.Any(IsRemote))) { _ = RemoteTransferAsync(sources, destDir, move); return; }
        var srcs = sources.Where(FileOps.PathExists).ToList();
        if (srcs.Count == 0 || destDir == "") return;
        var done = FileOps.Transfer(srcs, destDir, move);
        ErrorHelper.ReportFileOperation(Window.GetWindow(this), move ? "Couldn't move the items." : "Couldn't copy the items.", destDir);
        if (done.Count > 0)
        {
            if (move)
            {
                UndoManager.Push(new UndoManager.Entry("Move",
                    () => { foreach (var (src, dst) in done) FileOps.Transfer(new[] { dst }, Path.GetDirectoryName(src.TrimEnd('\\')) ?? "", true); },
                    () => FileOps.Transfer(done.Select(d => d.Src).ToList(), destDir, true)));
            }
            else
            {
                UndoManager.Push(new UndoManager.Entry("Copy",
                    () => FileOps.Delete(done.Select(d => d.Dst).ToList()),
                    () => FileOps.Transfer(srcs, destDir, false)));
            }
        }
        MarkUsed();
        AfterAction();
    }

    public void DeleteSelected(bool permanent = false)
    {
        CrashReporter.Note(permanent ? "Delete permanently" : "Delete (recycle bin)");
        if (IsRemoteView) { _ = RemoteDeleteSelectedAsync(); return; }
        var p = SelectedPaths();
        if (p.Count == 0 || List.SelectedItems.Cast<FileItem>().Any(i => i.IsDrive)) return;
        var gone = FileOps.Delete(p, permanent);
        ErrorHelper.ReportFileOperation(Window.GetWindow(this), "Couldn't delete the items.", CurrentPath);
        if (gone.Count > 0 && !permanent)
            UndoManager.Push(new UndoManager.Entry("Delete", () => FileOps.Restore(gone), () => FileOps.Delete(gone)));
        MarkUsed();
        AfterAction();
    }

    public void UndoLast() { UndoManager.Undo(); AfterAction(); }
    public void RedoLast() { UndoManager.Redo(); AfterAction(); }

    public void NewFolder()
    {
        if (CurrentPath == "") return;
        if (IsRemoteView) { _ = RemoteNewFolderAsync(); return; }
        string name = "New folder", full = Path.Combine(CurrentPath, name);
        for (int i = 2; Directory.Exists(full) || File.Exists(full); i++)
        {
            name = $"New folder ({i})";
            full = Path.Combine(CurrentPath, name);
        }
        try { Directory.CreateDirectory(full); }
        catch (Exception ex) { ErrorHelper.Show(Window.GetWindow(this), "Couldn't create the folder.", ex, CurrentPath); return; }
        string created = full;
        UndoManager.Push(new UndoManager.Entry("New folder",
            () => FileOps.Delete(new[] { created }),
            () => Directory.CreateDirectory(created)));
        MarkUsed();
        _ = CreatedThenRename(full);
    }

    private async Task CreatedThenRename(string fullPath)
    {
        await LoadAsync(CurrentPath, true);
        SelectByPath(fullPath);
        BeginRename();
    }

    private void SelectByPath(string path)
    {
        var it = _items.FirstOrDefault(i => string.Equals(i.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (it == null) return;
        List.SelectedItems.Clear();
        List.SelectedItem = it;
        List.ScrollIntoView(it);
    }

    public void BeginRename()
    {
        CrashReporter.Note("Rename");
        if (List.SelectedItems.Count != 1) return;
        var it = (FileItem)List.SelectedItem;
        if (it.IsDrive) return;
        if (_effMode == 0)
        {
            // rename in place, like Windows Explorer
            List.ScrollIntoView(it);
            it.EditName = it.Name;
            it.IsEditing = true;
            return;
        }
        string? name = InputDialog.Ask(Window.GetWindow(this), "Rename", "New name:", it.Name, !it.IsDirectory);
        if (name != null) DoRename(it, name.Trim());
    }

    private void DoRename(FileItem it, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == it.Name) return;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            MessageBox.Show(Window.GetWindow(this), "A file name can't contain any of the following characters:\n\\ / : * ? \" < > |", "Rename");
            return;
        }
        if (IsRemote(it.FullPath)) { _ = RemoteRenameAsync(it, name); return; }
        string oldPath = it.FullPath;
        string target = Path.Combine(Path.GetDirectoryName(oldPath) ?? CurrentPath, name);
        bool isDir = it.IsDirectory;
        try { MovePath(oldPath, target, isDir); }
        catch (Exception ex)
        {
            ErrorHelper.Show(Window.GetWindow(this), $"Couldn't rename '{it.Name}'.", ex, CurrentPath);
            return;
        }
        UndoManager.Push(new UndoManager.Entry("Rename",
            () => MovePath(target, oldPath, isDir),
            () => MovePath(oldPath, target, isDir)));
        MarkUsed();
        _ = RenamedThenSelect(target);
    }

    private void EditBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.IsVisible && tb.DataContext is FileItem { IsEditing: true } it)
            Dispatcher.BeginInvoke(() =>
            {
                tb.Focus();
                Keyboard.Focus(tb);
                int dot = tb.Text.LastIndexOf('.');
                if (!it.IsDirectory && dot > 0) tb.Select(0, dot); else tb.SelectAll();
            }, DispatcherPriority.Input);
    }

    private void EditBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: FileItem it }) return;
        if (e.Key == Key.Enter) { e.Handled = true; FinishRename(it, true); }
        else if (e.Key == Key.Escape) { e.Handled = true; FinishRename(it, false); }
    }

    private void EditBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: FileItem { IsEditing: true } it }) FinishRename(it, true);
    }

    private void FinishRename(FileItem it, bool commit)
    {
        if (!it.IsEditing) return;
        it.IsEditing = false;
        string name = (it.EditName ?? "").Trim();
        List.Focus();
        if (commit) DoRename(it, name);
    }

    // ───────────────────────── Clipboard image / text → file ─────────────────────────

    private void PasteClipboardImage(string dest)
    {
        System.Windows.Media.Imaging.BitmapSource? img = null;
        try { if (Clipboard.ContainsImage()) img = Clipboard.GetImage(); } catch { }
        if (img == null) return;
        string path = FileOps.UniquePath(dest, $"Screenshot {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
        var captured = img;
        void Save()
        {
            using var fs = File.Create(path);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(captured));
            enc.Save(fs);
        }
        try { Save(); }
        catch (Exception ex) { ErrorHelper.Show(Window.GetWindow(this), "Couldn't save the clipboard image.", ex, dest); return; }
        UndoManager.Push(new UndoManager.Entry("Paste image", () => FileOps.Delete(new[] { path }), Save));
        MarkUsed();
        _ = CreatedThenSelect(path);
    }

    private async Task CreatedThenSelect(string path)
    {
        await LoadAsync(CurrentPath, true);
        SelectByPath(path);
    }

    private static void MovePath(string from, string to, bool isDir)
    {
        if (isDir) Directory.Move(from, to); else File.Move(from, to);
    }

    private async Task RenamedThenSelect(string target)
    {
        await LoadAsync(CurrentPath, true);
        SelectByPath(target);
    }

    // ───────────────────────── Drag & drop ─────────────────────────

    private Point _dragStart;
    private bool _dragPending;
    private ListViewItem? _pendingSelect;
    private FileItem? _renameCandidate;
    private DispatcherTimer? _renameTimer;

    private void CancelClickRename() { _renameTimer?.Stop(); _renameCandidate = null; }

    private void StartClickRename()
    {
        var cand = _renameCandidate;
        if (cand == null) return;
        _renameTimer ??= new DispatcherTimer();
        _renameTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(400, Native.GetDoubleClickTime() + 150));
        _renameTimer.Tick -= RenameTimer_Tick;
        _renameTimer.Tick += RenameTimer_Tick;
        _renameTimer.Stop();
        _renameTimer.Start();
    }

    private void RenameTimer_Tick(object? sender, EventArgs e)
    {
        _renameTimer?.Stop();
        var cand = _renameCandidate;
        _renameCandidate = null;
        if (cand != null && List.SelectedItems.Count == 1 && ReferenceEquals(List.SelectedItem, cand) && !cand.IsEditing && List.IsKeyboardFocusWithin)
            BeginRename();
    }

    private void List_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragPending = false; _pendingSelect = null;
        CancelClickRename();
        var src = e.OriginalSource as DependencyObject;
        if (InTextBox(src)) return; // the rename box: select text with the mouse, don't start dragging the file
        if (FindAncestor<GridViewColumnHeader>(src) != null || FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(src) != null) return;
        var lvi = FindAncestor<ListViewItem>(src);
        if (lvi == null) return;
        if (IsBeyondColumns(e, lvi))
        {
            // empty space right of the last column: deselect, like clicking below the last row
            List.SelectedItems.Clear();
            List.Focus();
            e.Handled = true;
            return;
        }
        // a single click on the name of the one item that is already selected starts renaming (like Explorer)
        if (e.ClickCount == 1 && e.ChangedButton == MouseButton.Left && Keyboard.Modifiers == ModifierKeys.None && lvi.IsSelected
            && List.SelectedItems.Count == 1 && List.IsKeyboardFocusWithin && _effMode == 0
            && src is FrameworkElement { } fe && FindAncestor<TextBlock>(fe) is { DataContext: FileItem { IsDrive: false, IsEditing: false } cand } tb && Grid.GetColumn(tb) == 1)
            _renameCandidate = cand;
        _dragStart = e.GetPosition(List);
        _dragPending = true;
        // Keep a multi-selection intact so it can be dragged; collapse it on mouse-up if no drag happened.
        if (lvi.IsSelected && List.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1)
        {
            _pendingSelect = lvi;
            e.Handled = true;
            lvi.Focus();
        }
    }

    private void List_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingSelect != null)
        {
            var l = _pendingSelect;
            _pendingSelect = null;
            List.SelectedItems.Clear();
            l.IsSelected = true;
        }
        if (_dragPending && _renameCandidate != null) StartClickRename();
        _dragPending = false;
    }

    private void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragPending || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(List);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragPending = false;
        _pendingSelect = null;
        var sel = SelectedPaths();
        if (sel.Count == 0 || List.SelectedItems.Cast<FileItem>().Any(i => i.IsDrive)) return;
        if (IsRemoteView) { RemoteDrag.Start(sel, Busy); return; }
        var data = new DataObject();
        {
            var sc = new System.Collections.Specialized.StringCollection();
            sc.AddRange(sel.ToArray());
            data.SetFileDropList(sc);
        }
        DragDrop.DoDragDrop(List, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
    }

    private static string[]? DropSources(IDataObject d)
    {
        if (d.GetDataPresent(DataFormats.FileDrop)) return (string[])d.GetData(DataFormats.FileDrop);
        // items dragged from an FTP/SFTP view carry their addresses as text
        if (d.GetDataPresent(DataFormats.UnicodeText) && d.GetData(DataFormats.UnicodeText) is string t)
        {
            var lines = t.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 0 && lines.All(IsRemote)) return lines;
        }
        return null;
    }

    private static string RNorm(string url) => RemoteManager.Normalize(url);

    private static DragDropEffects ChooseEffect(string[] sources, string target, DragEventArgs e)
    {
        if (target == "" || sources.Length == 0) return DragDropEffects.None;
        bool ctrl = e.KeyStates.HasFlag(DragDropKeyStates.ControlKey);
        bool shift = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);

        if (IsRemote(target) || sources.Any(IsRemote))
        {
            bool destRemote = IsRemote(target);
            foreach (var s in sources)
            {
                if (IsRemote(s) && destRemote)
                {
                    string src = RNorm(s), tgt = RNorm(target);
                    if (src == tgt || tgt.StartsWith(src.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)) return DragDropEffects.None;
                    if (RemoteManager.Parent(s) is { } par && RNorm(par) == tgt) return DragDropEffects.None; // its own folder
                }
            }
            bool sameServer = destRemote && sources.All(s => IsRemote(s) &&
                string.Equals(RemoteManager.Split(s).Name, RemoteManager.Split(target).Name, StringComparison.OrdinalIgnoreCase));
            bool rmove = shift || (!ctrl && sameServer);
            return rmove ? DragDropEffects.Move : DragDropEffects.Copy;
        }

        string tg = target.TrimEnd('\\');
        foreach (var s in sources)
        {
            string src = s.TrimEnd('\\');
            if (string.Equals(src, tg, StringComparison.OrdinalIgnoreCase)) return DragDropEffects.None;
            if (tg.StartsWith(src + "\\", StringComparison.OrdinalIgnoreCase)) return DragDropEffects.None; // into itself
        }
        bool sameDrive = sources.All(s => string.Equals(Path.GetPathRoot(s), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase));
        bool move = shift || (!ctrl && sameDrive);
        if (move && sources.All(s => string.Equals(Path.GetDirectoryName(s.TrimEnd('\\')), tg, StringComparison.OrdinalIgnoreCase)))
            return DragDropEffects.None; // dropping in its own folder
        return move ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    private string ListDropFolder(DragEventArgs e, string[] sources)
    {
        var hit = List.InputHitTest(e.GetPosition(List)) as DependencyObject;
        if (FindAncestor<ListViewItem>(hit)?.DataContext is FileItem { IsDirectory: true } f &&
            !sources.Contains(f.FullPath, StringComparer.OrdinalIgnoreCase))
            return f.FullPath;
        return CurrentPath;
    }

    private void List_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        var sources = DropSources(e.Data);
        if (sources == null) return;
        e.Effects = ChooseEffect(sources, ListDropFolder(e, sources), e);
    }

    private void List_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var sources = DropSources(e.Data);
        if (sources == null) return;
        string target = ListDropFolder(e, sources);
        var effect = ChooseEffect(sources, target, e);
        if (effect == DragDropEffects.None) return;
        bool move = effect == DragDropEffects.Move;
        _ = Dispatcher.InvokeAsync(() => TransferInto(sources, target, move));
    }

    private string TreeDropFolder(DragEventArgs e)
    {
        var hit = Tree.InputHitTest(e.GetPosition(Tree)) as DependencyObject;
        return FindAncestor<TreeViewItem>(hit)?.Tag is string p && p != DummyTag && !p.StartsWith('<') ? p : "";
    }

    private void Tree_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        var sources = DropSources(e.Data);
        if (sources == null) return;
        e.Effects = ChooseEffect(sources, TreeDropFolder(e), e);
    }

    private void Tree_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var sources = DropSources(e.Data);
        if (sources == null) return;
        string target = TreeDropFolder(e);
        var effect = ChooseEffect(sources, target, e);
        if (effect == DragDropEffects.None) return;
        bool move = effect == DragDropEffects.Move;
        _ = Dispatcher.InvokeAsync(() => TransferInto(sources, target, move));
    }

    // ───────────────────────── Contextmenu ─────────────────────────

    /// <summary>In the details view every row is as wide as the list; the part of the row to the right of the last column counts as empty space.</summary>
    private bool IsBeyondColumns(MouseEventArgs e, ListViewItem lvi)
    {
        if (_effMode != 0 || _gridView.Columns.Count == 0) return false;
        double w = _gridView.Columns.Sum(c => c.ActualWidth);
        return e.GetPosition(lvi).X > w + 4;
    }

    private static bool InTextBox(object? src) => src is DependencyObject d && FindAncestor<TextBox>(d) != null;

    private void List_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        if (InTextBox(src)) return; // normal text menu (copy, paste, ...) in the rename box
        if (FindAncestor<GridViewColumnHeader>(src) != null || FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(src) != null) return;
        var lvi = FindAncestor<ListViewItem>(src);
        if (lvi != null && IsBeyondColumns(e, lvi)) lvi = null;
        if (lvi != null)
        {
            if (!lvi.IsSelected) { List.SelectedItems.Clear(); lvi.IsSelected = true; }
            lvi.Focus();
        }
        else
        {
            List.SelectedItems.Clear();
            e.Handled = true; // otherwise the row under the pointer selects itself again
        }
    }

    private void List_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        if (InTextBox(src)) return;
        if (FindAncestor<GridViewColumnHeader>(src) != null) { e.Handled = true; ShowColumnMenu(); return; }
        if (FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(src) != null) return;
        e.Handled = true;
        var item = FindAncestor<ListViewItem>(src);
        ShowContextMenu(item != null && !IsBeyondColumns(e, item));
    }

    private void ShowContextMenu(bool onItems)
    {
        if (IsRemoteView) { ShowRemoteContextMenu(onItems); return; }
        Native.GetCursorPos(out var pt);
        var hwnd = Hwnd;
        bool used = false, skip = false, renameRequested = false, pasted = false;
        HashSet<string>? before = null;

        if (onItems && List.SelectedItems.Count > 0)
        {
            var sel = List.SelectedItems.Cast<FileItem>().ToList();
            var extras = new List<(int, string)>();
            const int OpenTab = ShellMenu.CustomBase;
            const int FavId = ShellMenu.CustomBase + 1;
            if (sel.Count == 1 && sel[0].IsDirectory)
            {
                extras.Add((OpenTab, "Open in new tab"));
                extras.Add((FavId, Settings.IsFavorite(sel[0].FullPath) ? "Remove from favorites" : "Add to favorites"));
            }

            used = ShellMenu.ShowItems(hwnd, sel.Select(i => i.FullPath).ToList(), pt.X, pt.Y, extras, (custom, verb) =>
            {
                if (custom == OpenTab) { skip = true; OpenInNewTab?.Invoke(sel[0].FullPath); return true; }
                if (custom == FavId) { skip = true; Settings.ToggleFavorite(sel[0].FullPath); return true; }
                if (verb == "open" && sel.Count == 1 && sel[0].IsDirectory) { skip = true; Navigate(sel[0].FullPath); return true; }
                if (verb == "rename") { renameRequested = true; return true; }
                if (verb == "copy") { CopySelected(); return true; }
                if (verb == "cut") { CutSelected(); return true; }
                if (verb == "delete") { Dispatcher.InvokeAsync(() => DeleteSelected(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))); return true; }
                if (verb == "paste" && sel.Count == 1 && sel[0].IsDirectory) { string tgt = sel[0].FullPath; Dispatcher.InvokeAsync(() => Paste(tgt)); return true; }
                return false;
            });
        }
        else if (CurrentPath != "")
        {
            if (!_searchMode) before = _items.Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The shell's own menu for an empty spot has no Paste (that item comes from Explorer's view), so add it when files are on the clipboard
            const int PasteId = ShellMenu.CustomBase + 2;
            var bgExtras = new List<(int, string)>();
            if (RemoteClipAvailable || FileOps.GetClipboard() != null) bgExtras.Add((PasteId, "Paste"));
            used = ShellMenu.ShowBackground(hwnd, CurrentPath, pt.X, pt.Y, (custom, verb) =>
            {
                if (custom == PasteId || verb == "paste") { pasted = true; Dispatcher.InvokeAsync(() => Paste()); return true; }
                return false;
            }, bgExtras);
        }
        if (renameRequested)
        {
            // start the edit box only after the menu is gone, and don't refresh the list (that would cancel the edit)
            Dispatcher.InvokeAsync(BeginRename, DispatcherPriority.Background);
            return;
        }
        if (used && !skip) MarkUsed();
        if (before != null && used && !pasted) { _ = SelectNewItemAsync(before); return; }
        AfterAction();
    }

    /// <summary>Hidden/system entries are not in the list unless "Hidden" is on, so they can't be the item that was just created.</summary>
    private static bool ShownInList(string path)
    {
        if (AppSettings.ShowHidden) return true;
        try { return (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) == 0; }
        catch { return true; }
    }

    /// <summary>After "New" in the background menu (e.g. Text document): select the new item and start renaming it, like Explorer.
    /// "before" is the list as it was shown (no disk access needed, so it also works on slow network drives).</summary>
    private async Task SelectNewItemAsync(HashSet<string> before)
    {
        string dir = CurrentPath;
        bool network = ShellInfo.IsNetwork(dir);
        int tries = network ? 50 : 30, delay = network ? 100 : 50; // a network drive can take a moment to show the new file
        string? created = null;
        for (int i = 0; i < tries && created == null; i++)
        {
            await Task.Delay(delay);
            created = await Task.Run(() =>
            {
                try
                {
                    return Directory.EnumerateFileSystemEntries(dir)
                        .Where(p => !before.Contains(p) && ShownInList(p))
                        .OrderByDescending(p => File.GetCreationTimeUtc(p))
                        .FirstOrDefault();
                }
                catch { return null; }
            });
        }
        await LoadAsync(dir, true);
        if (created == null || !string.Equals(CurrentPath, dir, StringComparison.OrdinalIgnoreCase)) return;
        SelectByPath(created);
        BeginRename();
    }

    // ───────────────────────── Toetsen / muis ─────────────────────────

    private void View_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1) { GoBack(); e.Handled = true; }
        else if (e.ChangedButton == MouseButton.XButton2) { GoForward(); e.Handled = true; }
    }

    private void View_PreviewKeyDown(object sender, KeyEventArgs e) => ProcessKey(e);

    /// <summary>Keyboard shortcuts for the folder view (also used by the window when the focus is elsewhere).</summary>
    public void ProcessKey(KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (alt)
        {
            if (key == Key.Left) GoBack();
            else if (key == Key.Right) GoForward();
            else if (key == Key.Up) GoUp();
            else return;
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.Enter: OpenSelected(); break;
            case Key.Space when !ctrl && !shift && List.IsKeyboardFocusWithin:
                if (!QuickLook()) return;
                break;
            case Key.Back: GoBack(); break;
            case Key.F5: Refresh(); break;
            case Key.F2: BeginRename(); break;
            case Key.Delete: DeleteSelected(shift); break;
            case Key.Apps: ShowContextMenu(List.SelectedItems.Count > 0); break;
            case Key.F10 when shift: ShowContextMenu(List.SelectedItems.Count > 0); break;
            case Key.C when ctrl: CopySelected(); break;
            case Key.X when ctrl: CutSelected(); break;
            case Key.V when ctrl: Paste(); break;
            case Key.Z when ctrl: UndoLast(); break;
            case Key.Y when ctrl: RedoLast(); break;
            case Key.N when ctrl && shift: NewFolder(); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Space: large floating preview of the selected (local) file.</summary>
    private bool QuickLook()
    {
        if (List.SelectedItems.Count != 1 || List.SelectedItem is not FileItem { IsDirectory: false, IsDrive: false } f) return false;
        if (IsRemote(f.FullPath) || !File.Exists(f.FullPath) || !PreviewPane.CanPreview(Path.GetExtension(f.Name))) return false;
        var owner = Window.GetWindow(this);
        if (owner == null) return false;
        QuickLookWindow.Show(owner, f.FullPath);
        return true;
    }

    // ───────────────────────── Zijbalk ─────────────────────────

    private static UIElement NodeHeader(ImageSource? icon, string text, double topMargin = 0) =>
        new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, topMargin, 0, 0),
            Children =
            {
                new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(2, 0, 8, 0) },
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }
            }
        };

    private TreeViewItem MakeNode(string path, string label, ImageSource? icon, bool expandable, double top = 0)
    {
        var n = new TreeViewItem { Header = NodeHeader(icon, label, top), Tag = path };
        if (expandable)
        {
            n.Items.Add(new TreeViewItem { Tag = DummyTag });
            n.Expanded += Node_Expanded;
        }
        return n;
    }

    private int _quickCount;
    private int _favCount;

    private void RefreshFavorites()
    {
        for (int i = 0; i < _favCount; i++) Tree.Items.RemoveAt(_quickCount);
        _favCount = 0;
        foreach (var p in Settings.Favorites)
        {
            var e = ShellInfo.Real(p);
            string label = string.IsNullOrEmpty(Path.GetFileName(p)) ? e.Display : Path.GetFileName(p);
            var n = MakeNode(p, label, e.Icon ?? ShellInfo.Folder().Icon, false, _favCount == 0 ? 10 : 0);
            n.ToolTip = p;
            var menu = new ContextMenu();
            var open = new MenuItem { Header = "Open in new tab" };
            open.Click += (_, _) => OpenInNewTab?.Invoke(p);
            var rem = new MenuItem { Header = "Remove from favorites" };
            rem.Click += (_, _) => Settings.RemoveFavorite(p);
            menu.Items.Add(open);
            menu.Items.Add(rem);
            n.ContextMenu = menu;
            Tree.Items.Insert(_quickCount + _favCount, n);
            _favCount++;
        }
    }

    private void BuildSidebar()
    {
        Tree.Items.Clear();
        _favCount = 0;
        var quick = new List<string?>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            ShellInfo.DownloadsFolder(),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        foreach (var p in quick.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p)))
        {
            var e = ShellInfo.Real(p!);
            Tree.Items.Add(MakeNode(p!, e.Display, e.Icon, false));
        }
        _quickCount = Tree.Items.Count;
        RefreshFavorites();

        var pcIcon = ShellInfo.Real("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}");
        var pc = MakeNode("", "This PC", pcIcon.Icon, false, 10);
        foreach (var d in DriveInfo.GetDrives())
        {
            var e = ShellInfo.Real(d.Name);
            pc.Items.Add(MakeNode(d.Name, e.Display, e.Icon, true));
        }
        pc.IsExpanded = true;
        Tree.Items.Add(pc);

        AddRemoteGroup();
    }

    private void Node_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem n) return;
        if (n.Items.Count != 1 || n.Items[0] is not TreeViewItem d || (d.Tag as string) != DummyTag) return;
        n.Items.Clear();
        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = AppSettings.ShowHidden ? (FileAttributes)0 : FileAttributes.Hidden | FileAttributes.System
            };
            var dirs = new DirectoryInfo((string)n.Tag).EnumerateDirectories("*", opts).Select(x => x.FullName).ToList();
            dirs.Sort(Native.StrCmpLogicalW);
            var icon = ShellInfo.Folder().Icon;
            foreach (var p in dirs) n.Items.Add(MakeNode(p, Path.GetFileName(p), icon, true));
        }
        catch { }
    }

    private void Tree_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        if (FindAncestor<System.Windows.Controls.Primitives.ToggleButton>(src) != null) return;
        var n = FindAncestor<TreeViewItem>(src);
        if (n?.Tag is string path && path != DummyTag)
        {
            if (path == "<addremote>") RemoteAdminRequested?.Invoke("add", null);
            else if (!path.StartsWith('<')) Navigate(path);
        }
    }

    // ───────────────────────── Hulpjes ─────────────────────────

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            var r = FindChild<T>(c);
            if (r != null) return r;
        }
        return null;
    }
}
