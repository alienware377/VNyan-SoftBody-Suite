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
    // =====================================================================
    public partial class MeshProxy
    {
        class TightData
        {
            public int T;
            public int[] k;                  // guard group of each entry
            public float[] w, h0;            // blend by rest distance, rest height (m)
            public bool[] fix, tan;          // sunk cloth to lift clear; sideways offset worth keeping
            public float[] ox, oy;           // that offset along the triangle's two tangents
            public int[] aStart, aList;      // CSR: neighbours that are tight too
            // per frame
            public Vector3[] n, cp, e1;
            public float[] live, dm, fd;
            public Vector3[] fin; public Matrix4x4 M; public float gap, curve;
            public System.Action<int, int, int> body;
            // diagnostics
            public float dT, dSum, dMax; public int dFrames, dLive, dFaded;
        }

        int tightKeyLast = -1;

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
        void BuildTightFit(Follower f, Matrix4x4 toSrc, Vector3[] pts)
        {
            f.tf = null;
            if (f.kRep == null || guardPts == null || settingsRef == null) return;
            ClothFollow cf = settingsRef.cloth.follow;
            float reach = Mathf.Clamp(cf.tightReach, 0.002f, 0.05f);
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
                Vector3 A = guardPts[ia], B = guardPts[f.kTB[k]], C = guardPts[f.kTC[k]];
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
            TightData td = new TightData();
            td.T = T;
            td.k = ks.ToArray(); td.w = ws.ToArray(); td.h0 = hs.ToArray(); td.fix = fxs.ToArray();
            td.ox = oxs.ToArray(); td.oy = oys.ToArray(); td.tan = tns.ToArray();
            td.aStart = new int[T + 1];
            List<int> al = new List<int>();
            for (int t = 0; t < T; t++)
            {
                int[] nb = f.kAdj[td.k[t]];
                for (int j = 0; j < nb.Length; j++) if (tOf[nb[j]] >= 0) al.Add(tOf[nb[j]]);
                td.aStart[t + 1] = al.Count;
            }
            td.aList = al.ToArray();
            td.n = new Vector3[T]; td.cp = new Vector3[T]; td.e1 = new Vector3[T];
            td.live = new float[T]; td.dm = new float[T]; td.fd = new float[T];
            f.tf = td;
            Debug.Log("[TightFit] '" + f.nameC + "': " + T + " of " + K + " guard groups rest within "
                + (reach * 1000f).ToString("0") + "mm of the skin and ride it, gap " + (cf.tightGap * 1000f).ToString("0.0") + "mm");
        }

        // after the follow and the skin guard, before the upload
        void TightFitApply(Follower f, Matrix4x4 M)
        {
            TightData td = f.tf;
            Vector3[] fin = guardFin != null ? guardFin : bakedVerts;
            if (td == null || fin == null || bakedVerts == null || fin.Length != bakedVerts.Length) return;
            ClothFollow cf = settingsRef.cloth.follow;
            td.fin = fin; td.M = M;
            td.gap = Mathf.Clamp(cf.tightGap, 0f, 0.02f);
            td.curve = Mathf.Clamp(cf.tightCurve, 0f, 3f);
            if (td.body == null) MakeTightBody(f, td);
            // pass 0 reads the skin under every tight group; pass 1 reads the neighbours' results
            SoftBodySuite.Field.ParallelLoop.ForPasses(2, td.T, 512, td.body);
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

        // pass 0: the finished skin under each tight group
        void TightSkin(Follower f, TightData td, int lo, int hi)
        {
            Vector3[] fin = td.fin;
            for (int t = lo; t < hi; t++)
            {
                int k = td.k[t];
                Vector3 n = GuardNormalC(f, k, fin);
                if (n.x * n.x + n.y * n.y + n.z * n.z < 9.99999944E-11f) { td.live[t] = 0f; continue; }
                Vector3 A = fin[f.kTA[k]], B = fin[f.kTB[k]], C = fin[f.kTC[k]];
                Vector3 bw = f.kBar[k];
                float cx = A.x * bw.x + B.x * bw.y + C.x * bw.z;
                float cy = A.y * bw.x + B.y * bw.y + C.y * bw.z;
                float cz = A.z * bw.x + B.z * bw.y + C.z * bw.z;
                td.n[t] = n;
                td.cp[t] = new Vector3(cx, cy, cz);
                if (td.tan[t])
                {
                    float tx, ty, tz;
                    TightMath.Frame(B.x - A.x, B.y - A.y, B.z - A.z, n.x, n.y, n.z, out tx, out ty, out tz);
                    td.e1[t] = new Vector3(tx, ty, tz);
                }
                td.live[t] = 1f;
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
            int[] kMemStart = f.kMemStart, kMem = f.kMem, aStart = td.aStart, aList = td.aList;
            for (int t = lo; t < hi; t++)
            {
                td.dm[t] = 0f; td.fd[t] = 1f;
                if (td.live[t] <= 0f) continue;
                int k = td.k[t];
                Vector3 n = td.n[t], c = td.cp[t];
                // the worst of this vert's edges to other tight verts
                float worst = 0f;
                for (int j = aStart[t]; j < aStart[t + 1]; j++)
                {
                    int u = aList[j];
                    if (td.live[u] <= 0f) continue;
                    Vector3 nu = td.n[u], cu = td.cp[u];
                    float s = TightMath.EdgeSag(nu.x - n.x, nu.y - n.y, nu.z - n.z, cu.x - c.x, cu.y - c.y, cu.z - c.z);
                    if (s > worst) worst = s;
                }
                float height = TightMath.Height(td.h0[t], td.fix[t], td.gap, TightMath.SagAllowance(worst, td.curve));
                float px, py, pz;
                if (td.tan[t])
                {
                    Vector3 e = td.e1[t];
                    TightMath.Place(c.x, c.y, c.z, n.x, n.y, n.z, height, e.x, e.y, e.z, td.ox[t], td.oy[t], out px, out py, out pz);
                }
                else TightMath.Place(c.x, c.y, c.z, n.x, n.y, n.z, height, 0f, 0f, 0f, 0f, 0f, out px, out py, out pz);
                // into the garment's space, and the move from where the follow left the vert
                float qx = m00 * px + m01 * py + m02 * pz + m03;
                float qy = m10 * px + m11 * py + m12 * pz + m13;
                float qz = m20 * px + m21 * py + m22 * pz + m23;
                Vector3 vr = verts[f.kRep[k]];
                float dx = qx - vr.x, dy = qy - vr.y, dz = qz - vr.z;
                float dist = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                float fade = TightMath.Fade(dist);
                td.fd[t] = fade;
                float we = td.w[t] * fade;
                if (we <= 0f) continue;
                dx = dx * we; dy = dy * we; dz = dz * we;
                td.dm[t] = dist * we;
                int e2 = kMemStart[k + 1];
                for (int mm = kMemStart[k]; mm < e2; mm++)
                {
                    int vi = kMem[mm];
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
                if (td.live[t] <= 0f) continue;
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
