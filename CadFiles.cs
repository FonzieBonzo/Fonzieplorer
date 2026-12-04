using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Fonzieplorer;

/// <summary>A CAD drawing as plain polylines (x, y, z per point): DXF entities or the edges of a STEP model.</summary>
internal sealed class CadDrawing
{
    public const long MaxPoints = 4_000_000;
    public readonly List<double[]> Lines = new();
    public bool Is3D;                 // draw isometric instead of from above
    public int Count;                 // DXF: entities, STEP: edges
    public double MinX = double.MaxValue, MinY = double.MaxValue, MinZ = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue, MaxZ = double.MinValue;
    private long _points;

    public bool Full => _points >= MaxPoints;
    public bool IsEmpty => Lines.Count == 0;
    public double SizeX => IsEmpty ? 0 : MaxX - MinX;
    public double SizeY => IsEmpty ? 0 : MaxY - MinY;
    public double SizeZ => IsEmpty ? 0 : MaxZ - MinZ;

    public void Add(List<double> flat)
    {
        if (flat.Count < 6 || Full) return;
        for (int i = 0; i + 2 < flat.Count; i += 3)
        {
            double x = flat[i], y = flat[i + 1], z = flat[i + 2];
            if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z) || double.IsInfinity(x) || double.IsInfinity(y) || double.IsInfinity(z)) return;
        }
        for (int i = 0; i + 2 < flat.Count; i += 3)
        {
            double x = flat[i], y = flat[i + 1], z = flat[i + 2];
            if (x < MinX) MinX = x; if (x > MaxX) MaxX = x;
            if (y < MinY) MinY = y; if (y > MaxY) MaxY = y;
            if (z < MinZ) MinZ = z; if (z > MaxZ) MaxZ = z;
        }
        _points += flat.Count / 3;
        Lines.Add(flat.ToArray());
    }

    /// <summary>Splines (shared by the DXF and STEP readers): de Boor on homogeneous points. Null when the knots don't fit the points.</summary>
    public static List<double[]>? BSpline(int degree, double[] knots, List<double[]> pts, double[]? weights, int samples)
    {
        int n = pts.Count, p = degree;
        if (p < 1 || n < p + 1 || knots.Length != n + p + 1) return null;
        double t0 = knots[p], t1 = knots[n];
        if (!(t1 > t0)) return null;
        var res = new List<double[]>(samples + 1);
        var d = new double[p + 1][];
        for (int s = 0; s <= samples; s++)
        {
            double t = t0 + (t1 - t0) * s / samples;
            int k = p;
            while (k < n - 1 && t >= knots[k + 1]) k++;
            for (int j = 0; j <= p; j++)
            {
                var c = pts[j + k - p];
                double w = weights != null && j + k - p < weights.Length ? weights[j + k - p] : 1;
                d[j] = new[] { c[0] * w, c[1] * w, c[2] * w, w };
            }
            for (int r = 1; r <= p; r++)
                for (int j = p; j >= r; j--)
                {
                    int i = j + k - p;
                    double den = knots[i + p - r + 1] - knots[i];
                    double a = den == 0 ? 0 : (t - knots[i]) / den;
                    for (int q = 0; q < 4; q++) d[j][q] = (1 - a) * d[j - 1][q] + a * d[j][q];
                }
            double ww = d[p][3] == 0 ? 1 : d[p][3];
            res.Add(new[] { d[p][0] / ww, d[p][1] / ww, d[p][2] / ww });
        }
        return res;
    }
}

/// <summary>ASCII DXF: LINE, LWPOLYLINE, POLYLINE, CIRCLE, ARC, ELLIPSE, SPLINE, 3DFACE and INSERT (blocks). Text, hatches and dimensions are left out.</summary>
internal static class DxfReader
{
    private sealed class Ent
    {
        public string Type = "";
        public readonly List<(int C, string V)> P = new();
        public double D(int code, double def = 0) { foreach (var (c, v) in P) if (c == code) return Num(v, def); return def; }
        public bool Has(int code) { foreach (var (c, _) in P) if (c == code) return true; return false; }
        public string S(int code) { foreach (var (c, v) in P) if (c == code) return v; return ""; }
        public List<double> All(int code) { var l = new List<double>(); foreach (var (c, v) in P) if (c == code) l.Add(Num(v, 0)); return l; }
    }

