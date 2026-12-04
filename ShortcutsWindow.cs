using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Fonzieplorer;

internal sealed class ShortcutsWindow : Window
{
    private static readonly (string Section, (string Keys, string What)[] Items)[] Groups =
    {
        ("Tabs and windows", new[]
        {
            ("Ctrl+T", "New tab"), ("Ctrl+W", "Close tab"), ("Ctrl+Tab / Ctrl+Shift+Tab", "Next / previous tab"),
            ("Middle-click tab", "Close tab"), ("F1", "This overview"),
        }),
        ("Navigation", new[]
        {
            ("Alt+Left / Alt+Right", "Back / forward"), ("Alt+Up", "Up one folder"), ("Backspace", "Back"), ("F5", "Refresh"),
            ("Ctrl+L / Alt+D", "Type a path (address bar)"), ("Ctrl+F", "Search box (Enter = search subfolders)"),
            ("Enter / double-click", "Open"),
        }),
        ("Files", new[]
        {
            ("Ctrl+C / Ctrl+X / Ctrl+V", "Copy / cut / paste"), ("Ctrl+Z / Ctrl+Y", "Undo / redo"), ("F2", "Rename"),
            ("Delete", "Delete (recycle bin)"), ("Shift+Delete", "Delete permanently"), ("Ctrl+Shift+N", "New folder"),
            ("Drag & drop", "Move (same drive) or copy; hold Ctrl = copy, Shift = move"),
            ("Right-click", "Windows context menu"), ("Right-click column header", "Choose columns"),
        }),
        ("View", new[]
        {
            ("Ctrl+H", "Show / hide hidden files"), ("Preview button", "Preview pane (images, PDF, text, STL/OBJ/3MF)"),
            ("Dual button", "Second folder pane next to the first"),
        }),
        ("3D preview", new[]
        {
            ("Drag", "Rotate"), ("Mouse wheel", "Zoom"), ("Double-click", "Reset view"), ("Iso / Top / Front / Right", "Preset views"),
        }),
    };

    public ShortcutsWindow()
    {
        Title = "Keyboard shortcuts";
        Width = 560; Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("ChromeBrush");
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle, Settings.DarkMode);

        var panel = new StackPanel { Margin = new Thickness(22, 16, 22, 16) };
        foreach (var (section, items) in Groups)
        {
            panel.Children.Add(new TextBlock
            {
                Text = section, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 6),
                Foreground = (Brush)Application.Current.FindResource("AccentBrush")
            });
            foreach (var (keys, what) in items)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new TextBlock { Text = keys, FontFamily = new FontFamily("Consolas"), Foreground = (Brush)Application.Current.FindResource("TextBrush") });
                var t = new TextBlock { Text = what, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.FindResource("SubTextBrush") };
                Grid.SetColumn(t, 1);
                row.Children.Add(t);
                panel.Children.Add(row);
            }
        }
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };
    }
}
