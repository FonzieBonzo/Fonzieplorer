using System.Globalization;
using System.Windows.Threading;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Xml.Linq;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Fonzieplorer;

/// <summary>Preview of the selected file: images, text, PDF and 3D models (STL, OBJ, 3MF; rotatable).</summary>
public partial class PreviewPane : UserControl
{
    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
    { ".png", ".jpg", ".jpeg", ".jpe", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp", ".jfif", ".wdp", ".jxr" };

    private static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".cs", ".xaml", ".py", ".js", ".ts", ".tsx", ".jsx", ".json", ".xml", ".html", ".htm", ".css", ".scss",
        ".csv", ".tsv", ".ini", ".cfg", ".conf", ".yml", ".yaml", ".toml", ".bat", ".cmd", ".ps1", ".sh", ".c", ".h", ".cpp", ".hpp",
        ".java", ".kt", ".go", ".rs", ".php", ".sql", ".gcode", ".nc", ".tap", ".ngc", ".svg", ".csproj", ".sln", ".props", ".targets",
        ".razor", ".vb", ".lua", ".rb", ".swift", ".gitignore", ".env", ".reg", ".inf", ".srt", ".ino"
    };

    public static bool CanPreview(string ext) =>
        ImageExt.Contains(ext) || TextExt.Contains(ext) ||
        ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || ext.Equals(".stl", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".obj", StringComparison.OrdinalIgnoreCase) || ext.Equals(".3mf", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".gcode", StringComparison.OrdinalIgnoreCase) || ext.Equals(".gco", StringComparison.OrdinalIgnoreCase);

    private const long MaxModelBytes = 400L * 1024 * 1024;
    private const int MaxTextBytes = 200_000;
    private const double DefaultZoom = 2.6;

    private int _id;
    private GeometryModel3D? _model;
    private readonly RotateTransform3D _rotate = new(new QuaternionRotation3D(Quaternion.Identity));
    private Quaternion _q = Quaternion.Identity;
    private Point _last;
    private bool _dragging;

    private MeshGeometry3D? _mesh;
    private Rect3D _bounds;
    private bool _wire, _box;
    private readonly List<ModelVisual3D> _extras = new();
    private ModelVisual3D? _wireVisual;

    private PdfDocument? _pdf;
    private uint _pdfPage;
    private string _pdfName = "";

    public PreviewPane()
    {
        InitializeComponent();
        Img.RenderTransform = new TransformGroup { Children = { _iScale, _iMove } };
        Clear();
    }

    public void Clear(string message = "Select an image, PDF, text file or 3D model (STL, OBJ, 3MF) to preview it.")
    {
        _id++;
        ResetReduce();
        _pdf = null;
        Img.Source = null;
        Img.Visibility = Visibility.Collapsed;
        Txt.Visibility = Visibility.Collapsed;
        Txt.Clear();
        Stage.Visibility = Visibility.Collapsed;
        CadStage.Visibility = Visibility.Collapsed;
        Cad.Clear();
        InfoBar.Visibility = Visibility.Collapsed;
        PdfNav.Visibility = Visibility.Collapsed;
        Message.Text = message;
        Message.Visibility = Visibility.Visible;
        if (_model != null) { Scene.Children.Remove(_model); _model = null; }
        ClearExtras();

        LayerSlider.Visibility = Visibility.Collapsed;
    }

