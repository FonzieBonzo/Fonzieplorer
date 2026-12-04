using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

/// <summary>Asks for the password of a server again when the saved one is rejected.</summary>
internal sealed class PasswordPrompt : Window
{
    private readonly PasswordBox _pw = new() { Height = 30, Margin = new Thickness(0, 8, 0, 10) };
    private readonly CheckBox _remember = new() { Content = "Remember this password (stored encrypted)", IsChecked = true };

    public string Password => _pw.Password;
    public bool Remember => _remember.IsChecked == true;

    private PasswordPrompt(string name, string user, string reason)
    {
        Title = "Sign in to " + name;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("ChromeBrush");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);

        var ok = new Button { Content = "Sign in", IsDefault = true, Style = (Style)FindResource("DialogButton"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("DialogButton") };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var p = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
        p.Children.Add(new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.FindResource("SubTextBrush") });
        p.Children.Add(new TextBlock { Text = $"Password for {user}:", Margin = new Thickness(0, 12, 0, 0) });
        p.Children.Add(_pw);
        _remember.Foreground = (Brush)Application.Current.FindResource("TextBrush");
        p.Children.Add(_remember);
        p.Children.Add(buttons);
        Content = p;
        Loaded += (_, _) => _pw.Focus();
    }

    public static (string Password, bool Remember)? Ask(string name, string user, string reason)
    {
        return Application.Current.Dispatcher.Invoke<(string, bool)?>(() =>
        {
            var d = new PasswordPrompt(name, user, reason) { Owner = Application.Current.MainWindow };
            return d.ShowDialog() == true ? (d.Password, d.Remember) : null;
        });
    }
}
