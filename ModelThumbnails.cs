using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace Fonzieplorer;

/// <summary>
/// Thumbnails for 3D models (STL, OBJ) and G-code / CNC toolpaths in the icon views and the hover popup: the model is drawn by a small software renderer (flat shading, 2x
/// supersampling, transparent background), so it works on any thread. The pictures are kept as small PNG files in
/// %LocalAppData%\Fonzieplorer\thumbs, named after a hash of path + size + modified time (a changed model gets a new picture),
/// so nothing is ever written next to the models. The cache is trimmed to about 150 MB when it grows past 200 MB.
/// </summary>
internal static class ModelThumbnails
{
    private const int Version = 1;      // raise to make all pictures new after a change of the drawing
    private const long MB = 1024 * 1024;
    private const long CacheMax = 200 * MB, CacheKeep = 150 * MB;

    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fonzieplorer", "thumbs");
    private static int _trimmed;

    private static readonly HashSet<string> GcodeExt = new(StringComparer.OrdinalIgnoreCase) { ".gcode", ".gco", ".nc", ".ngc", ".tap" };

    public static bool IsGcode(string ext) => GcodeExt.Contains(ext);
    public static bool IsSvg(string ext) => ext.Equals(".svg", StringComparison.OrdinalIgnoreCase);

    public static bool CanHandle(string ext) =>
        ext.Equals(".stl", StringComparison.OrdinalIgnoreCase) || ext.Equals(".obj", StringComparison.OrdinalIgnoreCase) || IsGcode(ext) || IsSvg(ext) || CadFiles.Is(ext);