    public async Task ShowAsync(string path)
    {
        CrashReporter.Note("Preview of " + CrashReporter.Kind(path));
        int id = ++_id;
        ResetImgView();
        string ext = Path.GetExtension(path);
        string name = Path.GetFileName(path);
        PdfNav.Visibility = Visibility.Collapsed;
        ResetReduce();

        try
        {
            if (ImageExt.Contains(ext))
            {
                var (img, w, h, size) = await Task.Run(() => LoadImage(path));
                if (id != _id) return;
                ShowOnly(Img);
                Img.Source = img;
                SetInfo($"{name}   {w} × {h} px   {FileItem.FormatKb(size)}");
            }
            else if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                ShowMessage("Loading PDF…");
                // read the file into memory so no handle stays open (otherwise the PDF can't be deleted or renamed while previewed)
                byte[] bytes = await Task.Run(() =>
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var ms = new MemoryStream();
                    fs.CopyTo(ms);
                    return ms.ToArray();
                });
                var mem = new InMemoryRandomAccessStream();
                await mem.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
                mem.Seek(0);
                var doc = await PdfDocument.LoadFromStreamAsync(mem);
                if (id != _id) return;
                _pdf = doc; _pdfPage = 0; _pdfName = name;
                await RenderPdfPageAsync(id);
            }
            else if (ext.Equals(".stl", StringComparison.OrdinalIgnoreCase) || ext.Equals(".obj", StringComparison.OrdinalIgnoreCase)
                     || ext.Equals(".3mf", StringComparison.OrdinalIgnoreCase))
            {
                ShowMessage("Loading model…");
                var (mesh, bounds, tris, soup) = await Task.Run(() => LoadModel(path, ext));
                if (id != _id) return;
                ShowModel(mesh, bounds);
                SetupReduce(path, ext, mesh, bounds, tris, soup);
                SetInfo($"{name}   {tris:N0} triangles   {bounds.SizeX:0.##} × {bounds.SizeY:0.##} × {bounds.SizeZ:0.##}");
            }
            else if (ext.Equals(".gcode", StringComparison.OrdinalIgnoreCase) || ext.Equals(".gco", StringComparison.OrdinalIgnoreCase)
                     || ext.Equals(".nc", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ngc", StringComparison.OrdinalIgnoreCase)
                     || ext.Equals(".tap", StringComparison.OrdinalIgnoreCase))
            {
                ShowMessage("Reading G-code…");
                var (res, drawing) = await Task.Run(() => { var r = ParseGcode(path); return (r, r == null ? null : GcodeToDrawing(r)); });
                if (id != _id) return;
                if (res == null || drawing == null) { await ShowTextFallback(path, name, id); return; }
                ShowGcode(res, drawing, name);
            }
            else if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase) && new FileInfo(path).Length <= 8 * 1024 * 1024
                     && await Task.Run(() => SvgRender.Preview(path, 1400)) is { } svg)
            {
                if (id != _id) return;
                ShowOnly(Img);
                Img.Source = svg.Image;
                SetInfo($"{name}   SVG   {svg.Width:0.##} × {svg.Height:0.##}   {FileItem.FormatKb(new FileInfo(path).Length)}");
            }
            else if (CadFiles.Is(ext) && new FileInfo(path).Length <= CadFiles.Limit(ShellInfo.IsNetwork(path)) * 2
                     && await Task.Run(() => CadFiles.Load(path)) is { } dr)
            {
                if (id != _id) return;
                CadStage.Margin = new Thickness(12);
                Cad.Show(dr);
                CadViews.Visibility = dr.Is3D ? Visibility.Visible : Visibility.Collapsed;
                CadHint.Text = dr.Is3D ? "Drag to rotate · wheel to zoom · double-click to reset" : "Drag to move · wheel to zoom · double-click to reset";
                ShowOnly(CadStage);
                string kind = CadFiles.IsDxf(ext) ? "DXF" : "STEP";
                string what = CadFiles.IsDxf(ext) ? $"{dr.Count:N0} entities" : $"{dr.Count:N0} edges";
                string size = dr.Is3D ? $"{dr.SizeX:0.##} × {dr.SizeY:0.##} × {dr.SizeZ:0.##}" : $"{dr.SizeX:0.##} × {dr.SizeY:0.##}";
                SetInfo($"{name}   {kind}   {what}   {size}   {FileItem.FormatKb(new FileInfo(path).Length)}");
            }
            else if (TextExt.Contains(ext) || (ext == "" && name.StartsWith('.')))
            {
                var (text, truncated, size) = await Task.Run(() => LoadText(path));
                if (id != _id) return;
                if (text == null) { Clear("No preview available for this file type."); return; }
                ShowOnly(Txt);
                Txt.Text = text;
                Txt.ScrollToHome();
                SetInfo($"{name}   {FileItem.FormatKb(size)}" + (truncated ? "   (first 200 kB shown)" : ""));
            }
            else
            {
                Clear("No preview available for this file type.");
            }
        }
        catch (Exception ex)
        {
            if (id == _id) Clear("Can't preview this file.\n" + ex.Message);
        }
    }

    private void ShowMessage(string text)
    {
        Img.Visibility = Visibility.Collapsed;
        Txt.Visibility = Visibility.Collapsed;
        Stage.Visibility = Visibility.Collapsed;
        CadStage.Visibility = Visibility.Collapsed;

        LayerSlider.Visibility = Visibility.Collapsed;
        InfoBar.Visibility = Visibility.Collapsed;
        Message.Text = text;
        Message.Visibility = Visibility.Visible;
    }

    private void ShowOnly(UIElement? el)
    {
        Img.Visibility = el == Img ? Visibility.Visible : Visibility.Collapsed;
        Txt.Visibility = el == Txt ? Visibility.Visible : Visibility.Collapsed;
        Stage.Visibility = el == Stage ? Visibility.Visible : Visibility.Collapsed;
        CadStage.Visibility = el == CadStage ? Visibility.Visible : Visibility.Collapsed;
        LayerSlider.Visibility = Visibility.Collapsed;   // ShowGcode shows it again
        Message.Visibility = Visibility.Collapsed;
    }

    private void SetInfo(string text)
    {
        Info.Text = text;
        InfoBar.Visibility = Visibility.Visible;
    }

    // ───────────────────────── Images ─────────────────────────

    private static (BitmapSource, int, int, long) LoadImage(string path)
    {
        long size = new FileInfo(path).Length;
        int w, h;
        using (var fs = File.OpenRead(path))
        {
            var frame = BitmapFrame.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            w = frame.PixelWidth; h = frame.PixelHeight;
        }
        var bmp = new BitmapImage();
        using (var fs = File.OpenRead(path))
        {
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            if (w > 1800) bmp.DecodePixelWidth = 1800; // keep big photos light
            bmp.EndInit();
        }
        bmp.Freeze();
        return (bmp, w, h, size);
    }

    // ───────────────────────── Text ─────────────────────────

    private static (string?, bool, long) LoadText(string path)
    {
        long size = new FileInfo(path).Length;
        var buf = new byte[Math.Min(size, MaxTextBytes)];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            int read = 0;
            while (read < buf.Length) { int n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
        }
        int check = Math.Min(buf.Length, 4096);
        for (int i = 0; i < check; i++) if (buf[i] == 0) return (null, false, size);
        using var ms = new MemoryStream(buf);
        using var sr = new StreamReader(ms, System.Text.Encoding.UTF8, true);
        return (sr.ReadToEnd(), size > MaxTextBytes, size);
    }

    private async Task ShowTextFallback(string path, string name, int id)
    {
        var (text, truncated, size) = await Task.Run(() => LoadText(path));
        if (id != _id) return;
        if (text == null) { Clear("No preview available for this file type."); return; }
        ShowOnly(Txt);
        Txt.Text = text;
        Txt.ScrollToHome();
        SetInfo($"{name}   {FileItem.FormatKb(size)}" + (truncated ? "   (first 200 kB shown)" : ""));
    }

    // ───────────────────────── G-code (layer view) ─────────────────────────

    internal sealed class GcodeResult
    {
        public List<List<(float X1, float Y1, float X2, float Y2)>> Layers = new();
        public List<double> Heights = new();
        public double MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue;
        public int Segments;
        public string? Slicer;
    }


    /// <summary>Reads G0/G1 moves (extruding moves, or cutting moves for CNC) and groups them per Z layer.</summary>
    internal static GcodeResult? ParseGcode(string path)
    {
        var r = new GcodeResult();
        double x = 0, y = 0, z = 0, e = 0;
        bool abs = true, absE = true, any = false;
        double lastZ = double.NaN;
        List<(float, float, float, float)>? cur = null;
        int lines = 0;

        foreach (var raw in File.ReadLines(path))
        {
            if (++lines > 3_000_000) break;
            int sc = raw.IndexOf(';');
            if (sc == 0 && r.Slicer == null && raw.Length < 200) r.Slicer = raw.TrimStart(';').Trim();
            string line = (sc >= 0 ? raw[..sc] : raw).Trim();
            if (line.Length < 2) continue;
            char c0 = char.ToUpperInvariant(line[0]);
            if (c0 != 'G') continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string g = parts[0].ToUpperInvariant();
            if (g == "G90") { abs = true; continue; }
            if (g == "G91") { abs = false; continue; }
            if (g == "G92") { foreach (var p in parts.Skip(1)) if (p[0] is 'E' or 'e' && TryD(p, out var ev)) e = ev; continue; }
            if (g != "G0" && g != "G1" && g != "G00" && g != "G01") continue;

            double nx = x, ny = y, nz = z, ne = e;
            bool hasE = false, hasXY = false;
            foreach (var p in parts.Skip(1))
            {
                if (!TryD(p, out var v)) continue;
                switch (char.ToUpperInvariant(p[0]))
                {
                    case 'X': nx = abs ? v : x + v; hasXY = true; break;
                    case 'Y': ny = abs ? v : y + v; hasXY = true; break;
                    case 'Z': nz = abs ? v : z + v; break;
                    case 'E': ne = absE ? v : e + v; hasE = true; break;
                }
            }

            bool isGcode1 = g == "G1" || g == "G01";
            // 3D printer: extruding moves. CNC / plotter (no E axis at all): G1 moves.
            bool draw = hasXY && isGcode1 && (hasE ? ne > e : !HasE(parts) && nz <= z + 1e-9);
            if (nz != z || double.IsNaN(lastZ))
            {
                lastZ = nz;
                cur = null;
            }
            if (draw)
            {
                if (cur == null || r.Heights.Count == 0 || Math.Abs(r.Heights[^1] - nz) > 1e-6)
                {
                    cur = new List<(float, float, float, float)>();
                    r.Layers.Add(cur);
                    r.Heights.Add(nz);
                }
                cur.Add(((float)x, (float)y, (float)nx, (float)ny));
                r.Segments++;
                any = true;
                if (x < r.MinX) r.MinX = x; if (nx < r.MinX) r.MinX = nx;
                if (y < r.MinY) r.MinY = y; if (ny < r.MinY) r.MinY = ny;
                if (x > r.MaxX) r.MaxX = x; if (nx > r.MaxX) r.MaxX = nx;
                if (y > r.MaxY) r.MaxY = y; if (ny > r.MaxY) r.MaxY = ny;
            }
            x = nx; y = ny; z = nz; e = ne;
        }
        return any && r.Layers.Count > 0 ? r : null;
    }

    private static bool HasE(string[] parts) => parts.Skip(1).Any(p => p.Length > 0 && char.ToUpperInvariant(p[0]) == 'E');

    private static bool TryD(string p, out double v) =>
        double.TryParse(p.AsSpan(1), NumberStyles.Float, CultureInfo.InvariantCulture, out v);

    /// <summary>The moves of every layer as polylines (connected moves joined), Z = the height of the layer.</summary>
    private static CadDrawing GcodeToDrawing(GcodeResult r)
    {
        var d = new CadDrawing();
        var buf = new List<double>();
        for (int layer = 0; layer < r.Layers.Count && !d.Full; layer++)
        {
            double z = layer < r.Heights.Count ? r.Heights[layer] : 0;
            float px = 0, py = 0;
            buf.Clear();
            foreach (var (x1, y1, x2, y2) in r.Layers[layer])
            {
                if (buf.Count > 0 && (x1 != px || y1 != py))
                {
                    d.Add(buf, layer);
                    buf.Clear();
                }
                if (buf.Count == 0) { buf.Add(x1); buf.Add(y1); buf.Add(z); }
                buf.Add(x2); buf.Add(y2); buf.Add(z);
                px = x2; py = y2;
            }
            if (buf.Count > 0) d.Add(buf, layer);
        }
        d.Count = r.Segments;
        double xy = Math.Max(d.SizeX, d.SizeY);
        d.Is3D = d.SizeZ > 0.01 * Math.Max(xy, 1e-9);
        return d;
    }

    private void ShowGcode(GcodeResult r, CadDrawing drawing, string name)
    {
        CadStage.Margin = new Thickness(12, 12, 12, 34);   // room for the layer slider
        Cad.Show(drawing);
        CadViews.Visibility = drawing.Is3D ? Visibility.Visible : Visibility.Collapsed;
        CadHint.Text = drawing.Is3D ? "Drag to rotate · wheel to zoom · slider: layers" : "Drag to move · wheel to zoom · slider: layers";
        ShowOnly(CadStage);
        _ignoreLayer = true;
        LayerSlider.Minimum = 1;
        LayerSlider.Maximum = Math.Max(1, r.Layers.Count);
        LayerSlider.IsEnabled = r.Layers.Count > 1;
        LayerSlider.Value = r.Layers.Count;
        LayerSlider.TickFrequency = 1;
        _ignoreLayer = false;
        LayerSlider.Visibility = Visibility.Visible;
        SetInfo($"{name}   {r.Layers.Count:N0} layers   {r.Segments:N0} moves   {r.MaxX - r.MinX:0.#} × {r.MaxY - r.MinY:0.#} mm   top Z {r.Heights[^1]:0.##}");
    }

    private bool _ignoreLayer;
    private void LayerSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ignoreLayer) Cad.VisibleLayers = (int)LayerSlider.Value;
    }

    // ───────────────────────── PDF ─────────────────────────

    private uint _pdfTier = 1;      // render resolution of the shown page: 1000 px wide x tier

    private static async Task<BitmapImage> RenderPdfBitmapAsync(PdfPage page, int destinationWidth)
    {
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = (uint)destinationWidth });
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream.AsStream();
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private async Task RenderPdfPageAsync(int id)
    {
        if (_pdf == null) return;
        using var page = _pdf.GetPage(_pdfPage);
        _pdfTier = (uint)Math.Clamp((int)Math.Ceiling(_iz), 1, 3);
        var bmp = await RenderPdfBitmapAsync(page, (int)(1000 * _pdfTier));
        if (id != _id) return;
        ShowOnly(Img);
        Img.Source = bmp;
        PdfNav.Visibility = Visibility.Visible;
        PdfPager.Visibility = _pdf.PageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        PdfPageText.Text = $"{_pdfPage + 1} / {_pdf.PageCount}";
        SetInfo(_pdfName);
    }

    private async void PdfPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_pdf == null || _pdfPage == 0) return;
        _pdfPage--;
        try { await RenderPdfPageAsync(_id); } catch { }
    }

    private async void PdfNext_Click(object sender, RoutedEventArgs e)
    {
        if (_pdf == null || _pdfPage + 1 >= _pdf.PageCount) return;
        _pdfPage++;
        try { await RenderPdfPageAsync(_id); } catch { }
    }

    private async Task GoToPdfPageAsync(uint page)
    {
        if (_pdf == null || page >= _pdf.PageCount || page == _pdfPage) return;
        _pdfPage = page;
        try { await RenderPdfPageAsync(_id); } catch { }
    }

    /// <summary>Print the PDF (all pages, the current page or a range): the pages are drawn at about 250 dpi into a document for the print dialog.</summary>
    private async void PdfPrint_Click(object sender, RoutedEventArgs e)
    {
        if (_pdf == null) return;
        var pdf = _pdf;
        int count = (int)pdf.PageCount;
        var dlg = new PrintDialog { UserPageRangeEnabled = count > 1, CurrentPageEnabled = count > 1, MinPage = 1, MaxPage = (uint)count, PageRange = new PageRange(1, count) };
        try
        {
            using var first = pdf.GetPage(0);
            if (first.Size.Width > first.Size.Height) dlg.PrintTicket.PageOrientation = System.Printing.PageOrientation.Landscape;
        }
        catch { /* the printer's own default */ }
        if (dlg.ShowDialog() != true) return;

        int from = 1, to = count;
        if (dlg.PageRangeSelection == PageRangeSelection.UserPages) { from = Math.Clamp(dlg.PageRange.PageFrom, 1, count); to = Math.Clamp(dlg.PageRange.PageTo, from, count); }
        else if (dlg.PageRangeSelection == PageRangeSelection.CurrentPage) from = to = (int)_pdfPage + 1;

        var oldCursor = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var doc = new System.Windows.Documents.FixedDocument();
            double w = dlg.PrintableAreaWidth, h = dlg.PrintableAreaHeight;
            for (int p = from; p <= to; p++)
            {
                using var page = pdf.GetPage((uint)(p - 1));
                double ar = page.Size.Width / Math.Max(1, page.Size.Height);
                int px = ar >= 1 ? 2400 : (int)(2400 * ar);
                var bmp = await RenderPdfBitmapAsync(page, Math.Max(200, px));
                var fp = new System.Windows.Documents.FixedPage { Width = w, Height = h, Background = Brushes.White };
                fp.Children.Add(new Image { Source = bmp, Stretch = Stretch.Uniform, Width = w, Height = h });
                var pc = new System.Windows.Documents.PageContent();
                ((System.Windows.Markup.IAddChild)pc).AddChild(fp);
                doc.Pages.Add(pc);
            }
            dlg.PrintDocument(doc.DocumentPaginator, string.IsNullOrEmpty(_pdfName) ? "PDF" : _pdfName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), "Couldn't print this PDF.\n\n" + ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { Mouse.OverrideCursor = oldCursor; }
    }

    // ───────────────────────── Zoom and move a picture (images, SVG, PDF) ─────────────────────────

    private readonly ScaleTransform _iScale = new(1, 1);
    private readonly TranslateTransform _iMove = new();
    private double _iz = 1;
    private Point _iLast;
    private bool _iDrag;
    private DispatcherTimer? _iTimer;

    private void ResetImgView()
    {
        _iz = 1;
        _iScale.ScaleX = _iScale.ScaleY = 1;
        _iMove.X = _iMove.Y = 0;
    }

    private void ImgHost_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Img.Visibility != Visibility.Visible) return;
        double f = e.Delta > 0 ? 1.2 : 1 / 1.2;
        double z = Math.Clamp(_iz * f, 1, 16);
        f = z / _iz;
        var p = e.GetPosition(ImgHost);
        _iMove.X = p.X - (p.X - _iMove.X) * f;
        _iMove.Y = p.Y - (p.Y - _iMove.Y) * f;
        _iz = z;
        _iScale.ScaleX = _iScale.ScaleY = z;
        if (z <= 1.0001) { _iMove.X = _iMove.Y = 0; }
        e.Handled = true;

        // a PDF page is drawn sharper again when you have zoomed in (a short moment after the last wheel click)
        if (_pdf != null)
        {
            _iTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _iTimer.Tick -= PdfSharpen;
            _iTimer.Tick += PdfSharpen;
            _iTimer.Stop(); _iTimer.Start();
        }
    }

    private async void PdfSharpen(object? sender, EventArgs e)
    {
        _iTimer?.Stop();
        if (_pdf == null || Img.Visibility != Visibility.Visible) return;
        if ((uint)Math.Clamp((int)Math.Ceiling(_iz), 1, 3) == _pdfTier) return;
        try { await RenderPdfPageAsync(_id); } catch { }
    }

    private void ImgHost_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Img.Visibility != Visibility.Visible) return;
        ImgHost.Focus();
        if (e.ClickCount == 2) { ResetImgView(); if (_pdf != null) PdfSharpen(null, EventArgs.Empty); return; }
        if (_iz <= 1.0001) return;
        _iDrag = true;
        _iLast = e.GetPosition(ImgHost);
        ImgHost.CaptureMouse();
    }

    private void ImgHost_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _iDrag = false;
        ImgHost.ReleaseMouseCapture();
    }

    private void ImgHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_iDrag) return;
        var p = e.GetPosition(ImgHost);
        _iMove.X += p.X - _iLast.X;
        _iMove.Y += p.Y - _iLast.Y;
        _iLast = p;
    }

    private async void ImgHost_KeyDown(object sender, KeyEventArgs e)
    {
        if (_pdf == null || Img.Visibility != Visibility.Visible) return;
        switch (e.Key)
        {
            case Key.PageUp or Key.Left when _pdfPage > 0: e.Handled = true; await GoToPdfPageAsync(_pdfPage - 1); break;
            case Key.PageDown or Key.Right or Key.Space when _pdfPage + 1 < _pdf.PageCount: e.Handled = true; await GoToPdfPageAsync(_pdfPage + 1); break;
            case Key.Home: e.Handled = true; await GoToPdfPageAsync(0); break;
            case Key.End: e.Handled = true; await GoToPdfPageAsync(_pdf.PageCount - 1); break;
        }
    }

    // ───────────────────────── Fill the window ─────────────────────────

    public event Action? FullscreenToggleRequested;

    public void SetFullscreen(bool on)
    {
        FullBtn.Tag = on ? "\uE73F" : "\uE740";
        FullBtn.ToolTip = on ? "Back to the normal view (Esc)" : "Fill the whole window";
    }

    public void HideFullscreenButton() => FullBtn.Visibility = Visibility.Collapsed;

    private void Full_Click(object sender, RoutedEventArgs e) => FullscreenToggleRequested?.Invoke();

    // ───────────────────────── Reduce triangles (STL / OBJ) ─────────────────────────

    private string? _modelPath;
    private string _modelExt = "";
    private List<Point3D>? _soup;
    private int _origTris;
    private MeshGeometry3D? _origMesh;
    private Rect3D _origBounds;
    private MeshReducer.Prepared? _prep;
    private MeshReducer.Result? _reduced;
    private CancellationTokenSource? _redCts;
    private DispatcherTimer? _redTimer;

    private void ResetReduce()
    {
        _redCts?.Cancel();
        _redTimer?.Stop();
        ReduceBtn.Visibility = Visibility.Collapsed;
        ReduceBtn.IsChecked = false;
        ReducePanel.Visibility = Visibility.Collapsed;
        _wire = false;
        ResetCheck();
        _soup = null; _prep = null; _reduced = null; _origMesh = null; _modelPath = null;
    }

    private void SetupReduce(string path, string ext, MeshGeometry3D mesh, Rect3D bounds, int tris, List<Point3D> soup)
    {
        bool local = !path.StartsWith(RemoteManager.TempRoot, StringComparison.OrdinalIgnoreCase);
        if (!local || !(ext.Equals(".stl", StringComparison.OrdinalIgnoreCase) || ext.Equals(".obj", StringComparison.OrdinalIgnoreCase))) return;
        _modelPath = path; _modelExt = ext.ToLowerInvariant(); _soup = soup; _origTris = tris;
        _origMesh = mesh; _origBounds = bounds; _prep = null; _reduced = null;
        ReduceBtn.Visibility = Visibility.Visible;
        CheckBtn.Visibility = Visibility.Visible;
        ReduceNote.Text = _modelExt == ".obj" ? "OBJ: only the shape is saved (materials and texture coordinates are not kept). The original file is never changed." :
                                                 "The original file is never changed; the reduced model is saved next to it as a new file.";
    }

    private void Reduce_Click(object sender, RoutedEventArgs e)
    {
        if (ReduceBtn.IsChecked == true)
        {
            if (CheckBtn.IsChecked == true) CheckClose_Click(sender, e);
            ReducePanel.Visibility = Visibility.Visible;
            _wire = true; // wireframe while reducing, so the triangles are visible
            ApplyModelOptions();
            UpdateReduceTexts();
            _ = RunReduceAsync();
        }
        else CloseReduce();
    }

    private void ReduceClose_Click(object sender, RoutedEventArgs e)
    {
        ReduceBtn.IsChecked = false;
        CloseReduce();
    }

    private void CloseReduce()
    {
        _redCts?.Cancel();
        _redTimer?.Stop();
        ReducePanel.Visibility = Visibility.Collapsed;
        _wire = false;
        _reduced = null;
        if (_origMesh != null) ShowModel(_origMesh, _origBounds, keepView: true); // back to the original
    }

    private bool _ignoreReduceSlider;

    private void UpdateReduceTexts() => ReduceTargetText.Text = $"Keep {ReduceTarget.Value:0} %";

    /// <summary>"Auto": the strongest reduction whose deviation stays within AutoTolPercent of the model size.</summary>
    private void ReduceAuto_Click(object sender, RoutedEventArgs e)
    {
        _redTimer?.Stop();
        _ = RunReduceAsync(auto: true);
    }

    private void ReduceSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ReducePanel == null || ReducePanel.Visibility != Visibility.Visible) return;
        UpdateReduceTexts();
        if (_ignoreReduceSlider) return;
        _redTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _redTimer.Tick -= RedTimer_Tick;
        _redTimer.Tick += RedTimer_Tick;
        _redTimer.Stop();
        _redTimer.Start();
    }

    private void RedTimer_Tick(object? sender, EventArgs e)
    {
        _redTimer?.Stop();
        _ = RunReduceAsync();
    }

    // Auto: the largest reduction that changes the shape by at most this much (percentage of the model size; invisible in a print)
    private const double AutoTolPercent = 0.05;
    // Slider: the target is reached unless that would deviate more than this
    private const double SliderTolPercent = 0.25;

    private async Task RunReduceAsync(bool auto = false)
    {
        if (_soup == null) return;
        _redCts?.Cancel();
        var cts = _redCts = new CancellationTokenSource();
        var tok = cts.Token;
        int id = _id;
        var soup = _soup;
        double pct = ReduceTarget.Value;
        ReduceResult.Text = "Calculating…";
        ReduceSave.IsEnabled = false;
        try
        {
            var (res, built) = await Task.Run(() =>
            {
                var prep = _prep ??= MeshReducer.Prepare(soup, tok);
                int target = auto ? 4 : Math.Max(4, (int)(prep.TriangleCount * pct / 100.0));
                double tol = prep.Diagonal * (auto ? AutoTolPercent : SliderTolPercent) / 100.0;
                var r = MeshReducer.Reduce(prep, target, tol, tok);
                return (r, BuildMesh(MeshReducer.ToSoup(r)));
            }, tok);
            if (tok.IsCancellationRequested || id != _id || _soup != soup) return;

            _reduced = res;
            ShowModel(built.Item1, built.Item2, keepView: true);
            if (auto)
            {
                // show the outcome on the slider, without starting a second calculation
                _ignoreReduceSlider = true;
                try { ReduceTarget.Value = Math.Clamp(Math.Round(100.0 * res.TriangleCount / _origTris), ReduceTarget.Minimum, ReduceTarget.Maximum); }
                finally { _ignoreReduceSlider = false; }
            }
            if (res.TriangleCount >= _origTris)
            {
                ReduceResult.Text = auto
                    ? $"Original: {_origTris:N0} triangles. This model can't be reduced without changing its shape."
                    : "No reduction possible. Try a lower percentage.";
                return;
            }
            ReduceResult.Text = $"Original: {_origTris:N0} triangles  →  New: {res.TriangleCount:N0} triangles ({100.0 * (_origTris - res.TriangleCount) / _origTris:0.#} % fewer)" +
                                (auto ? "  ·  Auto: the shape stays the same" : "");
            ReduceSave.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (id == _id) ReduceResult.Text = "Reducing failed: " + ex.Message;
        }
    }

    private async void ReduceSave_Click(object sender, RoutedEventArgs e)
    {
        var red = _reduced;
        if (red == null || _modelPath == null) return;
        string dir = Path.GetDirectoryName(_modelPath)!;
        string name = Path.GetFileNameWithoutExtension(_modelPath);
        string target = FileOps.UniquePath(dir, $"{name}_{red.TriangleCount}triangles{Path.GetExtension(_modelPath)}");
        bool obj = _modelExt == ".obj";
        ReduceSave.IsEnabled = false;
        try
        {
            await Task.Run(() => { if (obj) MeshReducer.WriteObj(target, red); else MeshReducer.WriteStl(target, red); });
            ReduceResult.Text = $"Saved as {Path.GetFileName(target)} ({new FileInfo(target).Length / 1024:N0} kB). The original is unchanged.";
        }
        catch (Exception ex)
        {
            ReduceSave.IsEnabled = true;
            MessageBox.Show(Window.GetWindow(this), "Couldn't save the reduced model.\n\n" + ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────────────────── Model check and repair (STL / OBJ) ─────────────────────────

    private MeshRepair.Repaired? _repaired;
    private List<(MeshReducer.V3 A, MeshReducer.V3 B, int Kind)>? _openEdges;
    private CancellationTokenSource? _chkCts;

    private void ResetCheck()
    {
        _chkCts?.Cancel();
        CheckBtn.Visibility = Visibility.Collapsed;
        CheckBtn.IsChecked = false;
        CheckPanel.Visibility = Visibility.Collapsed;
        _repaired = null; _openEdges = null;
    }

    private static string Describe(MeshRepair.Report r)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(r.Watertight ? "✔ Watertight: closed and consistent, ready to print." : "✘ Not watertight: slicers may report errors or print gaps.");
        sb.AppendLine($"{r.Triangles:N0} triangles · {r.Shells:N0} separate piece{(r.Shells == 1 ? "" : "s")} · volume {r.Volume / 1000.0:0.##} cm³" + (r.Watertight ? "" : " (approximate)"));
        if (r.OpenEdges > 0) sb.AppendLine($"• {r.OpenEdges:N0} open edges in {r.Holes:N0} hole{(r.Holes == 1 ? "" : "s")} (red lines)");
        if (r.Inconsistent > 0) sb.AppendLine($"• {r.Inconsistent:N0} edges with triangles facing different ways (orange lines)");
        if (r.Inverted) sb.AppendLine("• Normals point inward (inside-out model)");
        if (r.NonManifold > 0) sb.AppendLine($"• {r.NonManifold:N0} edges shared by more than two triangles (touching parts; repair separates them; purple lines)");
        if (r.RemovedBad > 0) sb.AppendLine($"• {r.RemovedBad:N0} degenerate or duplicate triangles (removed automatically)");
        return sb.ToString().TrimEnd();
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if (CheckBtn.IsChecked != true) { CheckClose_Click(sender, e); return; }
        if (ReduceBtn.IsChecked == true) { ReduceBtn.IsChecked = false; CloseReduce(); }
        CheckPanel.Visibility = Visibility.Visible;
        _ = RunCheckAsync();
    }

    private async Task RunCheckAsync()
    {
        if (_soup == null) return;
        _chkCts?.Cancel();
        var cts = _chkCts = new CancellationTokenSource();
        int id = _id;
        var soup = _soup;
        CheckTitle.Text = "Model check";
        CheckText.Text = "Checking…";
        CheckNote.Text = "";
        CheckRepair.IsEnabled = CheckSave.IsEnabled = false;
        try
        {
            var (rep, edges) = await Task.Run(() =>
            {
                var prep = _prep ??= MeshReducer.Prepare(soup, cts.Token);
                return (MeshRepair.Analyze(prep), MeshRepair.OpenEdgeList(prep.Verts, prep.Faces));
            }, cts.Token);
            if (cts.IsCancellationRequested || id != _id || _soup != soup) return;
            _openEdges = edges;
            ApplyModelOptions();
            CheckText.Text = Describe(rep);
            bool fixable = !rep.Watertight || rep.RemovedBad > 0;
            CheckRepair.IsEnabled = fixable;
            CheckNote.Text = _modelExt == ".obj" ? "Repairs are saved as a new file (OBJ: only the shape; materials are not kept). The original is never changed."
                                                 : "Repairs are saved as a new file; the original is never changed.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (id == _id) CheckText.Text = "Check failed: " + ex.Message; }
    }

    private async void CheckRepair_Click(object sender, RoutedEventArgs e)
    {
        if (_prep == null) return;
        var prep = _prep;
        int id = _id;
        var soup = _soup;
        CheckRepair.IsEnabled = CheckSave.IsEnabled = false;
        CheckTitle.Text = "Repairing…";
        try
        {
            var rep = await Task.Run(() => MeshRepair.Repair(prep));
            if (id != _id || _soup != soup) return;
            _repaired = rep;
            _openEdges = MeshRepair.OpenEdgeList(rep.Mesh.Verts, rep.Mesh.Faces);
            var built = BuildMesh(MeshReducer.ToSoup(rep.Mesh));
            ShowModel(built.Item1, built.Item2, keepView: true);
            var done = new List<string>();
            if (rep.FlippedTriangles > 0) done.Add($"{rep.FlippedTriangles:N0} triangles turned the right way");
            if (rep.SplitEdges > 0) done.Add($"{rep.SplitEdges:N0} shared edges separated");
            if (rep.FilledHoles > 0) done.Add($"{rep.FilledHoles:N0} hole{(rep.FilledHoles == 1 ? "" : "s")} filled");
            if (rep.RemovedSpecks > 0) done.Add($"{rep.RemovedSpecks:N0} loose speck{(rep.RemovedSpecks == 1 ? "" : "s")} removed");
            if (rep.After.RemovedBad > 0) done.Add($"{rep.After.RemovedBad:N0} bad triangles removed");
            CheckTitle.Text = "Repaired (preview)";
            CheckText.Text = (done.Count > 0 ? "Done: " + string.Join(", ", done) + ".\n\n" : "") + Describe(rep.After) +
                             (rep.SkippedHoles > 0 ? $"\n• {rep.SkippedHoles:N0} hole{(rep.SkippedHoles == 1 ? "" : "s")} too large or too complex to fill" : "");
            CheckSave.IsEnabled = rep.Changed;
            if (!rep.Changed) CheckText.Text = "Nothing could be repaired automatically.\n\n" + CheckText.Text;
        }
        catch (Exception ex)
        {
            CheckTitle.Text = "Model check";
            CheckText.Text = "Repair failed: " + ex.Message;
        }
    }

    private async void CheckSave_Click(object sender, RoutedEventArgs e)
    {
        var rep = _repaired;
        if (rep == null || _modelPath == null) return;
        string dir = Path.GetDirectoryName(_modelPath)!;
        string name = Path.GetFileNameWithoutExtension(_modelPath);
        string target = FileOps.UniquePath(dir, $"{name}_repaired{Path.GetExtension(_modelPath)}");
        bool obj = _modelExt == ".obj";
        CheckSave.IsEnabled = false;
        try
        {
            await Task.Run(() => { if (obj) MeshReducer.WriteObj(target, rep.Mesh); else MeshReducer.WriteStl(target, rep.Mesh); });
            CheckNote.Text = $"Saved as {Path.GetFileName(target)} ({new FileInfo(target).Length / 1024:N0} kB). The original is unchanged.";
        }
        catch (Exception ex)
        {
            CheckSave.IsEnabled = true;
            MessageBox.Show(Window.GetWindow(this), "Couldn't save the repaired model.\n\n" + ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CheckClose_Click(object sender, RoutedEventArgs e)
    {
        CheckBtn.IsChecked = false;
        _chkCts?.Cancel();
        CheckPanel.Visibility = Visibility.Collapsed;
        _repaired = null; _openEdges = null;
        if (_origMesh != null) ShowModel(_origMesh, _origBounds, keepView: true);
    }

    // ───────────────────────── 3D models ─────────────────────────

    private static (MeshGeometry3D, Rect3D, int, List<Point3D>) LoadModel(string path, string ext)
    {
        var fi = new FileInfo(path);
        if (fi.Length > MaxModelBytes) throw new IOException("File is too large to preview.");
        List<Point3D> verts;
        if (ext.Equals(".stl", StringComparison.OrdinalIgnoreCase)) verts = ReadStl(path, fi.Length);
        else if (ext.Equals(".obj", StringComparison.OrdinalIgnoreCase)) verts = ReadObj(path);
        else verts = Read3mf(path);
        var (m, b, t) = BuildMesh(verts);
        return (m, b, t, verts);
    }

    private static (MeshGeometry3D, Rect3D, int) BuildMesh(List<Point3D> verts)
    {
        if (verts.Count < 3) throw new InvalidDataException("No triangles found in this file.");
        int tris = verts.Count / 3;
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        var positions = new Point3DCollection(tris * 3);
        var normals = new Vector3DCollection(tris * 3);
        for (int i = 0; i + 2 < verts.Count; i += 3)
        {
            Point3D a = verts[i], b = verts[i + 1], c = verts[i + 2];
            var n = Vector3D.CrossProduct(b - a, c - a);
            if (n.LengthSquared > 0) n.Normalize();
            positions.Add(a); positions.Add(b); positions.Add(c);
            normals.Add(n); normals.Add(n); normals.Add(n);
            foreach (var p in new[] { a, b, c })
            {
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }
        }
        var mesh = new MeshGeometry3D { Positions = positions, Normals = normals };
        mesh.Freeze();
        return (mesh, new Rect3D(minX, minY, minZ, maxX - minX, maxY - minY, maxZ - minZ), tris);
    }

    internal static List<Point3D> ReadStl(string path, long length)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        Span<byte> head = stackalloc byte[84];
        int read = fs.Read(head);
        bool binary = false;
        if (read == 84)
        {
            uint n = BitConverter.ToUInt32(head[80..84]);
            binary = 84 + 50L * n == length;
        }
        fs.Position = 0;
        return binary ? ReadBinaryStl(fs) : ReadAsciiStl(fs);
    }

    private static List<Point3D> ReadBinaryStl(Stream s)
    {
        using var br = new BinaryReader(s);
        br.ReadBytes(80);
        uint n = br.ReadUInt32();
        var list = new List<Point3D>((int)Math.Min(n * 3L, int.MaxValue / 2));
        for (uint i = 0; i < n; i++)
        {
            br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); // stored normal (recomputed instead)
            for (int v = 0; v < 3; v++)
                list.Add(new Point3D(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()));
            br.ReadUInt16();
        }
        return list;
    }

    private static List<Point3D> ReadAsciiStl(Stream s)
    {
        var list = new List<Point3D>();
        using var sr = new StreamReader(s);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            line = line.TrimStart();
            if (!line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            list.Add(new Point3D(Inv(parts[1]), Inv(parts[2]), Inv(parts[3])));
        }
        return list;
    }

    private static double Inv(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    internal static List<Point3D> ReadObj(string path)
    {
        var v = new List<Point3D>();
        var tris = new List<Point3D>();
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("v ", StringComparison.Ordinal))
            {
                var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4) v.Add(new Point3D(Inv(p[1]), Inv(p[2]), Inv(p[3])));
            }
            else if (line.StartsWith("f ", StringComparison.Ordinal))
            {
                var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var idx = new List<int>();
                for (int i = 1; i < p.Length; i++)
                {
                    int n = int.Parse(p[i].Split('/')[0], CultureInfo.InvariantCulture);
                    idx.Add(n > 0 ? n - 1 : v.Count + n);
                }
                for (int i = 1; i + 1 < idx.Count; i++) // fan triangulation
                {
                    if (idx[0] < 0 || idx[i] < 0 || idx[i + 1] < 0 || idx[0] >= v.Count || idx[i] >= v.Count || idx[i + 1] >= v.Count) continue;
                    tris.Add(v[idx[0]]); tris.Add(v[idx[i]]); tris.Add(v[idx[i + 1]]);
                }
            }
        }
        return tris;
    }

    // 3MF: zip with 3D/3dmodel.model; objects may be meshes or components (possibly in other .model files).
    private static List<Point3D> Read3mf(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var docs = new Dictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);

        XDocument Doc(string entryPath)
        {
            entryPath = entryPath.TrimStart('/');
            if (docs.TryGetValue(entryPath, out var d)) return d;
            var e = zip.GetEntry(entryPath) ?? throw new InvalidDataException("Missing " + entryPath);
            using var s = e.Open();
            return docs[entryPath] = XDocument.Load(s);
        }

        const string main = "3D/3dmodel.model";
        var root = Doc(main);
        var result = new List<Point3D>();

        XElement? FindObject(XDocument d, string id) =>
            d.Descendants().FirstOrDefault(x => x.Name.LocalName == "object" && (string?)x.Attribute("id") == id);

        void Emit(string file, string objectId, Matrix3D m, int depth)
        {
            if (depth > 8) return;
            var d = Doc(file);
            var obj = FindObject(d, objectId);
            if (obj == null) return;

            var mesh = obj.Elements().FirstOrDefault(x => x.Name.LocalName == "mesh");
            if (mesh != null)
            {
                var vs = mesh.Elements().First(x => x.Name.LocalName == "vertices").Elements()
                    .Select(x => new Point3D(Inv((string)x.Attribute("x")!), Inv((string)x.Attribute("y")!), Inv((string)x.Attribute("z")!))).ToList();
                foreach (var t in mesh.Elements().First(x => x.Name.LocalName == "triangles").Elements())
                {
                    result.Add(m.Transform(vs[int.Parse((string)t.Attribute("v1")!)]));
                    result.Add(m.Transform(vs[int.Parse((string)t.Attribute("v2")!)]));
                    result.Add(m.Transform(vs[int.Parse((string)t.Attribute("v3")!)]));
                }
            }

            var comps = obj.Elements().FirstOrDefault(x => x.Name.LocalName == "components");
            if (comps != null)
                foreach (var c in comps.Elements())
                {
                    string cid = (string?)c.Attribute("objectid") ?? "";
                    string? p = c.Attributes().FirstOrDefault(a => a.Name.LocalName == "path")?.Value;
                    var cm = ParseTransform((string?)c.Attribute("transform"));
                    Emit(p ?? file, cid, cm * m, depth + 1);
                }
        }

        var items = root.Descendants().Where(x => x.Name.LocalName == "item").ToList();
        foreach (var it in items)
        {
            string id = (string?)it.Attribute("objectid") ?? "";
            Emit(main, id, ParseTransform((string?)it.Attribute("transform")), 0);
        }
        return result;
    }

    private static Matrix3D ParseTransform(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return Matrix3D.Identity;
        var p = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Inv).ToArray();
        if (p.Length != 12) return Matrix3D.Identity;
        return new Matrix3D(p[0], p[1], p[2], 0, p[3], p[4], p[5], 0, p[6], p[7], p[8], 0, p[9], p[10], p[11], 1);
    }

    private void ShowModel(MeshGeometry3D mesh, Rect3D b, bool keepView = false)
    {
        if (_model != null) Scene.Children.Remove(_model);
        ClearExtras();
        _mesh = mesh; _bounds = b;

        var mat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x7F, 0xA7, 0xD0)));
        var back = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x5A, 0x7A, 0x99)));
        _model = new GeometryModel3D(mesh, mat) { BackMaterial = back };

        // Centre the model on the origin and scale it into a unit box.
        double max = Math.Max(b.SizeX, Math.Max(b.SizeY, b.SizeZ));
        double scale = max > 0 ? 1.0 / max : 1.0;
        var center = new Vector3D(b.X + b.SizeX / 2, b.Y + b.SizeY / 2, b.Z + b.SizeZ / 2);

        var group = new Transform3DGroup();
        group.Children.Add(new TranslateTransform3D(-center));
        group.Children.Add(new ScaleTransform3D(scale, scale, scale));
        group.Children.Add(_rotate);
        _model.Transform = group;
        Scene.Children.Add(_model);

        if (!keepView) SetView("iso");
        ShowOnly(Stage);
        ApplyModelOptions();
    }

    private void ClearExtras()
    {
        foreach (var v in _extras) View.Children.Remove(v);
        _extras.Clear();
        if (_wireVisual != null) { View.Children.Remove(_wireVisual); _wireVisual = null; }
        foreach (var t in _labels) Stage.Children.Remove(t);
        _labels.Clear();
    }

    private readonly List<TextBlock> _labels = new();

    private void Box_Click(object sender, RoutedEventArgs e) { _box = GridBtn.IsChecked == true; ApplyModelOptions(); }

    /// <summary>Wireframe and bounding box (with the size in mm) for the current model.</summary>
    private void ApplyModelOptions()
    {
        if (_model == null || _mesh == null) return;
        ClearExtras();
        var tf = _model.Transform;
        var b = _bounds;
        LineScale = Math.Max(b.SizeX, Math.Max(b.SizeY, b.SizeZ));

        if (_wire)
        {
            // thin lines along every triangle edge (cap for very heavy models)
            var pos = _mesh.Positions;
            int tris = Math.Min(pos.Count / 3, 40000);
            var lines = new MeshGeometry3D();
            double t = 0.0015;
            for (int i = 0; i < tris; i++)
                for (int k = 0; k < 3; k++)
                    AddLine(lines, Local(pos[i * 3 + k], b), Local(pos[i * 3 + (k + 1) % 3], b), t);
            lines.Freeze();
            var gm = new GeometryModel3D(lines, new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0xD8, 0xE6, 0xF5)))) { Transform = tf };
            _wireVisual = new ModelVisual3D { Content = gm };
            View.Children.Add(_wireVisual);
            // dim the solid so the wires stand out
            ((GeometryModel3D)_model).Material = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x2A, 0x3A, 0x4C)));
        }
        else
        {
            ((GeometryModel3D)_model).Material = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x7F, 0xA7, 0xD0)));
        }

        if (_openEdges is { Count: > 0 })
        {
            // dim the solid so the problem lines stand out
            ((GeometryModel3D)_model).Material = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x4A, 0x5E, 0x75)));
            var colors = new[] { Color.FromRgb(0xE0, 0x00, 0x00), Color.FromRgb(0xE0, 0x70, 0x00), Color.FromRgb(0xB0, 0x00, 0xE0) };
            for (int kind = 0; kind < 3; kind++)
            {
                var g = new MeshGeometry3D();
                foreach (var (a, c, k) in _openEdges)
                    if (k == kind) AddLine(g, new Point3D(a.X, a.Y, a.Z), new Point3D(c.X, c.Y, c.Z), 0.016);
                if (g.Positions.Count == 0) continue;
                g.Freeze();
                // drawn on top of the solid (no depth test is not available, so the lines are also pushed slightly outward by their width)
                var rv = new ModelVisual3D { Content = new GeometryModel3D(g, new EmissiveMaterial(new SolidColorBrush(colors[kind]))) { BackMaterial = new EmissiveMaterial(new SolidColorBrush(colors[kind])), Transform = tf } };
                View.Children.Add(rv);
                _extras.Add(rv);
            }
        }

        if (_box)
        {
            var box = new MeshGeometry3D();
            var c = new Point3D[8];
            for (int i = 0; i < 8; i++)
                c[i] = new Point3D((i & 1) == 0 ? b.X : b.X + b.SizeX, (i & 2) == 0 ? b.Y : b.Y + b.SizeY, (i & 4) == 0 ? b.Z : b.Z + b.SizeZ);
            int[,] edges = { {0,1},{2,3},{4,5},{6,7},{0,2},{1,3},{4,6},{5,7},{0,4},{1,5},{2,6},{3,7} };
            for (int i = 0; i < 12; i++) AddLine(box, Local(c[edges[i, 0]], b), Local(c[edges[i, 1]], b), 0.002);
            box.Freeze();
            var gm = new GeometryModel3D(box, new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x40)))) { Transform = tf };
            var vis = new ModelVisual3D { Content = gm };
            View.Children.Add(vis);
            _extras.Add(vis);

            foreach (var (txt, hAlign, vAlign, margin) in new[]
            {
                ($"X {b.SizeX:0.##} mm", HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(10, 0, 0, 28)),
                ($"Y {b.SizeY:0.##} mm", HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(10, 0, 0, 46)),
                ($"Z {b.SizeZ:0.##} mm", HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(10, 0, 0, 64)),
            })
            {
                var tb = new TextBlock { Text = txt, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x40)), HorizontalAlignment = hAlign, VerticalAlignment = vAlign, Margin = margin, IsHitTestVisible = false };
                Stage.Children.Add(tb);
                _labels.Add(tb);
            }
        }
    }

    // model coordinates -> the same unit space the solid is drawn in (the solid's own Transform is applied on top)
    private static Point3D Local(Point3D p, Rect3D b) => p;

    private static void AddLine(MeshGeometry3D m, Point3D a, Point3D b, double thickness)
    {
        // a thin flat quad pair, enough to read as a line at this size
        var d = b - a;
        if (d.LengthSquared < 1e-18) return;
        double len = d.Length;
        var dir = d / len;
        var side = Vector3D.CrossProduct(dir, Math.Abs(dir.Z) > 0.9 ? new Vector3D(1, 0, 0) : new Vector3D(0, 0, 1));
        side.Normalize();
        // the model is later scaled into a unit box, so use the model's own size to keep a constant on-screen width
        side *= thickness * LineScale;
        int i0 = m.Positions.Count;
        m.Positions.Add(a - side); m.Positions.Add(a + side); m.Positions.Add(b + side); m.Positions.Add(b - side);
        m.TriangleIndices.Add(i0); m.TriangleIndices.Add(i0 + 1); m.TriangleIndices.Add(i0 + 2);
        m.TriangleIndices.Add(i0); m.TriangleIndices.Add(i0 + 2); m.TriangleIndices.Add(i0 + 3);
        m.TriangleIndices.Add(i0 + 2); m.TriangleIndices.Add(i0 + 1); m.TriangleIndices.Add(i0);
        m.TriangleIndices.Add(i0 + 3); m.TriangleIndices.Add(i0 + 2); m.TriangleIndices.Add(i0);
    }

    [ThreadStatic] private static double LineScale;


    // ───────────────────────── Views / mouse ─────────────────────────

    private static Quaternion Rot(Vector3D axis, double deg) => new(axis, deg);

    private void SetView(string view)
    {
        var x = new Vector3D(1, 0, 0);
        var y = new Vector3D(0, 1, 0);
        var up = Rot(x, -90); // models are usually Z-up: tip Z towards the screen's up
        Quaternion q = view switch
        {
            "top" => Quaternion.Identity,
            "front" => up,
            "right" => Rot(y, -90) * up,
            _ => Rot(y, -30) * Rot(x, 20) * up
        };
        q.Normalize();
        _q = q;
        ((QuaternionRotation3D)_rotate.Rotation).Quaternion = _q;
        Cam.Position = new Point3D(0, 0, DefaultZoom);
    }

    private void CadIso_Click(object sender, RoutedEventArgs e) => Cad.SetView("iso");
    private void CadTop_Click(object sender, RoutedEventArgs e) => Cad.SetView("top");
    private void CadFront_Click(object sender, RoutedEventArgs e) => Cad.SetView("front");
    private void CadRight_Click(object sender, RoutedEventArgs e) => Cad.SetView("right");

    private void ViewIso_Click(object sender, RoutedEventArgs e) => SetView("iso");
    private void ViewTop_Click(object sender, RoutedEventArgs e) => SetView("top");
    private void ViewFront_Click(object sender, RoutedEventArgs e) => SetView("front");
    private void ViewRight_Click(object sender, RoutedEventArgs e) => SetView("right");

    private void Stage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Button) return;
        if (e.ClickCount == 2) { SetView("iso"); return; }
        _dragging = true;
        _last = e.GetPosition(Stage);
        Stage.CaptureMouse();
    }

    private void Stage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        Stage.ReleaseMouseCapture();
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || _model == null) return;
        var p = e.GetPosition(Stage);
        double dx = p.X - _last.X, dy = p.Y - _last.Y;
        _last = p;

        var qy = Rot(new Vector3D(0, 1, 0), dx * 0.6);
        var qx = Rot(new Vector3D(1, 0, 0), dy * 0.6);
        _q = qx * qy * _q;
        _q.Normalize();
        ((QuaternionRotation3D)_rotate.Rotation).Quaternion = _q;
    }

    private void Stage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double z = Cam.Position.Z * (e.Delta > 0 ? 0.9 : 1.1);
        Cam.Position = new Point3D(0, 0, Math.Clamp(z, 0.6, 12));
        e.Handled = true;
    }
}
