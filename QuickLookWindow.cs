using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Fonzieplorer;

/// <summary>Space = quick look: a large floating preview of the selected file. Space or Esc (or clicking elsewhere) closes it.</summary>
internal sealed class QuickLookWindow : Window
{
    private static QuickLookWindow? _open;

    public static void Show(Window owner, string path)
    {
        _open?.Close();
        var w = new QuickLookWindow(owner, path);
        _open = w;
        w.Show();
        w.Activate();
    }

    private QuickLookWindow(Window owner, string path)
    {
        Owner = owner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Max(520, owner.ActualWidth * 0.75);
        Height = Math.Max(400, owner.ActualHeight * 0.8);
        SetResourceReference(BackgroundProperty, "BgBrush");

        var preview = new PreviewPane();
        preview.HideFullscreenButton();

        var title = new TextBlock
        {
            Text = Path.GetFileName(path), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
            FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var close = new Button { Content = "", Width = 40, Height = 30, FontFamily = (FontFamily)Application.Current.FindResource("IconFont") };
        close.SetResourceReference(StyleProperty, "IconButton");
        close.Tag = ""; close.Content = null;
        close.Click += (_, _) => Close();
        var bar = new Grid { Height = 30 };
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(title);
        Grid.SetColumn(close, 1);
        bar.Children.Add(close);
        bar.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 1) try { DragMove(); } catch { } };
        bar.Background = Brushes.Transparent;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.Children.Add(bar);
        Grid.SetRow(preview, 1);
        grid.Children.Add(preview);

        var border = new Border { BorderThickness = new Thickness(1), Child = grid };
        border.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");
        Content = border;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape || (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox)) { e.Handled = true; Close(); }
        };
        Deactivated += (_, _) => { if (IsVisible) Close(); };
        Closed += (_, _) => { if (_open == this) _open = null; Owner?.Activate(); };
        Loaded += async (_, _) => await preview.ShowAsync(path);
    }
}
