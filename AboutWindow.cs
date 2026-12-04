using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Fonzieplorer;

/// <summary>Tools > Info: name of the program, that it is free, the website and the contact address.</summary>
internal sealed class AboutWindow : Window
{
    private const string Site = "https://easyfactuur.com/fonzieplorer/";
    private const string Repo = "https://github.com/FonzieBonzo/Fonzieplorer";
    private const string Mail = "Rene@EasyFactuur.com";

    private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    public AboutWindow()
    {
        Title = "Info";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Res("ChromeBrush");
        Foreground = Res("TextBrush");
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);

        var head = new StackPanel { Orientation = Orientation.Horizontal };
        try
        {
            head.Children.Add(new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/icons/Hopstarter-Mac-Folders-Documents.ico")),
                Width = 40, Height = 40, Margin = new Thickness(0, 0, 14, 0)
            });
        }
        catch { /* no icon: just the name */ }
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = "Fonzieplorer", FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Res("TextBrush") });
        names.Children.Add(new TextBlock { Text = "Free file explorer for Windows", Foreground = Res("SubTextBrush") });
        head.Children.Add(names);

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 18) };
        panel.Children.Add(head);
        panel.Children.Add(Line("Price", "Free. No ads, no account."));
        panel.Children.Add(LinkLine("Website", Site, Site));
        panel.Children.Add(LinkLine("Source", "github.com/FonzieBonzo/Fonzieplorer", Repo));
        panel.Children.Add(LinkLine("Contact", Mail, "mailto:" + Mail));

        var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true, Style = (Style)FindResource("DialogButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0), MinWidth = 80 };
        ok.Click += (_, _) => Close();
        panel.Children.Add(ok);
        Content = panel;
    }

    private static UIElement Line(string label, string value)
    {
        var g = Row(label);
        var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Foreground = Res("TextBrush") };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        return g;
    }

    private static UIElement LinkLine(string label, string text, string uri)
    {
        var g = Row(label);
        var link = new Hyperlink(new Run(text)) { NavigateUri = new Uri(uri) };
        link.SetResourceReference(Hyperlink.ForegroundProperty, "AccentBrush");
        link.RequestNavigate += (_, e) =>
        {
            try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
            catch { }
            e.Handled = true;
        };
        var v = new TextBlock { TextWrapping = TextWrapping.Wrap };
        v.Inlines.Add(link);
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        return g;
    }

    private static Grid Row(string label)
    {
        var g = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(new TextBlock { Text = label, Foreground = Res("SubTextBrush") });
        return g;
    }
}
