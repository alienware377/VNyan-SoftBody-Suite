using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    // =====================================================================
    // TIGHT FIT for clothes follow (off by default, ClothFollow.tightFit).
    // Cloth that rests within about a centimetre of the skin is put back on the body that is
    // on screen, the way the skin itself moved, instead of keeping the follow's blurred copy
    // of it plus the safety margins (minClear, guardGap).
    //
    // At bind, every skin-guard group that rests within tightReach of the skin keeps the
    // skin triangle it sits over (the guard's own render triangle), its rest height above it
    // and its small sideways offset in that triangle's frame. Each frame, after the follow and
    // the skin guard, the group is rebuilt on the finished body: skin point plus normal times
    // height. Its height is the rest height, raised only as far as the curvature around it
    // needs (a flat cloth edge over curved skin dips into it by about a sixth of
    // (n1 - n2) . (p1 - p2); the worst edge of the vert sets the allowance), and never below
    // min(rest height, tightGap). The rebuilt spot is blended with the follow's result by rest
    // distance (full under half the reach, none at the reach) and faded out when it lies more
    // than 1 cm from what the follow left, so loose cloth and bad binds keep today's result.
    // Only the cloth moves; the body is never touched.
    //
    // Cost: the spot a group is rebuilt at depends only on the skin under it and under its
    // tight neighbours. Each group remembers the triangle (and the normals) it was last built
    // from; when neither it nor a neighbour's has changed since the frame before, the earlier
    // spot is reused and only the blend into the follow's result is redone. Groups are kept in
    // the order of their skin triangle so groups sharing one triangle share its normal, and the
    // per-group numbers sit together in a few flat arrays.
    // =====================================================================
    public partial class MeshProxy
    {
        class TightData
        {
            public int T;
            public int[] k;                  // guard group of each entry
            public int[] ix;                 // 4 per entry: skin triangle (body render verts), group's own vert
            public float[] cst;              // 8 per entry: winding fix, barycentric x y z, blend by rest distance, rest height, offset x y
            public byte[] fl;                // 1 = sunk cloth to lift clear, 2 = sideways offset worth keeping
            public int[] mStart, mem;        // CSR: render verts of each group (the guard's own lists, in this order)
            public int[] aStart, aList;      // CSR: neighbours that are tight too
            // per frame, 16 floats per entry: normal 0-2, skin point 3-5, live 6, rebuilt this frame 7,
            // first tangent 8-10, the spot (skin space) 11-13
            public float[] st;
            public float[] snap;             // 12 per entry: the triangle and normal sum the numbers above were built from
            public bool haveSnap, forceAll, diag;
            public float pGap = -1f, pCurve = -1f;
            public float[] dm, fd;           // diagnostics only
            public Vector3[] fin; public Matrix4x4 M; public float gap, curve;
            public System.Action<int, int, int> body;
            public int frames, ckDone;       // for the self-check
            public Vector3[] ckIn, ckNew, rN, rCp, rE1; public float[] rLive;
            // diagnostics
            public float dT, dSum, dMax; public int dFrames, dLive, dFaded;
        }

        int tightKeyLast = -1;

        // pool bar for the two passes; a garment under this many tight groups stays on one thread
        public static int TightMinN = 512;

        // the knobs that shape the bind (on/off and reach): a change rebinds the garments
        bool TightKeyChanged()
        {
            if (settingsRef == null) return false;
            ClothFollow cf = settingsRef.cloth.follow;
            int key = cf.tightFit ? 1 + Mathf.RoundToInt(Mathf.Clamp(cf.tightReach, 0.002f, 0.05f) * 1000f) * 2 : 0;
            if (key == tightKeyLast) return false;
            bool first = tightKeyLast < 0;
            tightKeyLast = key;
            return !first;
        }

        // bind: pick the tight groups out of the skin guard's groups (f.k* arrays are built)
        // gPts: the body the guard's skin triangles index; logs: lines for the main thread to print
        void BuildTightFit(Follower f, Matrix4x4 toSrc, Vector3[] pts, Vector3[] gPts, float tightReach, float tightGap, List<string> logs)
        {
            f.tf = null;
            if (f.kRep == null || gPts == null) return;
            float reach = Mathf.Clamp(tightReach, 0.002f, 0.05f);
            int K = f.kRep.Length;
            int[] tOf = new int[K];
            List<int> ks = new List<int>();
            List<float> ws = new List<float>(), hs = new List<float>(), oxs = new List<float>(), oys = new List<float>();
            List<bool> fxs = new List<bool>(), tns = new List<bool>();
            for (int k = 0; k < K; k++)
            {
                tOf[k] = -1;
                int ia = f.kTA[k];
                if (ia < 0) continue;
                Vector3 A = gPts[ia], B = gPts[f.kTB[k]], C = gPts[f.kTC[k]];
                Vector3 nr = Vector3.Cross(B - A, C - A);
                float nm = nr.magnitude;
                if (nm < 1e-9f) continue;
                nr = nr / nm * f.kSign[k];
                Vector3 bw = f.kBar[k];
                Vector3 cpb = A * bw.x + B * bw.y + C * bw.z;
                Vector3 d = toSrc.MultiplyPoint3x4(pts[f.kRep[k]]) - cpb;
                float h = Vector3.Dot(d, nr);
                if (h >= reach) continue;
                float w = TightMath.Weight(h, reach);
                if (w <= 0.001f) continue;
                float tx, ty, tz, ox, oy;
                TightMath.Frame(B.x - A.x, B.y - A.y, B.z - A.z, nr.x, nr.y, nr.z, out tx, out ty, out tz);
                TightMath.Offset(d.x, d.y, d.z, nr.x, nr.y, nr.z, tx, ty, tz, out ox, out oy);
                tOf[k] = ks.Count;
                ks.Add(k); ws.Add(w); hs.Add(h); fxs.Add(f.kFix[k]);
                oxs.Add(ox); oys.Add(oy);
                tns.Add(ox * ox + oy * oy > 0.0002f * 0.0002f);   // under 0.2 mm: not worth a frame
            }
            int T = ks.Count;
            if (T == 0) return;
            // Order the entries by skin triangle: groups that share a triangle sit side by side and
            // share its normal, and neighbours in the body mesh are neighbours in memory. Nothing
            // here depends on the order (every group writes its own verts, the sag is a maximum).
            long[] key = new long[T];
            int[] ord = new int[T];
            for (int i = 0; i < T; i++)
            {
                int kk = ks[i];
                ord[i] = i;
                key[i] = ((long)f.kTA[kk] * 4194304L + f.kTB[kk]) * 4194304L + f.kTC[kk];
            }
            System.Array.Sort(key, ord);
            int[] newOf = new int[T];
            for (int t = 0; t < T; t++) newOf[ord[t]] = t;
            TightData td = new TightData();
            td.T = T;
            td.k = new int[T]; td.ix = new int[T * 4]; td.cst = new float[T * 8]; td.fl = new byte[T];
            td.mStart = new int[T + 1];
            int mTotal = 0;
            for (int t = 0; t < T; t++) { int kk = ks[ord[t]]; mTotal += f.kMemStart[kk + 1] - f.kMemStart[kk]; }
            td.mem = new int[mTotal];
            td.aStart = new int[T + 1];
            List<int> al = new List<int>();
            int mp = 0;
            for (int t = 0; t < T; t++)
            {
                int o = ord[t], kk = ks[o];
                td.k[t] = kk;
                td.ix[t * 4] = f.kTA[kk]; td.ix[t * 4 + 1] = f.kTB[kk]; td.ix[t * 4 + 2] = f.kTC[kk]; td.ix[t * 4 + 3] = f.kRep[kk];
                Vector3 bw = f.kBar[kk];
                int c = t * 8;
                td.cst[c] = f.kSign[kk]; td.cst[c + 1] = bw.x; td.cst[c + 2] = bw.y; td.cst[c + 3] = bw.z;
                td.cst[c + 4] = ws[o]; td.cst[c + 5] = hs[o]; td.cst[c + 6] = oxs[o]; td.cst[c + 7] = oys[o];
                td.fl[t] = (byte)((fxs[o] ? 1 : 0) | (tns[o] ? 2 : 0));
                td.mStart[t] = mp;
                for (int q = f.kMemStart[kk]; q < f.kMemStart[kk + 1]; q++) td.mem[mp++] = f.kMem[q];
                int[] nb = f.kAdj[kk];
                for (int j = 0; j < nb.Length; j++) if (tOf[nb[j]] >= 0) al.Add(newOf[tOf[nb[j]]]);
                td.aStart[t + 1] = al.Count;
            }
            td.mStart[T] = mp;
            td.aList = al.ToArray();
            td.st = new float[T * 16]; td.snap = new float[T * 12];
            td.dm = new float[T]; td.fd = new float[T];
            f.tf = td;
            logs.Add("[TightFit] '" + f.nameC + "': " + T + " of " + K + " guard groups rest within "
                + (reach * 1000f).ToString("0") + "mm of the skin and ride it, gap " + (tightGap * 1000f).ToString("0.0") + "mm");
        }

        // after the follow and the skin guard, before the upload
        void TightFitApply(Follower f, Matrix4x4 M)
        {
            TightData td = f.tf;
            Vector3[] fin = guardFin != null ? guardFin : bakedVerts;
            if (td == null || fin == null || bakedVerts == null || bakedNormals == null || fin.Length != bakedVerts.Length) return;
            ClothFollow cf = settingsRef.cloth.follow;
            td.fin = fin; td.M = M;
            td.gap = Mathf.Clamp(cf.tightGap, 0f, 0.02f);
            td.curve = Mathf.Clamp(cf.tightCurve, 0f, 3f);
            // a change of the two knobs that shape the spot rebuilds every group once
            td.forceAll = td.gap != td.pGap || td.curve != td.pCurve;
            td.pGap = td.gap; td.pCurve = td.curve;
            td.diag = followDiag;
            if (td.body == null) MakeTightBody(f, td);
            bool check = TightCheckForce || (td.ckDone < 8 && (td.frames % 600) == 47);
            td.frames++;
            int n = f.verts.Length;
            if (check) P2Keep(ref td.ckIn, f.verts, n);
            // pass 0 reads the skin under every tight group; pass 1 reads the neighbours' results
            SoftBodySuite.Field.ParallelLoop.ForPasses(2, td.T, TightMinN, td.body);
            td.haveSnap = true;
            if (check) TightCheck(f, td, M, fin, n);
            if (followDiag) TightDiag(f, td);
        }

        // its own method, so the closure is made once and not on every frame
        void MakeTightBody(Follower f, TightData td)
        {
            td.body = delegate (int pass, int lo, int hi)
            {
                if (pass == 0) TightSkin(f, td, lo, hi); else TightPlace(f, td, lo, hi);
            };
        }

        // pass 0: the finished skin under each tight group. A group whose triangle and normals are
        // the ones it was last built from keeps its numbers; the rest are rebuilt (the normal is the
        // skin guard's, GuardNormalC, in the same order of operations).
        void TightSkin(Follower f, TightData td, int lo, int hi)
        {
            Vector3[] fin = td.fin, bn = bakedNormals;
            float[] st = td.st, snap = td.snap, cst = td.cst;
            int[] ix = td.ix; byte[] fl = td.fl;
            bool have = td.haveSnap;
            // the triangle whose numbers are held in the locals below
            int la = -1, lb = -1, lc = -1;
            float nx = 0f, ny = 0f, nz = 0f, m = 0f, skx = 0f, sky = 0f, skz = 0f, sm = 0f;
            for (int t = lo; t < hi; t++)
            {
                int j = t << 2;
                int ia = ix[j], ib = ix[j + 1], ic = ix[j + 2];
                Vector3 A = fin[ia], B = fin[ib], C = fin[ic];
                Vector3 na = bn[ia], nb = bn[ib], nc = bn[ic];
                float rx = na.x + nb.x, ry = na.y + nb.y, rz = na.z + nb.z;
                rx = rx + nc.x; ry = ry + nc.y; rz = rz + nc.z;
                int s = t * 12, o = t << 4;
                if (have && snap[s] == A.x && snap[s + 1] == A.y && snap[s + 2] == A.z
                    && snap[s + 3] == B.x && snap[s + 4] == B.y && snap[s + 5] == B.z
                    && snap[s + 6] == C.x && snap[s + 7] == C.y && snap[s + 8] == C.z
                    && snap[s + 9] == rx && snap[s + 10] == ry && snap[s + 11] == rz)
                {
                    st[o + 7] = 0f;
                    continue;
                }
                snap[s] = A.x; snap[s + 1] = A.y; snap[s + 2] = A.z;
                snap[s + 3] = B.x; snap[s + 4] = B.y; snap[s + 5] = B.z;
                snap[s + 6] = C.x; snap[s + 7] = C.y; snap[s + 8] = C.z;
                snap[s + 9] = rx; snap[s + 10] = ry; snap[s + 11] = rz;
                st[o + 7] = 1f;
                if (ia != la || ib != lb || ic != lc)
                {
                    la = ia; lb = ib; lc = ic;
                    float e1x = B.x - A.x, e1y = B.y - A.y, e1z = B.z - A.z;
                    float e2x = C.x - A.x, e2y = C.y - A.y, e2z = C.z - A.z;
                    nx = e1y * e2z - e1z * e2y; ny = e1z * e2x - e1x * e2z; nz = e1x * e2y - e1y * e2x;
                    m = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    skx = rx; sky = ry; skz = rz;
                    sm = (float)System.Math.Sqrt(skx * skx + sky * sky + skz * skz);
                    if (sm > 1e-9f) { skx = skx / sm; sky = sky / sm; skz = skz / sm; }
                }
                int c = t << 3;
                float gx, gy, gz;
                if (m < 1e-12f)
                {
                    if (sm > 1e-9f) { gx = skx; gy = sky; gz = skz; } else { gx = 0f; gy = 0f; gz = 0f; }
                }
                else
                {
                    float sg = cst[c] / m;
                    gx = (float)(nx * sg); gy = (float)(ny * sg); gz = (float)(nz * sg);
                    if (sm > 1e-9f && gx * skx + gy * sky + gz * skz < 0.5f) { gx = skx; gy = sky; gz = skz; }
                }
                if (gx * gx + gy * gy + gz * gz < 9.99999944E-11f) { st[o + 6] = 0f; continue; }
                float bx = cst[c + 1], by = cst[c + 2], bz = cst[c + 3];
                st[o] = gx; st[o + 1] = gy; st[o + 2] = gz;
                st[o + 3] = A.x * bx + B.x * by + C.x * bz;
                st[o + 4] = A.y * bx + B.y * by + C.y * bz;
                st[o + 5] = A.z * bx + B.z * by + C.z * bz;
                if ((fl[t] & 2) != 0)
                {
                    float tx, ty, tz;
                    TightMath.Frame(B.x - A.x, B.y - A.y, B.z - A.z, gx, gy, gz, out tx, out ty, out tz);
                    st[o + 8] = tx; st[o + 9] = ty; st[o + 10] = tz;
                }
                st[o + 6] = 1f;
            }
        }

        // pass 1: curvature allowance, the rebuilt spot, and the blend into the follow's result
        void TightPlace(Follower f, TightData td, int lo, int hi)
        {
            Matrix4x4 M = td.M;
            float m00 = M.m00, m01 = M.m01, m02 = M.m02, m03 = M.m03;
            float m10 = M.m10, m11 = M.m11, m12 = M.m12, m13 = M.m13;
            float m20 = M.m20, m21 = M.m21, m22 = M.m22, m23 = M.m23;
            Vector3[] verts = f.verts;
            float[] st = td.st, cst = td.cst, dm = td.dm, fd = td.fd;
            int[] ix = td.ix, mStart = td.mStart, mem = td.mem, aStart = td.aStart, aList = td.aList;
            byte[] fl = td.fl;
            float gap = td.gap, curve = td.curve;
            bool force = td.forceAll, diag = td.diag;
            for (int t = lo; t < hi; t++)
            {
                int o = t << 4;
                if (diag) { dm[t] = 0f; fd[t] = 1f; }
                if (st[o + 6] <= 0f) continue;
                int a0 = aStart[t], a1 = aStart[t + 1];
                int c = t << 3;
                // Cloth that rests clear of the skin by more than the largest sag allowance keeps its
                // rest height whatever the neighbours do (the allowance is clamped to SagMax), and with
                // curve 0 there is no allowance at all: those groups never look at their edges.
                float h0 = cst[c + 5];
                float bas = (fl[t] & 1) != 0 ? gap : (h0 < gap ? h0 : gap);
                bool edges = curve > 0f && !(h0 > bas + TightMath.SagMax);
                // the spot only changes when the skin under this group (or a neighbour, if it looks) did
                bool fresh = force || st[o + 7] > 0f;
                if (!fresh && edges)
                    for (int j = a0; j < a1; j++)
                        if (st[(aList[j] << 4) + 7] > 0f) { fresh = true; break; }
                float px, py, pz;
                if (fresh)
                {
                    float nx = st[o], ny = st[o + 1], nz = st[o + 2];
                    float cx = st[o + 3], cy = st[o + 4], cz = st[o + 5];
                    float height;
                    if (edges)
                    {
                        // the worst of this vert's edges to other tight verts
                        float worst = 0f;
                        for (int j = a0; j < a1; j++)
                        {
                            int u = aList[j] << 4;
                            if (st[u + 6] <= 0f) continue;
                            float dnx = (float)(st[u] - nx), dny = (float)(st[u + 1] - ny), dnz = (float)(st[u + 2] - nz);
                            float dex = (float)(st[u + 3] - cx), dey = (float)(st[u + 4] - cy), dez = (float)(st[u + 5] - cz);
                            float s = (float)(dnx * dex + dny * dey + dnz * dez);
                            if (s > worst) worst = s;
                        }
                        height = TightMath.Height(h0, (fl[t] & 1) != 0, gap, TightMath.SagAllowance(worst, curve));
                    }
                    else height = h0 > bas ? h0 : bas;
                    if ((fl[t] & 2) != 0)
                    {
                        float tx = st[o + 8], ty = st[o + 9], tz = st[o + 10], ox = cst[c + 6], oy = cst[c + 7];
                        float sx = ny * tz - nz * ty, sy = nz * tx - nx * tz, sz = nx * ty - ny * tx;
                        px = (float)(cx + nx * height + tx * ox + sx * oy);
                        py = (float)(cy + ny * height + ty * ox + sy * oy);
                        pz = (float)(cz + nz * height + tz * ox + sz * oy);
                    }
                    else
                    {
                        px = (float)(cx + nx * height); py = (float)(cy + ny * height); pz = (float)(cz + nz * height);
                    }
                    st[o + 11] = px; st[o + 12] = py; st[o + 13] = pz;
                }
                else { px = st[o + 11]; py = st[o + 12]; pz = st[o + 13]; }
                // into the garment's space, and the move from where the follow left the vert
                float qx = m00 * px + m01 * py + m02 * pz + m03;
                float qy = m10 * px + m11 * py + m12 * pz + m13;
                float qz = m20 * px + m21 * py + m22 * pz + m23;
                Vector3 vr = verts[ix[(t << 2) + 3]];
                float dx = qx - vr.x, dy = qy - vr.y, dz = qz - vr.z;
                float d2 = dx * dx + dy * dy + dz * dz;
                // under 9.9 mm the fade is 1 whatever the rounding of the root
                float fade = 1f, dist = 0f;
                if (d2 >= 9.8e-5f || diag)
                {
                    dist = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    fade = TightMath.Fade(dist);
                }
                float we = cst[c + 4] * fade;
                if (diag) fd[t] = fade;
                if (we <= 0f) continue;
                dx = dx * we; dy = dy * we; dz = dz * we;
                if (diag) dm[t] = dist * we;
                int e2 = mStart[t + 1];
                for (int mm = mStart[t]; mm < e2; mm++)
                {
                    int vi = mem[mm];
                    Vector3 vv = verts[vi];
                    verts[vi] = new Vector3(vv.x + dx, vv.y + dy, vv.z + dz);
                }
            }
        }

        // ---- self-check: the old per-group code on the same inputs ----
        public static bool TightCheckForce;           // the bench runs the check on every call
        public static int TightCheckBad, TightCheckAll; public static float TightCheckMax;

        // Runs the version this replaced (a plain loop over the groups, Vector3 operators, every
        // normal and every sag worked out from scratch) on the verts the follow left, and compares
        // the result with what the real pass just made. The real result is kept.
        void TightCheck(Follower f, TightData td, Matrix4x4 M, Vector3[] fin, int n)
        {
            td.ckDone++;
            P2Keep(ref td.ckNew, f.verts, n);
            System.Array.Copy(td.ckIn, f.verts, n);
            TightApplyRef(f, td, M, fin);
            int bad = 0; float big = 0f;
            Vector3[] a = td.ckNew, b = f.verts;
            for (int i = 0; i < n; i++)
            {
                if (P2Same(a[i].x, b[i].x) && P2Same(a[i].y, b[i].y) && P2Same(a[i].z, b[i].z)) continue;
                bad++;
                float d = Mathf.Max(P2Gap(a[i].x, b[i].x), Mathf.Max(P2Gap(a[i].y, b[i].y), P2Gap(a[i].z, b[i].z)));
                if (d > big) big = d;
            }
            System.Array.Copy(td.ckNew, f.verts, n);
            TightCheckBad += bad; TightCheckAll += n; if (big > TightCheckMax) TightCheckMax = big;
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'tight fit " + f.nameC + "': " + bad + " of " + n + " differ (largest "
                + big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        // the tight fit as it was written, over the same groups
        void TightApplyRef(Follower f, TightData td, Matrix4x4 M, Vector3[] fin)
        {
            int T = td.T;
            if (td.rN == null || td.rN.Length != T)
            {
                td.rN = new Vector3[T]; td.rCp = new Vector3[T]; td.rE1 = new Vector3[T]; td.rLive = new float[T];
            }
            Vector3[] rn = td.rN, rcp = td.rCp, re1 = td.rE1; float[] rlive = td.rLive;
            float[] cst = td.cst; byte[] fl = td.fl;
            for (int t = 0; t < T; t++)
            {
                int k = td.k[t];
                Vector3 n = GuardNormalC(f, k, fin);
                if (n.x * n.x + n.y * n.y + n.z * n.z < 9.99999944E-11f) { rlive[t] = 0f; continue; }
                Vector3 A = fin[f.kTA[k]], B = fin[f.kTB[k]], C = fin[f.kTC[k]];
                Vector3 bw = f.kBar[k];
                float cx = A.x * bw.x + B.x * bw.y + C.x * bw.z;
                float cy = A.y * bw.x + B.y * bw.y + C.y * bw.z;
                float cz = A.z * bw.x + B.z * bw.y + C.z * bw.z;
                rn[t] = n;
                rcp[t] = new Vector3(cx, cy, cz);
                if ((fl[t] & 2) != 0)
                {
                    float tx, ty, tz;
                    TightMath.Frame(B.x - A.x, B.y - A.y, B.z - A.z, n.x, n.y, n.z, out tx, out ty, out tz);
                    re1[t] = new Vector3(tx, ty, tz);
                }
                rlive[t] = 1f;
            }
            Vector3[] verts = f.verts;
            for (int t = 0; t < T; t++)
            {
                if (rlive[t] <= 0f) continue;
                int k = td.k[t];
                Vector3 n = rn[t], c = rcp[t];
                float worst = 0f;
                for (int j = td.aStart[t]; j < td.aStart[t + 1]; j++)
                {
                    int u = td.aList[j];
                    if (rlive[u] <= 0f) continue;
                    Vector3 nu = rn[u], cu = rcp[u];
                    float s = TightMath.EdgeSag(nu.x - n.x, nu.y - n.y, nu.z - n.z, cu.x - c.x, cu.y - c.y, cu.z - c.z);
                    if (s > worst) worst = s;
                }
                float height = TightMath.Height(cst[t * 8 + 5], (fl[t] & 1) != 0, td.gap, TightMath.SagAllowance(worst, td.curve));
                float px, py, pz;
                if ((fl[t] & 2) != 0)
                {
                    Vector3 e = re1[t];
                    TightMath.Place(c.x, c.y, c.z, n.x, n.y, n.z, height, e.x, e.y, e.z, cst[t * 8 + 6], cst[t * 8 + 7], out px, out py, out pz);
                }
                else TightMath.Place(c.x, c.y, c.z, n.x, n.y, n.z, height, 0f, 0f, 0f, 0f, 0f, out px, out py, out pz);
                float qx = M.m00 * px + M.m01 * py + M.m02 * pz + M.m03;
                float qy = M.m10 * px + M.m11 * py + M.m12 * pz + M.m13;
                float qz = M.m20 * px + M.m21 * py + M.m22 * pz + M.m23;
                Vector3 vr = verts[f.kRep[k]];
                float dx = qx - vr.x, dy = qy - vr.y, dz = qz - vr.z;
                float dist = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                float fade = TightMath.Fade(dist);
                float we = cst[t * 8 + 4] * fade;
                if (we <= 0f) continue;
                dx = dx * we; dy = dy * we; dz = dz * we;
                int e2 = f.kMemStart[k + 1];
                for (int mm = f.kMemStart[k]; mm < e2; mm++)
                {
                    int vi = f.kMem[mm];
                    Vector3 vv = verts[vi];
                    verts[vi] = new Vector3(vv.x + dx, vv.y + dy, vv.z + dz);
                }
            }
        }

        // every two seconds with the follow diagnostics on: how many tight groups were placed
        // and how far the rebuild moved them
        void TightDiag(Follower f, TightData td)
        {
            td.dT += Time.deltaTime; td.dFrames++;
            for (int t = 0; t < td.T; t++)
            {
                if (td.st[t * 16 + 6] <= 0f) continue;
                td.dLive++;
                float m = td.dm[t];
                td.dSum += m;
                if (m > td.dMax) td.dMax = m;
                if (td.fd[t] < 0.999f) td.dFaded++;
            }
            if (td.dT < 2f) return;
            int frames = Mathf.Max(td.dFrames, 1);
            Debug.Log("[TightFit] '" + f.nameC + "': " + (td.dLive / frames) + " of " + td.T + " tight groups placed per frame, "
                + "moved " + (td.dSum / Mathf.Max(td.dLive, 1) * 1000f).ToString("0.00") + "mm on average, "
                + (td.dMax * 1000f).ToString("0.0") + "mm at most, " + (td.dFaded / frames) + " partly handed back to the follow");
            td.dT = 0f; td.dSum = 0f; td.dMax = 0f; td.dFrames = 0; td.dLive = 0; td.dFaded = 0;
        }
    }
}
