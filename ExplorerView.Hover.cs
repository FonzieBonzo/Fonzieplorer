using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Fonzieplorer;

/// <summary>Details view: hold the mouse over a file for a moment and a popup shows a large picture of it
/// (the Windows thumbnail; for STL/OBJ the model), with name, type and size.</summary>
public partial class ExplorerView
{
    private Popup? _hoverPopup;
    private Image? _hoverImage;
    private TextBlock? _hoverTitle, _hoverSub;
    private DispatcherTimer? _hoverTimer;
    private FileItem? _hoverItem;
    private Point _hoverPos;
    private int _hoverGen;
    private readonly Dictionary<string, ImageSource> _hoverCache = new();
    private readonly HashSet<string> _hoverNone = new(StringComparer.OrdinalIgnoreCase);   // files that only have their type icon
    private const int HoverPx = 160;

    private void InitHover()
    {
        List.PreviewMouseMove += (_, e) => HoverMove(e);
        List.MouseLeave += (_, _) => HideHover();
        List.PreviewMouseDown += (_, _) => HideHover();
        List.PreviewMouseWheel += (_, _) => HideHover();
        List.PreviewKeyDown += (_, _) => HideHover();
        Loaded += (_, _) => { if (Window.GetWindow(this) is Window w) w.Deactivated += (_, _) => HideHover(); };
    }

    private void HoverMove(MouseEventArgs e)
    {
        if (!Settings.Current.HoverPreview || _effMode != 0 || e.LeftButton == MouseButtonState.Pressed || _items.Any(i => i.IsEditing)) { HideHover(); return; }
        var src = e.OriginalSource as DependencyObject;
        var lvi = FindAncestor<ListViewItem>(src);
        if (lvi == null || InTextBox(src) || IsBeyondColumns(e, lvi) || lvi.DataContext is not FileItem it || it.IsDrive || it.IsDirectory) { HideHover(); return; }   // folders: the popup would only repeat the icon
        _hoverPos = e.GetPosition(List);
        if (ReferenceEquals(it, _hoverItem)) return;   // same row: the popup stays where it is
        HideHover();
        _hoverItem = it;
        _hoverTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _hoverTimer.Tick -= HoverTimer_Tick;
        _hoverTimer.Tick += HoverTimer_Tick;
        _hoverTimer.Start();
    }

    private void HideHover()
    {
        _hoverTimer?.Stop();
        _hoverGen++;
        _hoverItem = null;
        if (_hoverPopup != null) _hoverPopup.IsOpen = false;
    }

    private async void HoverTimer_Tick(object? sender, EventArgs e)
    {
        _hoverTimer?.Stop();
        var it = _hoverItem;
        if (it == null || IsRemote(it.FullPath)) return;
        int gen = ++_hoverGen;

        ImageSource? img;
        lock (_hoverCache) _hoverCache.TryGetValue(it.FullPath, out img);
        if (img == null)
        {
            string path = it.FullPath;
            lock (_hoverCache) if (_hoverNone.Contains(path)) return;
            // only a real picture of the content: our own for 3D models and G-code, the Windows thumbnail for images, PDFs, videos, ...;
            // a file that would only get its type icon gets no popup (it would add nothing)
            img = await Task.Run(() => ModelThumbnails.Get(path, HoverPx) ?? Thumbnails.Get(path, HoverPx, thumbnailOnly: true));
            lock (_hoverCache)
            {
                if (img == null) { if (_hoverNone.Count > 500) _hoverNone.Clear(); _hoverNone.Add(path); return; }
                if (_hoverCache.Count > 60) _hoverCache.Clear();
                _hoverCache[path] = img;
            }
        }
        if (gen != _hoverGen || !ReferenceEquals(_hoverItem, it) || !List.IsMouseOver) return;   // the mouse moved on in the meantime

        EnsureHoverPopup();
        _hoverImage!.Source = img;
        _hoverTitle!.Text = it.DisplayName;
        string sub = it.TypeName;
        if (!it.IsDirectory && it.Size is long s) sub += (sub.Length > 0 ? " · " : "") + FileItem.FormatBytes(s);
        _hoverSub!.Text = sub;
        _hoverSub.Visibility = sub.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        // below and to the right of the mouse; flip above / to the left when the list has no room there
        _hoverPopup!.Child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _hoverPopup.Child.DesiredSize;
        double px = _hoverPos.X + 18, py = _hoverPos.Y + 24;
        if (py + size.Height > List.ActualHeight) py = Math.Max(0, _hoverPos.Y - size.Height - 6);
        if (px + size.Width > List.ActualWidth) px = Math.Max(0, _hoverPos.X - size.Width - 12);
        _hoverPopup.HorizontalOffset = px;
        _hoverPopup.VerticalOffset = py;
        _hoverPopup.IsOpen = true;
    }

    private void EnsureHoverPopup()
    {
        if (_hoverPopup != null) return;
        _hoverImage = new Image { MaxWidth = HoverPx, MaxHeight = HoverPx, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(_hoverImage, BitmapScalingMode.HighQuality);
        _hoverTitle = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 220, Margin = new Thickness(0, 8, 0, 0) };
        _hoverTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _hoverSub = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 220, FontSize = 12 };
        _hoverSub.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");

        var panel = new StackPanel { MinWidth = 120, IsHitTestVisible = false };
        panel.Children.Add(_hoverImage);
        panel.Children.Add(_hoverTitle);
        panel.Children.Add(_hoverSub);
        var border = new Border { Padding = new Thickness(10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = panel, IsHitTestVisible = false };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        // the popup is made of its own visual tree, so give it the program's font size
        _hoverPopup = new Popup
        {
            PlacementTarget = List, Placement = PlacementMode.Relative, StaysOpen = true, AllowsTransparency = true,
            Focusable = false, IsHitTestVisible = false, Child = new Border { Child = border, Margin = new Thickness(0, 0, 12, 12) }
        };
    }
}
