using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    // Fit ruler for the followed clothes: how close the garments really sit to the body
    // that is on screen, in millimetres.
    //
    // Off unless the file softfleshfield.fit.on exists next to the settings (checked every
    // 10 s, same idea as softfleshfield.perf.on). The file may be empty or hold options as
    // key=value words: interval=5 (seconds between samples), mids=1 (use every n-th triangle
    // and edge for the midpoint tests), tight=10 (mm, only verts this near the skin at rest
    // count), reach=60 (mm, search range for the signed distance), restmids=1 (0 = skip the
    // rest-pose midpoints).
    //
    // One sample takes a single frame on the main thread: the garments' skinned verts are
    // copied when they are baked, the finished verts after the skin guard, and the body is
    // copied once at the end of the clothes pass. A background thread does the searching and
    // writes the log lines, which the main thread prints.
    //
    // Distances are signed along the body's smooth normal (plus = outside the skin). The "rest"
    // numbers use the same garment verts as they come off the skinning and the same body
    // without the wobble, jell-o and field offsets, so they show what the fit would be if
    // nothing moved.
    public sealed class FitProbe
    {
        // ---------------- switch and options ----------------
        static float flagT = -100f;
        static bool flagOn;
        static float optInterval = 5f, optTightMm = 10f, optReachMm = 60f;
        static int optMids = 1;
        static bool optRestMids = true;

        public static bool FlagOn()
        {
            float now = Time.realtimeSinceStartup;
            if (now - flagT < 10f) return flagOn;
            flagT = now;
            try
            {
                string p = System.IO.Path.Combine(Application.persistentDataPath, "softfleshfield.fit.on");
                flagOn = System.IO.File.Exists(p);
                if (flagOn) ParseOptions(System.IO.File.ReadAllText(p));
            }
            catch (Exception) { flagOn = false; }
            return flagOn;
        }

        static void ParseOptions(string text)
        {
            optInterval = 5f; optTightMm = 10f; optReachMm = 60f; optMids = 1; optRestMids = true;
            if (string.IsNullOrEmpty(text)) return;
            string[] words = text.Split(new char[] { ' ', '\t', '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++)
            {
                int eq = words[i].IndexOf('=');
                if (eq <= 0) continue;
                string k = words[i].Substring(0, eq).ToLowerInvariant();
                float v;
                if (!float.TryParse(words[i].Substring(eq + 1), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out v)) continue;
                if (k == "interval") optInterval = Mathf.Clamp(v, 1f, 120f);
                else if (k == "mids") optMids = Mathf.Clamp((int)v, 1, 64);
                else if (k == "tight") optTightMm = Mathf.Clamp(v, 1f, 50f);
                else if (k == "reach") optReachMm = Mathf.Clamp(v, 10f, 200f);
                else if (k == "restmids") optRestMids = v > 0.5f;
            }
        }

        // ---------------- main-thread side ----------------
        sealed class Garment
        {
            public object key;
            public string name;
            public int n;
            public Vector3[] skin, fin;       // garment frame: as skinned, and as finished (after the guard)
            public int skinFrame = -1, finFrame = -1;
            public int[] tris;
            public float[] mi = new float[12];   // garment frame -> body frame (3x4 of the inverse)
        }

        readonly Dictionary<object, Garment> garments = new Dictionary<object, Garment>();
        readonly List<Garment> job = new List<Garment>();   // the garments the worker is working on
        float nextT;
        bool armed;
        readonly System.Diagnostics.Stopwatch mainSw = new System.Diagnostics.Stopwatch();
        double mainMs;

        // the body, copied for the worker
        Vector3[] bodyFin, bodyClean;
        int[] bodyTris; Mesh bodyTrisFor; int bodyTrisVerts;

        // worker
        Thread thread;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool quit;
        int busy;                    // 1 while the worker holds the buffers
        string pending;              // text for the main thread to log (under pendLock)
        readonly object pendLock = new object();

        public FitProbe()
        {
            nextT = Time.realtimeSinceStartup + 2f;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "FitProbe";
            thread.Priority = System.Threading.ThreadPriority.BelowNormal;
            thread.Start();
            Debug.Log("[Jello] fit probe ON (softfleshfield.fit.on exists): sampling every "
                + optInterval.ToString("0.#") + " s");
        }

        public void Dispose()
        {
            quit = true;
            wake.Set();
            Debug.Log("[Jello] fit probe off");
        }

        // true on the frame the garments are copied
        public bool Armed { get { return armed; } }

        // when a garment is baked: its verts as skinned, before any follow
        public void CaptureSkin(object key, string name, Vector3[] verts)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Garment g;
            if (!garments.TryGetValue(key, out g)) { g = new Garment(); g.key = key; garments[key] = g; }
            g.name = name;
            if (g.skin == null || g.skin.Length != verts.Length)
            {
                g.skin = new Vector3[verts.Length]; g.fin = new Vector3[verts.Length]; g.tris = null;
            }
            g.n = verts.Length;
            Array.Copy(verts, g.skin, verts.Length);
            g.skinFrame = Time.frameCount;
            mainMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        // after the skin guard: the verts as finished, and the garment-to-body matrix of this frame
        public void CaptureFinal(object key, Vector3[] verts, Matrix4x4 garmentToBodyInv, Mesh display)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Garment g;
            if (!garments.TryGetValue(key, out g) || g.skin == null || g.skin.Length != verts.Length) return;
            if (g.tris == null && display != null)
            {
                int[] t = display.triangles;
                int bad = 0;
                for (int i = 0; i < t.Length; i++) if (t[i] < 0 || t[i] >= verts.Length) { bad++; break; }
                g.tris = bad == 0 ? t : new int[0];
            }
            Array.Copy(verts, g.fin, verts.Length);
            Matrix4x4 m = garmentToBodyInv;
            float[] f = g.mi;
            f[0] = m.m00; f[1] = m.m01; f[2] = m.m02; f[3] = m.m03;
            f[4] = m.m10; f[5] = m.m11; f[6] = m.m12; f[7] = m.m13;
            f[8] = m.m20; f[9] = m.m21; f[10] = m.m22; f[11] = m.m23;
            g.finFrame = Time.frameCount;
            mainMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        // end of the clothes pass, every frame. finalBody = the body as rendered (or this stage's
        // own output when nothing is chained after it), baked/disp/upDisp give the same body without
        // the soft-body offsets.
        public void FrameEnd(Vector3[] finalBody, Vector3[] baked, Vector3[] disp, Vector3[] upDisp, Mesh display)
        {
            string p;
            lock (pendLock) { p = pending; pending = null; }
            if (p != null) Debug.Log(p);
            if (Interlocked.CompareExchange(ref busy, 0, 0) != 0) { armed = false; return; }
            float now = Time.realtimeSinceStartup;
            if (!armed)
            {
                if (now >= nextT) { armed = true; mainMs = 0.0; }
                return;
            }
            armed = false;
            nextT = now + optInterval;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int frame = Time.frameCount;
            job.Clear();
            foreach (KeyValuePair<object, Garment> kv in garments)
            {
                Garment g = kv.Value;
                if (g.skinFrame == frame && g.finFrame == frame && g.tris != null && g.tris.Length >= 3) job.Add(g);
            }
            // forget garments that were not seen for a while (removed or rebound followers)
            if (garments.Count > 0 && (frame & 255) == 0)
            {
                List<object> dead = null;
                foreach (KeyValuePair<object, Garment> kv in garments)
                    if (frame - kv.Value.finFrame > 600) { if (dead == null) dead = new List<object>(); dead.Add(kv.Key); }
                if (dead != null) for (int i = 0; i < dead.Count; i++) garments.Remove(dead[i]);
            }
            if (job.Count == 0 || finalBody == null || baked == null || finalBody.Length != baked.Length || display == null) return;
            int n = finalBody.Length;
            if (bodyTris == null || bodyTrisFor != display || bodyTrisVerts != n)
            {
                int[] t = display.triangles;
                bodyTris = t; bodyTrisFor = display; bodyTrisVerts = n;
            }
            if (bodyFin == null || bodyFin.Length != n) { bodyFin = new Vector3[n]; bodyClean = new Vector3[n]; }
            Array.Copy(finalBody, bodyFin, n);
            bool hasD = disp != null && disp.Length >= n, hasU = upDisp != null && upDisp.Length >= n;
            for (int i = 0; i < n; i++)
            {
                Vector3 b = baked[i];
                float x = b.x, y = b.y, z = b.z;
                if (hasD) { Vector3 d = disp[i]; x -= d.x; y -= d.y; z -= d.z; }
                if (hasU) { Vector3 u = upDisp[i]; x -= u.x; y -= u.y; z -= u.z; }
                bodyClean[i] = new Vector3(x, y, z);
            }
            mainMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            cycleMainMs = mainMs;
            Interlocked.Exchange(ref busy, 1);
            wake.Set();
        }

        double cycleMainMs;

        // ---------------- worker ----------------
        void Loop()
        {
            while (true)
            {
                wake.WaitOne();
                if (quit) return;
                try { Run(); }
                catch (Exception e) { AppendPending("[Jello] fit probe failed: " + e.GetType().Name + ": " + e.Message); }
                Interlocked.Exchange(ref busy, 0);
            }
        }

        // buffers kept between samples
        Grid gridClean = new Grid(), gridFin = new Grid();
        Vector3[] nClean, nFin;
        float[] restGap; bool[] tight; float[] sortBuf;

        struct Stat
        {
            public int n, inside, lt05, lt1; public float min; public int worstId;
            public void Init() { n = 0; inside = 0; lt05 = 0; lt1 = 0; min = float.MaxValue; worstId = -1; }
            public void Add(float d, int id)
            {
                n++;
                if (d < 0f) inside++;
                if (d < 0.0005f) lt05++;
                if (d < 0.001f) lt1++;
                if (d < min) { min = d; worstId = id; }
            }
        }

        void Run()
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            float tightM = optTightMm * 0.001f, reachM = optReachMm * 0.001f;
            float midReach = Mathf.Max(tightM * 2f, 0.02f);
            int G = job.Count;
            int nb = bodyFin.Length;
            int[] bt = bodyTris;
            for (int i = 0; i < bt.Length; i++)
                if (bt[i] < 0 || bt[i] >= nb) { AppendPending("[Jello] fit probe: body triangles do not match the body verts, skipped"); return; }

            // everything in the body's frame
            float minx = float.MaxValue, miny = float.MaxValue, minz = float.MaxValue;
            float maxx = float.MinValue, maxy = float.MinValue, maxz = float.MinValue;
            Vector3[][] sk = new Vector3[G][], fn = new Vector3[G][];
            for (int gi = 0; gi < G; gi++)
            {
                Garment g = job[gi];
                sk[gi] = new Vector3[g.n]; fn[gi] = new Vector3[g.n];
                ToBody(g.skin, g.mi, sk[gi], g.n);
                ToBody(g.fin, g.mi, fn[gi], g.n);
                Extend(sk[gi], ref minx, ref miny, ref minz, ref maxx, ref maxy, ref maxz);
                Extend(fn[gi], ref minx, ref miny, ref minz, ref maxx, ref maxy, ref maxz);
            }
            float mg = reachM + 0.02f;
            minx -= mg; miny -= mg; minz -= mg; maxx += mg; maxy += mg; maxz += mg;

            long tg = System.Diagnostics.Stopwatch.GetTimestamp();
            if (nClean == null || nClean.Length != nb) { nClean = new Vector3[nb]; nFin = new Vector3[nb]; }
            SmoothNormals(bodyClean, bt, nClean);
            SmoothNormals(bodyFin, bt, nFin);
            gridClean.Build(bodyClean, bt, nClean, minx, miny, minz, maxx, maxy, maxz, 0.01f);
            gridFin.Build(bodyFin, bt, nFin, minx, miny, minz, maxx, maxy, maxz, 0.01f);
            double gridMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tg) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            StringBuilder sb = new StringBuilder(512);
            for (int gi = 0; gi < G; gi++)
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                Garment g = job[gi];
                Vector3[] P0 = sk[gi], P1 = fn[gi];
                int n = g.n;
                if (restGap == null || restGap.Length < n) { restGap = new float[n]; tight = new bool[n]; sortBuf = new float[n]; }

                // 1. which verts are near the skin at rest, and how near
                int nTight = 0, nSunkRest = 0;
                for (int i = 0; i < n; i++)
                {
                    tight[i] = false;
                    float d;
                    if (gridClean.Signed(P0[i], tightM, out d) && d >= -tightM && d <= tightM)
                    {
                        tight[i] = true; restGap[i] = d; sortBuf[nTight++] = d;
                        if (d < 0f) nSunkRest++;
                    }
                }
                float median = 0f;
                if (nTight > 0) { Array.Sort(sortBuf, 0, nTight); median = sortBuf[nTight / 2]; }

                // 2. the same verts now, against the body on screen
                Stat sv = new Stat(); sv.Init();
                int lost = 0;
                for (int i = 0; i < n; i++)
                {
                    if (!tight[i]) continue;
                    float d;
                    if (!gridFin.Signed(P1[i], reachM, out d)) { lost++; continue; }
                    sv.Add(d, i);
                }

                // 3. triangle and edge midpoints between tight verts
                Stat sm = new Stat(); sm.Init();
                int restInside = 0, restN = 0;
                int[] tr = g.tris;
                int cntT = 0, cntE = 0, step = optMids;
                for (int t = 0; t + 2 < tr.Length; t += 3)
                {
                    int a = tr[t], b = tr[t + 1], c = tr[t + 2];
                    bool ta = tight[a], tb = tight[b], tc = tight[c];
                    if (!(ta || tb || tc)) continue;
                    if (ta && tb && tc && (cntT++ % step) == 0)
                        MidTest(gridFin, gridClean, P1, P0, a, b, c, reachM, midReach, ref sm, ref restInside, ref restN);
                    for (int e = 0; e < 3; e++)
                    {
                        int va = tr[t + e], vb = tr[t + (e + 1) % 3];
                        if (va >= vb || !tight[va] || !tight[vb]) continue;
                        if ((cntE++ % step) != 0) continue;
                        MidTest(gridFin, gridClean, P1, P0, va, vb, -1, reachM, midReach, ref sm, ref restInside, ref restN);
                    }
                }
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

                sb.Length = 0;
                sb.Append("[Jello] fit '").Append(g.name).Append("': verts ").Append(sv.n)
                  .Append(" inside ").Append(sv.inside)
                  .Append(" <0.5mm ").Append(sv.lt05)
                  .Append(" <1mm ").Append(sv.lt1)
                  .Append(" min ").Append(Mm(sv.n > 0 ? sv.min : 0f))
                  .Append(" (inside at rest ").Append(nSunkRest);
                if (lost > 0) sb.Append(", out of reach ").Append(lost);
                sb.Append(") | mids ").Append(sm.n).Append(" inside ").Append(sm.inside)
                  .Append(" min ").Append(Mm(sm.n > 0 ? sm.min : 0f))
                  .Append(" (inside at rest ").Append(restInside).Append(" of ").Append(restN).Append(")")
                  .Append(" | rest-gap median ").Append(Mm(median))
                  .Append(" | probe ").Append(ms.ToString("0.0")).Append("ms");
                if (sv.inside > 0 && sv.worstId >= 0)
                    sb.Append("\n   worst vert ").Append(sv.worstId).Append(": rest ").Append(Mm(restGap[sv.worstId]))
                      .Append(" now ").Append(Mm(sv.min));
                if (sv.n == 0) sb.Append("\n   no verts within ").Append(optTightMm.ToString("0.#")).Append("mm of the skin at rest");
                AppendPending(sb.ToString());
            }
            AppendPending("[Jello] fit cycle: " + G + " garment(s), body grids " + gridMs.ToString("0.0") + "ms, worker total "
                + sw.Elapsed.TotalMilliseconds.ToString("0.0") + "ms (background thread), main thread "
                + cycleMainMs.ToString("0.00") + "ms");
        }

        // a pending text is one string the main thread logs; keep lines together
        void AppendPending(string s)
        {
            lock (pendLock) { pending = pending == null ? s : pending + "\n" + s; }
        }

        static string Mm(float m) { return (m * 1000f).ToString("+0.0;-0.0;0.0") + "mm"; }

        // midpoint of two (c < 0) or three verts, now (grid f on P1) and at rest (grid r on P0)
        void MidTest(Grid gf, Grid gr, Vector3[] P1, Vector3[] P0, int a, int b, int c,
                     float reach, float restReach, ref Stat s, ref int restInside, ref int restN)
        {
            Vector3 q;
            if (c >= 0) q = new Vector3((P1[a].x + P1[b].x + P1[c].x) / 3f, (P1[a].y + P1[b].y + P1[c].y) / 3f, (P1[a].z + P1[b].z + P1[c].z) / 3f);
            else q = new Vector3((P1[a].x + P1[b].x) * 0.5f, (P1[a].y + P1[b].y) * 0.5f, (P1[a].z + P1[b].z) * 0.5f);
            float d;
            if (gf.Signed(q, reach, out d)) s.Add(d, -1);
            if (!optRestMids) return;
            Vector3 q0;
            if (c >= 0) q0 = new Vector3((P0[a].x + P0[b].x + P0[c].x) / 3f, (P0[a].y + P0[b].y + P0[c].y) / 3f, (P0[a].z + P0[b].z + P0[c].z) / 3f);
            else q0 = new Vector3((P0[a].x + P0[b].x) * 0.5f, (P0[a].y + P0[b].y) * 0.5f, (P0[a].z + P0[b].z) * 0.5f);
            if (gr.Signed(q0, restReach, out d)) { restN++; if (d < 0f) restInside++; }
        }

        static void ToBody(Vector3[] v, float[] m, Vector3[] o, int n)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 p = v[i];
                o[i] = new Vector3(m[0] * p.x + m[1] * p.y + m[2] * p.z + m[3],
                                   m[4] * p.x + m[5] * p.y + m[6] * p.z + m[7],
                                   m[8] * p.x + m[9] * p.y + m[10] * p.z + m[11]);
            }
        }

        static void Extend(Vector3[] v, ref float minx, ref float miny, ref float minz, ref float maxx, ref float maxy, ref float maxz)
        {
            for (int i = 0; i < v.Length; i++)
            {
                Vector3 p = v[i];
                if (p.x < minx) minx = p.x; if (p.x > maxx) maxx = p.x;
                if (p.y < miny) miny = p.y; if (p.y > maxy) maxy = p.y;
                if (p.z < minz) minz = p.z; if (p.z > maxz) maxz = p.z;
            }
        }

        // area-weighted vertex normals (the cross product's length is the weight)
        static void SmoothNormals(Vector3[] p, int[] t, Vector3[] n)
        {
            for (int i = 0; i < n.Length; i++) n[i] = Vector3.zero;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                int a = t[i], b = t[i + 1], c = t[i + 2];
                float e1x = p[b].x - p[a].x, e1y = p[b].y - p[a].y, e1z = p[b].z - p[a].z;
                float e2x = p[c].x - p[a].x, e2y = p[c].y - p[a].y, e2z = p[c].z - p[a].z;
                float nx = e1y * e2z - e1z * e2y, ny = e1z * e2x - e1x * e2z, nz = e1x * e2y - e1y * e2x;
                Vector3 v;
                v = n[a]; n[a] = new Vector3(v.x + nx, v.y + ny, v.z + nz);
                v = n[b]; n[b] = new Vector3(v.x + nx, v.y + ny, v.z + nz);
                v = n[c]; n[c] = new Vector3(v.x + nx, v.y + ny, v.z + nz);
            }
            for (int i = 0; i < n.Length; i++)
            {
                Vector3 v = n[i];
                float m = (float)Math.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
                n[i] = m > 1e-20f ? new Vector3(v.x / m, v.y / m, v.z / m) : Vector3.zero;
            }
        }

        // ---------------- uniform grid over the body's triangles ----------------
        // Counting sort into flat arrays (no per-cell lists), kept between samples so a sample
        // allocates nothing once the sizes have settled. Plain floats throughout: this runs on a
        // worker, where Mono's Vector3 operators would cost the most.
        sealed class Grid
        {
            const int MaxCells = 1 << 20;
            float ox, oy, oz, cell, inv;
            int nx, ny, nz;
            int[] start = new int[0], fill = new int[0], items = new int[0];
            Vector3[] P; int[] T; Vector3[] N;

            public void Build(Vector3[] p, int[] t, Vector3[] n, float minx, float miny, float minz,
                              float maxx, float maxy, float maxz, float cellSize)
            {
                P = p; T = t; N = n;
                cell = cellSize;
                while (true)
                {
                    nx = (int)Math.Ceiling((maxx - minx) / cell) + 1;
                    ny = (int)Math.Ceiling((maxy - miny) / cell) + 1;
                    nz = (int)Math.Ceiling((maxz - minz) / cell) + 1;
                    if ((long)nx * ny * nz <= MaxCells) break;
                    cell *= 1.4f;
                }
                inv = 1f / cell; ox = minx; oy = miny; oz = minz;
                int cells = nx * ny * nz;
                if (start.Length < cells + 1) { start = new int[cells + 1]; fill = new int[cells + 1]; }
                else Array.Clear(start, 0, cells + 1);
                // pass 1: count
                for (int i = 0; i + 2 < T.Length; i += 3)
                {
                    int x0, x1, y0, y1, z0, z1;
                    if (!Range(i, out x0, out x1, out y0, out y1, out z0, out z1)) continue;
                    for (int x = x0; x <= x1; x++)
                        for (int y = y0; y <= y1; y++)
                        {
                            int row = (x * ny + y) * nz;
                            for (int z = z0; z <= z1; z++) start[row + z + 1]++;
                        }
                }
                for (int c = 0; c < cells; c++) start[c + 1] += start[c];
                int total = start[cells];
                if (items.Length < total) items = new int[total + total / 4];
                Array.Copy(start, fill, cells + 1);
                // pass 2: fill
                for (int i = 0; i + 2 < T.Length; i += 3)
                {
                    int x0, x1, y0, y1, z0, z1;
                    if (!Range(i, out x0, out x1, out y0, out y1, out z0, out z1)) continue;
                    for (int x = x0; x <= x1; x++)
                        for (int y = y0; y <= y1; y++)
                        {
                            int row = (x * ny + y) * nz;
                            for (int z = z0; z <= z1; z++) items[fill[row + z]++] = i;
                        }
                }
            }

            // the cells a triangle's box covers, clipped to the grid; false = none
            bool Range(int i, out int x0, out int x1, out int y0, out int y1, out int z0, out int z1)
            {
                Vector3 a = P[T[i]], b = P[T[i + 1]], c = P[T[i + 2]];
                float mnx = Math.Min(a.x, Math.Min(b.x, c.x)), mxx = Math.Max(a.x, Math.Max(b.x, c.x));
                float mny = Math.Min(a.y, Math.Min(b.y, c.y)), mxy = Math.Max(a.y, Math.Max(b.y, c.y));
                float mnz = Math.Min(a.z, Math.Min(b.z, c.z)), mxz = Math.Max(a.z, Math.Max(b.z, c.z));
                x0 = (int)Math.Floor((mnx - ox) * inv); x1 = (int)Math.Floor((mxx - ox) * inv);
                y0 = (int)Math.Floor((mny - oy) * inv); y1 = (int)Math.Floor((mxy - oy) * inv);
                z0 = (int)Math.Floor((mnz - oz) * inv); z1 = (int)Math.Floor((mxz - oz) * inv);
                if (x1 < 0 || y1 < 0 || z1 < 0 || x0 >= nx || y0 >= ny || z0 >= nz) return false;
                if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0; if (z0 < 0) z0 = 0;
                if (x1 >= nx) x1 = nx - 1; if (y1 >= ny) y1 = ny - 1; if (z1 >= nz) z1 = nz - 1;
                return true;
            }

            // Signed distance from q to the nearest body triangle within maxD (metres), plus when q is
            // on the outer side of the smooth normal at the nearest point. False = nothing in range.
            public bool Signed(Vector3 q, float maxD, out float signed)
            {
                signed = 0f;
                int cx = (int)Math.Floor((q.x - ox) * inv), cy = (int)Math.Floor((q.y - oy) * inv), cz = (int)Math.Floor((q.z - oz) * inv);
                int maxRing = (int)Math.Ceiling(maxD * inv) + 1;
                if (maxRing > 12) maxRing = 12;
                float best = float.MaxValue; int bestTri = -1; float bv = 0f, bw = 0f;
                float maxD2 = maxD * maxD;
                for (int ring = 0; ring <= maxRing; ring++)
                {
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        int x = cx + dx; if (x < 0 || x >= nx) continue;
                        for (int dy = -ring; dy <= ring; dy++)
                        {
                            int y = cy + dy; if (y < 0 || y >= ny) continue;
                            bool edgeXY = dx == -ring || dx == ring || dy == -ring || dy == ring;
                            int zStep = edgeXY || ring == 0 ? 1 : 2 * ring;
                            for (int dz = -ring; dz <= ring; dz += zStep)
                            {
                                int z = cz + dz; if (z < 0 || z >= nz) continue;
                                int c = (x * ny + y) * nz + z;
                                int s = start[c], e = start[c + 1];
                                for (int k = s; k < e; k++)
                                {
                                    int tri = items[k];
                                    float v, w;
                                    float d2 = Closest(q, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]], out v, out w);
                                    if (d2 < best) { best = d2; bestTri = tri; bv = v; bw = w; }
                                }
                            }
                        }
                    }
                    // anything not scanned yet is outside the block of cells just done, so at least
                    // as far as the nearest face of that block
                    float fx0 = q.x - (ox + (cx - ring) * cell), fx1 = ox + (cx + ring + 1) * cell - q.x;
                    float fy0 = q.y - (oy + (cy - ring) * cell), fy1 = oy + (cy + ring + 1) * cell - q.y;
                    float fz0 = q.z - (oz + (cz - ring) * cell), fz1 = oz + (cz + ring + 1) * cell - q.z;
                    float clear = Math.Min(Math.Min(Math.Min(fx0, fx1), Math.Min(fy0, fy1)), Math.Min(fz0, fz1));
                    if (clear < 0f) clear = 0f;
                    if (bestTri >= 0 && best <= clear * clear) break;
                    if (clear >= maxD) break;
                }
                if (bestTri < 0 || best > maxD2) return false;
                int ia = T[bestTri], ib = T[bestTri + 1], ic = T[bestTri + 2];
                float u = 1f - bv - bw;
                Vector3 na = N[ia], nb = N[ib], nc = N[ic];
                float nx2 = na.x * u + nb.x * bv + nc.x * bw;
                float ny2 = na.y * u + nb.y * bv + nc.y * bw;
                float nz2 = na.z * u + nb.z * bv + nc.z * bw;
                Vector3 pa = P[ia], pb = P[ib], pc = P[ic];
                float cpx = pa.x * u + pb.x * bv + pc.x * bw;
                float cpy = pa.y * u + pb.y * bv + pc.y * bw;
                float cpz = pa.z * u + pb.z * bv + pc.z * bw;
                float side = (q.x - cpx) * nx2 + (q.y - cpy) * ny2 + (q.z - cpz) * nz2;
                float dist = (float)Math.Sqrt(best);
                signed = side < 0f ? -dist : dist;
                return true;
            }

            // Closest point on triangle abc to p (Ericson, Real-Time Collision Detection 5.1.5), as the
            // barycentric weights (v on b, w on c) of that point. Returns the squared distance.
            static float Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out float v, out float w)
            {
                float abx = b.x - a.x, aby = b.y - a.y, abz = b.z - a.z;
                float acx = c.x - a.x, acy = c.y - a.y, acz = c.z - a.z;
                float apx = p.x - a.x, apy = p.y - a.y, apz = p.z - a.z;
                float d1 = abx * apx + aby * apy + abz * apz, d2 = acx * apx + acy * apy + acz * apz;
                if (d1 <= 0f && d2 <= 0f) { v = 0f; w = 0f; return Sq(apx, apy, apz); }
                float bpx = p.x - b.x, bpy = p.y - b.y, bpz = p.z - b.z;
                float d3 = abx * bpx + aby * bpy + abz * bpz, d4 = acx * bpx + acy * bpy + acz * bpz;
                if (d3 >= 0f && d4 <= d3) { v = 1f; w = 0f; return Sq(bpx, bpy, bpz); }
                float vc = d1 * d4 - d3 * d2;
                if (vc <= 0f && d1 >= 0f && d3 <= 0f)
                {
                    v = d1 / (d1 - d3); w = 0f;
                    return Sq(apx - abx * v, apy - aby * v, apz - abz * v);
                }
                float cpx = p.x - c.x, cpy = p.y - c.y, cpz = p.z - c.z;
                float d5 = abx * cpx + aby * cpy + abz * cpz, d6 = acx * cpx + acy * cpy + acz * cpz;
                if (d6 >= 0f && d5 <= d6) { v = 0f; w = 1f; return Sq(cpx, cpy, cpz); }
                float vb = d5 * d2 - d1 * d6;
                if (vb <= 0f && d2 >= 0f && d6 <= 0f)
                {
                    w = d2 / (d2 - d6); v = 0f;
                    return Sq(apx - acx * w, apy - acy * w, apz - acz * w);
                }
                float va = d3 * d6 - d5 * d4;
                if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
                {
                    float t = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                    w = t; v = 1f - t;
                    // b + (c - b) * t
                    return Sq(p.x - (b.x + (c.x - b.x) * t), p.y - (b.y + (c.y - b.y) * t), p.z - (b.z + (c.z - b.z) * t));
                }
                float den = va + vb + vc;
                if (den == 0f) { v = 0f; w = 0f; return Sq(apx, apy, apz); }   // sliver
                den = 1f / den;
                v = vb * den; w = vc * den;
                return Sq(apx - abx * v - acx * w, apy - aby * v - acy * w, apz - abz * v - acz * w);
            }

            static float Sq(float x, float y, float z) { return x * x + y * y + z * z; }
        }
    }
}
