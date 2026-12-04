using System.Windows.Media.Media3D;

namespace Fonzieplorer;

/// <summary>
/// Checks a triangle mesh for printing problems (open edges, holes, flipped or inconsistent triangles, loose parts)
/// and repairs what can be repaired safely. Works on the welded mesh from <see cref="MeshReducer.Prepare"/>.
/// </summary>
internal static class MeshRepair
{
    private const int MaxHoleEdges = 2000;

    public sealed class Report
    {
        public int InputTriangles, Triangles, Vertices;
        public int RemovedBad;          // degenerate + duplicate triangles dropped while welding
        public int OpenEdges;           // edges used by one triangle only
        public int Holes;               // closed loops of open edges
        public int NonManifold;         // edges used by 3 or more triangles
        public int Inconsistent;        // edges whose two triangles disagree on direction
        public int Shells;              // separate pieces
        public double Volume;           // mm³ (absolute)
        public bool Inverted;           // normals point inward
        public bool Watertight => OpenEdges == 0 && NonManifold == 0 && Inconsistent == 0;
    }

    public sealed class Repaired
    {
        public MeshReducer.Result Mesh = new();
        public Report After = new();
        public int FlippedTriangles, FilledHoles, SkippedHoles, RemovedSpecks, SplitEdges;
        public bool Changed => FlippedTriangles + FilledHoles + RemovedSpecks + SplitEdges > 0;
    }

    private static long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    private static bool HasDir(int[] f, int t, int a, int b)
    {
        int i = t * 3;
        return (f[i] == a && f[i + 1] == b) || (f[i + 1] == a && f[i + 2] == b) || (f[i + 2] == a && f[i] == b);
    }

    private static Dictionary<long, (int n, int f0, int f1)> BuildEdges(int[] faces)
    {
        var map = new Dictionary<long, (int n, int f0, int f1)>(faces.Length);
        for (int t = 0; t < faces.Length / 3; t++)
            for (int k = 0; k < 3; k++)
            {
                long key = Key(faces[t * 3 + k], faces[t * 3 + (k + 1) % 3]);
                map.TryGetValue(key, out var e);
                map[key] = (e.n + 1, e.n == 0 ? t : e.f0, e.n == 1 ? t : e.f1);
            }
        return map;
    }

    private static int Find(int[] parent, int x)
    {
        while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
        return x;
    }

    private static int[] Components(int vertCount, int[] faces)
    {
        var parent = new int[vertCount];
        for (int i = 0; i < vertCount; i++) parent[i] = i;
        for (int t = 0; t < faces.Length / 3; t++)
        {
            int a = Find(parent, faces[t * 3]), b = Find(parent, faces[t * 3 + 1]), c = Find(parent, faces[t * 3 + 2]);
            parent[b] = a; parent[Find(parent, c)] = a;
        }
        var root = new int[vertCount];
        for (int i = 0; i < vertCount; i++) root[i] = Find(parent, i);
        return root;
    }

    private static double SignedVolume(MeshReducer.V3[] v, int[] f, int t) =>
        v[f[t * 3]].Dot(v[f[t * 3 + 1]].Cross(v[f[t * 3 + 2]])) / 6.0;

    /// <summary>Boundary loops (vertex ids in the direction of the triangles that own the open edges).</summary>
    private static List<int[]> FindLoops(int[] faces, Dictionary<long, (int n, int f0, int f1)> map, out int broken)
    {
        var next = new Dictionary<int, List<int>>();
        var used = new HashSet<long>();
        var starts = new List<(int a, int b)>();
        foreach (var (key, e) in map)
        {
            if (e.n != 1) continue;
            int a = (int)(key >> 32), b = (int)(key & 0xFFFFFFFF);
            if (!HasDir(faces, e.f0, a, b)) (a, b) = (b, a);
            if (!next.TryGetValue(a, out var l)) next[a] = l = new List<int>(1);
            l.Add(b);
            starts.Add((a, b));
        }
        var loops = new List<int[]>();
        broken = 0;
        foreach (var (a0, b0) in starts)
        {
            long dk = ((long)a0 << 32) | (uint)b0;
            if (!used.Add(dk)) continue;
            var loop = new List<int> { a0 };
            int cur = b0;
            bool ok = true;
            while (cur != a0)
            {
                loop.Add(cur);
                if (loop.Count > 200000) { ok = false; break; }
                int nxt = -1;
                if (next.TryGetValue(cur, out var cand))
                    foreach (int c in cand)
                        if (!used.Contains(((long)cur << 32) | (uint)c)) { nxt = c; break; }
                if (nxt < 0) { ok = false; break; }
                used.Add(((long)cur << 32) | (uint)nxt);
                cur = nxt;
            }
            if (ok) loops.Add(loop.ToArray()); else broken++;
        }
        return loops;
    }