    private static double Num(string s, double def) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : def;

    private struct Tf
    {
        public double A, B, C, D, Tx, Ty;
        public static Tf Id => new() { A = 1, D = 1 };
        public (double, double) Ap(double x, double y) => (A * x + C * y + Tx, B * x + D * y + Ty);
        /// <summary>this ∘ inner</summary>
        public Tf After(Tf i) => new()
        {
            A = A * i.A + C * i.B, B = B * i.A + D * i.B, C = A * i.C + C * i.D, D = B * i.C + D * i.D,
            Tx = A * i.Tx + C * i.Ty + Tx, Ty = B * i.Tx + D * i.Ty + Ty
        };
    }

    public static CadDrawing? Read(string path, CancellationToken ct = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var head = new byte[18];
        int hn = fs.Read(head, 0, 18);
        if (hn == 18 && Encoding.ASCII.GetString(head) == "AutoCAD Binary DXF") return null;
        fs.Position = 0;
        using var sr = new StreamReader(fs, Encoding.Latin1, false, 1 << 16);

        var all = new List<Ent>();
        Ent? cur = null;
        int guard = 0;
        while (true)
        {
            string? a = sr.ReadLine(), b = sr.ReadLine();
            if (a == null || b == null) break;
            if (!int.TryParse(a.Trim(), out int code)) break;
            if (code == 0)
            {
                b = b.Trim();
                if (b == "EOF") break;
                cur = new Ent { Type = b };
                all.Add(cur);
                if ((++guard & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            }
            else cur?.P.Add((code, b.Trim()));
        }

        var model = new List<Ent>();
        var blocks = new Dictionary<string, (double Bx, double By, List<Ent> Ents)>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        List<Ent>? curBlock = null;
        foreach (var e in all)
        {
            switch (e.Type)
            {
                case "SECTION": section = e.S(2); curBlock = null; break;
                case "ENDSEC": section = ""; curBlock = null; break;
                case "BLOCK":
                    curBlock = new List<Ent>();
                    blocks[e.S(2)] = (e.D(10), e.D(20), curBlock);
                    break;
                case "ENDBLK": curBlock = null; break;
                default:
                    if (section == "BLOCKS") curBlock?.Add(e);
                    else if (section == "ENTITIES") model.Add(e);
                    break;
            }
        }

        var dr = new CadDrawing();
        Emit(model, Tf.Id, dr, blocks, 0, ct);
        if (dr.IsEmpty) return null;
        double xy = Math.Max(dr.SizeX, dr.SizeY);
        dr.Is3D = dr.SizeZ > 0.01 * Math.Max(xy, 1e-9);
        return dr;
    }

    private static void Emit(List<Ent> ents, Tf tf, CadDrawing dr, Dictionary<string, (double Bx, double By, List<Ent> Ents)> blocks, int depth, CancellationToken ct)
    {
        var buf = new List<double>();
        void P(double x, double y, double z) { var (X, Y) = tf.Ap(x, y); buf.Add(X); buf.Add(Y); buf.Add(z); }
        void Flush() { dr.Add(buf); buf.Clear(); dr.Count++; }

        for (int i = 0; i < ents.Count && !dr.Full; i++)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            var e = ents[i];
            switch (e.Type)
            {
                case "LINE":
                    P(e.D(10), e.D(20), e.D(30)); P(e.D(11), e.D(21), e.D(31)); Flush();
                    break;
                case "CIRCLE":
                    Arc(P, e.D(10), e.D(20), e.D(30), e.D(40), 0, 2 * Math.PI); Flush();
                    break;
                case "ARC":
                {
                    double a0 = e.D(50) * Math.PI / 180, a1 = e.D(51) * Math.PI / 180;
                    if (a1 <= a0) a1 += 2 * Math.PI;
                    Arc(P, e.D(10), e.D(20), e.D(30), e.D(40), a0, a1); Flush();
                    break;
                }
                case "ELLIPSE":
                {
                    double cx = e.D(10), cy = e.D(20), cz = e.D(30), mx = e.D(11), my = e.D(21), ratio = e.D(40, 1);
                    double t0 = e.Has(41) ? e.D(41) : 0, t1 = e.Has(42) ? e.D(42) : 2 * Math.PI;
                    if (t1 <= t0) t1 += 2 * Math.PI;
                    int n = Math.Max(16, (int)Math.Ceiling((t1 - t0) / (Math.PI / 36)));
                    for (int k = 0; k <= n; k++)
                    {
                        double t = t0 + (t1 - t0) * k / n, c = Math.Cos(t), s = Math.Sin(t);
                        P(cx + mx * c - my * ratio * s, cy + my * c + mx * ratio * s, cz);
                    }
                    Flush();
                    break;
                }
                case "LWPOLYLINE":
                {
                    var v = new List<(double X, double Y, double B)>();
                    int flag = 0;
                    double z = e.D(38);
                    foreach (var (c, s) in e.P)
                    {
                        if (c == 70) flag = (int)Num(s, 0);
                        else if (c == 10) v.Add((Num(s, 0), 0, 0));
                        else if (c == 20 && v.Count > 0) v[^1] = (v[^1].X, Num(s, 0), v[^1].B);
                        else if (c == 42 && v.Count > 0) v[^1] = (v[^1].X, v[^1].Y, Num(s, 0));
                    }
                    Poly(v.Select(q => (q.X, q.Y, z, q.B)).ToList(), (flag & 1) != 0, P);
                    Flush();
                    break;
                }
                case "POLYLINE":
                {
                    int flag = (int)e.D(70);
                    var v = new List<(double X, double Y, double Z, double B)>();
                    int j = i + 1;
                    while (j < ents.Count && ents[j].Type == "VERTEX") { var q = ents[j]; v.Add((q.D(10), q.D(20), q.D(30), q.D(42))); j++; }
                    if (j < ents.Count && ents[j].Type == "SEQEND") j++;
                    i = j - 1;
                    if ((flag & (16 | 64)) == 0) { Poly(v, (flag & 1) != 0, P); Flush(); }
                    break;
                }
                case "3DFACE":
                {
                    var pts = new List<(double, double, double)>();
                    for (int k = 0; k < 4; k++) pts.Add((e.D(10 + k), e.D(20 + k), e.D(30 + k)));
                    foreach (var p in pts) P(p.Item1, p.Item2, p.Item3);
                    P(pts[0].Item1, pts[0].Item2, pts[0].Item3);
                    Flush();
                    break;
                }
                case "SPLINE":
                    Spline(e, P);
                    Flush();
                    break;
                case "INSERT":
                {
                    if (depth >= 6 || !blocks.TryGetValue(e.S(2), out var blk)) break;
                    double sx = e.Has(41) ? e.D(41) : 1, sy = e.Has(42) ? e.D(42) : 1, rot = e.D(50) * Math.PI / 180;
                    double cos = Math.Cos(rot), sin = Math.Sin(rot);
                    var rs = new Tf { A = cos * sx, B = sin * sx, C = -sin * sy, D = cos * sy };
                    rs.Tx = e.D(10) - (rs.A * blk.Bx + rs.C * blk.By);
                    rs.Ty = e.D(20) - (rs.B * blk.Bx + rs.D * blk.By);
                    Emit(blk.Ents, tf.After(rs), dr, blocks, depth + 1, ct);
                    break;
                }
            }
            buf.Clear();
        }
    }

    private static void Arc(Action<double, double, double> p, double cx, double cy, double cz, double r, double a0, double a1)
    {
        int n = Math.Max(8, (int)Math.Ceiling(Math.Abs(a1 - a0) / (Math.PI / 36)));
        for (int k = 0; k <= n; k++)
        {
            double a = a0 + (a1 - a0) * k / n;
            p(cx + r * Math.Cos(a), cy + r * Math.Sin(a), cz);
        }
    }

    /// <summary>Vertices with bulges (a bulge is tan(angle/4) of the arc between two vertices).</summary>
    private static void Poly(List<(double X, double Y, double Z, double B)> v, bool closed, Action<double, double, double> p)
    {
        int n = v.Count;
        if (n < 2) return;
        int segs = closed ? n : n - 1;
        for (int k = 0; k < segs; k++)
        {
            var a = v[k]; var b = v[(k + 1) % n];
            p(a.X, a.Y, a.Z);
            if (Math.Abs(a.B) > 1e-9)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y, chord = Math.Sqrt(dx * dx + dy * dy);
                if (chord > 1e-12)
                {
                    double off = chord * (1 - a.B * a.B) / (4 * a.B);
                    double cx = (a.X + b.X) / 2 - dy / chord * off, cy = (a.Y + b.Y) / 2 + dx / chord * off;
                    double a0 = Math.Atan2(a.Y - cy, a.X - cx), sweep = 4 * Math.Atan(a.B);
                    int steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 36)));
                    double r = Math.Sqrt((a.X - cx) * (a.X - cx) + (a.Y - cy) * (a.Y - cy));
                    for (int s = 1; s < steps; s++)
                    {
                        double ang = a0 + sweep * s / steps;
                        p(cx + r * Math.Cos(ang), cy + r * Math.Sin(ang), a.Z);
                    }
                }
            }
        }
        var last = closed ? v[0] : v[n - 1];
        p(last.X, last.Y, last.Z);
    }

    private static void Spline(Ent e, Action<double, double, double> p)
    {
        // control points: 10/20/30 in order; fit points: 11/21/31
        var ctrl = new List<double[]>();
        var fit = new List<double[]>();
        foreach (var (c, s) in e.P)
        {
            double v = Num(s, 0);
            switch (c)
            {
                case 10: ctrl.Add(new[] { v, 0, 0 }); break;
                case 20: if (ctrl.Count > 0) ctrl[^1][1] = v; break;
                case 30: if (ctrl.Count > 0) ctrl[^1][2] = v; break;
                case 11: fit.Add(new[] { v, 0, 0 }); break;
                case 21: if (fit.Count > 0) fit[^1][1] = v; break;
                case 31: if (fit.Count > 0) fit[^1][2] = v; break;
            }
        }
        int degree = (int)e.D(71, 3);
        var knots = e.All(40).ToArray();
        var weights = e.All(41);
        var curve = ctrl.Count > 0 ? CadDrawing.BSpline(degree, knots, ctrl, weights.Count == ctrl.Count ? weights.ToArray() : null, Math.Clamp(ctrl.Count * 12, 24, 600)) : null;
        var pts = curve ?? (fit.Count >= 2 ? fit : ctrl);
        foreach (var q in pts) p(q[0], q[1], q[2]);
    }
}

