using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Fonzieplorer;

/// <summary>
/// Wrap panel for the icon views that only creates the items that are visible (plus one row),
/// so folders with tens of thousands of files stay fast. All items have the same size.
/// </summary>
public class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(120.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(136.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ItemWidth { get => (double)GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }
    public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }

    private Size _extent, _viewport;
    private double _offsetY;
    private int _perRow = 1;

    // ───────────────────────── Layout ─────────────────────────

    private IItemContainerGenerator Generator => ItemContainerGenerator;

    protected override Size MeasureOverride(Size availableSize)
    {
        _ = InternalChildren; // makes sure the item container generator exists
        var owner = ItemsControl.GetItemsOwner(this);
        int count = owner?.Items.Count ?? 0;

        double w = double.IsInfinity(availableSize.Width) ? ItemWidth * 5 : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? ItemHeight * 5 : availableSize.Height;

        _perRow = Math.Max(1, (int)(w / ItemWidth));
        int rows = (count + _perRow - 1) / _perRow;
        var extent = new Size(w, rows * ItemHeight);
        var viewport = new Size(w, h);

        double maxY = Math.Max(0, extent.Height - viewport.Height);
        if (_offsetY > maxY) _offsetY = maxY;

        if (extent != _extent || viewport != _viewport)
        {
            _extent = extent;
            _viewport = viewport;
            ScrollOwner?.InvalidateScrollInfo();
        }

        int first = 0, last = -1;
        if (count > 0)
        {
            int firstRow = (int)Math.Floor(_offsetY / ItemHeight);
            int lastRow = (int)Math.Ceiling((_offsetY + h) / ItemHeight);
            first = Math.Max(0, firstRow * _perRow);
            last = Math.Min(count - 1, (lastRow + 1) * _perRow - 1);
        }

        if (last >= first)
        {
            var start = Generator.GeneratorPositionFromIndex(first);
            int childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
            using (Generator.StartAt(start, GeneratorDirection.Forward, true))
            {
                for (int i = first; i <= last; i++, childIndex++)
                {
                    var child = (UIElement)Generator.GenerateNext(out bool isNew);
                    if (isNew)
                    {
                        if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                        else InsertInternalChild(childIndex, child);
                        Generator.PrepareItemContainer(child);
                    }
                    child.Measure(new Size(ItemWidth, ItemHeight));
                }
            }
        }

        // remove containers that scrolled out of range
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            int index = Generator.IndexFromGeneratorPosition(pos);
            if (index < first || index > last)
            {
                Generator.Remove(pos, 1);
                RemoveInternalChildRange(i, 1);
            }
        }

        return new Size(w, Math.Min(h, Math.Max(extent.Height, 0)));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = Generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            int row = index / _perRow, col = index % _perRow;
            InternalChildren[i].Arrange(new Rect(col * ItemWidth, row * ItemHeight - _offsetY, ItemWidth, ItemHeight));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Replace:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.OldPosition.Index, args.ItemUICount);
                break;
        }
        InvalidateMeasure();
    }

    protected override void OnClearChildren()
    {
        base.OnClearChildren();
        if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
        _offsetY = 0;
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;
        double top = index / _perRow * ItemHeight;
        if (top < _offsetY) SetVerticalOffset(top);
        else if (top + ItemHeight > _offsetY + _viewport.Height) SetVerticalOffset(top + ItemHeight - _viewport.Height);
    }

    // ───────────────────────── IScrollInfo ─────────────────────────

    public bool CanVerticallyScroll { get; set; } = true;
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offsetY;
    public ScrollViewer? ScrollOwner { get; set; }

    public void SetVerticalOffset(double offset)
    {
        offset = Math.Clamp(offset, 0, Math.Max(0, _extent.Height - _viewport.Height));
        if (Math.Abs(offset - _offsetY) < 0.01) return;
        _offsetY = offset;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetHorizontalOffset(double offset) { }
    public void LineUp() => SetVerticalOffset(_offsetY - 24);
    public void LineDown() => SetVerticalOffset(_offsetY + 24);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageUp() => SetVerticalOffset(_offsetY - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offsetY + _viewport.Height);
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelUp() => SetVerticalOffset(_offsetY - ItemHeight / 2);
    public void MouseWheelDown() => SetVerticalOffset(_offsetY + ItemHeight / 2);
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            if (InternalChildren[i] == visual || (visual is DependencyObject d && IsAncestor(InternalChildren[i], d)))
            {
                BringIndexIntoView(Generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0)));
                break;
            }
        }
        return rectangle;
    }

    private static bool IsAncestor(DependencyObject ancestor, DependencyObject d)
    {
        while (d != null)
        {
            if (d == ancestor) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }
}
