using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

/// <summary>Add or edit an FTP / FTPS / SFTP connection.</summary>
internal sealed class RemoteDialog : Window
{
    private readonly RemoteProfile? _existing;
    private readonly TextBox _name = new() { Height = 30 };
    private readonly List<RadioButton> _protocol = new();
    private RemoteProtocol Proto() => (RemoteProtocol)Math.Max(0, _protocol.FindIndex(r => r.IsChecked == true));
    private readonly TextBox _host = new() { Height = 30 };
    private readonly TextBox _port = new() { Height = 30, Width = 80 };
    private readonly TextBox _user = new() { Height = 30 };
    private readonly PasswordBox _password = new() { Height = 30 };
    private readonly TextBox _key = new() { Height = 30 };
    private readonly TextBox _start = new() { Height = 30 };
    private readonly TextBox _website = new() { Height = 30 };
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Button _test, _save;
    private StackPanel? _keyPanel;

    public RemoteProfile? Result { get; private set; }

    private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    public RemoteDialog(RemoteProfile? existing)
    {
        _existing = existing;
        Title = existing == null ? "Add FTP / SFTP connection" : "Edit connection";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("ChromeBrush");
        Foreground = Res("TextBrush");
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);

        string[] names = { "SFTP (SSH)", "FTP", "FTPS (FTP over TLS)" };
        for (int i = 0; i < names.Length; i++)
            _protocol.Add(new RadioButton { Content = names[i], GroupName = "proto", Margin = new Thickness(0, 2, 18, 2), Foreground = Res("TextBrush") });
        var e = existing ?? new RemoteProfile();
        _name.Text = e.Name;
        _protocol[(int)e.Protocol].IsChecked = true;
        _host.Text = e.Host;
        _port.Text = e.Port.ToString();
        _user.Text = e.User;
        _key.Text = e.KeyFile;
        _start.Text = e.StartPath;
        _website.Text = e.Website;
        foreach (var r in _protocol) r.Checked += (_, _) => OnProtocolChanged();

        var p = new StackPanel { Margin = new Thickness(22, 14, 22, 18) };
        p.Children.Add(Label("Name (shown in the sidebar)"));
        p.Children.Add(_name);

