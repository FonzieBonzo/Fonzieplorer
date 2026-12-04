using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

internal sealed class SettingsWindow : Window
{
    private readonly TextBox _startFolder = new() { Height = 30 };
    private readonly CheckBox _restore = new() { Content = "Restore open tabs at startup" };
    private readonly CheckBox _hidden = new() { Content = "Show hidden and system files by default" };
    private readonly CheckBox _shell = new() { Content = "Show the CMD, PowerShell and As admin buttons" };
    private readonly CheckBox _defaultExplorer = new() { Content = "Use Fonzieplorer as the default file explorer" };
    private bool _defaultWas;
    private readonly CheckBox _hover = new() { Content = "Show a picture when the mouse rests on a file (Details view)" };
    private readonly List<RadioButton> _newTab = new();
    private readonly List<RadioButton> _view = new();
    private readonly List<RadioButton> _font = new();
    private readonly List<RadioButton> _theme = new();
    private readonly List<RadioButton> _editor = new();
    private readonly TextBox _editorPath = new() { Height = 30 };
    private Button? _editorBrowse;

    private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    public SettingsWindow()
    {
        Title = "Settings";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("ChromeBrush");
        Foreground = Res("TextBrush");
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);

        var d = Settings.Current;
        _startFolder.Text = d.StartFolder;
        _restore.IsChecked = d.RestoreTabs;
        _hidden.IsChecked = d.ShowHiddenDefault;
        _shell.IsChecked = d.ShowShellButtons;
        _hover.IsChecked = d.HoverPreview;

        var panel = new StackPanel { Margin = new Thickness(22, 14, 22, 18) };

        Section(panel, "Start");
        panel.Children.Add(Label("Start folder (used when there are no tabs to restore; empty = Documents)"));
        panel.Children.Add(_startFolder);
        panel.Children.Add(Spaced(_restore));
        panel.Children.Add(Label("A new tab (+ or Ctrl+T) opens at"));
        panel.Children.Add(Radios(_newTab, d.NewTabMode, "This PC", "Documents", "Same folder as current tab"));

        Section(panel, "Look");
        panel.Children.Add(Label("Theme"));
        panel.Children.Add(Radios(_theme, d.DarkMode ? 0 : 1, "Dark", "Light"));
        panel.Children.Add(Label("Text size"));
        int fontIdx = d.FontSize <= 11 ? 0 : d.FontSize <= 12 ? 1 : d.FontSize <= 14 ? 2 : 3;
        panel.Children.Add(Radios(_font, fontIdx, "Small", "Normal", "Large", "Extra large"));
        panel.Children.Add(Label("Default view"));
        panel.Children.Add(Radios(_view, d.ViewMode, "Details", "Medium icons", "Large icons"));

        Section(panel, "Files");
        panel.Children.Add(Spaced(_hidden));
        panel.Children.Add(Spaced(_hover));

