using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Fonzieplorer;

/// <summary>FTP / FTPS / SFTP support of the folder view: listing, open/edit, transfers, context menu.</summary>
public partial class ExplorerView
{
    public bool IsRemoteView => RemoteManager.IsRemote(CurrentPath);
    private static bool IsRemote(string? p) => RemoteManager.IsRemote(p);

    public event Action<string, RemoteProfile?>? RemoteAdminRequested;

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();

    private static List<string>? _remoteClip;
    private static bool _remoteClipCut;
    private static uint _remoteClipSeq;
    private bool _remoteBusy;

    private void Busy(string text) => Dispatcher.BeginInvoke(() => StatusText.Text = text);

    private async Task<LoadResult> LoadRemoteAsync(string path)
    {
        var entries = await RemoteManager.ListAsync(path);
        bool hidden = AppSettings.ShowHidden;
        var items = entries
            .Where(e => hidden || !e.Name.StartsWith('.'))
            .Select(e => new FileItem
            {
                Name = e.Name,
                FullPath = RemoteManager.Combine(path, e.Name),
                IsDirectory = e.IsDir,
                Modified = e.Modified,
                Size = e.IsDir ? null : e.Size
            }).ToList();
        return new LoadResult(items, "");
    }

    private bool RemoteNotSupported(string what)
    {
        if (!IsRemoteView) return false;
        MessageBox.Show(Window.GetWindow(this), $"{what} isn't available on an FTP/SFTP server.", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    private void ReportRemoteError(string what, Exception ex)
    {
        MessageBox.Show(Window.GetWindow(this), $"{what}\n\n{RemoteDialog.Describe(ex)}", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ───────────────────────── Clipboard ─────────────────────────

    private void RemoteCopyToClip(bool cut)
    {
        var paths = SelectedPaths();
        if (paths.Count == 0) return;
        _remoteClip = paths;
        _remoteClipCut = cut;
        try { Clipboard.SetText(string.Join("\r\n", paths)); } catch { }
        _remoteClipSeq = GetClipboardSequenceNumber();
    }

    private static bool RemoteClipAvailable => _remoteClip != null && GetClipboardSequenceNumber() == _remoteClipSeq;

    private bool TryPasteRemoteClip(string dest)
    {
        if (!RemoteClipAvailable) return false;
        var paths = _remoteClip!;
        bool cut = _remoteClipCut;
        if (cut) _remoteClip = null;
        TransferInto(paths, dest, cut);
        return true;
    }

    // ───────────────────────── Transfers ─────────────────────────

    /// <summary>Copy or move between this PC and a server, or between servers. Several transfers may run at the same time.</summary>
    private async Task RemoteTransferAsync(IReadOnlyList<string> sources, string destDir, bool move)
    {
        string? error = null;
        using var job = TransferManager.StartJob(Busy);
        try
        {
            Busy("Scanning…");
            bool destRemote = IsRemote(destDir);
            var direct = new List<(string Src, RemoteManager.TransferPlan Plan, bool FromRemote)>();
            var viaTemp = new List<string>();

            foreach (var s in sources)
            {
                bool srcRemote = IsRemote(s);
                if (srcRemote && !destRemote) direct.Add((s, await RemoteManager.PlanDownloadAsync(s, destDir), true));
                else if (!srcRemote && destRemote) direct.Add((s, await RemoteManager.PlanUploadAsync(s, destDir), false));
                else viaTemp.Add(s);
            }

            if (direct.Count > 0)
            {
                await RemoteManager.ExecuteAsync(direct.Select(d => d.Plan).ToList());
                if (move)
                    foreach (var d in direct.Where(d => !d.Plan.Skipped))
                    {
                        if (d.FromRemote) await RemoteManager.DeleteAsync(d.Src);
                        else FileOps.Delete(new[] { d.Src });
                    }
            }

            // server to server
            foreach (var s in viaTemp)
            {
                bool sameServer = string.Equals(RemoteManager.Split(s).Name, RemoteManager.Split(destDir).Name, StringComparison.OrdinalIgnoreCase);
                if (sameServer && move) { await RemoteManager.RenameMoveAsync(s, destDir); continue; }
                string tmp = Path.Combine(RemoteManager.TempRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tmp);
                try
                {
                    var down = await RemoteManager.PlanDownloadAsync(s, tmp);
                    await RemoteManager.ExecuteAsync(new[] { down });
                    var ups = new List<RemoteManager.TransferPlan>();
                    foreach (var item in Directory.EnumerateFileSystemEntries(tmp))
                        ups.Add(await RemoteManager.PlanUploadAsync(item, destDir));
                    await RemoteManager.ExecuteAsync(ups);
                    if (move) await RemoteManager.DeleteAsync(s);
                }
                finally { try { Directory.Delete(tmp, true); } catch { } }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = RemoteDialog.Describe(ex); }

        if (error != null)
            MessageBox.Show(Window.GetWindow(this), $"The transfer stopped.\n\n{error}", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        MarkUsed();
        Refresh();
    }

    public void UploadFilesDialog()
    {
        if (!IsRemoteView) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Upload files", Multiselect = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) TransferInto(dlg.FileNames, CurrentPath, false);
    }

    private void DownloadSelectedTo()
    {
        var paths = SelectedPaths();
        if (paths.Count == 0) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Download to" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        _ = RemoteTransferAsync(paths, dlg.FolderName, false);
    }

    // ───────────────────────── Delete / rename / new folder ─────────────────────────

    private async Task RemoteDeleteSelectedAsync()
    {
        var paths = SelectedPaths();
        if (paths.Count == 0 || _remoteBusy) return;
        var r = MessageBox.Show(Window.GetWindow(this),
            $"Permanently delete {(paths.Count == 1 ? "'" + RemoteManager.FileName(paths[0]) + "'" : paths.Count + " items")} from the server?\n\nThis can't be undone.",
            "Delete from server", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (r != MessageBoxResult.Yes) return;
        _remoteBusy = true;
        try
        {
            foreach (var p in paths)
            {
                Busy($"Deleting {RemoteManager.FileName(p)}…");
                await RemoteManager.DeleteAsync(p);
            }
        }
        catch (Exception ex) { ReportRemoteError("Couldn't delete everything.", ex); }
        finally { _remoteBusy = false; }
        MarkUsed();
        Refresh();
    }

    private async Task RemoteRenameAsync(FileItem it, string name)
    {
        string newUrl = RemoteManager.Combine(RemoteManager.Parent(it.FullPath) ?? it.FullPath, name);
        try
        {
            if (await RemoteManager.ExistsAsync(newUrl))
            {
                MessageBox.Show(Window.GetWindow(this), $"'{name}' already exists.", "Rename", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            await RemoteManager.RenameAsync(it.FullPath, name);
        }
        catch (Exception ex) { ReportRemoteError($"Couldn't rename '{it.Name}'.", ex); return; }
        MarkUsed();
        await LoadAsync(CurrentPath, true);
        SelectByPath(newUrl);
    }

    private async Task RemoteNewFolderAsync()
    {
        string name = "New folder";
        var names = new HashSet<string>(_items.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        for (int i = 2; names.Contains(name); i++) name = $"New folder ({i})";
        string url = RemoteManager.Combine(CurrentPath, name);
        try { await RemoteManager.MkdirAsync(url); }
        catch (Exception ex) { ReportRemoteError("Couldn't create the folder.", ex); return; }
        MarkUsed();
        await LoadAsync(CurrentPath, true);
        SelectByPath(url);
        BeginRename();
    }

    // ───────────────────────── Open / edit ─────────────────────────

    private static readonly List<EditSession> Sessions = new();

    /// <summary>Downloads the file, opens it, and uploads it again every time it is saved.</summary>
    private async Task RemoteOpenAsync(string url)
    {
        string name = RemoteManager.FileName(url);
        string dir = Path.Combine(RemoteManager.TempRoot, Guid.NewGuid().ToString("N")[..10]);
        string local = Path.Combine(dir, name);
        try
        {
            Busy($"Downloading {name}…");
            RemoteManager.CurrentMeter.Value = new TransferMeter(Busy);
            long size = _items.FirstOrDefault(i => i.FullPath == url)?.Size ?? -1;
            await RemoteManager.DownloadFileAsync(url, local, size);
        }
        catch (Exception ex)
        {
            ReportRemoteError($"Couldn't download '{name}'.", ex);
            UpdateStatus();
            return;
        }
        try
        {
            Sessions.Add(new EditSession(local, url, this));
            string? exe = ResolveEditor(Settings.Current.RemoteEditor, out string? problem);
            if (problem != null)
                MessageBox.Show(Window.GetWindow(this), problem + "\n\nThe file is opened with the Windows default program instead.", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Information);
            if (exe != null) Process.Start(new ProcessStartInfo(exe, $"\"{local}\"") { UseShellExecute = false, WorkingDirectory = dir });
            else Process.Start(new ProcessStartInfo(local) { UseShellExecute = true, WorkingDirectory = dir });
            Busy($"Opened {name}. When you save it, it is uploaded to the server again.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Finds the chosen editor; null = use the Windows default (problem explains why, if the choice was not found).</summary>
    private static string? ResolveEditor(string choice, out string? problem)
    {
        problem = null;
        if (string.IsNullOrEmpty(choice)) return null;
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = choice switch
        {
            "npp" => new[] { Path.Combine(pf, "Notepad++", "notepad++.exe"), Path.Combine(pf86, "Notepad++", "notepad++.exe"), Path.Combine(local, "Programs", "Notepad++", "notepad++.exe") },
            "vscode" => new[] { Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"), Path.Combine(pf, "Microsoft VS Code", "Code.exe"), Path.Combine(pf86, "Microsoft VS Code", "Code.exe") },
            _ => new[] { choice }
        };
        foreach (var c in candidates) if (File.Exists(c)) return c;
        string name = choice == "npp" ? "Notepad++" : choice == "vscode" ? "VS Code" : choice;
        problem = $"{name} was not found.";
        return null;
    }

    internal void AfterRemoteSave(string url)
    {
        Busy($"Saved {RemoteManager.FileName(url)} to the server.");
        if (string.Equals(CurrentPath, RemoteManager.Parent(url), StringComparison.OrdinalIgnoreCase)) Refresh();
    }

    private sealed class EditSession
    {
        private readonly string _local, _url;
        private readonly ExplorerView _view;
        private readonly FileSystemWatcher _watcher;
        private readonly System.Threading.Timer _timer;
        private DateTime _uploaded;
        private bool _uploading;

        public EditSession(string local, string url, ExplorerView view)
        {
            _local = local; _url = url; _view = view;
            _uploaded = File.GetLastWriteTimeUtc(local);
            _timer = new System.Threading.Timer(_ => _view.Dispatcher.InvokeAsync(UploadAsync), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(local)!, Path.GetFileName(local))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _watcher.Changed += (_, _) => Kick();
            _watcher.Created += (_, _) => Kick();
            _watcher.Renamed += (_, _) => Kick();
        }

        private void Kick() => _timer.Change(1200, Timeout.Infinite);

        private async Task UploadAsync()
        {
            if (_uploading) { Kick(); return; }
            if (!File.Exists(_local)) return;
            var stamp = File.GetLastWriteTimeUtc(_local);
            if (stamp == _uploaded) return;
            _uploading = true;
            try
            {
                for (int i = 0; ; i++)
                {
                    try
                    {
                        await RemoteManager.UploadFileAsync(_local, _url);
                        _uploaded = stamp;
                        _view.AfterRemoteSave(_url);
                        return;
                    }
                    catch (IOException) when (i < 5) { await Task.Delay(600); } // the editor may still hold the file
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(Window.GetWindow(_view) ?? Application.Current.MainWindow,
                    $"Couldn't save '{RemoteManager.FileName(_url)}' to the server.\n\n{RemoteDialog.Describe(ex)}\n\nSave the file again in your editor to retry.",
                    "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { _uploading = false; }
        }
    }

    // ───────────────────────── Preview ─────────────────────────

    private int _remotePreviewGen;

    private async Task RemotePreviewAsync(FileItem f)
    {
        int gen = ++_remotePreviewGen;
        if (!PreviewPane.CanPreview(Path.GetExtension(f.Name))) { Preview.Clear("No preview available for this file type."); return; }
        if ((f.Size ?? 0) > 30L * 1024 * 1024) { Preview.Clear("This file is too large to preview from a server."); return; }
        try
        {
            string local = Path.Combine(RemoteManager.TempRoot, "preview", Guid.NewGuid().ToString("N")[..8], f.Name);
            await RemoteManager.DownloadFileAsync(f.FullPath, local);
            if (gen != _remotePreviewGen || List.SelectedItem != f) return;
            await Preview.ShowAsync(local);
        }
        catch (Exception ex)
        {
            if (gen == _remotePreviewGen) Preview.Clear("Can't preview this file.\n" + RemoteDialog.Describe(ex));
        }
    }

    private async Task ChangePermissionsAsync(string url)
    {
        try
        {
            int mode = await RemoteManager.GetModeAsync(url);
            var dlg = new PermissionsDialog(RemoteManager.FileName(url), mode) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) return;
            await RemoteManager.ChmodAsync(url, dlg.Mode);
            Busy($"Permissions of {RemoteManager.FileName(url)} set to {Convert.ToString(dlg.Mode, 8).PadLeft(3, '0')}.");
        }
        catch (Exception ex) { ReportRemoteError("Couldn't change the permissions.", ex); }
    }

    // ───────────────────────── Context menu ─────────────────────────

    private void ShowRemoteContextMenu(bool onItems)
    {
        var menu = new ContextMenu { PlacementTarget = List, Placement = PlacementMode.MousePoint };
        void Add(string text, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled, Opacity = enabled ? 1 : 0.4 };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        var sel = List.SelectedItems.Cast<FileItem>().ToList();
        bool clip = RemoteClipAvailable || FileOps.GetClipboard() != null;
        if (onItems && sel.Count > 0)
        {
            Add("Open", OpenSelected);
            if (sel.Count == 1 && !sel[0].IsDirectory) { string eu = sel[0].FullPath; Add("Edit in Fonzieplorer", () => RemoteEditorWindow.Open(eu)); }
            Add("Download to…", DownloadSelectedTo);
            Add("Cut", CutSelected);
            Add("Copy", CopySelected);
            if (sel.Count == 1 && sel[0].IsDirectory) { string t = sel[0].FullPath; Add("Paste into folder", () => Paste(t), clip); }
            if (sel.Count == 1 && RemoteManager.Find(RemoteManager.Split(sel[0].FullPath).Name) is { } prof &&
                prof.WebUrl(RemoteManager.RemotePath(sel[0].FullPath)) is { } web)
            {
                Add("Open in browser", () =>
                {
                    try { Process.Start(new ProcessStartInfo(web) { UseShellExecute = true }); }
                    catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "Fonzieplorer"); }
                });
                Add("Copy URL", () => { try { Clipboard.SetText(web); Busy("Copied " + web); } catch { } });
            }
            if (sel.Count == 1) { string pu = sel[0].FullPath; Add("Permissions…", () => _ = ChangePermissionsAsync(pu)); }
            Add("Rename", BeginRename, sel.Count == 1);
            Add("Delete", () => DeleteSelected());
        }
        else
        {
            Add("Paste", () => Paste(), clip);
            Add("New folder", NewFolder);
            Add("Upload files…", UploadFilesDialog);
            Add("Refresh", Refresh);
        }
        menu.IsOpen = true;
    }

    // ───────────────────────── Sidebar group ─────────────────────────

    private void AddRemoteGroup()
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        header.Children.Add(new TextBlock { Text = "", FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont"), Width = 20, Margin = new Thickness(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(new TextBlock { Text = "FTP / SFTP", VerticalAlignment = VerticalAlignment.Center });
        var group = new TreeViewItem { Header = header, Tag = "<ftpgroup>", IsExpanded = true };

        foreach (var p in Settings.Current.Remotes)
        {
            var prof = p;
            var h = new StackPanel { Orientation = Orientation.Horizontal };
            h.Children.Add(new TextBlock { Text = prof.Protocol == RemoteProtocol.Sftp ? "" : "", FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont"), Width = 20, Margin = new Thickness(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            h.Children.Add(new TextBlock { Text = prof.Name, VerticalAlignment = VerticalAlignment.Center });
            var node = new TreeViewItem { Header = h, Tag = prof.StartUrl, ToolTip = $"{prof.Scheme}://{prof.User}@{prof.Host}:{prof.Port}" };
            var menu = new ContextMenu();
            void Item(string text, Action a) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => a(); menu.Items.Add(mi); }
            Item("Open in new tab", () => OpenInNewTab?.Invoke(prof.StartUrl));
            Item("Edit connection…", () => RemoteAdminRequested?.Invoke("edit", prof));
            Item("Disconnect", () => RemoteManager.Disconnect(prof.Name));
            Item("Delete connection", () => RemoteAdminRequested?.Invoke("delete", prof));
            node.ContextMenu = menu;
            group.Items.Add(node);
        }

        var addH = new StackPanel { Orientation = Orientation.Horizontal };
        addH.Children.Add(new TextBlock { Text = "", FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont"), Width = 20, Margin = new Thickness(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        addH.Children.Add(new TextBlock { Text = "Add connection…", VerticalAlignment = VerticalAlignment.Center });
        group.Items.Add(new TreeViewItem { Header = addH, Tag = "<addremote>" });
        Tree.Items.Add(group);
    }
}
