using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpVectors.Converters;
using SharpVectors.Renderers.Wpf;

namespace Fonzieplorer;

/// <summary>SVG files drawn to a bitmap (SharpVectors). The drawing happens on a short-lived thread of its own (WPF drawing wants
/// an STA thread) with a time limit, so a broken or huge SVG can never block the program. The picture is put on a light tile,
/// because many SVG icons are black on transparent and would disappear on the dark theme.</summary>
internal static class SvgRender
{
    public sealed record Rendered(BitmapSource Image, double Width, double Height);

    private static readonly Brush Paper = MakePaper();
    private static Brush MakePaper() { var b = new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF3)); b.Freeze(); return b; }

    private static T? OnSta<T>(Func<T?> work) where T : class
    {
        T? result = null;
        var t = new Thread(() => { try { result = work(); } catch { } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return t.Join(8000) ? result : null;
    }

    private static DrawingGroup? Read(string path)
    {
        var settings = new WpfDrawingSettings { IncludeRuntime = false, TextAsGeometry = true, OptimizePath = true };
        var reader = new FileSvgReader(settings);
        return reader.Read(path);
    }

    /// <summary>Square picture (px x px): the drawing centred on a light rounded tile.</summary>
    public static BitmapSource? Thumbnail(string path, int px) => OnSta<BitmapSource>(() =>
    {
        var d = Read(path);
        if (d == null) return null;
        var b = d.Bounds;
        if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) return null;
        double margin = px * 0.1, scale = (px - 2 * margin) / Math.Max(b.Width, b.Height);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRoundedRectangle(Paper, null, new Rect(0, 0, px, px), px * 0.08, px * 0.08);
            double ox = (px - b.Width * scale) / 2 - b.X * scale, oy = (px - b.Height * scale) / 2 - b.Y * scale;
            dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, ox, oy));
            dc.DrawDrawing(d);
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    });

    /// <summary>For the preview: the whole drawing in its own proportions (longest side maxSide pixels) with a light margin.</summary>
    public static Rendered? Preview(string path, int maxSide) => OnSta<Rendered>(() =>
    {
        var d = Read(path);
        if (d == null) return null;
        var b = d.Bounds;
        if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) return null;
        double pad = maxSide * 0.04, scale = (maxSide - 2 * pad) / Math.Max(b.Width, b.Height);
        int pw = Math.Max(2, (int)Math.Round(b.Width * scale + 2 * pad)), ph = Math.Max(2, (int)Math.Round(b.Height * scale + 2 * pad));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRoundedRectangle(Paper, null, new Rect(0, 0, pw, ph), pad * 0.6, pad * 0.6);
            dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, pad - b.X * scale, pad - b.Y * scale));
            dc.DrawDrawing(d);
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return new Rendered(rtb, b.Width, b.Height);
    });
}