        Section(panel, "FTP / SFTP");
        panel.Children.Add(Label("Open files from any server with"));
        string cur = d.RemoteEditor;
        int sel = cur == "" ? 0 : cur == "npp" ? 1 : cur == "vscode" ? 2 : 3;
        panel.Children.Add(Radios(_editor, sel, "Windows default", "Notepad++", "VS Code", "Other program"));
        var eg = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        eg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        eg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _editorBrowse = new Button { Content = "Browse…", Style = (Style)FindResource("DialogButton"), Margin = new Thickness(8, 0, 0, 0), MinWidth = 80 };
        _editorBrowse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Program", Filter = "Programs (*.exe)|*.exe|All files|*.*" };
            if (dlg.ShowDialog(this) == true) _editorPath.Text = dlg.FileName;
        };
        Grid.SetColumn(_editorBrowse, 1);
        eg.Children.Add(_editorPath);
        eg.Children.Add(_editorBrowse);
        panel.Children.Add(eg);
        _editorPath.Text = sel == 3 ? cur : "";
        _editorPath.IsEnabled = _editorBrowse.IsEnabled = sel == 3;
        foreach (var r in _editor)
            r.Checked += (_, _) => _editorPath.IsEnabled = _editorBrowse.IsEnabled = Index(_editor) == 3;

        Section(panel, "Buttons");
        panel.Children.Add(Spaced(_shell));

        Section(panel, "Windows");
        _defaultWas = DefaultExplorer.IsEnabled();
        _defaultExplorer.IsChecked = _defaultWas;
        _defaultExplorer.Foreground = Res("TextBrush");
        panel.Children.Add(Spaced(_defaultExplorer));

        Section(panel, "Backup");
        panel.Children.Add(Label("Export or import all settings, including the FTP / SFTP accounts."));
        var ie = new StackPanel { Orientation = Orientation.Horizontal };
        var imp = new Button { Content = "Import settings…", Style = (Style)FindResource("DialogButton"), Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 8, 0) };
        var exp = new Button { Content = "Export settings…", Style = (Style)FindResource("DialogButton"), Padding = new Thickness(10, 0, 10, 0) };
        imp.Click += (_, _) => Import();
        exp.Click += (_, _) => Export();
        ie.Children.Add(imp);
        ie.Children.Add(exp);
        panel.Children.Add(ie);

        var ok = new Button { Content = "Save", IsDefault = true, Style = (Style)FindResource("DialogButton"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("DialogButton") };
        ok.Click += (_, _) => { Apply(); DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        foreach (var c in new Control[] { _restore, _hidden, _shell, _hover }) c.Foreground = Res("TextBrush");
        Content = panel;
    }

    private static void Section(Panel p, string text) =>
        p.Children.Add(new TextBlock
        {
            Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4), Foreground = Res("AccentBrush")
        });

    private static TextBlock Label(string text) =>
        new() { Text = text, Margin = new Thickness(0, 8, 0, 4), Foreground = Res("SubTextBrush"), TextWrapping = TextWrapping.Wrap };

    private static UIElement Spaced(UIElement e)
    {
        if (e is FrameworkElement f) f.Margin = new Thickness(0, 10, 0, 0);
        return e;
    }

    private static WrapPanel Radios(List<RadioButton> list, int selected, params string[] names)
    {
        var wp = new WrapPanel();
        string group = Guid.NewGuid().ToString();
        for (int i = 0; i < names.Length; i++)
        {
            var rb = new RadioButton { Content = names[i], GroupName = group, IsChecked = i == selected, Margin = new Thickness(0, 2, 16, 2), Foreground = Res("TextBrush") };
            list.Add(rb);
            wp.Children.Add(rb);
        }
        return wp;
    }

    private static int Index(List<RadioButton> l) => Math.Max(0, l.FindIndex(r => r.IsChecked == true));

    /// <summary>Makes Windows open folders in Fonzieplorer, or gives them back, when the box was changed.</summary>
    private void ApplyDefaultExplorer()
    {
        bool want = _defaultExplorer.IsChecked == true;
        if (want == _defaultWas) return;
        try
        {
            if (want)
            {
                if (MessageBox.Show(this,
                        "From now on Windows opens folders and drives in Fonzieplorer (for your account only).\n\n" +
                        "You can undo this at any time: untick this box again.",
                        "Default file explorer", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.OK) != MessageBoxResult.OK) return;
                DefaultExplorer.Enable(Environment.ProcessPath ?? throw new InvalidOperationException("Unknown program path."));
            }
            else DefaultExplorer.Disable();
            _defaultWas = want;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't change the default file explorer.\n\n" + ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Apply()
    {
        ApplyDefaultExplorer();
        double[] sizes = { 11, 12, 14, 16 };
        bool dark = Index(_theme) == 0;
        Settings.Update(d =>
        {
            d.StartFolder = _startFolder.Text.Trim();
            d.RestoreTabs = _restore.IsChecked == true;
            d.NewTabMode = Index(_newTab);
            d.ViewMode = Index(_view);
            d.FontSize = sizes[Index(_font)];
            d.ShowHiddenDefault = _hidden.IsChecked == true;
            d.ShowShellButtons = _shell.IsChecked == true;
            d.HoverPreview = _hover.IsChecked == true;
            d.DarkMode = dark;
            d.RemoteEditor = Index(_editor) switch { 1 => "npp", 2 => "vscode", 3 => _editorPath.Text.Trim(), _ => "" };
        });
        ThemeManager.Apply(dark);
        if (Application.Current.MainWindow is Window w) w.FontSize = Settings.Current.FontSize;
        if (Application.Current.MainWindow is MainWindow mw) mw.ApplySettings();
    }

    // ───────────────────────── Import / export ─────────────────────────

    private const string Magic = "pp1:";

    private static string Encrypt(string plain, string pass)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16), nonce = RandomNumberGenerator.GetBytes(12);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(pass, salt, 200_000, HashAlgorithmName.SHA256, 32);
        byte[] data = Encoding.UTF8.GetBytes(plain), cipher = new byte[data.Length], tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, data, cipher, tag);
        return Magic + Convert.ToBase64String(salt.Concat(nonce).Concat(tag).Concat(cipher).ToArray());
    }

    private static string Decrypt(string text, string pass)
    {
        byte[] all = Convert.FromBase64String(text[Magic.Length..]);
        byte[] salt = all[..16], nonce = all[16..28], tag = all[28..44], cipher = all[44..];
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(pass, salt, 200_000, HashAlgorithmName.SHA256, 32);
        byte[] plain = new byte[cipher.Length];
        using (var aes = new AesGcm(key, 16)) aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    private string? AskPassphrase(string title, string message)
    {
        var box = new PasswordBox { Height = 30, Margin = new Thickness(0, 8, 0, 0) };
        var w = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Res("ChromeBrush"), Foreground = Res("TextBrush")
        };
        w.SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(w).Handle, Settings.DarkMode);
        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)FindResource("DialogButton"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("DialogButton") };
        ok.Click += (_, _) => w.DialogResult = true;
        var bp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        bp.Children.Add(ok);
        bp.Children.Add(cancel);
        var p = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        p.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = Res("SubTextBrush") });
        p.Children.Add(box);
        p.Children.Add(bp);
        w.Content = p;
        w.Loaded += (_, _) => box.Focus();
        return w.ShowDialog() == true ? box.Password : null;
    }

    private void Export()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export settings", FileName = "Fonzieplorer-settings.json", Filter = "Settings (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        string? pass = AskPassphrase("Export settings",
            "FTP passwords are only readable on this PC. Choose a password to protect them in the export file; you need it again when importing.\n\nLeave empty to export without passwords.");
        if (pass == null) return;
        try
        {
            var data = JsonSerializer.Deserialize<Settings.Data>(JsonSerializer.Serialize(Settings.Current))!;
            foreach (var r in data.Remotes)
                r.Secret = pass.Length == 0 || r.Secret == "" ? "" : Encrypt(r.GetPassword(), pass);
            File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            MessageBox.Show(this, "Settings exported.", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Import()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Import settings", Filter = "Settings (*.json)|*.json|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var data = JsonSerializer.Deserialize<Settings.Data>(File.ReadAllText(dlg.FileName)) ?? throw new InvalidDataException("Empty file.");
            string? pass = null;
            if (data.Remotes.Any(r => r.Secret.StartsWith(Magic)))
            {
                pass = AskPassphrase("Import settings", "Enter the password that was chosen when this file was exported (it protects the FTP passwords).");
                if (pass == null) return;
            }
            foreach (var r in data.Remotes)
                r.Secret = r.Secret.StartsWith(Magic) ? RemoteProfile.Protect(Decrypt(r.Secret, pass!)) : "";
            if (MessageBox.Show(this, "This replaces all current settings and FTP / SFTP connections. Continue?", "Import settings",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            foreach (var r in Settings.Current.Remotes) RemoteManager.Disconnect(r.Name);
            Settings.Replace(data);
            ThemeManager.Apply(data.DarkMode);
            if (Application.Current.MainWindow is Window w) w.FontSize = data.FontSize;
            if (Application.Current.MainWindow is MainWindow mw) { mw.ApplySettings(); mw.RefreshSidebars(); }
            MessageBox.Show(this, "Settings imported. Open tabs and columns are fully applied after a restart.", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
        }
        catch (CryptographicException)
        {
            MessageBox.Show(this, "Wrong password.", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't import: " + ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