    /// <summary>The open edges themselves (for drawing them in red), capped.</summary>
    /// <summary>Kind 0 = open edge, 1 = triangles facing different ways, 2 = shared by more than two triangles.</summary>
    public static List<(MeshReducer.V3 A, MeshReducer.V3 B, int Kind)> OpenEdgeList(MeshReducer.V3[] verts, int[] faces, int max = 4000)
    {
        var list = new List<(MeshReducer.V3, MeshReducer.V3, int)>();
        var counts = new int[3];
        foreach (var (key, e) in BuildEdges(faces))
        {
            int a = (int)(key >> 32), b = (int)(key & 0xFFFFFFFF);
            int kind = e.n == 1 ? 0 : e.n > 2 ? 2 : HasDir(faces, e.f0, a, b) == HasDir(faces, e.f1, a, b) ? 1 : -1;
            if (kind < 0 || counts[kind] >= max) continue;
            counts[kind]++;
            list.Add((verts[a], verts[b], kind));
        }
        return list;
    }

    public static Report Analyze(MeshReducer.Prepared p) => Analyze(p.Verts, p.Faces, p.InputTriangles);

    private static Report Analyze(MeshReducer.V3[] verts, int[] faces, int inputTris)
    {
        var r = new Report { InputTriangles = inputTris, Triangles = faces.Length / 3, Vertices = verts.Length };
        r.RemovedBad = Math.Max(0, inputTris - r.Triangles);
        var map = BuildEdges(faces);
        foreach (var (key, e) in map)
        {
            if (e.n == 1) r.OpenEdges++;
            else if (e.n > 2) r.NonManifold++;
            else
            {
                int a = (int)(key >> 32), b = (int)(key & 0xFFFFFFFF);
                if (HasDir(faces, e.f0, a, b) == HasDir(faces, e.f1, a, b)) r.Inconsistent++;
            }
        }
        r.Holes = r.OpenEdges == 0 ? 0 : FindLoops(faces, map, out int broken).Count + broken;

        var root = Components(verts.Length, faces);
        var shells = new HashSet<int>();
        double vol = 0;
        for (int t = 0; t < faces.Length / 3; t++) { shells.Add(root[faces[t * 3]]); vol += SignedVolume(verts, faces, t); }
        r.Shells = shells.Count;
        r.Inverted = vol < 0 && r.Inconsistent == 0 && r.OpenEdges == 0;
        r.Volume = Math.Abs(vol);
        return r;
    }