/// <summary>STEP (ISO 10303-21, .step / .stp): the edges of the solid (lines, circles, ellipses, B-splines) as a wireframe. A real STEP model needs a
/// CAD kernel to be shaded, so it is shown the way many CAD viewers do their thumbnails: as its outline. Positions of parts inside an assembly (placement
/// transformations) are not applied.</summary>
internal static class StepReader
{
    private static readonly Regex Quoted = new(@"'(?:[^']|'')*'", RegexOptions.Compiled);
    private static readonly Regex RefTok = new(@"#(\d+)|\$", RegexOptions.Compiled);
    private static readonly Regex NumTok = new(@"[-+]?(?:\d+\.?\d*|\.\d+)(?:[Ee][-+]?\d+)?", RegexOptions.Compiled);
    private static readonly Regex Groups = new(@"\(([^()]*)\)", RegexOptions.Compiled);

    private static int[] Refs(string a) => RefTok.Matches(a).Select(m => m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 0).ToArray();
    private static double[] Nums(string a)
    {
        a = RefTok.Replace(Quoted.Replace(a, " "), " ");
        return NumTok.Matches(a).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
    }

    public static CadDrawing? Read(string path, CancellationToken ct = default)
    {
        string text = File.ReadAllText(path, Encoding.Latin1);
        int start = text.IndexOf("DATA;", StringComparison.Ordinal);
        if (start < 0) return null;
        start += 5;

        var ents = new Dictionary<int, (string T, string A)>();
        int pos = start;
        int guard = 0;
        while (pos < text.Length)
        {
            while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
            if (pos >= text.Length || text[pos] != '#')
            {
                int semi = text.IndexOf(';', pos);       // ENDSEC; and the like
                if (semi < 0) break;
                pos = semi + 1;
                continue;
            }
            int end = pos; bool inQ = false;
            while (end < text.Length)
            {
                char ch = text[end];
                if (ch == '\'') inQ = !inQ;
                else if (ch == ';' && !inQ) break;
                end++;
            }
            int eq = text.IndexOf('=', pos, Math.Min(end - pos, 24));
            if (eq > 0 && int.TryParse(text.AsSpan(pos + 1, eq - pos - 1).Trim(), out int id))
            {
                string rest = text.Substring(eq + 1, end - eq - 1).Trim();
                if (rest.StartsWith('(')) ents[id] = ("(", rest);
                else
                {
                    int par = rest.IndexOf('(');
                    ents[id] = par < 0 ? (rest, "") : (rest[..par].Trim().ToUpperInvariant(), rest[par..]);
                }
            }
            pos = end + 1;
            if ((++guard & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
        }
        text = "";

        double[] Pt(int id) => ents.TryGetValue(id, out var e) && e.T == "CARTESIAN_POINT" ? Pad3(Nums(e.A)) : new double[3];
        double[] Vert(int id) => ents.TryGetValue(id, out var e) && e.T == "VERTEX_POINT" && Refs(e.A) is { Length: > 0 } r ? Pt(r[0]) : new double[3];

        var dr = new CadDrawing { Is3D = true };
        int n = 0;
        foreach (var (id, ent) in ents)
        {
            if (ent.T != "EDGE_CURVE") continue;
            if (dr.Full) break;
            if ((++n & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            var r = Refs(ent.A);
            if (r.Length < 3) continue;
            var p1 = Vert(r[0]); var p2 = Vert(r[1]);
            bool same = !ent.A.Contains(".F.", StringComparison.Ordinal);
            List<double[]> pts;
            try { pts = EdgePoints(ents, r[2], p1, p2, same); } catch { pts = new() { p1, p2 }; }
            var flat = new List<double>(pts.Count * 3);
            foreach (var q in pts) { flat.Add(q[0]); flat.Add(q[1]); flat.Add(q[2]); }
            dr.Add(flat);
            dr.Count++;
        }
        return dr.IsEmpty ? null : dr;
    }

    private static double[] Pad3(double[] a) => a.Length >= 3 ? new[] { a[0], a[1], a[2] } : new[] { a.Length > 0 ? a[0] : 0, a.Length > 1 ? a[1] : 0, 0 };

    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static double[] Sub(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
    private static double Len(double[] a) => Math.Sqrt(Dot(a, a));
    private static double[] Norm(double[] a) { double l = Len(a); return l < 1e-15 ? new[] { 0.0, 0, 1 } : new[] { a[0] / l, a[1] / l, a[2] / l }; }
    private static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };

    /// <summary>Origin and axes of an AXIS2_PLACEMENT_3D.</summary>
    private static (double[] O, double[] X, double[] Y, double[] Z) Frame(Dictionary<int, (string T, string A)> ents, int id)
    {
        double[] o = { 0, 0, 0 }, z = { 0, 0, 1 }, xr = { 1, 0, 0 };
        if (ents.TryGetValue(id, out var e) && e.T == "AXIS2_PLACEMENT_3D")
        {
            var r = Refs(e.A);
            double[] Get(int i, double[] def) => i < r.Length && r[i] != 0 && ents.TryGetValue(r[i], out var q) ? Pad3(Nums(q.A)) : def;
            o = Get(0, o); z = Norm(Get(1, z)); xr = Get(2, Math.Abs(z[0]) < 0.9 ? new[] { 1.0, 0, 0 } : new[] { 0.0, 1, 0 });
        }
        var x = Norm(Sub(xr, new[] { z[0] * Dot(xr, z), z[1] * Dot(xr, z), z[2] * Dot(xr, z) }));
        return (o, x, Cross(z, x), z);
    }

    private static List<double[]> EdgePoints(Dictionary<int, (string T, string A)> ents, int curveId, double[] p1, double[] p2, bool same)
    {
        var line = new List<double[]> { p1, p2 };
        if (!ents.TryGetValue(curveId, out var c)) return line;
        for (int k = 0; k < 4 && c.T is "SURFACE_CURVE" or "SEAM_CURVE" or "INTERSECTION_CURVE" or "TRIMMED_CURVE" or "COMPOSITE_CURVE_SEGMENT"; k++)
        {
            var r = Refs(c.A);
            if (r.Length == 0 || !ents.TryGetValue(r[0], out c)) return line;
        }

        switch (c.T)
        {
            case "CIRCLE":
            case "ELLIPSE":
            {
                var r = Refs(c.A);
                if (r.Length == 0) return line;
                var (o, x, y, _) = Frame(ents, r[0]);
                var nums = Nums(c.A);
                double rx = nums.Length > 0 ? nums[0] : 1, ry = c.T == "ELLIPSE" && nums.Length > 1 ? nums[1] : rx;
                if (rx <= 0 || ry <= 0) return line;
                double Ang(double[] p) { var d = Sub(p, o); return Math.Atan2(Dot(d, y) / ry, Dot(d, x) / rx); }
                double a1 = Ang(p1), a2 = Ang(p2);
                bool full = Len(Sub(p1, p2)) < 1e-9 * Math.Max(rx, ry);
                double sweep;
                if (full) sweep = same ? 2 * Math.PI : -2 * Math.PI;
                else if (same) { sweep = a2 - a1; while (sweep <= 0) sweep += 2 * Math.PI; }
                else { sweep = a2 - a1; while (sweep >= 0) sweep -= 2 * Math.PI; }
                int steps = Math.Max(8, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 36)));
                var res = new List<double[]>(steps + 1);
                for (int s = 0; s <= steps; s++)
                {
                    double a = a1 + sweep * s / steps, ca = Math.Cos(a) * rx, sa = Math.Sin(a) * ry;
                    res.Add(new[] { o[0] + x[0] * ca + y[0] * sa, o[1] + x[1] * ca + y[1] * sa, o[2] + x[2] * ca + y[2] * sa });
                }
                return res;
            }
            case "B_SPLINE_CURVE_WITH_KNOTS":
            case "BEZIER_CURVE":
            case "B_SPLINE_CURVE":
            case "(":
                return Spline(ents, c, p1, p2) ?? line;
        }
        return line;
    }

    private static List<double[]>? Spline(Dictionary<int, (string T, string A)> ents, (string T, string A) c, double[] p1, double[] p2)
    {
        int degree;
        int[] refs;
        double[]? knots = null, weights = null;
        string a = Quoted.Replace(c.A, " ");
        if (c.T == "(")
        {
            var m = Regex.Match(a, @"B_SPLINE_CURVE\s*\(\s*(\d+)\s*,\s*\(([^()]*)\)");
            if (!m.Success) return null;
            degree = int.Parse(m.Groups[1].Value);
            refs = Refs(m.Groups[2].Value);
            var k = Regex.Match(a, @"B_SPLINE_CURVE_WITH_KNOTS\s*\(\s*\(([^()]*)\)\s*,\s*\(([^()]*)\)");
            if (k.Success) knots = ExpandKnots(Nums(k.Groups[1].Value), Nums(k.Groups[2].Value));
            var w = Regex.Match(a, @"RATIONAL_B_SPLINE_CURVE\s*\(\s*\(([^()]*)\)");
            if (w.Success) weights = Nums(w.Groups[1].Value);
        }
        else
        {
            var g = Groups.Matches(a);
            if (g.Count == 0) return null;
            var firstNum = NumTok.Match(a.Substring(0, g[0].Index));
            degree = firstNum.Success ? (int)double.Parse(firstNum.Value, CultureInfo.InvariantCulture) : 3;
            refs = Refs(g[0].Groups[1].Value);
            if (c.T == "B_SPLINE_CURVE_WITH_KNOTS" && g.Count >= 3) knots = ExpandKnots(Nums(g[1].Groups[1].Value), Nums(g[2].Groups[1].Value));
        }
        var pts = refs.Where(r => r != 0).Select(r => ents.TryGetValue(r, out var e) && e.T == "CARTESIAN_POINT" ? Pad3(Nums(e.A)) : new double[3]).ToList();
        if (pts.Count < 2) return null;

        List<double[]>? curve = null;
        if (knots != null) curve = CadDrawing.BSpline(degree, knots, pts, weights, Math.Clamp(pts.Count * 10, 24, 400));
        if (curve == null) return pts;      // no usable knots: the control polygon

        // keep only the part between the two vertices of the edge
        double tol = 1e-9 * Math.Max(1, Len(Sub(curve[0], curve[^1])));
        if (Len(Sub(p1, p2)) < tol) return curve;
        int i1 = Nearest(curve, p1), i2 = Nearest(curve, p2);
        bool rev = i1 > i2;
        if (rev) (i1, i2) = (i2, i1);
        var part = curve.GetRange(i1, i2 - i1 + 1);
        if (rev) part.Reverse();
        part[0] = p1; part[^1] = p2;
        return part;
    }

    private static int Nearest(List<double[]> pts, double[] p)
    {
        int best = 0; double bd = double.MaxValue;
        for (int i = 0; i < pts.Count; i++) { double d = Len(Sub(pts[i], p)); if (d < bd) { bd = d; best = i; } }
        return best;
    }

    private static double[]? ExpandKnots(double[] mults, double[] values)
    {
        if (mults.Length != values.Length) return null;
        var l = new List<double>();
        for (int i = 0; i < values.Length; i++) for (int m = 0; m < (int)mults[i]; m++) l.Add(values[i]);
        return l.ToArray();
    }
}

/// <summary>DXF and STEP files as pictures (thumbnail, preview) and as a few facts for the info panel.</summary>
internal static class CadFiles
{
    public sealed record Rendered(BitmapSource Image, CadDrawing Drawing);

    private static readonly Brush Tile = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x22)));
    private static readonly Color LineColor = Color.FromRgb(0x8F, 0xC3, 0xF7);
    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    public static bool IsDxf(string ext) => ext.Equals(".dxf", StringComparison.OrdinalIgnoreCase);
    public static bool IsStep(string ext) => ext.Equals(".step", StringComparison.OrdinalIgnoreCase) || ext.Equals(".stp", StringComparison.OrdinalIgnoreCase);
    public static bool Is(string ext) => IsDxf(ext) || IsStep(ext);

    /// <summary>Size limit for a quick picture (lower on a network drive, where the file has to come over the network first).</summary>
    public static long Limit(bool network) => (network ? 15 : 60) * 1024L * 1024;

    public static CadDrawing? Load(string path, CancellationToken ct = default)
    {
        string ext = Path.GetExtension(path);
        try { return IsDxf(ext) ? DxfReader.Read(path, ct) : IsStep(ext) ? StepReader.Read(path, ct) : null; }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static T? OnSta<T>(Func<T?> work) where T : class
    {
        T? result = null;
        var t = new Thread(() => { try { result = work(); } catch { } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return t.Join(10000) ? result : null;
    }

    public static BitmapSource? Thumbnail(string path, int px) => OnSta<BitmapSource>(() =>
    {
        var d = Load(path);
        return d == null ? null : Draw(d, px, px, Math.Max(1.0, px / 110.0), px * 0.09);
    });

    public static Rendered? Preview(string path, int maxSide) => OnSta<Rendered>(() =>
    {
        var d = Load(path);
        if (d == null) return null;
        var (w, h) = Project(d, out _);
        double aspect = h > 0 ? w / h : 1;
        int pw = aspect >= 1 ? maxSide : Math.Max(64, (int)(maxSide * aspect));
        int ph = aspect >= 1 ? Math.Max(64, (int)(maxSide / aspect)) : maxSide;
        var img = Draw(d, pw, ph, 1.6, maxSide * 0.04);
        return img == null ? null : new Rendered(img, d);
    });

    // screen position of a point: straight from above for flat drawings, isometric (from front-right above, Z up) for 3D
    private const double Az = 35 * Math.PI / 180, Tilt = 30 * Math.PI / 180;
    private static (double X, double Y) Map(CadDrawing d, double x, double y, double z)
    {
        if (!d.Is3D) return (x, -y);
        double xr = x * Math.Cos(Az) - y * Math.Sin(Az), yr = x * Math.Sin(Az) + y * Math.Cos(Az);
        return (xr, -(z * Math.Cos(Tilt) + yr * Math.Sin(Tilt)));
    }

    private static (double W, double H) Project(CadDrawing d, out (double MinX, double MinY) min)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var l in d.Lines)
            for (int i = 0; i + 2 < l.Length; i += 3)
            {
                var (sx, sy) = Map(d, l[i], l[i + 1], l[i + 2]);
                if (sx < x0) x0 = sx; if (sx > x1) x1 = sx;
                if (sy < y0) y0 = sy; if (sy > y1) y1 = sy;
            }
        min = (x0, y0);
        return (Math.Max(x1 - x0, 1e-9), Math.Max(y1 - y0, 1e-9));
    }

    private static BitmapSource? Draw(CadDrawing d, int w, int h, double lineWidth, double pad)
    {
        var (bw, bh) = Project(d, out var min);
        double scale = Math.Min((w - 2 * pad) / bw, (h - 2 * pad) / bh);
        if (!(scale > 0) || double.IsInfinity(scale)) return null;
        double ox = (w - bw * scale) / 2 - min.MinX * scale, oy = (h - bh * scale) / 2 - min.MinY * scale;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            foreach (var l in d.Lines)
            {
                if (l.Length < 6) continue;
                var (sx, sy) = Map(d, l[0], l[1], l[2]);
                ctx.BeginFigure(new Point(sx * scale + ox, sy * scale + oy), false, false);
                var pts = new List<Point>(l.Length / 3);
                for (int i = 3; i + 2 < l.Length; i += 3)
                {
                    var (px, py) = Map(d, l[i], l[i + 1], l[i + 2]);
                    pts.Add(new Point(px * scale + ox, py * scale + oy));
                }
                ctx.PolyLineTo(pts, true, true);
            }
        }
        geo.Freeze();
        var pen = new Pen(new SolidColorBrush(LineColor), lineWidth) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRoundedRectangle(Tile, null, new Rect(0, 0, w, h), pad * 0.7, pad * 0.7);
            dc.DrawGeometry(null, pen, geo);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
