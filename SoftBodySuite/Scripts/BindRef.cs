using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    // The follower bind exactly as it was written before it moved off the main thread and got its
    // faster searches: one garment, start to finish, over the snapshot a BindJob carries. It is
    // what the self-checks run the faster path against ('follower build' and friends), and what
    // the bench times as the old cost. Nothing here reads live state or Unity objects.
    public partial class MeshProxy
    {
        // the result of one bind, whichever path made it
        sealed class BindOut
        {
            public bool ok;                 // enough groups bound to build a follower
            public bool boneDead;           // failed, and no vert of the garment has a flesh bone at all
            public int lastFleshCand;
            public int nGlobal;
            public int[] gOfGlobal, gFirst; public Vector3[] gNormSum;
            public int[] whyG; public float[] distG; public int[] localOf;
            public int drivenCount;
            public Follower f;
            public readonly List<string> logs = new List<string>();
        }

        // ---- weld duplicate render verts (UV/normal seams) into groups ----
        static void WeldRef(Vector3[] pts, Vector3[] nrm, bool haveN, out int[] gOfGlobal, out List<int> gFirst, out List<Vector3> gNormSum)
        {
            Dictionary<long, int> cellMap = new Dictionary<long, int>();
            gOfGlobal = new int[pts.Length];
            gFirst = new List<int>();
            gNormSum = new List<Vector3>();
            for (int i = 0; i < pts.Length; i++)
            {
                Vector3 p = pts[i];
                long key = (((long)Mathf.RoundToInt(p.x * 20000f) & 0x1FFFFF) << 42)
                         | (((long)Mathf.RoundToInt(p.y * 20000f) & 0x1FFFFF) << 21)
                         | ((long)Mathf.RoundToInt(p.z * 20000f) & 0x1FFFFF);
                int gg;
                if (!cellMap.TryGetValue(key, out gg))
                { gg = gFirst.Count; cellMap[key] = gg; gFirst.Add(i); gNormSum.Add(Vector3.zero); }
                gOfGlobal[i] = gg;
                if (haveN) gNormSum[gg] += nrm[i];
            }
        }

        // One group's search for the bind: why it was or was not bound, its distance and its
        // triangle. Over the plain triangle grid.
        void BindSearchGroupRef(int gg, Vector3[] pts, List<int> gFirst, List<Vector3> gNormSum, Matrix4x4 toSrc,
                                Vector3 offSrc, Vector3 lo, Vector3 hi, float range, RemeshCage.TriGrid grid,
                                bool[] boneOkG, int[] whyG, float[] distG, int[] btG, Vector3[] barG)
        {
            distG[gg] = -1f;
            Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]) - offSrc;
            if (boneOkG != null && !boneOkG[gg]) { whyG[gg] = FD_BONE; return; }
            if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) { whyG[gg] = FD_FAR; return; }
            Vector3 ns = gNormSum[gg];
            Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
            int bt; Vector3 cp, bar; bool viaGate;
            if (!grid.NearestGatedWithin(q, nq, 0.35f, range * 1.25f, out bt, out cp, out bar, out viaGate))
            { whyG[gg] = FD_NOHIT; return; }
            float dist = (q - cp).magnitude;
            distG[gg] = dist;
            if (dist > range) { whyG[gg] = FD_RANGE; return; }
            whyG[gg] = FD_BOUND;
            btG[gg] = bt; barG[gg] = bar;
        }

        // the guard's per-group search, over the plain triangle grid
        void GuardSearchGroupRef(int gg, Vector3[] pts, List<int> gFirst, List<Vector3> gNormSum, Matrix4x4 toSrc,
                                 float reach, float sunk, RemeshCage.TriGrid grid, Vector3[] gPts, int[] gTris, Vector3[] bNormals,
                                 bool[] sWatch, bool[] sFix, int[] sA, int[] sB, int[] sC,
                                 float[] sSgn, float[] sH0, Vector3[] sBar)
        {
            Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]);           // true position, no zone offset
            Vector3 ns = gNormSum[gg];
            Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
            int bt; Vector3 cp, bar; bool via;
            bool watch = grid.NearestGatedWithin(q, nq, 0.35f, reach, out bt, out cp, out bar, out via)
                         && (q - cp).sqrMagnitude <= reach * reach;
            int a = -1, b = -1, c = -1; float sgn = 1f, h0 = 0f; bool fix = false;
            if (watch)
            {
                a = gTris[bt]; b = gTris[bt + 1]; c = gTris[bt + 2];
                Vector3 nr = Vector3.Cross(gPts[b] - gPts[a], gPts[c] - gPts[a]);
                if (nr.sqrMagnitude < 1e-14f) watch = false;
                else
                {
                    sgn = Vector3.Dot(nr, bNormals[a] + bNormals[b] + bNormals[c]) < 0f ? -1f : 1f;
                    nr = nr.normalized * sgn;
                    h0 = Vector3.Dot(q - cp, nr);
                    // Rests INSIDE this skin. Deeper than 1 cm it is usually not a layer over
                    // it at all (a sleeve over the chest), unless the user says the model
                    // itself sinks the cloth in that far: then it is lifted just above it.
                    fix = sunk > 0f && h0 < 0f && h0 >= -sunk;
                    if (h0 < -0.01f && !fix) watch = false;
                }
            }
            if (!watch) { a = -1; b = -1; c = -1; fix = false; h0 = 0f; }
            sWatch[gg] = watch; sFix[gg] = fix; sA[gg] = a; sB[gg] = b; sC[gg] = c;
            sSgn[gg] = sgn; sH0[gg] = h0; sBar[gg] = bar;
        }

        static long HashCellRef(Vector3 p, float cell, int dx, int dy, int dz)
        {
            long x = Mathf.FloorToInt(p.x / cell) + dx, y = Mathf.FloorToInt(p.y / cell) + dy, z = Mathf.FloorToInt(p.z / cell) + dz;
            return ((x & 0x1FFFFF) << 42) | ((y & 0x1FFFFF) << 21) | (z & 0x1FFFFF);
        }

        // which groups sit further than floatDist from the real skin, by a hash of the body verts
        bool[] OffSkinFlagsRef(Follower f, Matrix4x4 toSrc, Vector3[] pts, Vector3[] body, float floatDist)
        {
            int G = f.gRep.Length;
            bool[] far = new bool[G];
            float cell = Mathf.Max(0.004f, floatDist);
            float c2 = cell * cell;
            Dictionary<long, List<int>> grid = new Dictionary<long, List<int>>();
            for (int i = 0; i < body.Length; i++)
            {
                long k = HashCellRef(body[i], cell, 0, 0, 0);
                List<int> l;
                if (!grid.TryGetValue(k, out l)) { l = new List<int>(8); grid[k] = l; }
                l.Add(i);
            }
            for (int g = 0; g < G; g++)
            {
                Vector3 q = toSrc.MultiplyPoint3x4(pts[f.gRep[g]]);
                bool near = false;
                for (int dx = -1; dx <= 1 && !near; dx++)
                    for (int dy = -1; dy <= 1 && !near; dy++)
                        for (int dz = -1; dz <= 1 && !near; dz++)
                        {
                            List<int> l;
                            if (!grid.TryGetValue(HashCellRef(q, cell, dx, dy, dz), out l)) continue;
                            for (int j = 0; j < l.Count; j++)
                                if ((body[l[j]] - q).sqrMagnitude <= c2) { near = true; break; }
                        }
                far[g] = !near;
            }
            return far;
        }

        // The skin guard's bind, as written before: the guard grid is the plain triangle grid.
        void BuildSkinGuardRef(BindJob J, BindOut O, Follower f, string meshName, Matrix4x4 toSrc, Vector3[] pts, int[] gOfGlobal,
                               List<int> gFirst, List<Vector3> gNormSum, int[] localOf, int[] tris,
                               RemeshCage.TriGrid guardG, Vector3[] gPts, int[] gTris)
        {
            f.kRep = null;
            if (guardG == null) return;
            float reach = Mathf.Clamp(J.guardReach, 0.005f, 0.3f);
            float sunk = Mathf.Clamp(J.guardSunk, 0f, 0.1f);
            int nSunk = 0, nWatch = 0;
            int nGlobal = gFirst.Count;
            // Glue weld groups joined by an edge shorter than GUARD_WELD into one guard group:
            // seams with verts 0.14 mm apart were bound to different skin triangles at a fold,
            // pushed in two directions, and that sliver stretched 85-160x.
            int[] par = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) par[i] = i;
            float w2 = GUARD_WELD * GUARD_WELD;
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int va = tris[t + e], vb = tris[t + (e + 1) % 3];
                    int ga = gOfGlobal[va], gb = gOfGlobal[vb];
                    if (ga == gb) continue;
                    if (toSrc.MultiplyVector(pts[va] - pts[vb]).sqrMagnitude > w2) continue;
                    int ra = UfFind(par, ga), rb = UfFind(par, gb);
                    if (ra != rb) par[ra] = rb;
                }
            int[] kOf = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) kOf[i] = -1;
            List<int> rp = new List<int>(), ta = new List<int>(), tb = new List<int>(), tc = new List<int>();
            List<Vector3> br = new List<Vector3>();
            List<float> sg = new List<float>(), rs = new List<float>();
            List<bool> fx = new List<bool>();
            long tGuard = SoftBodySuite.Field.FieldDiag.Stamp();
            bool[] gRoot = new bool[nGlobal];
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (UfFind(par, gg) != gg) continue;   // bound once, by its root
                int lg = localOf[gg];
                if (lg >= 0 && f.gIsl != null && f.gIsl[lg] >= 0) continue;   // rigid piece: has its own motion
                gRoot[gg] = true;
            }
            bool[] sWatch = new bool[nGlobal], sFix = new bool[nGlobal];
            int[] sA = new int[nGlobal], sB = new int[nGlobal], sC = new int[nGlobal];
            float[] sSgn = new float[nGlobal], sH0 = new float[nGlobal];
            Vector3[] sBar = new Vector3[nGlobal];
            for (int gg = 0; gg < nGlobal; gg++)
                if (gRoot[gg])
                    GuardSearchGroupRef(gg, pts, gFirst, gNormSum, toSrc, reach, sunk, guardG, gPts, gTris, J.bNormals, sWatch, sFix, sA, sB, sC, sSgn, sH0, sBar);
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (!gRoot[gg]) continue;
                bool watch = sWatch[gg], fix = sFix[gg];
                float h0 = sH0[gg];
                if (fix) nSunk++;
                if (watch) nWatch++;
                kOf[gg] = rp.Count;
                rp.Add(gFirst[gg]); ta.Add(sA[gg]); tb.Add(sB[gg]); tc.Add(sC[gg]); br.Add(sBar[gg]); sg.Add(sSgn[gg]);
                rs.Add(fix ? GUARD_LIFT : h0); fx.Add(fix);
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.guard", tGuard);
            for (int gg = 0; gg < nGlobal; gg++) kOf[gg] = kOf[UfFind(par, gg)];
            int K = rp.Count;
            if (K == 0 || nWatch == 0) return;
            int[] cnt = new int[K];
            for (int i = 0; i < pts.Length; i++) { int k = kOf[gOfGlobal[i]]; if (k >= 0) cnt[k]++; }
            f.kMemStart = new int[K + 1];
            for (int k = 0; k < K; k++) f.kMemStart[k + 1] = f.kMemStart[k] + cnt[k];
            f.kMem = new int[f.kMemStart[K]];
            int[] cur = new int[K];
            for (int i = 0; i < pts.Length; i++) { int k = kOf[gOfGlobal[i]]; if (k >= 0) f.kMem[f.kMemStart[k] + cur[k]++] = i; }
            List<int>[] adj = new List<int>[K];
            for (int k = 0; k < K; k++) adj[k] = new List<int>(6);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int ka = kOf[gOfGlobal[tris[t]]], kb = kOf[gOfGlobal[tris[t + 1]]], kc = kOf[gOfGlobal[tris[t + 2]]];
                if (ka >= 0 && kb >= 0 && ka != kb && !adj[ka].Contains(kb)) { adj[ka].Add(kb); adj[kb].Add(ka); }
                if (kb >= 0 && kc >= 0 && kb != kc && !adj[kb].Contains(kc)) { adj[kb].Add(kc); adj[kc].Add(kb); }
                if (ka >= 0 && kc >= 0 && ka != kc && !adj[ka].Contains(kc)) { adj[ka].Add(kc); adj[kc].Add(ka); }
            }
            f.kAdj = new int[K][];
            f.kAdjLen = new float[K][];
            for (int k = 0; k < K; k++)
            {
                f.kAdj[k] = adj[k].ToArray();
                f.kAdjLen[k] = new float[f.kAdj[k].Length];
                for (int j = 0; j < f.kAdj[k].Length; j++)   // Source space: the units pushes are measured in
                    f.kAdjLen[k][j] = toSrc.MultiplyVector(pts[rp[k]] - pts[rp[f.kAdj[k][j]]]).magnitude;
            }
            f.kHeap = new MinHeap(256);
            f.kTA = ta.ToArray(); f.kTB = tb.ToArray(); f.kTC = tc.ToArray();
            f.kBar = br.ToArray(); f.kSign = sg.ToArray(); f.kRest = rs.ToArray(); f.kFix = fx.ToArray();
            f.kCorr = new Vector3[K]; f.kCorr2 = new Vector3[K]; f.kNl = new Vector3[K]; f.kNs = new Vector3[K]; f.kNeed = new float[K];
            f.kSeed = new int[K];
            f.kWatched = nWatch;
            f.kAnyFix = nSunk > 0;   // nSunk counts exactly the true entries of kFix
            f.kRep = rp.ToArray();
            if (J.tightFit) BuildTightFit(f, toSrc, pts, gPts, J.tightReach, J.tightGap, O.logs);
            O.logs.Add("[FollowDiag] '" + meshName + "' skin guard watches " + nWatch + " groups (+" + (K - nWatch) + " that only carry its falloff) of " + nGlobal
                + " (within " + (reach * 1000f).ToString("0") + "mm of the skin, seams under "
                + (GUARD_WELD * 1000f).ToString("0") + "mm glued"
                + (sunk > 0f ? ", " + nSunk + " sunk up to " + (sunk * 1000f).ToString("0") + "mm will be lifted" : "") + ")");
        }

        // The whole bind compute as it was: weld, search, fill, build, islands, guard, seam, wrap.
        // gridRef / guardRef are the plain triangle grids over the job's points (null guardRef = no guard).
        BindOut BindComputeRef(BindJob J, RemeshCage.TriGrid gridRef, RemeshCage.TriGrid guardRef)
        {
            BindOut O = new BindOut();
            Vector3[] pts = J.pts, nrm = J.nrm;
            bool haveN = J.haveN;
            Matrix4x4 toSrc = J.toSrc;
            Vector3 offSrc = J.offSrc;
            float range = J.range;
            bool whole = J.whole;
            long tw = SoftBodySuite.Field.FieldDiag.Stamp();
            int[] gOfGlobal; List<int> gFirst; List<Vector3> gNormSum;
            WeldRef(pts, nrm, haveN, out gOfGlobal, out gFirst, out gNormSum);
            Vector3 bMin = J.bindPts[0], bMax = bMin;
            for (int i = 1; i < J.bindPts.Length; i++)
            { bMin = Vector3.Min(bMin, J.bindPts[i]); bMax = Vector3.Max(bMax, J.bindPts[i]); }
            Vector3 lo = bMin - Vector3.one * range, hi = bMax + Vector3.one * range;
            int nGlobal = gFirst.Count;
            O.nGlobal = nGlobal; O.gOfGlobal = gOfGlobal;
            int[] localOf = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) localOf[i] = -1;
            List<int> rep = new List<int>(), A = new List<int>(), B = new List<int>(), C = new List<int>();
            List<float> WA = new List<float>(), WB = new List<float>(), WC = new List<float>(), FF = new List<float>();
            bool[] boneOkG = null;
            if (J.okVert != null)
            {
                boneOkG = new bool[nGlobal];
                for (int i = 0; i < J.okVert.Length; i++) if (J.okVert[i]) boneOkG[gOfGlobal[i]] = true;
            }
            if (boneOkG != null)
            {
                int okN = 0;
                for (int gg = 0; gg < nGlobal; gg++) if (boneOkG[gg]) okN++;
                FleshStage(J, O, pts, toSrc, gOfGlobal, gFirst.ToArray(), boneOkG);
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.weld", tw);
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            int[] whyG = new int[nGlobal];
            float[] distG = new float[nGlobal];
            int[] btG = new int[nGlobal];
            Vector3[] barG = new Vector3[nGlobal];
            for (int gg = 0; gg < nGlobal; gg++)
                BindSearchGroupRef(gg, pts, gFirst, gNormSum, toSrc, offSrc, lo, hi, range, gridRef, boneOkG, whyG, distG, btG, barG);
            int[] bindTris = J.bindTris;
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (whyG[gg] != FD_BOUND) continue;
                int bt = btG[gg]; Vector3 bar = barG[gg];
                float u = Mathf.Clamp01((distG[gg] - range * 0.5f) / (range * 0.5f));
                float fall = 1f - u * u * (3f - 2f * u);   // 1 inside half-range, smooth to 0 at range
                localOf[gg] = rep.Count;
                rep.Add(gFirst[gg]);
                A.Add(bindTris[bt]); B.Add(bindTris[bt + 1]); C.Add(bindTris[bt + 2]);
                WA.Add(bar.x); WB.Add(bar.y); WC.Add(bar.z); FF.Add(fall);
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.search", tw);
            O.whyG = whyG; O.distG = distG; O.gFirst = gFirst.ToArray(); O.gNormSum = gNormSum.ToArray(); O.localOf = localOf;
            if (rep.Count < 8)
            {
                bool boneDead = false;
                if (boneOkG != null && O.lastFleshCand == 0)
                {
                    boneDead = true;
                    for (int gg = 0; gg < boneOkG.Length; gg++) if (boneOkG[gg]) { boneDead = false; break; }
                }
                O.boneDead = boneDead;
                return O;
            }
            int drivenCount = rep.Count;
            O.drivenCount = drivenCount;

            // ---- VALLEY-GAP INFILL ----
            List<bool> FILL = new List<bool>();
            for (int i = 0; i < drivenCount; i++) FILL.Add(false);
            {
                List<int>[] adjG = new List<int>[nGlobal];
                for (int i = 0; i < nGlobal; i++) adjG[i] = new List<int>(6);
                int[] tris0 = J.tris0;
                for (int t = 0; t + 2 < tris0.Length; t += 3)
                {
                    int ga = gOfGlobal[tris0[t]], gb = gOfGlobal[tris0[t + 1]], gc = gOfGlobal[tris0[t + 2]];
                    if (ga != gb && !adjG[ga].Contains(gb)) { adjG[ga].Add(gb); adjG[gb].Add(ga); }
                    if (gb != gc && !adjG[gb].Contains(gc)) { adjG[gb].Add(gc); adjG[gc].Add(gb); }
                    if (ga != gc && !adjG[ga].Contains(gc)) { adjG[ga].Add(gc); adjG[gc].Add(ga); }
                }
                int fillMax = J.haveSettings ? Mathf.Max(0, J.fillMax) : 600;
                int anchorMin = J.haveSettings ? Mathf.Max(1, J.anchorMin) : 150;

                int[] drvComp = new int[nGlobal];
                for (int i = 0; i < nGlobal; i++) drvComp[i] = -1;
                List<int> drvSize = new List<int>();
                List<int> stack = new List<int>();
                for (int s0 = 0; s0 < nGlobal; s0++)
                {
                    if (drvComp[s0] >= 0 || localOf[s0] < 0) continue;
                    int id = drvSize.Count; drvSize.Add(0);
                    stack.Clear(); stack.Add(s0); drvComp[s0] = id;
                    while (stack.Count > 0)
                    {
                        int g0 = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                        drvSize[id]++;
                        List<int> nb = adjG[g0];
                        for (int j = 0; j < nb.Count; j++)
                            if (localOf[nb[j]] >= 0 && drvComp[nb[j]] < 0) { drvComp[nb[j]] = id; stack.Add(nb[j]); }
                    }
                }

                bool[] seen = new bool[nGlobal];
                List<int> comp = new List<int>();
                for (int s0 = 0; s0 < nGlobal; s0++)
                {
                    if (seen[s0] || localOf[s0] >= 0) continue;
                    comp.Clear(); stack.Clear(); stack.Add(s0); seen[s0] = true;
                    int anchoredTouch = 0;
                    while (stack.Count > 0)
                    {
                        int g0 = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                        comp.Add(g0);
                        List<int> nb = adjG[g0];
                        for (int j = 0; j < nb.Count; j++)
                        {
                            int b0 = nb[j];
                            if (localOf[b0] >= 0)
                            { if (drvSize[drvComp[b0]] >= anchorMin) anchoredTouch++; continue; }
                            if (!seen[b0]) { seen[b0] = true; stack.Add(b0); }
                        }
                    }
                    if (fillMax > 0 && comp.Count <= fillMax && anchoredTouch >= 6 && anchoredTouch * 6 >= comp.Count)
                        for (int j = 0; j < comp.Count; j++)
                        {
                            localOf[comp[j]] = rep.Count;
                            rep.Add(gFirst[comp[j]]);
                            A.Add(0); B.Add(0); C.Add(0);
                            WA.Add(0f); WB.Add(0f); WC.Add(0f); FF.Add(0f);
                            FILL.Add(true);
                        }
                }
            }

            Follower f = new Follower(); f.nameC = J.name;
            int G = rep.Count;
            f.whole = whole;
            f.gRep = rep.ToArray(); f.gA = A.ToArray(); f.gB = B.ToArray(); f.gC = C.ToArray();
            f.gwA = WA.ToArray(); f.gwB = WB.ToArray(); f.gwC = WC.ToArray(); f.gFall = FF.ToArray();
            f.verts = new Vector3[pts.Length];
            f.gDisp = new Vector3[G]; f.gDisp2 = new Vector3[G];
            f.gNrm = new Vector3[G]; f.gProt = new float[G]; f.gDnRaw = new float[G];
            f.gIsFill = FILL.ToArray();
            f.hasFill = G > drivenCount;
            f.fillStart = drivenCount;   // fill groups were appended after every driven one
            for (int gg = 0; gg < nGlobal; gg++)
                if (localOf[gg] >= 0 && f.gIsFill[localOf[gg]]) whyG[gg] = FD_FILL;

            // Wrap offsets
            f.gOff = new Vector3[G];
            f.gOffRest = new Vector3[G];
            Vector3[] refN = J.refN;
            Vector3[] bindPts = J.bindPts;
            for (int g2 = 0; g2 < G; g2++)
            {
                if (f.gIsFill[g2]) continue;   // fill groups have no binding to measure
                Vector3 q2 = toSrc.MultiplyPoint3x4(pts[f.gRep[g2]]);
                Vector3 A3 = bindPts[f.gA[g2]], B3 = bindPts[f.gB[g2]], C3 = bindPts[f.gC[g2]];
                Vector3 cpB = A3 * f.gwA[g2] + B3 * f.gwB[g2] + C3 * f.gwC[g2];
                Vector3 e1, e2, n3;
                TriFrame(A3, B3, C3, out e1, out e2, out n3);
                if (Vector3.Dot(n3, refN[f.gA[g2]] + refN[f.gB[g2]] + refN[f.gC[g2]]) < 0f) { n3 = -n3; e2 = -e2; }
                Vector3 d3 = q2 - cpB;
                f.gOffRest[g2] = d3;
                f.gOff[g2] = new Vector3(Vector3.Dot(d3, e1), Vector3.Dot(d3, e2), Vector3.Dot(d3, n3));
            }

            // members CSR (driven groups only)
            int[] cnt = new int[G];
            for (int i = 0; i < pts.Length; i++) { int lg = localOf[gOfGlobal[i]]; if (lg >= 0) cnt[lg]++; }
            f.gMemStart = new int[G + 1];
            for (int g2 = 0; g2 < G; g2++) f.gMemStart[g2 + 1] = f.gMemStart[g2] + cnt[g2];
            f.gMem = new int[f.gMemStart[G]];
            int[] cur = new int[G];
            for (int i = 0; i < pts.Length; i++)
            {
                int lg = localOf[gOfGlobal[i]];
                if (lg >= 0) f.gMem[f.gMemStart[lg] + cur[lg]++] = i;
            }

            // adjacency among driven groups + boundary detection (edge into undriven territory)
            List<int>[] adj = new List<int>[G];
            for (int g2 = 0; g2 < G; g2++) adj[g2] = new List<int>(6);
            bool[] boundary = new bool[G];
            int[] tris = J.tris0;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int la = localOf[gOfGlobal[tris[t]]], lb = localOf[gOfGlobal[tris[t + 1]]], lc = localOf[gOfGlobal[tris[t + 2]]];
                if (la >= 0 && lb >= 0 && la != lb && !adj[la].Contains(lb)) { adj[la].Add(lb); adj[lb].Add(la); }
                if (lb >= 0 && lc >= 0 && lb != lc && !adj[lb].Contains(lc)) { adj[lb].Add(lc); adj[lc].Add(lb); }
                if (la >= 0 && lc >= 0 && la != lc && !adj[la].Contains(lc)) { adj[la].Add(lc); adj[lc].Add(la); }
                if (la >= 0 && (lb < 0 || lc < 0)) boundary[la] = true;
                if (lb >= 0 && (la < 0 || lc < 0)) boundary[lb] = true;
                if (lc >= 0 && (la < 0 || lb < 0)) boundary[lc] = true;
            }
            f.gAdj = new int[G][];
            for (int g2 = 0; g2 < G; g2++) f.gAdj[g2] = adj[g2].ToArray();
            f.gInv1 = new float[G]; f.gInvH = new float[G];
            for (int g2 = 0; g2 < G; g2++)
            {
                int nAdj = f.gAdj[g2].Length;
                f.gInv1[g2] = 1f / nAdj;
                f.gInvH[g2] = 0.5f / nAdj;
            }
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            bool[] off = !J.haveSettings ? null : (J.body != null ? OffSkinFlagsRef(f, toSrc, pts, J.body, J.floatDist) : new bool[G]);
            FindFloatingIslands(f, J.name, off, J.haveSettings, J.floatDist, O.logs);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.islands", tw);
            f.allRigid = f.islN > 0;
            for (int g2 = 0; g2 < f.gRep.Length && f.allRigid; g2++)
                if (!f.gIsFill[g2] && f.gIsl[g2] < 0) f.allRigid = false;
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            if (J.haveSettings)
                BuildSkinGuardRef(J, O, f, J.name, toSrc, pts, gOfGlobal, gFirst, gNormSum, localOf, tris, guardRef, J.guardPtsFor, J.guardTrisFor);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.guard", tw);

            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            BuildSeam(f, pts, boundary);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.seam", tw);
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            BuildWrapTris(f, drivenCount);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.wrap", tw);
            O.f = f; O.ok = true;
            return O;
        }

        // seam field: multi-source Dijkstra from the driven-area boundary (mirrors the main
        // mesh's painted<->unpainted seam machinery, reusing the same sliders)
        void BuildSeam(Follower f, Vector3[] pts, bool[] boundary)
        {
            int G = f.gRep.Length;
            f.gSeam = new float[G];
            for (int g2 = 0; g2 < G; g2++) f.gSeam[g2] = float.MaxValue;
            MinHeap heap = new MinHeap(G);
            for (int g2 = 0; g2 < G; g2++)
                if (boundary[g2] || (!f.gIsFill[g2] && f.gFall[g2] < 0.5f)) { f.gSeam[g2] = 0f; heap.Push(0f, g2); }
            while (heap.Count > 0)
            {
                float d2; int a2; heap.Pop(out d2, out a2);
                if (d2 > f.gSeam[a2] || d2 > SEAM_MAXR) continue;
                Vector3 pa = pts[f.gRep[a2]];
                int[] nb = f.gAdj[a2];
                for (int j = 0; j < nb.Length; j++)
                {
                    int b2 = nb[j];
                    float nd = d2 + (pa - pts[f.gRep[b2]]).magnitude;
                    if (nd < f.gSeam[b2]) { f.gSeam[b2] = nd; if (nd <= SEAM_MAXR) heap.Push(nd, b2); }
                }
            }
            List<int> band = new List<int>();
            for (int g2 = 0; g2 < G; g2++) if (f.gSeam[g2] <= SEAM_MAXR) band.Add(g2);
            f.gBand = band.ToArray();
            float[] gs = f.gSeam;
            System.Array.Sort(f.gBand, delegate (int x, int y) { return gs[x].CompareTo(gs[y]); });
        }
    }
}
