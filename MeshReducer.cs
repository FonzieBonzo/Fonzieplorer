using System.Globalization;
using System.Text;
using System.Windows.Media.Media3D;

namespace Fonzieplorer;

/// <summary>
/// Reduces the number of triangles of a mesh with quadric edge collapse (Garland-Heckbert).
/// The cheapest collapses (flat areas, collinear points) are done first, so sharp edges and details stay.
/// The reduction stops at the target triangle count or when the next collapse would move the surface further than the tolerance.
/// </summary>
internal static class MeshReducer
{
    public readonly record struct V3(double X, double Y, double Z)
    {
        public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static V3 operator *(V3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public double Dot(V3 o) => X * o.X + Y * o.Y + Z * o.Z;
        public V3 Cross(V3 o) => new(Y * o.Z - Z * o.Y, Z * o.X - X * o.Z, X * o.Y - Y * o.X);
        public double Length => Math.Sqrt(Dot(this));
    }

    /// <summary>A welded mesh: shared vertices, no degenerate or duplicate triangles. Reusable for several reductions.</summary>
    public sealed class Prepared
    {
        public V3[] Verts = Array.Empty<V3>();
        public int[] Faces = Array.Empty<int>(); // 3 indices per triangle
        public int TriangleCount => Faces.Length / 3;
        public double Diagonal;
        public int InputTriangles;
    }

    public sealed class Result
    {
        public V3[] Verts = Array.Empty<V3>();
        public int[] Faces = Array.Empty<int>();
        public int TriangleCount => Faces.Length / 3;
        /// <summary>Largest deviation (same units as the model) that a collapse introduced, estimated from the quadric error.</summary>
        public double MaxDeviation;
    }

    // ───────────────────────── Prepare (lossless clean-up) ─────────────────────────

    public static Prepared Prepare(List<Point3D> soup, CancellationToken ct = default)
    {
        var index = new Dictionary<(double, double, double), int>(soup.Count / 3 + 16);
        var verts = new List<V3>(soup.Count / 3 + 16);
        var faces = new List<int>(soup.Count);
        var seen = new HashSet<(int, int, int)>();
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

        int Id(Point3D p)
        {
            var key = (p.X, p.Y, p.Z);
            if (!index.TryGetValue(key, out int i))
            {
                i = verts.Count;
                index[key] = i;
                verts.Add(new V3(p.X, p.Y, p.Z));
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }
            return i;
        }

        for (int t = 0; t + 2 < soup.Count; t += 3)
        {
            if ((t & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int a = Id(soup[t]), b = Id(soup[t + 1]), c = Id(soup[t + 2]);
            if (a == b || b == c || a == c) continue; // degenerate
            var area = (verts[b] - verts[a]).Cross(verts[c] - verts[a]).Length;
            if (area <= 0) continue;
            // duplicate triangle (same three vertices in any order)
            int lo = Math.Min(a, Math.Min(b, c)), hi = Math.Max(a, Math.Max(b, c)), mid = a + b + c - lo - hi;
            if (!seen.Add((lo, mid, hi))) continue;
            faces.Add(a); faces.Add(b); faces.Add(c);
        }

        double dx = maxX - minX, dy = maxY - minY, dz = maxZ - minZ;
        return new Prepared
        {
            Verts = verts.ToArray(),
            Faces = faces.ToArray(),
            Diagonal = Math.Sqrt(dx * dx + dy * dy + dz * dz),
            InputTriangles = soup.Count / 3
        };
    }

    // ───────────────────────── Reduction ─────────────────────────

    private readonly record struct Cand(int A, int B, int VerA, int VerB, V3 P);

    public static Result Reduce(Prepared m, int targetTriangles, double tolerance, CancellationToken ct = default)
    {
        int nv = m.Verts.Length, nf = m.Faces.Length / 3;
        var pos = (V3[])m.Verts.Clone();
        var faces = (int[])m.Faces.Clone();
        var fAlive = new bool[nf];
        Array.Fill(fAlive, true);
        var vAlive = new bool[nv];
        Array.Fill(vAlive, true);
        var version = new int[nv];
        var boundary = new bool[nv];
        var q = new double[nv * 10];
        var vf = new List<int>[nv];
        for (int i = 0; i < nv; i++) vf[i] = new List<int>(6);
        var mark = new int[nv];
        int stamp = 0;
        var nbuf = new List<int>(16);

        for (int f = 0; f < nf; f++)
            for (int k = 0; k < 3; k++) vf[faces[f * 3 + k]].Add(f);

        // quadrics from the planes of the triangles
        for (int f = 0; f < nf; f++)
        {
            V3 a = pos[faces[f * 3]], b = pos[faces[f * 3 + 1]], c = pos[faces[f * 3 + 2]];
            var n = (b - a).Cross(c - a);
            double len = n.Length;
            if (len <= 0) continue;
            n = n * (1.0 / len);
            double d = -n.Dot(a);
            for (int k = 0; k < 3; k++) AddPlane(q, faces[f * 3 + k], n.X, n.Y, n.Z, d, 1.0);
        }

        // edges used by only one triangle are open borders: keep them in place with a strong plane
        var edgeCount = new Dictionary<long, int>(nf * 2, EdgeComparer.Instance);
        for (int f = 0; f < nf; f++)
            for (int k = 0; k < 3; k++)
            {
                int a = faces[f * 3 + k], b = faces[f * 3 + (k + 1) % 3];
                long key = EdgeKey(a, b);
                edgeCount[key] = edgeCount.TryGetValue(key, out int c) ? c + 1 : 1;
            }
        for (int f = 0; f < nf; f++)
        {
            V3 p0 = pos[faces[f * 3]], p1 = pos[faces[f * 3 + 1]], p2 = pos[faces[f * 3 + 2]];
            var fn = (p1 - p0).Cross(p2 - p0);
            double fl = fn.Length;
            if (fl <= 0) continue;
            fn = fn * (1.0 / fl);
            for (int k = 0; k < 3; k++)
            {
                int a = faces[f * 3 + k], b = faces[f * 3 + (k + 1) % 3];
                if (edgeCount[EdgeKey(a, b)] != 1) continue;
                boundary[a] = boundary[b] = true;
                var e = pos[b] - pos[a];
                var pn = e.Cross(fn);
                double pl = pn.Length;
                if (pl <= 0) continue;
                pn = pn * (1.0 / pl);
                double d = -pn.Dot(pos[a]);
                AddPlane(q, a, pn.X, pn.Y, pn.Z, d, 100.0);
                AddPlane(q, b, pn.X, pn.Y, pn.Z, d, 100.0);
            }
        }

        var heap = new PriorityQueue<Cand, double>(edgeCount.Count);
        void Push(int a, int b)
        {
            var (p, cost) = BestPosition(q, pos, a, b);
            heap.Enqueue(new Cand(a, b, version[a], version[b], p), cost);
        }
        foreach (long key in edgeCount.Keys) Push((int)(key >> 32), (int)(key & 0xFFFFFFFF));

        double tolSq = tolerance * tolerance;
        int alive = nf;
        double maxCost = 0;
        int iter = 0;
        var moved = new List<int>(16);

        while (alive > targetTriangles && heap.TryDequeue(out var cand, out double cost))
        {
            if ((++iter & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            int a = cand.A, b = cand.B;
            if (!vAlive[a] || !vAlive[b] || version[a] != cand.VerA || version[b] != cand.VerB) continue; // outdated entry
            if (cost > tolSq) break; // the cheapest valid collapse is already too destructive

            if (!CanCollapse(a, b, cand.P)) continue;

            // collapse b into a
            pos[a] = cand.P;
            for (int k = 0; k < 10; k++) q[a * 10 + k] += q[b * 10 + k];
            boundary[a] |= boundary[b];
            moved.Clear();
            moved.AddRange(vf[b]);
            foreach (int f in moved)
            {
                if (!fAlive[f]) continue;
                bool hasA = faces[f * 3] == a || faces[f * 3 + 1] == a || faces[f * 3 + 2] == a;
                if (hasA)
                {
                    fAlive[f] = false; alive--;
                    for (int k = 0; k < 3; k++) { int v = faces[f * 3 + k]; if (v != b) vf[v].Remove(f); }
                }
                else
                {
                    for (int k = 0; k < 3; k++) if (faces[f * 3 + k] == b) faces[f * 3 + k] = a;
                    vf[a].Add(f);
                }
            }
            vf[b].Clear();
            vAlive[b] = false;
            version[a]++;
            if (cost > maxCost) maxCost = cost;

            Neighbours(a);
            for (int i = 0; i < nbuf.Count; i++) Push(a, nbuf[i]);
        }

        // compact
        var map = new int[nv];
        Array.Fill(map, -1);
        var outVerts = new List<V3>();
        var outFaces = new List<int>(alive * 3);
        for (int f = 0; f < nf; f++)
        {
            if (!fAlive[f]) continue;
            for (int k = 0; k < 3; k++)
            {
                int v = faces[f * 3 + k];
                if (map[v] < 0) { map[v] = outVerts.Count; outVerts.Add(pos[v]); }
                outFaces.Add(map[v]);
            }
        }
        return new Result { Verts = outVerts.ToArray(), Faces = outFaces.ToArray(), MaxDeviation = Math.Sqrt(maxCost) };

        // ───── local helpers (no allocations in the hot path) ─────

        /// <summary>Fills nbuf with the distinct neighbour vertices of v.</summary>
        void Neighbours(int v)
        {
            stamp++;
            nbuf.Clear();
            var list = vf[v];
            for (int i = 0; i < list.Count; i++)
            {
                int f = list[i];
                for (int k = 0; k < 3; k++)
                {
                    int o = faces[f * 3 + k];
                    if (o != v && mark[o] != stamp) { mark[o] = stamp; nbuf.Add(o); }
                }
            }
        }

        bool CanCollapse(int a, int b, V3 p)
        {
            int sh0 = -1, sh1 = -1, shared = 0;
            var la = vf[a];
            for (int i = 0; i < la.Count; i++)
            {
                int f = la[i];
                if (faces[f * 3] == b || faces[f * 3 + 1] == b || faces[f * 3 + 2] == b)
                {
                    if (shared == 0) sh0 = f; else if (shared == 1) sh1 = f;
                    shared++;
                }
            }
            if (shared == 0 || shared > 2) return false;

            // an interior edge between two border vertices would pinch the surface
            if (boundary[a] && boundary[b] && shared == 2) return false;

            // link condition: the neighbours both vertices have in common must be exactly the opposite corners of the shared triangles
            int opp0 = -1, opp1 = -1;
            for (int k = 0; k < 3; k++) { int o = faces[sh0 * 3 + k]; if (o != a && o != b) opp0 = o; }
            if (shared == 2) for (int k = 0; k < 3; k++) { int o = faces[sh1 * 3 + k]; if (o != a && o != b) opp1 = o; }

            Neighbours(a);                       // marks the neighbours of a with the current stamp
            int markA = stamp;
            int common = 0;
            var lb = vf[b];
            for (int i = 0; i < lb.Count; i++)
            {
                int f = lb[i];
                for (int k = 0; k < 3; k++)
                {
                    int o = faces[f * 3 + k];
                    if (o == a || o == b || mark[o] != markA) continue;
                    // count each common neighbour once
                    mark[o] = -markA;
                    common++;
                    if (o != opp0 && o != opp1) return false;
                }
            }
            if (common != (shared == 2 ? 2 : 1)) return false;

            // no triangle may flip over or collapse to a sliver
            for (int pass = 0; pass < 2; pass++)
            {
                var list = pass == 0 ? la : lb;
                int endpoint = pass == 0 ? a : b;
                for (int i = 0; i < list.Count; i++)
                {
                    int f = list[i];
                    if (f == sh0 || f == sh1) continue;
                    V3 v0 = pos[faces[f * 3]], v1 = pos[faces[f * 3 + 1]], v2 = pos[faces[f * 3 + 2]];
                    V3 n0 = v0, n1 = v1, n2 = v2;
                    if (faces[f * 3] == endpoint) n0 = p; else if (faces[f * 3 + 1] == endpoint) n1 = p; else n2 = p;
                    var oldN = (v1 - v0).Cross(v2 - v0);
                    var newN = (n1 - n0).Cross(n2 - n0);
                    double ol = oldN.Length, nl = newN.Length;
                    if (nl <= 1e-18 || ol <= 0) return false;
                    if (oldN.Dot(newN) / (ol * nl) < 0.2) return false;
                }
            }
            return true;
        }
    }

    /// <summary>The default hash of a long (low XOR high half) collides heavily for neighbouring vertex numbers, so mix the bits properly.</summary>
    private sealed class EdgeComparer : IEqualityComparer<long>
    {
        public static readonly EdgeComparer Instance = new();
        public bool Equals(long x, long y) => x == y;
        public int GetHashCode(long k)
        {
            ulong h = (ulong)k * 0x9E3779B97F4A7C15UL;
            return (int)(h >> 32);
        }
    }

    private static long EdgeKey(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    private static void AddPlane(double[] q, int v, double a, double b, double c, double d, double w)
    {
        int o = v * 10;
        q[o] += w * a * a; q[o + 1] += w * a * b; q[o + 2] += w * a * c; q[o + 3] += w * a * d;
        q[o + 4] += w * b * b; q[o + 5] += w * b * c; q[o + 6] += w * b * d;
        q[o + 7] += w * c * c; q[o + 8] += w * c * d; q[o + 9] += w * d * d;
    }

    private static double Error(ReadOnlySpan<double> s, V3 p)
    {
        double x = p.X, y = p.Y, z = p.Z;
        return s[0] * x * x + 2 * s[1] * x * y + 2 * s[2] * x * z + 2 * s[3] * x
             + s[4] * y * y + 2 * s[5] * y * z + 2 * s[6] * y
             + s[7] * z * z + 2 * s[8] * z + s[9];
    }

    /// <summary>Best place for the merged vertex: one of the two ends, the middle, or the optimum of the quadric (only if clearly better).</summary>
    private static (V3 P, double Cost) BestPosition(double[] q, V3[] pos, int a, int b)
    {
        Span<double> s = stackalloc double[10];
        for (int k = 0; k < 10; k++) s[k] = q[a * 10 + k] + q[b * 10 + k];

        V3 best = pos[a];
        double bestCost = Math.Max(0, Error(s, best));
        double cb = Math.Max(0, Error(s, pos[b]));
        if (cb < bestCost) { bestCost = cb; best = pos[b]; }
        V3 mid = (pos[a] + pos[b]) * 0.5;
        double cm = Math.Max(0, Error(s, mid));
        if (cm < bestCost) { bestCost = cm; best = mid; }

        // optimum: solve the 3x3 system of the quadric
        double a11 = s[0], a12 = s[1], a13 = s[2], a22 = s[4], a23 = s[5], a33 = s[7];
        double det = a11 * (a22 * a33 - a23 * a23) - a12 * (a12 * a33 - a23 * a13) + a13 * (a12 * a23 - a22 * a13);
        double scale = Math.Abs(a11) + Math.Abs(a22) + Math.Abs(a33);
        if (scale > 0 && Math.Abs(det) > 1e-9 * scale * scale * scale)
        {
            double bx = -s[3], by = -s[6], bz = -s[8];
            double x = (bx * (a22 * a33 - a23 * a23) - a12 * (by * a33 - a23 * bz) + a13 * (by * a23 - a22 * bz)) / det;
            double y = (a11 * (by * a33 - bz * a23) - bx * (a12 * a33 - a23 * a13) + a13 * (a12 * bz - by * a13)) / det;
            double z = (a11 * (a22 * bz - by * a23) - a12 * (a12 * bz - by * a13) + bx * (a12 * a23 - a22 * a13)) / det;
            var opt = new V3(x, y, z);
            double c = Math.Max(0, Error(s, opt));
            // stay near the original surface: the optimum must not be far away from the edge
            double edge = (pos[a] - pos[b]).Length;
            if (c < bestCost * 0.5 - 1e-18 && (opt - pos[a]).Length < 2 * edge + 1e-12) { bestCost = c; best = opt; }
        }
        return (best, bestCost);
    }

    // ───────────────────────── Output ─────────────────────────

    public static List<Point3D> ToSoup(Result r)
    {
        var list = new List<Point3D>(r.Faces.Length);
        foreach (int i in r.Faces) list.Add(new Point3D(r.Verts[i].X, r.Verts[i].Y, r.Verts[i].Z));
        return list;
    }

    public static void WriteStl(string path, Result r)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        using var bw = new BinaryWriter(fs);
        var header = new byte[80];
        Encoding.ASCII.GetBytes("Created by Fonzieplorer").CopyTo(header, 0);
        bw.Write(header);
        bw.Write((uint)r.TriangleCount);
        for (int t = 0; t < r.TriangleCount; t++)
        {
            V3 a = r.Verts[r.Faces[t * 3]], b = r.Verts[r.Faces[t * 3 + 1]], c = r.Verts[r.Faces[t * 3 + 2]];
            var n = (b - a).Cross(c - a);
            double l = n.Length;
            if (l > 0) n = n * (1.0 / l);
            bw.Write((float)n.X); bw.Write((float)n.Y); bw.Write((float)n.Z);
            foreach (var v in new[] { a, b, c }) { bw.Write((float)v.X); bw.Write((float)v.Y); bw.Write((float)v.Z); }
            bw.Write((ushort)0);
        }
    }

    public static void WriteObj(string path, Result r)
    {
        var inv = CultureInfo.InvariantCulture;
        using var w = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 16);
        w.WriteLine("# Created by Fonzieplorer");
        foreach (var v in r.Verts) w.WriteLine(string.Create(inv, $"v {v.X:R} {v.Y:R} {v.Z:R}"));
        for (int t = 0; t < r.TriangleCount; t++)
            w.WriteLine($"f {r.Faces[t * 3] + 1} {r.Faces[t * 3 + 1] + 1} {r.Faces[t * 3 + 2] + 1}");
    }
}
