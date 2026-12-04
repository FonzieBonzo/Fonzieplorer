using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

/// <summary>Dialog to view and change Unix permissions (chmod) of a file or folder on a server.</summary>
internal sealed class PermissionsDialog : Window
{
    private readonly CheckBox[,] _box = new CheckBox[3, 3]; // [owner/group/others, r/w/x]
    private readonly TextBox _octal = new() { Width = 70, Height = 28, MaxLength = 4 };
    private bool _busy;

    public int Mode { get; private set; }

    private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    public PermissionsDialog(string name, int mode)
    {
        Title = "Permissions";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("ChromeBrush");
        Foreground = Res("TextBrush");
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);

        var p = new StackPanel { Margin = new Thickness(22, 16, 22, 18) };
        p.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (mode < 0) p.Children.Add(new TextBlock { Text = "The server did not report the current permissions.", Margin = new Thickness(0, 4, 0, 0), Foreground = Res("SubTextBrush"), TextWrapping = TextWrapping.Wrap });

        var g = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        for (int c = 0; c < 4; c++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = c == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        string[] who = { "Owner", "Group", "Others" };
        string[] what = { "Read", "Write", "Execute" };
        for (int c = 0; c < 3; c++)
        {
            var h = new TextBlock { Text = what[c], Margin = new Thickness(14, 0, 0, 6), Foreground = Res("SubTextBrush") };
            Grid.SetColumn(h, c + 1);
            g.Children.Add(h);
        }
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int r = 0; r < 3; r++)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = who[r], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
            Grid.SetRow(l, r + 1);
            g.Children.Add(l);
            for (int c = 0; c < 3; c++)
            {
                var cb = new CheckBox { Margin = new Thickness(14, 4, 0, 4), HorizontalAlignment = HorizontalAlignment.Left, Foreground = Res("TextBrush") };
                cb.Checked += (_, _) => FromBoxes();
                cb.Unchecked += (_, _) => FromBoxes();
                Grid.SetRow(cb, r + 1); Grid.SetColumn(cb, c + 1);
                _box[r, c] = cb;
                g.Children.Add(cb);
            }
        }
        p.Children.Add(g);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        row.Children.Add(new TextBlock { Text = "Octal:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        row.Children.Add(_octal);
        p.Children.Add(row);
        _octal.TextChanged += (_, _) => FromOctal();

        var ok = new Button { Content = "Apply", IsDefault = true, Style = (Style)FindResource("DialogButton"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("DialogButton") };
        ok.Click += (_, _) => { Mode = Current(); DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        p.Children.Add(buttons);
        Content = p;

        SetMode(mode < 0 ? 0x1A4 /* 644 */ : mode & 0x1FF);
    }

    private int Current()
    {
        int m = 0;
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                if (_box[r, c].IsChecked == true) m |= 1 << (8 - (r * 3 + c));
        return m;
    }

    private void SetMode(int m)
    {
        _busy = true;
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                _box[r, c].IsChecked = (m & (1 << (8 - (r * 3 + c)))) != 0;
        _octal.Text = Convert.ToString(m, 8).PadLeft(3, '0');
        _busy = false;
    }

    private void FromBoxes()
    {
        if (_busy) return;
        _busy = true;
        _octal.Text = Convert.ToString(Current(), 8).PadLeft(3, '0');
        _busy = false;
    }

    private void FromOctal()
    {
        if (_busy) return;
        string t = _octal.Text.Trim();
        if (t.Length < 3 || t.Any(ch => ch < '0' || ch > '7')) return;
        SetMode(Convert.ToInt32(t, 8) & 0x1FF);
    }
}

/// <summary>A small text editor for files on a server: open, change, Ctrl+S uploads them again.</summary>
internal sealed class RemoteEditorWindow : Window
{
    private readonly string _url;
    private readonly TextBox _box = new()
    {
        AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), FontSize = 13,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        BorderThickness = new Thickness(0), Padding = new Thickness(8), TextWrapping = TextWrapping.NoWrap
    };
    private readonly TextBlock _status = new() { Margin = new Thickness(12, 6, 12, 6) };
    private readonly Button _save;
    private bool _dirty, _loaded, _bom, _crlf;
    private const long MaxBytes = 5 * 1024 * 1024;

    private RemoteEditorWindow(string url)
    {
        _url = url;
        Width = 900; Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = Application.Current.MainWindow;
        Background = (Brush)Application.Current.FindResource("BgBrush");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);
        UpdateTitle();

        _box.Background = (Brush)Application.Current.FindResource("BgBrush");
        _box.Foreground = (Brush)Application.Current.FindResource("TextBrush");
        _box.CaretBrush = (Brush)Application.Current.FindResource("TextBrush");
        _box.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='TextBox'>" +
            "<ScrollViewer x:Name='PART_ContentHost' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' VerticalAlignment='Stretch' HorizontalAlignment='Stretch'/>" +
            "</ControlTemplate>");
        _box.VerticalContentAlignment = VerticalAlignment.Top;
        _box.IsEnabled = false;
        _box.TextChanged += (_, _) => { if (_loaded) { _dirty = true; UpdateTitle(); _save!.IsEnabled = true; } };

        _save = new Button { Content = "Save (Ctrl+S)", Style = (Style)FindResource("DialogButton"), Margin = new Thickness(8, 6, 8, 6), Padding = new Thickness(12, 0, 12, 0), IsEnabled = false };
        _save.Click += async (_, _) => await SaveAsync();
        _status.Foreground = (Brush)Application.Current.FindResource("SubTextBrush");

        var bar = new DockPanel { Background = (Brush)Application.Current.FindResource("ChromeBrush") };
        DockPanel.SetDock(_save, Dock.Left);
        bar.Children.Add(_save);
        bar.Children.Add(_status);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_box);
        Content = root;

        InputBindings.Add(new KeyBinding(new RelayCommand(async () => await SaveAsync()), Key.S, ModifierKeys.Control));
        Closing += OnClosing;
        Loaded += async (_, _) => await LoadAsync();
    }

    private sealed class RelayCommand : ICommand
    {
        private readonly Func<Task> _run;
        public RelayCommand(Func<Task> run) => _run = run;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public async void Execute(object? parameter) => await _run();
    }

    public static void Open(string url) => new RemoteEditorWindow(url).Show();

    private void UpdateTitle() => Title = (_dirty ? "● " : "") + RemoteManager.FileName(_url) + " — " + RemoteManager.Split(_url).Name + " (Fonzieplorer editor)";

    private async Task LoadAsync()
    {
        string tmp = Path.Combine(RemoteManager.TempRoot, "edit", Guid.NewGuid().ToString("N")[..8], RemoteManager.FileName(_url));
        try
        {
            _status.Text = "Downloading…";
            await RemoteManager.DownloadFileAsync(_url, tmp);
            var info = new FileInfo(tmp);
            if (info.Length > MaxBytes) throw new IOException("This file is larger than 5 MB; open it in another editor.");
            var bytes = await File.ReadAllBytesAsync(tmp);
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8192)).Contains((byte)0)) throw new IOException("This looks like a binary file.");
            _bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            string text = new UTF8Encoding(false).GetString(bytes, _bom ? 3 : 0, bytes.Length - (_bom ? 3 : 0));
            _crlf = text.Contains("\r\n");
            _box.Text = text;
            _box.IsEnabled = true;
            _loaded = true;
            _dirty = false;
            UpdateTitle();
            _status.Text = $"{FileItem.FormatKb(bytes.Length)} · {(_crlf ? "Windows (CRLF)" : "Unix (LF)")} line endings";
            _box.Focus();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Can't open the file for editing.\n\n" + RemoteDialog.Describe(ex), "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
            _dirty = false;
            Close();
        }
    }

    private async Task<bool> SaveAsync()
    {
        if (!_loaded) return false;
        try
        {
            string text = _box.Text.Replace("\r\n", "\n");
            if (_crlf) text = text.Replace("\n", "\r\n");
            string tmp = Path.Combine(RemoteManager.TempRoot, "edit", Guid.NewGuid().ToString("N")[..8], RemoteManager.FileName(_url));
            Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
            var enc = new UTF8Encoding(_bom);
            await File.WriteAllBytesAsync(tmp, enc.GetPreamble().Concat(enc.GetBytes(text)).ToArray());
            _status.Text = "Saving to the server…";
            _save.IsEnabled = false;
            await RemoteManager.UploadFileAsync(tmp, _url);
            _dirty = false;
            UpdateTitle();
            _status.Text = "Saved to the server at " + DateTime.Now.ToString("HH:mm:ss");
            return true;
        }
        catch (Exception ex)
        {
            _save.IsEnabled = true;
            _status.Text = "Saving failed.";
            MessageBox.Show(this, "Couldn't save to the server.\n\n" + RemoteDialog.Describe(ex), "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool _closing;

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_dirty || _closing) return;
        var r = MessageBox.Show(this, $"Save the changes to '{RemoteManager.FileName(_url)}' on the server?", "Fonzieplorer editor",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) { e.Cancel = true; return; }
        if (r == MessageBoxResult.No) return;
        e.Cancel = true;
        if (await SaveAsync()) { _closing = true; Close(); }
    }
}
