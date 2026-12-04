using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Fonzieplorer;

/// <summary>Interactive view of a DXF / STEP drawing in the preview: drag to rotate (3D) or move (flat), wheel to zoom towards the mouse,
/// right or middle button to move, double-click to reset. The lines are redrawn on every change; while the mouse is down only a part of the
/// points is used when the drawing is big, so it stays smooth.</summary>
internal sealed class CadView : FrameworkElement
{
    private static readonly Brush Tile = Frozen(new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x22)));
    private static readonly Pen LinePen = MakePen();
    private static Brush Frozen(Brush b) { b.Freeze(); return b; }
    private static Pen MakePen()
    {
        var p = new Pen(new SolidColorBrush(Color.FromRgb(0x8F, 0xC3, 0xF7)), 1.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    private static readonly Pen TopPen = MakeTopPen();
    private static Pen MakeTopPen()
    {
        var p = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x6B)), 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    private CadDrawing? _d;
    private int _visibleLayers = int.MaxValue;

    /// <summary>G-code: show the layers up to this one (1-based).</summary>
    public int VisibleLayers { get => _visibleLayers; set { _visibleLayers = Math.Max(1, value); InvalidateVisual(); } }
    private double _cx, _cy, _cz, _radius = 1;
    private long _total;
    private double _az, _tilt, _zoom = 1, _px, _py;
    private Point _last;
    private bool _rotating, _panning, _busy;

    public CadView() { ClipToBounds = true; }

    public bool Is3D => _d?.Is3D == true;

    public void Show(CadDrawing d)
    {
        _d = d;
        _visibleLayers = int.MaxValue;
        _cx = (d.MinX + d.MaxX) / 2; _cy = (d.MinY + d.MaxY) / 2; _cz = (d.MinZ + d.MaxZ) / 2;
        _radius = Math.Max(1e-9, 0.5 * Math.Sqrt(d.SizeX * d.SizeX + d.SizeY * d.SizeY + (d.Is3D ? d.SizeZ * d.SizeZ : 0)));
        _total = d.Lines.Sum(l => (long)l.Length / 3);
        SetView(d.Is3D ? "iso" : "top");
    }

    public void Clear() { _d = null; InvalidateVisual(); }

    public void SetView(string view)
    {
        (_az, _tilt) = view switch
        {
            "top" => (0.0, 90.0),
            "front" => (0.0, 0.0),
            "right" => (-90.0, 0.0),
            _ => (35.0, 30.0)
        };
        _zoom = 1; _px = _py = 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRoundedRectangle(Tile, null, new Rect(0, 0, w, h), 8, 8);
        if (_d == null || w < 10 || h < 10) return;

        double s = Math.Min(w, h) * 0.46 / _radius * _zoom;
        double az = _az * Math.PI / 180, t = _tilt * Math.PI / 180;
        double ca = Math.Cos(az), sa = Math.Sin(az), ct = Math.Cos(t), st = Math.Sin(t);
        double ox = w / 2 + _px, oy = h / 2 + _py;
        Point P(double x, double y, double z)
        {
            double dx = x - _cx, dy = y - _cy, dz = z - _cz;
            double xr = dx * ca - dy * sa, yr = dx * sa + dy * ca;
            return new Point(ox + xr * s, oy - (dz * ct + yr * st) * s);
        }

        // G-code: only the layers up to the slider; the top layer in another colour
        bool layered = _d.LayerIdx.Count == _d.Lines.Count && _d.LayerIdx.Count > 0;
        long limit = _busy ? 60_000 : layered ? CadDrawing.MaxPoints : 600_000;
        int stride = _total > limit ? (int)Math.Ceiling((double)_total / limit) : 1;
        int visible = Math.Min(VisibleLayers, _d.LayerCount);

        var geo = new StreamGeometry();
        var top = layered ? new StreamGeometry() : null;
        using (var ctx = geo.Open())
        using (var topCtx = top?.Open())
        {
            for (int k = 0; k < _d.Lines.Count; k++)
            {
                var l = _d.Lines[k];
                int n = l.Length / 3;
                if (n < 2) continue;
                var target = ctx;
                int step = stride;
                if (layered)
                {
                    int layer = _d.LayerIdx[k];
                    if (layer >= visible) continue;
                    if (layer == visible - 1) { target = topCtx!; step = 1; }
                    else if (stride > 1 && k % stride != 0) continue;   // thin out the lower layers while moving
                    else step = 1;
                }
                target.BeginFigure(P(l[0], l[1], l[2]), false, false);
                var pts = new List<Point>(n / step + 2);
                int i = step;
                for (; i < n - 1; i += step) pts.Add(P(l[i * 3], l[i * 3 + 1], l[i * 3 + 2]));
                pts.Add(P(l[(n - 1) * 3], l[(n - 1) * 3 + 1], l[(n - 1) * 3 + 2]));
                target.PolyLineTo(pts, true, true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, LinePen, geo);
        if (top != null) { top.Freeze(); dc.DrawGeometry(null, TopPen, top); }
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (_d == null) return;
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2) { SetView(_d.Is3D ? "iso" : "top"); return; }
        _last = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Left) { if (_d.Is3D) _rotating = true; else _panning = true; }
        else if (e.ChangedButton is MouseButton.Right or MouseButton.Middle) _panning = true;
        else return;
        _busy = true;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_rotating && !_panning) return;
        var p = e.GetPosition(this);
        double dx = p.X - _last.X, dy = p.Y - _last.Y;
        _last = p;
        if (_panning) { _px += dx; _py += dy; }
        else { _az += dx * 0.5; _tilt = Math.Clamp(_tilt + dy * 0.5, -90, 90); }
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_rotating && !_panning) return;
        _rotating = _panning = _busy = false;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_d == null) return;
        double f = e.Delta > 0 ? 1.15 : 1 / 1.15;
        double z = Math.Clamp(_zoom * f, 0.2, 400);
        f = z / _zoom;
        var p = e.GetPosition(this);
        // keep the point under the mouse where it is
        _px = (p.X - ActualWidth / 2) - (p.X - ActualWidth / 2 - _px) * f;
        _py = (p.Y - ActualHeight / 2) - (p.Y - ActualHeight / 2 - _py) * f;
        _zoom = z;
        InvalidateVisual();
        e.Handled = true;
    }
}
