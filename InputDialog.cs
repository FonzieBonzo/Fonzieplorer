using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

internal sealed class InputDialog : Window
{
    private readonly TextBox _box = new() { Height = 32, Margin = new Thickness(0, 8, 0, 14) };

    private InputDialog(string title, string label, string initial, bool isFile)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("ChromeBrush");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        ShowInTaskbar = false;
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);

        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)FindResource("DialogButton"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("DialogButton") };
        ok.Click += (_, _) => { DialogResult = true; };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = label, Foreground = (Brush)Application.Current.FindResource("TextBrush") });
        panel.Children.Add(_box);
        panel.Children.Add(buttons);
        Content = panel;

        _box.Text = initial;
        Loaded += (_, _) =>
        {
            _box.Focus();
            int dot = initial.LastIndexOf('.');
            if (isFile && dot > 0) _box.Select(0, dot); else _box.SelectAll();
        };
    }

    public static string? Ask(Window? owner, string title, string label, string initial, bool isFile = false)
    {
        var d = new InputDialog(title, label, initial, isFile) { Owner = owner };
        return d.ShowDialog() == true ? d._box.Text : null;
    }
}
