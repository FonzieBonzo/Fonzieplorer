using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Fonzieplorer;

/// <summary>Details panel under the list (button "Info"): facts about the selected item, without opening the preview.</summary>
public partial class ExplorerView
{
    private bool _detailsOn;
    private CancellationTokenSource? _detailsCts;
    private DispatcherTimer? _detailsTimer;

    public void SetDetailsVisible(bool on)
    {
        _detailsOn = on;
        DetailsPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) UpdateDetails(); else _detailsCts?.Cancel();
    }

    /// <summary>Called whenever the selection or the folder changes; waits a moment so quickly moving through the list stays smooth.</summary>
    private void ScheduleDetails()
    {
        if (!_detailsOn) return;
        _detailsTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _detailsTimer.Tick -= DetailsTimer_Tick;
        _detailsTimer.Tick += DetailsTimer_Tick;
        _detailsTimer.Stop();
        _detailsTimer.Start();
    }

    private void DetailsTimer_Tick(object? sender, EventArgs e)
    {
        _detailsTimer?.Stop();
        UpdateDetails();
    }

    private void UpdateDetails()
    {
        if (!_detailsOn) return;
        _detailsCts?.Cancel();
        var cts = _detailsCts = new CancellationTokenSource();
        var sel = List.SelectedItems.Cast<FileItem>().ToList();
        var rows = new List<(string, string)>();

        if (sel.Count == 0)
        {
            // nothing selected: the folder itself
            int dirs = _items.Count(i => i.IsDirectory), files = _items.Count - dirs;
            long total = _items.Where(i => !i.IsDirectory && i.Size is long).Sum(i => i.Size ?? 0);
            string name = CurrentPath == "" ? "This PC" : (IsRemote(CurrentPath) ? CurrentPath : (Path.GetFileName(CurrentPath.TrimEnd('\\')) is { Length: > 0 } n ? n : CurrentPath));
            if (CurrentPath != "") rows.Add(("Location", CurrentPath));
            rows.Add(("Contains", $"{files:N0} file{(files == 1 ? "" : "s")}, {dirs:N0} folder{(dirs == 1 ? "" : "s")}"));
            if (files > 0) rows.Add(("Size of the files", FileItem.FormatBytes(total)));
            ShowDetails(name, null, rows);
            return;
        }

        if (sel.Count > 1)
        {
            int dirs = sel.Count(i => i.IsDirectory), files = sel.Count - dirs;
            long total = sel.Where(i => !i.IsDirectory && i.Size is long).Sum(i => i.Size ?? 0);
            rows.Add(("Selected", $"{files:N0} file{(files == 1 ? "" : "s")}, {dirs:N0} folder{(dirs == 1 ? "" : "s")}"));
            if (files > 0) rows.Add(("Size of the files", $"{FileItem.FormatBytes(total)} ({total:N0} bytes)"));
            ShowDetails($"{sel.Count:N0} items selected", null, rows);
            return;
        }

        var f = sel[0];
        if (f.IsDrive)
        {
            rows.Add(("Type", string.IsNullOrEmpty(f.TypeName) ? "Drive" : f.TypeName));
            ShowDetails(f.DisplayName, f.Icon, rows);
            return;
        }
        if (!string.IsNullOrEmpty(f.TypeName)) rows.Add(("Type", f.TypeName));
        if (!f.IsDirectory && f.Size is long size) rows.Add(("Size", size < 1024 ? $"{size:N0} bytes" : $"{FileItem.FormatBytes(size)} ({size:N0} bytes)"));
        if (f.Modified != null) rows.Add(("Modified", f.ModifiedText));
        if (f.Created != null) rows.Add(("Created", f.CreatedText));
        string? where = IsRemote(f.FullPath) ? f.FullPath : Path.GetDirectoryName(f.FullPath);
        if (!string.IsNullOrEmpty(where)) rows.Add(("Location", where));
        ShowDetails(f.DisplayName, f.Icon, rows);

        // what the file itself says (image size, triangles, pages, …): read on a background thread, added when ready
        if (IsRemote(f.FullPath)) return;
        bool network = ShellInfo.IsNetwork(f.FullPath); // network drive: read less, a big file would have to come over the network first
        string path = f.FullPath;
        bool isDir = f.IsDirectory;
        long fileSize = f.Size ?? 0;
        _ = Task.Run(async () =>
        {
            try { return isDir ? (network ? new List<(string, string)>() : FolderExtras(path)) : await FileExtras(path, fileSize, network, cts.Token); }
            catch { return new List<(string, string)>(); }
        }, cts.Token).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !cts.IsCancellationRequested && t.Result.Count > 0)
                Dispatcher.InvokeAsync(() => { if (!cts.IsCancellationRequested) AddDetailRows(t.Result); });
        }, TaskScheduler.Default);
    }

    private void ShowDetails(string title, ImageSource? icon, List<(string Label, string Value)> rows)
    {
        DetailsTitle.Text = title;
        DetailsIcon.Source = icon;
        DetailsIcon.Visibility = icon == null ? Visibility.Collapsed : Visibility.Visible;
        DetailsItems.Children.Clear();
        AddDetailRows(rows);
    }

    private void AddDetailRows(List<(string Label, string Value)> rows)
    {
        foreach (var (label, value) in rows)
        {
            var l = new TextBlock { Text = label + "  ", VerticalAlignment = VerticalAlignment.Center };
            l.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
            var v = new TextBlock { Text = value, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 560, ToolTip = value, VerticalAlignment = VerticalAlignment.Center };
            v.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 24, 3) };
            sp.Children.Add(l);
            sp.Children.Add(v);
            DetailsItems.Children.Add(sp);
        }
    }

    // ───────────────────────── What is inside the file ─────────────────────────

    private static readonly HashSet<string> ImgExt = new(StringComparer.OrdinalIgnoreCase)
    { ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".wdp", ".jxr" };

    private static readonly HashSet<string> TxtExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".cs", ".xaml", ".py", ".js", ".ts", ".tsx", ".jsx", ".json", ".xml", ".html", ".htm", ".css", ".scss",
        ".csv", ".tsv", ".ini", ".cfg", ".conf", ".yml", ".yaml", ".toml", ".bat", ".cmd", ".ps1", ".sh", ".c", ".h", ".cpp", ".hpp",
        ".java", ".kt", ".go", ".rs", ".php", ".sql", ".gcode", ".nc", ".svg", ".csproj", ".sln", ".razor", ".vb", ".lua", ".rb", ".ino", ".srt"
    };

    private static List<(string, string)> FolderExtras(string path)
    {
        var rows = new List<(string, string)>();
        int files = 0, dirs = 0;
        foreach (var e in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((e.Attributes & FileAttributes.Directory) != 0) dirs++; else files++;
            if (files + dirs >= 100_000) break;
        }
        string more = files + dirs >= 100_000 ? "+" : "";
        rows.Add(("Contains", $"{files:N0}{more} file{(files == 1 ? "" : "s")}, {dirs:N0}{more} folder{(dirs == 1 ? "" : "s")}"));
        return rows;
    }

    private static async Task<List<(string, string)>> FileExtras(string path, long size, bool network, CancellationToken ct)
    {
        var rows = new List<(string, string)>();
        string ext = Path.GetExtension(path);
        try
        {
            var attr = File.GetAttributes(path);
            var flags = new List<string>();
            if ((attr & FileAttributes.ReadOnly) != 0) flags.Add("read-only");
            if ((attr & FileAttributes.Hidden) != 0) flags.Add("hidden");
            if ((attr & FileAttributes.System) != 0) flags.Add("system");
            if (flags.Count > 0) rows.Add(("Attributes", string.Join(", ", flags)));
        }
        catch { }

        const long MB = 1024 * 1024;
        // on a network drive the whole file has to be fetched for most of these, so the limits are much lower
        if (ImgExt.Contains(ext)) { if (!network || size <= 100 * MB) rows.AddRange(ImageInfo(path)); } // only the header is read
        else if (ext.Equals(".stl", StringComparison.OrdinalIgnoreCase) && size <= (network ? 40 : 400) * MB) rows.AddRange(StlInfo(path, size, ct));
        else if (ext.Equals(".obj", StringComparison.OrdinalIgnoreCase) && size <= (network ? 25 : 200) * MB) rows.AddRange(ObjInfo(path, ct));
        else if (CadFiles.Is(ext) && size <= CadFiles.Limit(network)) rows.AddRange(CadInfo(path, ext, ct));
        else if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && size <= (network ? 30 : 150) * MB) rows.AddRange(await PdfInfo(path));
        else if (ext is ".exe" or ".dll" or ".sys" or ".ocx" or ".msi") { if (!network || size <= 30 * MB) rows.AddRange(VersionInfo(path)); }
        else if (TxtExt.Contains(ext) && size <= (network ? 2 : 8) * MB) rows.AddRange(TextInfo(path, ct));
        return rows;
    }

    private static string Dims(double x, double y, double z) =>
        string.Create(CultureInfo.CurrentCulture, $"{x:0.##} × {y:0.##} × {z:0.##} mm");

    private static IEnumerable<(string, string)> CadInfo(string path, string ext, CancellationToken ct)
    {
        var d = CadFiles.Load(path, ct);
        if (d == null) yield break;
        yield return (CadFiles.IsDxf(ext) ? "Entities" : "Edges", d.Count.ToString("N0", CultureInfo.CurrentCulture));
        string F(double v) => v.ToString("0.##", CultureInfo.CurrentCulture);
        yield return ("Extent", (d.Is3D ? $"{F(d.SizeX)} × {F(d.SizeY)} × {F(d.SizeZ)}" : $"{F(d.SizeX)} × {F(d.SizeY)}") + " (units of the file)");
    }

    private static IEnumerable<(string, string)> ImageInfo(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        var fr = dec.Frames[0];
        yield return ("Dimensions", $"{fr.PixelWidth:N0} × {fr.PixelHeight:N0} px");
        if (fr.DpiX > 1) yield return ("Resolution", $"{fr.DpiX:0.#} dpi");
        yield return ("Color depth", $"{fr.Format.BitsPerPixel} bit");
        if (dec.Frames.Count > 1) yield return ("Frames", dec.Frames.Count.ToString("N0"));
    }

    private static IEnumerable<(string, string)> StlInfo(string path, long length, CancellationToken ct)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        long triangles = 0;
        void Add(double x, double y, double z)
        {
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var head = new byte[84];
        int read = fs.Read(head, 0, 84);
        bool binary = read == 84 && 84 + 50L * BitConverter.ToUInt32(head, 80) == length;
        if (binary)
        {
            triangles = BitConverter.ToUInt32(head, 80);
            var buf = new byte[50 * 4096];
            long left = triangles;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(left, 4096) * 50, got = 0;
                while (got < want) { int n = fs.Read(buf, got, want - got); if (n <= 0) break; got += n; }
                int recs = got / 50;
                if (recs == 0) break;
                for (int r = 0; r < recs; r++)
                    for (int k = 0; k < 3; k++)
                    {
                        int o = r * 50 + 12 + k * 12;
                        Add(BitConverter.ToSingle(buf, o), BitConverter.ToSingle(buf, o + 4), BitConverter.ToSingle(buf, o + 8));
                    }
                left -= recs;
            }
            yield return ("Format", "binary STL");
        }
        else
        {
            fs.Position = 0;
            using var sr = new StreamReader(fs, Encoding.ASCII);
            string? line;
            long n = 0;
            while ((line = sr.ReadLine()) != null)
            {
                if ((++n & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                line = line.TrimStart();
                if (line.StartsWith("facet", StringComparison.OrdinalIgnoreCase)) triangles++;
                else if (line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
                {
                    var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length >= 4 && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                        && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                        && double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double z)) Add(x, y, z);
                }
            }
            yield return ("Format", "ASCII STL");
        }
        yield return ("Triangles", triangles.ToString("N0"));
        if (minX <= maxX) yield return ("Model size", Dims(maxX - minX, maxY - minY, maxZ - minZ));
    }

    private static IEnumerable<(string, string)> ObjInfo(string path, CancellationToken ct)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        long verts = 0, tris = 0, n = 0;
        foreach (string raw in File.ReadLines(path))
        {
            if ((++n & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (raw.StartsWith("v ", StringComparison.Ordinal))
            {
                var p = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4 && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                    && double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                {
                    verts++;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                }
            }
            else if (raw.StartsWith("f ", StringComparison.Ordinal))
            {
                int corners = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length - 1;
                if (corners >= 3) tris += corners - 2;
            }
        }
        yield return ("Vertices", verts.ToString("N0"));
        yield return ("Triangles", tris.ToString("N0"));
        if (minX <= maxX) yield return ("Model size", Dims(maxX - minX, maxY - minY, maxZ - minZ));
    }

    private static async Task<List<(string, string)>> PdfInfo(string path)
    {
        // read into memory so no handle stays open on the file
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var ms = new MemoryStream()) { fs.CopyTo(ms); bytes = ms.ToArray(); }
        var mem = new InMemoryRandomAccessStream();
        await mem.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
        mem.Seek(0);
        var doc = await PdfDocument.LoadFromStreamAsync(mem);
        var rows = new List<(string, string)> { ("Pages", doc.PageCount.ToString("N0")) };
        if (doc.PageCount > 0)
        {
            using var page = doc.GetPage(0);
            double wmm = page.Size.Width / 96 * 25.4, hmm = page.Size.Height / 96 * 25.4;
            rows.Add(("Page size", $"{wmm:0} × {hmm:0} mm"));
        }
        return rows;
    }

    private static IEnumerable<(string, string)> VersionInfo(string path)
    {
        var v = FileVersionInfo.GetVersionInfo(path);
        if (!string.IsNullOrWhiteSpace(v.FileDescription)) yield return ("Description", v.FileDescription!.Trim());
        if (!string.IsNullOrWhiteSpace(v.ProductName)) yield return ("Product", v.ProductName!.Trim());
        if (!string.IsNullOrWhiteSpace(v.FileVersion)) yield return ("Version", v.FileVersion!.Trim());
        if (!string.IsNullOrWhiteSpace(v.CompanyName)) yield return ("Company", v.CompanyName!.Trim());
    }

    private static IEnumerable<(string, string)> TextInfo(string path, CancellationToken ct)
    {
        byte[] data = File.ReadAllBytes(path);
        ct.ThrowIfCancellationRequested();
        string enc = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? "UTF-8 with BOM"
                   : data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE ? "UTF-16 LE"
                   : data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF ? "UTF-16 BE"
                   : "UTF-8 / ANSI";
        if (Array.IndexOf(data, (byte)0) >= 0 && !enc.StartsWith("UTF-16")) yield break; // binary file with a text extension
        int lines = data.Length == 0 ? 0 : 1, crlf = 0, lf = 0;
        for (int i = 0; i < data.Length; i++)
            if (data[i] == (byte)'\n')
            {
                lines++;
                if (i > 0 && data[i - 1] == (byte)'\r') crlf++; else lf++;
            }
        if (data.Length > 0 && data[^1] == (byte)'\n') lines--;
        yield return ("Lines", lines.ToString("N0"));
        yield return ("Encoding", enc);
        if (crlf + lf > 0) yield return ("Line endings", crlf >= lf ? (lf > 0 ? "Windows (CRLF), mixed" : "Windows (CRLF)") : (crlf > 0 ? "Unix (LF), mixed" : "Unix (LF)"));
    }
}