    /// <summary>The picture for a model file, from the cache or newly drawn; null when it isn't a model, is too big for a quick
    /// thumbnail (much lower limit on a network drive, where the file has to come over the network first) or can't be read.</summary>
    public static ImageSource? Get(string path, int px)
    {
        string ext = Path.GetExtension(path);
        if (!CanHandle(ext)) return null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;

            string key = $"{Version}|{path.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{px}";
            string cache = Path.Combine(Dir, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))) + ".png");
            if (File.Exists(cache))
            {
                try
                {
                    using var fs = File.OpenRead(cache);
                    var dec = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var f = dec.Frames[0];
                    f.Freeze();
                    return f;
                }
                catch { /* damaged file: draw it again */ }
            }

            bool network = ShellInfo.IsNetwork(path);
            bool stl = ext.Equals(".stl", StringComparison.OrdinalIgnoreCase);
            bool gcode = IsGcode(ext), svg = IsSvg(ext);
            bool cad = CadFiles.Is(ext);
            long limit = cad ? CadFiles.Limit(network) : svg ? (network ? 2 : 8) * MB : gcode ? (network ? 15 : 60) * MB : stl ? (network ? 40 : 400) * MB : (network ? 25 : 200) * MB;
            if (fi.Length > limit) return null;

            BitmapSource? bs;
            if (svg)
            {
                bs = SvgRender.Thumbnail(path, px);
            }
            else if (cad)
            {
                bs = CadFiles.Thumbnail(path, px);
            }
            else
            {
                byte[]? bgra;
                if (gcode)
                {
                    var gc = PreviewPane.ParseGcode(path);
                    bgra = gc == null ? null : RenderToolpath(gc, px);
                }
                else
                {
                    var soup = stl ? PreviewPane.ReadStl(path, fi.Length) : PreviewPane.ReadObj(path);
                    bgra = Render(soup, px);
                }
                if (bgra == null) return null;
                bs = BitmapSource.Create(px, px, 96, 96, PixelFormats.Bgra32, null, bgra, px * 4);
                bs.Freeze();
            }
            if (bs == null) return null;

            try
            {
                Directory.CreateDirectory(Dir);
                string tmp = cache + "." + Environment.CurrentManagedThreadId + ".tmp";
                using (var fs = File.Create(tmp))
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bs));
                    enc.Save(fs);
                }
                File.Move(tmp, cache, true);
            }
            catch { /* no cache this time, the picture itself is fine */ }

            if (Interlocked.Exchange(ref _trimmed, 1) == 0) _ = Task.Run(Trim);
            return bs;
        }
        catch { return null; }
    }

    private static void Trim()
    {
        try
        {
            var files = new DirectoryInfo(Dir).GetFiles("*.png").OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = files.Sum(f => f.Length);
            if (total <= CacheMax) return;
            foreach (var f in files)
            {
                if (total <= CacheKeep) break;
                try { total -= f.Length; f.Delete(); } catch { }
            }
        }
        catch { }
    }

    // ───────────────────────── Software renderer ─────────────────────────

    private static readonly (byte B, byte G, byte R) Front = (0xD0, 0xA7, 0x7F), Back = (0x99, 0x7A, 0x5A);

    /// <summary>Draws the triangles (3 points each, Z up) from the front right above, flat shaded, into a px x px picture with
    /// a transparent background. Returns BGRA bytes (not premultiplied), or null when there is nothing to draw.</summary>
    private static byte[]? Render(List<Point3D> soup, int px)
    {
        int tris = soup.Count / 3;
        if (tris == 0) return null;
        const int SS = 2;
        int S = px * SS;

        // view space: x = right, y = up, z = towards the viewer
        double az = 35 * Math.PI / 180, el = 28 * Math.PI / 180;
        double ca = Math.Cos(az), sa = Math.Sin(az), ce = Math.Cos(el), se = Math.Sin(el);
        var vx = new double[tris * 3]; var vy = new double[tris * 3]; var vz = new double[tris * 3];
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int i = 0; i < tris * 3; i++)
        {
            var p = soup[i];
            double x1 = p.X * ca - p.Y * sa, y1 = p.X * sa + p.Y * ca;
            double sx = x1, sy = p.Z * ce + y1 * se, sz = -y1 * ce + p.Z * se;
            vx[i] = sx; vy[i] = sy; vz[i] = sz;
            if (sx < minX) minX = sx; if (sx > maxX) maxX = sx;
            if (sy < minY) minY = sy; if (sy > maxY) maxY = sy;
        }
        double w = maxX - minX, h = maxY - minY;
        if (w <= 0 && h <= 0) return null;
        double margin = S * 0.07, scale = (S - 2 * margin) / Math.Max(w, h);
        double ox = S / 2.0 - (minX + maxX) / 2 * scale, oy = S / 2.0 + (minY + maxY) / 2 * scale;

        var color = new uint[S * S];            // 0 = empty
        var zbuf = new float[S * S];
        Array.Fill(zbuf, float.MinValue);
        double lx = -0.4, ly = 0.6, lz = 0.7, ll = Math.Sqrt(lx * lx + ly * ly + lz * lz);
        lx /= ll; ly /= ll; lz /= ll;

        for (int t = 0; t < tris; t++)
        {
            int i0 = t * 3, i1 = i0 + 1, i2 = i0 + 2;
            // face normal in view space
            double ux = vx[i1] - vx[i0], uy = vy[i1] - vy[i0], uz = vz[i1] - vz[i0];
            double wx = vx[i2] - vx[i0], wy = vy[i2] - vy[i0], wz = vz[i2] - vz[i0];
            double nx = uy * wz - uz * wy, ny = uz * wx - ux * wz, nz = ux * wy - uy * wx;
            double nl = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (nl < 1e-12) continue;
            nx /= nl; ny /= nl; nz /= nl;
            bool back = nz < 0;
            if (back) { nx = -nx; ny = -ny; nz = -nz; }
            double lit = 0.32 + 0.68 * Math.Max(0, nx * lx + ny * ly + nz * lz);
            var baseCol = back ? Back : Front;
            uint c = 0xFF000000u | (uint)Math.Min(255, baseCol.R * lit) << 16 | (uint)Math.Min(255, baseCol.G * lit) << 8 | (uint)Math.Min(255, baseCol.B * lit);

            double x0 = vx[i0] * scale + ox, y0 = oy - vy[i0] * scale;
            double x1 = vx[i1] * scale + ox, y1 = oy - vy[i1] * scale;
            double x2 = vx[i2] * scale + ox, y2 = oy - vy[i2] * scale;
            double area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (Math.Abs(area) < 1e-9) continue;
            int xa = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2)))), xb = Math.Min(S - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
            int ya = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2)))), yb = Math.Min(S - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
            double inv = 1.0 / area;
            for (int y = ya; y <= yb; y++)
            {
                double py = y + 0.5;
                for (int x = xa; x <= xb; x++)
                {
                    double pxx = x + 0.5;
                    double b0 = ((x1 - pxx) * (y2 - py) - (x2 - pxx) * (y1 - py)) * inv;
                    double b1 = ((x2 - pxx) * (y0 - py) - (x0 - pxx) * (y2 - py)) * inv;
                    double b2 = 1 - b0 - b1;
                    if (b0 < 0 || b1 < 0 || b2 < 0) continue;
                    float z = (float)(b0 * vz[i0] + b1 * vz[i1] + b2 * vz[i2]);
                    int idx = y * S + x;
                    if (z > zbuf[idx]) { zbuf[idx] = z; color[idx] = c; }
                }
            }
        }

        return Downsample(color, S, px, SS);
    }

    /// <summary>2x2 average down to px x px (colours weighted by coverage); BGRA, not premultiplied. Null when nothing was drawn.</summary>
    private static byte[]? Downsample(uint[] color, int S, int px, int SS)
    {
        var outp = new byte[px * px * 4];
        bool any = false;
        for (int y = 0; y < px; y++)
            for (int x = 0; x < px; x++)
            {
                int a = 0, r = 0, g = 0, b = 0;
                for (int dy = 0; dy < SS; dy++)
                    for (int dx = 0; dx < SS; dx++)
                    {
                        uint c = color[(y * SS + dy) * S + x * SS + dx];
                        if (c == 0) continue;
                        a++; r += (int)(c >> 16 & 0xFF); g += (int)(c >> 8 & 0xFF); b += (int)(c & 0xFF);
                    }
                if (a == 0) continue;
                any = true;
                int o = (y * px + x) * 4;
                outp[o] = (byte)(b / a); outp[o + 1] = (byte)(g / a); outp[o + 2] = (byte)(r / a);
                outp[o + 3] = (byte)(255 * a / (SS * SS));
            }
        return any ? outp : null;
    }

    /// <summary>Toolpath of a G-code file: a 3D print is drawn from the front-right above, layer by layer (higher = lighter),
    /// a flat CNC/plotter path (hardly any height) is drawn from straight above.</summary>
    private static byte[]? RenderToolpath(PreviewPane.GcodeResult gc, int px)
    {
        if (gc.Layers.Count == 0) return null;
        const int SS = 2;
        int S = px * SS;
        double zMin = gc.Heights.Min(), zMax = gc.Heights.Max();
        double w = gc.MaxX - gc.MinX, h = gc.MaxY - gc.MinY;
        bool flat = (zMax - zMin) < 0.04 * Math.Max(w, h) || gc.Layers.Count < 3;
        double az = flat ? 0 : 35 * Math.PI / 180, el = flat ? Math.PI / 2 : 28 * Math.PI / 180;
        double ca = Math.Cos(az), sa = Math.Sin(az), ce = Math.Cos(el), se = Math.Sin(el);

        // screen position of a point: x to the right, y up
        (double X, double Y) Proj(double x, double y, double z)
        {
            double x1 = x * ca - y * sa, y1 = x * sa + y * ca;
            return (x1, z * ce + y1 * se);
        }

        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int l = 0; l < gc.Layers.Count; l++)
        {
            double z = gc.Heights[l];
            foreach (var (x1, y1, x2, y2) in gc.Layers[l])
            {
                var a = Proj(x1, y1, z); var b = Proj(x2, y2, z);
                minX = Math.Min(minX, Math.Min(a.X, b.X)); maxX = Math.Max(maxX, Math.Max(a.X, b.X));
                minY = Math.Min(minY, Math.Min(a.Y, b.Y)); maxY = Math.Max(maxY, Math.Max(a.Y, b.Y));
            }
        }
        double sw = maxX - minX, sh = maxY - minY;
        if (sw <= 0 && sh <= 0) return null;
        double margin = S * 0.07, scale = (S - 2 * margin) / Math.Max(Math.Max(sw, sh), 1e-9);
        double ox = S / 2.0 - (minX + maxX) / 2 * scale, oy = S / 2.0 + (minY + maxY) / 2 * scale;

        var color = new uint[S * S];
        void Plot(int x, int y, uint c)
        {
            // a line 2 pixels thick at 2x = 1 pixel in the end
            for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if ((uint)xx < (uint)S && (uint)yy < (uint)S) color[yy * S + xx] = c;
                }
        }

        for (int l = 0; l < gc.Layers.Count; l++)   // bottom to top: later layers are drawn over earlier ones
        {
            double t = gc.Layers.Count > 1 ? (double)l / (gc.Layers.Count - 1) : 1;
            uint c;
            if (flat) c = 0xFF7FA7D0;
            else
            {
                int r = (int)(0x48 + (0xB4 - 0x48) * t), g = (int)(0x72 + (0xD8 - 0x72) * t), b = (int)(0xB0 + (0xFF - 0xB0) * t);
                c = 0xFF000000u | (uint)r << 16 | (uint)g << 8 | (uint)b;
            }
            double z = gc.Heights[l];
            foreach (var (x1, y1, x2, y2) in gc.Layers[l])
            {
                var a = Proj(x1, y1, z); var b = Proj(x2, y2, z);
                int ax = (int)Math.Round(a.X * scale + ox), ay = (int)Math.Round(oy - a.Y * scale);
                int bx = (int)Math.Round(b.X * scale + ox), by = (int)Math.Round(oy - b.Y * scale);
                // Bresenham
                int dxl = Math.Abs(bx - ax), dyl = -Math.Abs(by - ay), sx = ax < bx ? 1 : -1, sy = ay < by ? 1 : -1, err = dxl + dyl;
                int guard = dxl - dyl + 2;
                while (guard-- > 0)
                {
                    Plot(ax, ay, c);
                    if (ax == bx && ay == by) break;
                    int e2 = 2 * err;
                    if (e2 >= dyl) { err += dyl; ax += sx; }
                    if (e2 <= dxl) { err += dxl; ay += sy; }
                }
            }
        }
        return Downsample(color, S, px, SS);
    }
}