    public static Repaired Repair(MeshReducer.Prepared p, CancellationToken ct = default)
    {
        var verts = new List<MeshReducer.V3>(p.Verts);
        var faces = new List<int>(p.Faces);
        var res = new Repaired();

        // 1. loose specks: tiny separate pieces (smaller than 0.5 % of the model), only when other parts remain
        {
            var arr = faces.ToArray();
            var root = Components(verts.Count, arr);
            var min = new Dictionary<int, MeshReducer.V3>();
            var max = new Dictionary<int, MeshReducer.V3>();
            for (int t = 0; t < arr.Length / 3; t++)
                for (int k = 0; k < 3; k++)
                {
                    int v = arr[t * 3 + k], r = root[v];
                    var q = verts[v];
                    if (!min.TryGetValue(r, out var lo)) { min[r] = q; max[r] = q; continue; }
                    var hi = max[r];
                    min[r] = new(Math.Min(lo.X, q.X), Math.Min(lo.Y, q.Y), Math.Min(lo.Z, q.Z));
                    max[r] = new(Math.Max(hi.X, q.X), Math.Max(hi.Y, q.Y), Math.Max(hi.Z, q.Z));
                }
            if (min.Count > 1)
            {
                double diag = p.Diagonal;
                var tiny = min.Keys.Where(r => (max[r] - min[r]).Length < diag * 0.005).ToHashSet();
                if (tiny.Count > 0 && tiny.Count < min.Count)
                {
                    var keep = new List<int>(arr.Length);
                    for (int t = 0; t < arr.Length / 3; t++)
                        if (!tiny.Contains(root[arr[t * 3]])) { keep.Add(arr[t * 3]); keep.Add(arr[t * 3 + 1]); keep.Add(arr[t * 3 + 2]); }
                    faces = keep;
                    res.RemovedSpecks = tiny.Count;
                }
            }
        }
        ct.ThrowIfCancellationRequested();

        // 2. consistent orientation: every neighbour must walk the shared edge in the opposite direction
        var f = faces.ToArray();
        {
            var map = BuildEdges(f);
            int nt = f.Length / 3;
            var seen = new bool[nt];
            var comp = new int[nt];
            int cid = 0;
            var queue = new Queue<int>();
            for (int s = 0; s < nt; s++)
            {
                if (seen[s]) continue;
                seen[s] = true; comp[s] = cid; queue.Enqueue(s);
                while (queue.Count > 0)
                {
                    int t = queue.Dequeue();
                    for (int k = 0; k < 3; k++)
                    {
                        int a = f[t * 3 + k], b = f[t * 3 + (k + 1) % 3];
                        if (!map.TryGetValue(Key(a, b), out var e) || e.n != 2) continue;
                        int g = e.f0 == t ? e.f1 : e.f0;
                        if (seen[g]) continue;
                        if (HasDir(f, g, a, b)) { (f[g * 3 + 1], f[g * 3 + 2]) = (f[g * 3 + 2], f[g * 3 + 1]); res.FlippedTriangles++; }
                        seen[g] = true; comp[g] = cid; queue.Enqueue(g);
                    }
                }
                cid++;
            }

            // 2b. edges shared by 3+ triangles (touching parts): give every smooth surface patch its own copy of the shared vertices
            int nonManifold = map.Values.Count(e => e.n > 2);
            if (nonManifold > 0 && cid > 1)
            {
                var copy = new Dictionary<(int, int), int>();
                for (int i = 0; i < f.Length; i++)
                {
                    var key = (comp[i / 3], f[i]);
                    if (!copy.TryGetValue(key, out int dup))
                    {
                        dup = verts.Count;
                        verts.Add(verts[f[i]]);
                        copy[key] = dup;
                    }
                    f[i] = dup;
                }
                res.SplitEdges = nonManifold;
            }
        }
        ct.ThrowIfCancellationRequested();

        // 3. fill holes (fan from the centre of the loop; triangle for 3-edge holes)
        {
            var map = BuildEdges(f);
            var loops = FindLoops(f, map, out int broken);
            res.SkippedHoles += broken;
            var extra = new List<int>();
            foreach (var loop in loops)
            {
                int n = loop.Length;
                if (n < 3 || n > MaxHoleEdges) { res.SkippedHoles++; continue; }
                if (n == 3) { extra.Add(loop[0]); extra.Add(loop[2]); extra.Add(loop[1]); }
                else
                {
                    double x = 0, y = 0, z = 0;
                    foreach (int i in loop) { x += verts[i].X; y += verts[i].Y; z += verts[i].Z; }
                    int c = verts.Count;
                    verts.Add(new(x / n, y / n, z / n));
                    for (int i = 0; i < n; i++) { extra.Add(loop[(i + 1) % n]); extra.Add(loop[i]); extra.Add(c); }
                }
                res.FilledHoles++;
            }
            if (extra.Count > 0) f = f.Concat(extra).ToArray();
        }

        // 4. a piece whose normals point inward gets flipped as a whole
        {
            var va = verts.ToArray();
            var root = Components(va.Length, f);
            var vol = new Dictionary<int, double>();
            for (int t = 0; t < f.Length / 3; t++)
            {
                int r = root[f[t * 3]];
                vol[r] = vol.GetValueOrDefault(r) + SignedVolume(va, f, t);
            }
            var edges = BuildEdges(f);
            var open = new HashSet<int>();
            foreach (var (key, e) in edges) if (e.n != 2) open.Add(root[f[e.f0 * 3]]);
            for (int t = 0; t < f.Length / 3; t++)
            {
                int r = root[f[t * 3]];
                if (vol[r] < 0 && !open.Contains(r)) { (f[t * 3 + 1], f[t * 3 + 2]) = (f[t * 3 + 2], f[t * 3 + 1]); res.FlippedTriangles++; }
            }
        }

        // compact: drop unused vertices
        var map2 = new int[verts.Count];
        Array.Fill(map2, -1);
        var nv = new List<MeshReducer.V3>();
        for (int i = 0; i < f.Length; i++)
        {
            int v = f[i];
            if (map2[v] < 0) { map2[v] = nv.Count; nv.Add(verts[v]); }
            f[i] = map2[v];
        }
        res.Mesh = new MeshReducer.Result { Verts = nv.ToArray(), Faces = f };
        res.After = Analyze(res.Mesh.Verts, res.Mesh.Faces, p.InputTriangles);
        res.After.RemovedBad = Math.Max(0, p.InputTriangles - p.TriangleCount);
        return res;
    }
}
