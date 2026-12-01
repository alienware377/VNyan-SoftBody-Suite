using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace SoftBodySuite.Field
{
    // The display meshes rewritten every frame (the field body and the cage-driven
    // garments) with positions and normals moved into vertex streams of their own, so a
    // frame's upload is two plain copies (SetVertexBufferData) instead of the legacy
    // setters writing into an interleaved stream. The attribute bytes stay the same and
    // are only split across streams differently; shaders bind inputs by semantic.
    //
    // Decided once per mesh at bind. The layout must need it (positions or normals share
    // a stream), both must be Float32x3, no blend shapes and no skin weights, and a short
    // bench on two throwaway copies must show the stream writes at least 1.3x faster with
    // bounds left alone by both ways. The real display is then re-laid and compared with what
    // it held before, bit for bit; anything unexpected keeps the legacy path on a fresh
    // copy. Bounds are never touched per frame, as with the legacy setters: the field
    // still recalculates them when it contributed, the garments keep their one-time
    // expansion.
    public sealed class VertexStreams
    {
        public const int FieldKind = 0, GarmentKind = 1;
        const int BenchRuns = 20;
        const float MinGain = 1.3f;

        Mesh mesh;
        int kind, n;
        bool split;         // false after a write of another length: legacy from then on
        int tick;
        Vector3[] ckV;      // a check is open: the positions as written
        Bounds ckB;

        // ------------------------------------------------------------------
        // per frame
        // ------------------------------------------------------------------

        // the field: both channels, arrays of the mesh's own length
        public void Upload(Mesh m, Vector3[] v, Vector3[] nrm)
        {
            WritePositions(m, v);
            // what the legacy call did; it can drop the normal stream, so legacy from here on
            if (nrm == null) { ckV = null; split = false; m.SetNormals(nrm); return; }
            WriteNormals(m, nrm, null);
        }

        // garments: the display's entry if it was split, else the legacy setters
        public static void Positions(Mesh m, Vector3[] v)
        {
            VertexStreams s = Find(m);
            if (s != null) s.WritePositions(m, v);
            else m.SetVertices(v);
        }

        // nrm null: no normals this frame (nothing written, an open check still closes)
        public static void Normals(Mesh m, List<Vector3> nrm)
        {
            VertexStreams s = Find(m);
            if (s != null) s.WriteNormals(m, null, nrm);
            else if (nrm != null) m.SetNormals(nrm);
        }

        void WritePositions(Mesh m, Vector3[] v)
        {
            if (++tick >= 600) { tick = 0; if (split && checks[kind] < 8) CheckBegin(m, v); }
            if (split && v.Length == n) m.SetVertexBufferData(v, 0, 0, n, 0);
            else { split = false; m.SetVertices(v); }
        }

        void WriteNormals(Mesh m, Vector3[] a, List<Vector3> l)
        {
            if (a != null)
            {
                if (split && a.Length == n) m.SetVertexBufferData(a, 0, 0, n, 1);
                else { split = false; m.SetNormals(a); }
            }
            else if (l != null)
            {
                if (split && l.Count == n) m.SetVertexBufferData(l, 0, 0, n, 1);
                else { split = false; m.SetNormals(l); }
            }
            if (ckV != null) CheckEnd(m, a, l);
        }

        // ------------------------------------------------------------------
        // garment entries (the follower keeps only its Mesh)
        // ------------------------------------------------------------------

        static readonly List<VertexStreams> garments = new List<VertexStreams>();

        static VertexStreams Find(Mesh m)
        {
            for (int i = 0; i < garments.Count; i++)
                if ((object)garments[i].mesh == (object)m) return garments[i];
            return null;
        }

        // right after the garment display's Instantiate, before anything reads it
        public static void Garment(Mesh src, ref Mesh display)
        {
            for (int i = garments.Count - 1; i >= 0; i--)
                if (garments[i].mesh == null) garments.RemoveAt(i);   // destroyed with their follower
            VertexStreams s = Prepare(src, ref display, GarmentKind);
            if (s != null) garments.Add(s);
        }

        // ------------------------------------------------------------------
        // bind: probe, bench, re-lay, verify
        // ------------------------------------------------------------------

        // src: what display was instantiated from (unchanged since). Null = legacy path;
        // display may come back as a fresh copy when the re-laid one did not match.
        static readonly Dictionary<string, bool> decided = new Dictionary<string, bool>();

        public static VertexStreams Prepare(Mesh src, ref Mesh display, int kind)
        {
            if (src == null || display == null) return null;
            string name = display.name;
            string layout = "?", key;
            bool want, fresh;
            string numbers = "";
            try
            {
                VertexAttributeDescriptor[] at = display.GetVertexAttributes();
                layout = LayoutText(display, at);
                key = name + "|" + display.vertexCount + "|" + layout;
                string why = Eligible(display, at);
                if (why != null)
                {
                    if (!decided.ContainsKey(key)) { decided[key] = false; Log(name, "legacy, " + why + " (" + display.vertexCount + " verts, " + layout + ")"); }
                    return null;
                }
                fresh = !decided.TryGetValue(key, out want);
                if (fresh)
                {
                    double usOld, usNew;
                    bool boundsSame, legacyMoved;
                    string bw = Bench(src, out usOld, out usNew, out boundsSame, out legacyMoved);
                    if (bw != null)
                    {
                        decided[key] = false;
                        Log(name, "legacy, the bench failed: " + bw + " (" + display.vertexCount + " verts, " + layout + ")");
                        return null;
                    }
                    double gain = usNew > 0.0 ? usOld / usNew : 0.0;
                    // both ways must leave the bounds alone: the per-frame check expects it
                    want = boundsSame && !legacyMoved && gain >= MinGain;
                    decided[key] = want;
                    numbers = " (" + display.vertexCount + " verts, " + layout + "; legacy "
                        + usOld.ToString("0.0", CultureInfo.InvariantCulture) + " us, streams "
                        + usNew.ToString("0.0", CultureInfo.InvariantCulture) + " us per upload, "
                        + gain.ToString("0.00", CultureInfo.InvariantCulture) + "x; "
                        + (!boundsSame ? "the two ways leave different bounds"
                           : legacyMoved ? "both ways recalculate bounds" : "bounds kept by both")
                        + ")";
                }
            }
            catch (System.Exception e)
            {
                Log(name, "legacy, probe failed: " + e.GetType().Name + ": " + e.Message);
                return null;
            }
            if (!want) { if (fresh) Log(name, "legacy" + numbers); return null; }

            string fail;
            try { fail = Relayout(display, true); }
            catch (System.Exception e) { fail = e.GetType().Name + ": " + e.Message; }
            if (fail != null)
            {
                Object.Destroy(display);
                display = Object.Instantiate(src);
                display.MarkDynamic();
                display.name = name;
                decided[key] = false;   // a rebind does not try again
                Log(name, "legacy, the re-laid mesh did not match: " + fail + numbers);
                return null;
            }
            if (fresh) Log(name, "split" + numbers);
            VertexStreams s = new VertexStreams();
            s.mesh = display; s.kind = kind; s.n = display.vertexCount; s.split = true;
            return s;
        }

        static void Log(string name, string what)
        {
            Debug.Log("[SoftBody] streams \"" + name + "\": " + what);
        }

        // null = worth trying, else why not
        static string Eligible(Mesh m, VertexAttributeDescriptor[] at)
        {
            if (m.vertexCount <= 0) return "no vertices";
            if (!m.isReadable) return "not readable";
            if (m.blendShapeCount != 0) return "has blend shapes";
            int ps = -1, ns = -1;
            for (int i = 0; i < at.Length; i++)
            {
                VertexAttribute a = at[i].attribute;
                if (FormatSize(at[i].format) == 0) return "unknown format on " + a;
                if (a == VertexAttribute.BlendWeight || a == VertexAttribute.BlendIndices) return "has skin weights";
                if (a == VertexAttribute.Position)
                {
                    if (at[i].format != VertexAttributeFormat.Float32 || at[i].dimension != 3) return "positions are not Float32x3";
                    ps = at[i].stream;
                }
                else if (a == VertexAttribute.Normal)
                {
                    if (at[i].format != VertexAttributeFormat.Float32 || at[i].dimension != 3) return "normals are not Float32x3";
                    ns = at[i].stream;
                }
            }
            if (ps < 0) return "no positions";
            if (ns < 0) return "no normals";
            int inP = 0, inN = 0;
            for (int i = 0; i < at.Length; i++)
            {
                if (at[i].stream == ps) inP++;
                if (at[i].stream == ns) inN++;
            }
            if (inP == 1 && inN == 1) return "positions and normals already have streams of their own";
            return null;
        }

        static string LayoutText(Mesh m, VertexAttributeDescriptor[] at)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int s = 0; s < 4; s++)
            {
                bool any = false;
                for (int i = 0; i < at.Length; i++)
                {
                    if (at[i].stream != s) continue;
                    sb.Append(any ? " " : (sb.Length > 0 ? ", s" + s + " " : "s" + s + " "));
                    sb.Append(at[i].attribute).Append(':').Append(at[i].format).Append('x').Append(at[i].dimension);
                    any = true;
                }
                if (any) sb.Append(" /").Append(m.GetVertexBufferStride(s)).Append(" B");
            }
            return sb.ToString();
        }

        static int FormatSize(VertexAttributeFormat f)
        {
            switch (f)
            {
                case VertexAttributeFormat.Float32:
                case VertexAttributeFormat.UInt32:
                case VertexAttributeFormat.SInt32:
                    return 4;
                case VertexAttributeFormat.Float16:
                case VertexAttributeFormat.UNorm16:
                case VertexAttributeFormat.SNorm16:
                case VertexAttributeFormat.UInt16:
                case VertexAttributeFormat.SInt16:
                    return 2;
                case VertexAttributeFormat.UNorm8:
                case VertexAttributeFormat.SNorm8:
                case VertexAttributeFormat.UInt8:
                case VertexAttributeFormat.SInt8:
                    return 1;
            }
            return 0;
        }

        // Two throwaway copies of src: the legacy setters on one, the stream writes on a
        // re-laid other, BenchRuns uploads each (after two warm-ups, alternating which goes
        // first). The positions are moved off the bake's bounds so a write that
        // recalculated them would show. Null = measured, else why not.
        static string Bench(Mesh src, out double usOld, out double usNew, out bool boundsSame, out bool legacyMoved)
        {
            usOld = 0.0; usNew = 0.0; boundsSame = false; legacyMoved = false;
            Mesh a = null, b = null;
            try
            {
                a = Object.Instantiate(src); a.MarkDynamic();
                b = Object.Instantiate(src); b.MarkDynamic();
                string why = Relayout(b, false);
                if (why != null) return why;
                int nv = src.vertexCount;
                Vector3[] v = src.vertices, nr = src.normals;
                if (v.Length != nv || nr.Length != nv) return "no normals to write";
                for (int i = 0; i < nv; i++) v[i] = new Vector3(v[i].x + 0.5f, v[i].y + 0.5f, v[i].z + 0.5f);
                Bounds a0 = a.bounds;
                long tOld = 0, tNew = 0;
                for (int r = 0; r < 2 + BenchRuns; r++)
                {
                    long t0, t1, t2;
                    if ((r & 1) == 0)
                    {
                        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        a.SetVertices(v); a.SetNormals(nr);
                        t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                        b.SetVertexBufferData(v, 0, 0, nv, 0); b.SetVertexBufferData(nr, 0, 0, nv, 1);
                        t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (r >= 2) { tOld += t1 - t0; tNew += t2 - t1; }
                    }
                    else
                    {
                        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        b.SetVertexBufferData(v, 0, 0, nv, 0); b.SetVertexBufferData(nr, 0, 0, nv, 1);
                        t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                        a.SetVertices(v); a.SetNormals(nr);
                        t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (r >= 2) { tNew += t1 - t0; tOld += t2 - t1; }
                    }
                }
                double us = 1e6 / System.Diagnostics.Stopwatch.Frequency / BenchRuns;
                usOld = tOld * us; usNew = tNew * us;
                Bounds a1 = a.bounds;
                legacyMoved = !SameBounds(a0, a1);
                boundsSame = SameBounds(a1, b.bounds);
                return null;
            }
            catch (System.Exception e) { return e.GetType().Name + ": " + e.Message; }
            finally
            {
                if (a != null) Object.Destroy(a);
                if (b != null) Object.Destroy(b);
            }
        }

        // Position alone in stream 0, Normal alone in stream 1, every other attribute in
        // stream 2 with its order, format and dimension unchanged, then the old bytes
        // copied across attribute by attribute. Bounds and submeshes are put back as they
        // were. verify: compare everything with what the mesh held before. Null = done.
        static System.Reflection.MethodInfo setParams;

        static string Relayout(Mesh m, bool verify)
        {
            int nv = m.vertexCount;
            VertexAttributeDescriptor[] oa = m.GetVertexAttributes();
            int na = oa.Length;
            int[] size = new int[na], oStream = new int[na], oOff = new int[na], nStream = new int[na], nOff = new int[na];
            for (int i = 0; i < na; i++)
            {
                size[i] = FormatSize(oa[i].format) * oa[i].dimension;
                oStream[i] = m.GetVertexAttributeStream(oa[i].attribute);
                oOff[i] = m.GetVertexAttributeOffset(oa[i].attribute);
                nStream[i] = oa[i].attribute == VertexAttribute.Position ? 0 : oa[i].attribute == VertexAttribute.Normal ? 1 : 2;
                if (oStream[i] < 0 || oStream[i] > 3) return "stream of " + oa[i].attribute;
            }
            byte[][] oData = new byte[4][];
            int[] oStride = new int[4];
            using (Mesh.MeshDataArray arr = Mesh.AcquireReadOnlyMeshData(m))
            {
                Mesh.MeshData md = arr[0];
                for (int i = 0; i < na; i++)
                {
                    int s = oStream[i];
                    if (oData[s] != null) continue;
                    oStride[s] = md.GetVertexBufferStride(s);
                    NativeArray<byte> raw = md.GetVertexData<byte>(s);
                    if (raw.Length != oStride[s] * nv) return "stream " + s + " holds " + raw.Length + " bytes, not " + oStride[s] + " x " + nv;
                    oData[s] = raw.ToArray();
                }
            }
            for (int i = 0; i < na; i++)
                if (size[i] <= 0 || oOff[i] < 0 || oOff[i] + size[i] > oStride[oStream[i]]) return "offset of " + oa[i].attribute;

            Snap before = verify ? Snap.Take(m, oa) : null;
            Bounds bounds = m.bounds;
            int subN = m.subMeshCount;
            SubMeshDescriptor[] subs = new SubMeshDescriptor[subN];
            for (int k = 0; k < subN; k++) subs[k] = m.GetSubMesh(k);

            VertexAttributeDescriptor[] da = new VertexAttributeDescriptor[na];
            for (int i = 0; i < na; i++)
                da[i] = new VertexAttributeDescriptor(oa[i].attribute, oa[i].format, oa[i].dimension, nStream[i]);
            // called by reflection: binding it in source makes the compiler look at the
            // NativeArray overload, whose Span types this build cannot resolve
            if (setParams == null)
                setParams = typeof(Mesh).GetMethod("SetVertexBufferParams", new System.Type[] { typeof(int), typeof(VertexAttributeDescriptor[]) });
            if (setParams == null) return "no SetVertexBufferParams(int, VertexAttributeDescriptor[])";
            try { setParams.Invoke(m, new object[] { nv, da }); }
            catch (System.Reflection.TargetInvocationException e)
            {
                System.Exception x = e.InnerException != null ? e.InnerException : e;
                return "SetVertexBufferParams: " + x.GetType().Name + ": " + x.Message;
            }

            int[] nStride = new int[3];
            for (int i = 0; i < na; i++)
            {
                if (m.GetVertexAttributeStream(oa[i].attribute) != nStream[i]) return oa[i].attribute + " did not move to stream " + nStream[i];
                nOff[i] = m.GetVertexAttributeOffset(oa[i].attribute);
                nStride[nStream[i]] = m.GetVertexBufferStride(nStream[i]);
            }
            for (int i = 0; i < na; i++)
                if (nOff[i] < 0 || nOff[i] + size[i] > nStride[nStream[i]]) return "new offset of " + oa[i].attribute;
            byte[][] nData = new byte[3][];
            for (int s = 0; s < 3; s++) if (nStride[s] > 0) nData[s] = new byte[nStride[s] * nv];
            for (int i = 0; i < na; i++)
            {
                byte[] sb = oData[oStream[i]], db = nData[nStream[i]];
                int ss = oStride[oStream[i]], so = oOff[i], ds = nStride[nStream[i]], dof = nOff[i], sz = size[i];
                for (int v = 0; v < nv; v++) System.Buffer.BlockCopy(sb, v * ss + so, db, v * ds + dof, sz);
            }
            for (int s = 0; s < 3; s++)
                if (nData[s] != null) m.SetVertexBufferData(nData[s], 0, 0, nData[s].Length, s);
            m.MarkDynamic();
            for (int k = 0; k < subN && k < m.subMeshCount; k++)
                if (!SameSub(m.GetSubMesh(k), subs[k]))
                    m.SetSubMesh(k, subs[k], MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
            m.bounds = bounds;
            if (!verify) return null;

            // ---- verify ----
            if (m.vertexCount != nv) return "vertex count " + m.vertexCount;
            if (m.blendShapeCount != 0) return "blend shapes appeared";
            VertexAttributeDescriptor[] ca = m.GetVertexAttributes();
            if (ca.Length != na) return ca.Length + " attributes, not " + na;
            for (int i = 0; i < na; i++)
                if (ca[i].attribute != oa[i].attribute || ca[i].format != oa[i].format
                    || ca[i].dimension != oa[i].dimension || ca[i].stream != nStream[i])
                    return "attribute " + i + " is " + ca[i].attribute + ":" + ca[i].format + "x" + ca[i].dimension + " in stream " + ca[i].stream;
            byte[][] cData = new byte[3][];
            using (Mesh.MeshDataArray arr = Mesh.AcquireReadOnlyMeshData(m))
            {
                Mesh.MeshData md = arr[0];
                for (int s = 0; s < 3; s++)
                {
                    if (nData[s] == null) continue;
                    if (md.GetVertexBufferStride(s) != nStride[s]) return "stride of stream " + s;
                    cData[s] = md.GetVertexData<byte>(s).ToArray();
                    if (cData[s].Length != nStride[s] * nv) return "stream " + s + " holds " + cData[s].Length + " bytes";
                }
            }
            for (int i = 0; i < na; i++)
            {
                byte[] sb = oData[oStream[i]], cb = cData[nStream[i]];
                int ss = oStride[oStream[i]], so = oOff[i], cs = nStride[nStream[i]], co = nOff[i], sz = size[i];
                for (int v = 0; v < nv; v++)
                {
                    int p = v * ss + so, q = v * cs + co;
                    for (int k = 0; k < sz; k++)
                        if (sb[p + k] != cb[q + k]) return oa[i].attribute + " bytes differ at vertex " + v;
                }
            }
            return before.Compare(m, oa, subs, bounds);
        }

        // What the legacy getters returned before the re-lay, for the bind-time compare.
        sealed class Snap
        {
            Vector3[] v, nrm;
            Vector4[] tan;
            Color[] col;
            readonly List<Vector4>[] uv = new List<Vector4>[8];
            IndexFormat fmt;
            int[][] idx;

            public static Snap Take(Mesh m, VertexAttributeDescriptor[] at)
            {
                Snap s = new Snap();
                s.v = m.vertices;
                s.nrm = m.normals;
                if (Has(at, VertexAttribute.Tangent)) s.tan = m.tangents;
                if (Has(at, VertexAttribute.Color)) s.col = m.colors;
                for (int c = 0; c < 8; c++)
                    if (Has(at, VertexAttribute.TexCoord0 + c)) { s.uv[c] = new List<Vector4>(); m.GetUVs(c, s.uv[c]); }
                s.fmt = m.indexFormat;
                s.idx = new int[m.subMeshCount][];
                for (int k = 0; k < s.idx.Length; k++) s.idx[k] = m.GetIndices(k);
                return s;
            }

            public string Compare(Mesh m, VertexAttributeDescriptor[] at, SubMeshDescriptor[] subs, Bounds bounds)
            {
                if (!SameBounds(m.bounds, bounds)) return "bounds";
                if (m.subMeshCount != subs.Length) return "submesh count " + m.subMeshCount;
                for (int k = 0; k < subs.Length; k++) if (!SameSub(m.GetSubMesh(k), subs[k])) return "submesh " + k;
                if (m.indexFormat != fmt) return "index format";
                for (int k = 0; k < idx.Length; k++)
                {
                    int[] now = m.GetIndices(k);
                    if (now.Length != idx[k].Length) return "index count of submesh " + k;
                    for (int i = 0; i < now.Length; i++) if (now[i] != idx[k][i]) return "index " + i + " of submesh " + k;
                }
                if (!Same3(m.vertices, v)) return "vertices";
                if (!Same3(m.normals, nrm)) return "normals";
                if (tan != null && !Same4(m.tangents, tan)) return "tangents";
                if (col != null)
                {
                    Color[] c2 = m.colors;
                    if (c2.Length != col.Length) return "colors";
                    for (int i = 0; i < c2.Length; i++)
                        if (!Same(c2[i].r, col[i].r) || !Same(c2[i].g, col[i].g) || !Same(c2[i].b, col[i].b) || !Same(c2[i].a, col[i].a)) return "colors";
                }
                List<Vector4> tmp = new List<Vector4>();
                for (int c = 0; c < 8; c++)
                {
                    if (uv[c] == null) continue;
                    m.GetUVs(c, tmp);
                    if (tmp.Count != uv[c].Count) return "uv" + c;
                    for (int i = 0; i < tmp.Count; i++)
                        if (!Same(tmp[i].x, uv[c][i].x) || !Same(tmp[i].y, uv[c][i].y) || !Same(tmp[i].z, uv[c][i].z) || !Same(tmp[i].w, uv[c][i].w)) return "uv" + c;
                }
                return null;
            }

            static bool Has(VertexAttributeDescriptor[] at, VertexAttribute a)
            {
                for (int i = 0; i < at.Length; i++) if (at[i].attribute == a) return true;
                return false;
            }
        }

        // ---- bit-exact compares (bind time) ----
        [StructLayout(LayoutKind.Explicit)]
        struct FBits
        {
            [FieldOffset(0)] public float f;
            [FieldOffset(0)] public int i;
        }

        static bool Same(float a, float b)
        {
            FBits x = new FBits(), y = new FBits();
            x.f = a; y.f = b;
            return x.i == y.i;
        }

        static bool Same3(Vector3[] a, Vector3[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!Same(a[i].x, b[i].x) || !Same(a[i].y, b[i].y) || !Same(a[i].z, b[i].z)) return false;
            return true;
        }

        static bool Same4(Vector4[] a, Vector4[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!Same(a[i].x, b[i].x) || !Same(a[i].y, b[i].y) || !Same(a[i].z, b[i].z) || !Same(a[i].w, b[i].w)) return false;
            return true;
        }

        static bool SameBounds(Bounds a, Bounds b)
        {
            Vector3 ac = a.center, ae = a.extents, bc = b.center, be = b.extents;
            return Same(ac.x, bc.x) && Same(ac.y, bc.y) && Same(ac.z, bc.z)
                && Same(ae.x, be.x) && Same(ae.y, be.y) && Same(ae.z, be.z);
        }

        static bool SameSub(SubMeshDescriptor a, SubMeshDescriptor b)
        {
            return a.indexStart == b.indexStart && a.indexCount == b.indexCount && a.baseVertex == b.baseVertex
                && a.firstVertex == b.firstVertex && a.vertexCount == b.vertexCount && a.topology == b.topology
                && SameBounds(a.bounds, b.bounds);
        }

        // ------------------------------------------------------------------
        // self-check
        // ------------------------------------------------------------------
        // Every 600 uploads of a split mesh (the first 8 per session for the field and for
        // the garments) the display is read back with the legacy getters and compared with
        // the arrays just written, value by value (float ==, NaN equal to NaN). The bounds
        // count as one more element: the writes must leave them as they were.
        static readonly int[] checks = new int[2];
        static readonly string[] CheckNames = { "field streams", "garment streams" };
        static readonly List<Vector3> rdV = new List<Vector3>(), rdN = new List<Vector3>();

        void CheckBegin(Mesh m, Vector3[] v)
        {
            ckV = new Vector3[v.Length];
            System.Array.Copy(v, ckV, v.Length);
            ckB = m.bounds;
        }

        void CheckEnd(Mesh m, Vector3[] a, List<Vector3> l)
        {
            Vector3[] wv = ckV;
            ckV = null;
            if (checks[kind] >= 8) return;   // another mesh took the last one
            checks[kind]++;
            int nv = wv.Length;
            bool haveN = a != null || l != null;
            int nn = a != null ? a.Length : l != null ? l.Count : 0;
            m.GetVertices(rdV);
            if (haveN) m.GetNormals(rdN);
            float largest = 0f;
            int bad = 0;
            if (rdV.Count != nv || (haveN && (rdN.Count != nv || nn != nv)))
            {
                bad = nv;
                largest = float.PositiveInfinity;
            }
            else
                for (int i = 0; i < nv; i++)
                {
                    Vector3 r = rdV[i];
                    bool d = CkDiff(wv[i].x, r.x, ref largest) | CkDiff(wv[i].y, r.y, ref largest) | CkDiff(wv[i].z, r.z, ref largest);
                    if (haveN)
                    {
                        Vector3 w = a != null ? a[i] : l[i], rn = rdN[i];
                        d |= CkDiff(w.x, rn.x, ref largest) | CkDiff(w.y, rn.y, ref largest) | CkDiff(w.z, rn.z, ref largest);
                    }
                    if (d) bad++;
                }
            Bounds b1 = m.bounds;
            Vector3 c0 = ckB.center, e0 = ckB.extents, c1 = b1.center, e1 = b1.extents;
            bool db = CkDiff(c0.x, c1.x, ref largest) | CkDiff(c0.y, c1.y, ref largest) | CkDiff(c0.z, c1.z, ref largest)
                    | CkDiff(e0.x, e1.x, ref largest) | CkDiff(e0.y, e1.y, ref largest) | CkDiff(e0.z, e1.z, ref largest);
            if (db) bad++;
            rdV.Clear(); rdN.Clear();
            if (checks[kind] >= 8) { rdV.TrimExcess(); rdN.TrimExcess(); }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass3 check '" + CheckNames[kind] + "': " + bad + " of " + (nv + 1)
                + " differ (largest " + largest.ToString("G6", CultureInfo.InvariantCulture) + " m)");
        }

        static bool CkDiff(float a, float b, ref float largest)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return false;
            float d = Mathf.Abs(a - b);
            if (d > largest || float.IsNaN(d)) largest = d;
            return true;
        }
    }
}