        p.Children.Add(Label("Type"));
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var r in _protocol) row.Children.Add(r);
        p.Children.Add(row);

        p.Children.Add(Label("Server and port"));
        var hp = new Grid();
        hp.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hp.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _port.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_port, 1);
        hp.Children.Add(_host);
        hp.Children.Add(_port);
        p.Children.Add(hp);

        p.Children.Add(Label("User name"));
        p.Children.Add(_user);

        p.Children.Add(Label(existing == null ? "Password" : "Password (leave empty to keep the saved one)"));
        p.Children.Add(_password);

        _keyPanel = new StackPanel();
        _keyPanel.Children.Add(Label("Private key file (optional, SFTP only; the password above is then the key passphrase)"));
        var kg = new Grid();
        kg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var browse = new Button { Content = "Browse…", Style = (Style)FindResource("DialogButton"), Margin = new Thickness(8, 0, 0, 0), MinWidth = 80 };
        browse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Private key" };
            if (dlg.ShowDialog(this) == true) _key.Text = dlg.FileName;
        };
        Grid.SetColumn(browse, 1);
        kg.Children.Add(_key);
        kg.Children.Add(browse);
        _keyPanel.Children.Add(kg);
        p.Children.Add(_keyPanel);

        p.Children.Add(Label("Start folder on the server"));
        p.Children.Add(_start);
        p.Children.Add(Label("Website (optional): the start folder is the root of this site, for example https://easyfactuur.com"));
        p.Children.Add(_website);

        p.Children.Add(_status);

        _test = new Button { Content = "Test connection", Style = (Style)FindResource("DialogButton"), Padding = new Thickness(10, 0, 10, 0) };
        _save = new Button { Content = "Save", IsDefault = true, Style = (Style)FindResource("DialogButton"), Margin = new Thickness(8, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("DialogButton") };
        _test.Click += async (_, _) => await TestAsync();
        _save.Click += (_, _) => Save();
        var buttons = new DockPanel { Margin = new Thickness(0, 16, 0, 0), LastChildFill = false };
        DockPanel.SetDock(_test, Dock.Left);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(_save);
        right.Children.Add(cancel);
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(_test);
        buttons.Children.Add(right);
        p.Children.Add(buttons);

        Content = p;
        OnProtocolChanged(existing == null);
        Loaded += (_, _) => { if (existing == null) _name.Focus(); else _password.Focus(); };
    }

    private static TextBlock Label(string text) =>
        new() { Text = text, Margin = new Thickness(0, 10, 0, 4), Foreground = Res("SubTextBrush"), TextWrapping = TextWrapping.Wrap };

    private void OnProtocolChanged(bool setPort = true)
    {
        var proto = Proto();
        if (_keyPanel != null) _keyPanel.Visibility = proto == RemoteProtocol.Sftp ? Visibility.Visible : Visibility.Collapsed;
        if (setPort || _port.Text is "21" or "22" or "")
            _port.Text = proto == RemoteProtocol.Sftp ? "22" : "21";
    }

    private RemoteProfile? Build(bool forSave)
    {
        string name = _name.Text.Trim();
        if (forSave)
        {
            if (name.Length == 0) return Fail("Enter a name.");
            if (name.IndexOfAny(new[] { '/', '\\', ':', '?', '#', '*', '"', '<', '>', '|' }) >= 0) return Fail("The name can't contain / \\ : ? # * \" < > |");
            if (Settings.Current.Remotes.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase) && r != _existing))
                return Fail("There is already a connection with this name.");
        }
        if (string.IsNullOrWhiteSpace(_host.Text)) return Fail("Enter the server name or address.");
        if (!int.TryParse(_port.Text, out int port) || port < 1 || port > 65535) return Fail("The port must be a number between 1 and 65535.");

        var proto = Proto();
        var p = new RemoteProfile
        {
            Name = name,
            Protocol = proto,
            Host = _host.Text.Trim(),
            Port = port,
            User = _user.Text.Trim(),
            KeyFile = proto == RemoteProtocol.Sftp ? _key.Text.Trim() : "",
            StartPath = string.IsNullOrWhiteSpace(_start.Text) ? "/" : _start.Text.Trim(),
            Website = NormalizeWebsite(_website.Text),
            // keep the saved password unless a new one is typed
            Secret = _password.Password.Length > 0 ? RemoteProfile.Protect(_password.Password) : (_existing?.Secret ?? ""),
            // a changed server or type means a different identity
            HostKey = _existing != null && _existing.Host == _host.Text.Trim() && _existing.Protocol == proto ? _existing.HostKey : ""
        };
        return p;
    }

    private static string NormalizeWebsite(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return "";
        if (!s.Contains("://")) s = "https://" + s;
        return s.TrimEnd('/');
    }

    private RemoteProfile? Fail(string msg)
    {
        _status.Foreground = Brushes.OrangeRed;
        _status.Text = msg;
        return null;
    }

    private async Task TestAsync()
    {
        var p = Build(false);
        if (p == null) return;
        p.Name = "__test__" + Guid.NewGuid().ToString("N")[..6];
        _test.IsEnabled = _save.IsEnabled = false;
        _status.Foreground = Res("SubTextBrush");
        _status.Text = "Connecting…";
        try
        {
            // the test must not write into the saved list, so trust prompts use a throw-away profile
            Settings.Current.Remotes.Add(p);
            await RemoteManager.TestAsync(p);
            _status.Foreground = Brushes.LightGreen;
            _status.Text = "Connected. The login works.";
        }
        catch (Exception ex)
        {
            _status.Foreground = Brushes.OrangeRed;
            _status.Text = Describe(ex);
        }
        finally
        {
            RemoteManager.Disconnect(p.Name);
            Settings.Current.Remotes.Remove(p);
            if (!string.IsNullOrEmpty(p.HostKey) && _existing != null && p.Host == _existing.Host && p.Protocol == _existing.Protocol)
                _existing.HostKey = p.HostKey;
            _test.IsEnabled = _save.IsEnabled = true;
        }
    }

    internal static string Describe(Exception ex)
    {
        string m = ex.Message;
        if (ex is Renci.SshNet.Common.SshAuthenticationException) return "The user name, password or key was rejected.";
        if (ex is System.Net.Sockets.SocketException) return "Could not reach the server. Check the address and port.";
        if (ex is Renci.SshNet.Common.SshConnectionException) return "The server refused the connection: " + m;
        if (ex is FluentFTP.Exceptions.FtpAuthenticationException) return "The user name or password was rejected.";
        if (ex is TimeoutException || ex is OperationCanceledException) return "The server did not answer in time.";
        return m;
    }

    private void Save()
    {
        var p = Build(true);
        if (p == null) return;
        Result = p;
        DialogResult = true;
    }
}
