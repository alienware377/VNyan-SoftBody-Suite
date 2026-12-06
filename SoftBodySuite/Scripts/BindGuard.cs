using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    // The second half of the follower bind: floating islands, the skin guard's bind, and the
    // comparison of the faster bind with the old one (see JelloBind.cs, BindRef.cs).
    public partial class MeshProxy
    {
        // ---- floating islands ----
        // Which groups sit further than floatDist from the real skin (the whole body render
        // mesh, clean pose), not from the bound triangle. The first version measured the
        // bound triangle, and in cage mode that is the painted region only, so a top
        // lying right on the ribcage read as "100% off-body" and was frozen solid along
        // with the bow. Nearest body vert, via a hash grid of cell = floatDist: within
        // half an edge of the true surface distance, which is plenty against 20 mm.
        static readonly int[] NearOrder = MakeNearOrder();

        // the 27 neighbour offsets, own cell first, then faces, edges, corners
        static int[] MakeNearOrder()
        {
            List<int> o = new List<int>();
            for (int pass = 0; pass <= 3; pass++)
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            int nz = (dx != 0 ? 1 : 0) + (dy != 0 ? 1 : 0) + (dz != 0 ? 1 : 0);
                            if (nz == pass) { o.Add(dx); o.Add(dy); o.Add(dz); }
                        }
            return o.ToArray();
        }

        // The result is a yes or no per group (is any body vert within one cell's distance), so
        // the order the cells are searched in changes nothing: own cell first, and cells that
        // cannot reach the vert (by their distance from it) not at all. The body verts sit in a
        // flat table of cells instead of a Dictionary of Lists.
        static bool[] OffSkinFlags(Follower f, Matrix4x4 toSrc, Vector3[] pts, Vector3[] body, float floatDist)
        {
            int G = f.gRep.Length;
            bool[] far = new bool[G];
            float cell = Mathf.Max(0.004f, floatDist);
            float c2 = cell * cell;
            int n = body.Length;
            int size = 64; while (size < n * 2) size <<= 1;
            int mask = size - 1;
            long[] keys = new long[size]; int[] slot = new int[size];
            int[] cellOf = new int[n];
            int cells = 0;
            for (int i = 0; i < n; i++)
            {
                long k = HashCellRef(body[i], cell, 0, 0, 0);
                int s = (int)((ulong)k * 11400714819323198485UL >> 32) & mask;
                for (; ; )
                {
                    int v = slot[s];
                    if (v == 0) { slot[s] = ++cells; keys[s] = k; cellOf[i] = cells - 1; break; }
                    if (keys[s] == k) { cellOf[i] = v - 1; break; }
                    s = (s + 1) & mask;
                }
            }
            int[] cStart = new int[cells + 1];
            for (int i = 0; i < n; i++) cStart[cellOf[i] + 1]++;
            for (int c = 0; c < cells; c++) cStart[c + 1] += cStart[c];
            int[] items = new int[n];
            int[] fillAt = new int[cells];
            for (int i = 0; i < n; i++) { int c = cellOf[i]; items[cStart[c] + fillAt[c]++] = i; }
            int[] order = NearOrder;
            float limit = c2 * 1.002f + 1e-12f;
            for (int g = 0; g < G; g++)
            {
                Vector3 q = toSrc.MultiplyPoint3x4(pts[f.gRep[g]]);
                float qx = q.x / cell, qy = q.y / cell, qz = q.z / cell;
                float fx = qx - Mathf.FloorToInt(qx), fy = qy - Mathf.FloorToInt(qy), fz = qz - Mathf.FloorToInt(qz);
                bool near = false;
                for (int o = 0; o < order.Length && !near; o += 3)
                {
                    int dx = order[o], dy = order[o + 1], dz = order[o + 2];
                    float ex = dx == 0 ? 0f : (dx < 0 ? fx : 1f - fx);
                    float ey = dy == 0 ? 0f : (dy < 0 ? fy : 1f - fy);
                    float ez = dz == 0 ? 0f : (dz < 0 ? fz : 1f - fz);
                    ex = ex * cell - 0.002f * cell; ey = ey * cell - 0.002f * cell; ez = ez * cell - 0.002f * cell;
                    float lb = 0f;
                    if (ex > 0f) lb += ex * ex;
                    if (ey > 0f) lb += ey * ey;
                    if (ez > 0f) lb += ez * ez;
                    if (lb > limit) continue;
                    long k = HashCellRef(q, cell, dx, dy, dz);
                    int s = (int)((ulong)k * 11400714819323198485UL >> 32) & mask;
                    int cid = -1;
                    for (; ; )
                    {
                        int v = slot[s];
                        if (v == 0) break;
                        if (keys[s] == k) { cid = v - 1; break; }
                        s = (s + 1) & mask;
                    }
                    if (cid < 0) continue;
                    for (int j = cStart[cid]; j < cStart[cid + 1]; j++)
                        if ((body[items[j]] - q).sqrMagnitude <= c2) { near = true; break; }
                }
                far[g] = !near;
            }
            return far;
        }

        // 'follower offskin': every group's flag made again with the Dictionary of Lists, compared. The
        // first 3 binds of a session.
        static int offChecks;
        public static int dbgOffBad;
        void OffSkinCheck(Follower f, Matrix4x4 toSrc, Vector3[] pts, Vector3[] body, float floatDist, bool[] got)
        {
            offChecks++;
            bool[] want = OffSkinFlagsRef(f, toSrc, pts, body, floatDist);
            int bad = 0;
            for (int g = 0; g < want.Length; g++) if (want[g] != got[g]) bad++;
            dbgOffBad += bad;
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'follower offskin': " + bad + " of " + want.Length + " differ (largest "
                + (bad == 0 ? "0" : "?") + " m)");
        }

        void FindFloatingIslands(Follower f, string meshName, bool[] offSkin, bool haveSettings, float floatDist, List<string> logs)
        {
            f.gIsl = null; f.islN = 0; f.islQ = null; f.islMem = null; f.islBin = null;
            if (!haveSettings) return;
            float floatD = Mathf.Max(0.001f, floatDist);
            int G = f.gRep.Length;
            int[] isl = new int[G];
            for (int g = 0; g < G; g++) isl[g] = -1;
            List<int> stack = new List<int>(), members = new List<int>();
            int id = 0; int rigidGroups = 0;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int[] tmp = new int[G];
            for (int g = 0; g < G; g++) tmp[g] = -2;
            for (int s0 = 0; s0 < G; s0++)
            {
                if (tmp[s0] != -2) continue;
                members.Clear(); stack.Clear(); stack.Add(s0); tmp[s0] = -3;
                while (stack.Count > 0)
                {
                    int a = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                    members.Add(a);
                    int[] nb = f.gAdj[a];
                    for (int j = 0; j < nb.Length; j++) if (tmp[nb[j]] == -2) { tmp[nb[j]] = -3; stack.Add(nb[j]); }
                }
                int far = 0, real = 0;
                for (int j = 0; j < members.Count; j++)
                {
                    int g = members[j];
                    if (f.gIsFill[g]) continue;
                    real++;
                    if (offSkin != null ? offSkin[g] : f.gOffRest[g].magnitude > floatD) far++;
                }
                // floating = most of the piece hangs off the body, and big enough to fit
                bool floating = real >= 8 && far * 10 >= real * 6;
                for (int j = 0; j < members.Count; j++) tmp[members[j]] = -1;
                if (!floating) continue;
                for (int j = 0; j < members.Count; j++) isl[members[j]] = id;
                rigidGroups += members.Count;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(members.Count).Append(" groups (").Append(far * 100 / Mathf.Max(1, real)).Append("% off-body)");
                id++;
            }
            if (id == 0) return;
            f.gIsl = isl; f.islN = id;
            // each island's groups in ascending order: the fit used to scan every group of
            // the garment once per island (3 sweeps each); same order = same sums
            int[] cnt = new int[id];
            for (int g = 0; g < G; g++) if (isl[g] >= 0) cnt[isl[g]]++;
            f.islMem = new int[id][];
            for (int k = 0; k < id; k++) f.islMem[k] = new int[cnt[k]];
            for (int k = 0; k < id; k++) cnt[k] = 0;
            for (int g = 0; g < G; g++) if (isl[g] >= 0) f.islMem[isl[g]][cnt[isl[g]]++] = g;
            f.islBin = IslandBins(f.islMem);
            f.islQ = new Quaternion[id];
            for (int i = 0; i < id; i++) f.islQ[i] = Quaternion.identity;
            logs.Add("[FollowDiag] '" + meshName + "' " + id + " floating piece(s) will move rigidly (beyond "
                + (floatD * 1000f).ToString("0") + "mm): " + sb.ToString());
        }

        // =====================================================================
        // SKIN GUARD: the bind half (see ApplySkinGuard for what it does every frame)
        // =====================================================================
        static int UfFind(int[] par, int x)
        {
            while (par[x] != x) { par[x] = par[par[x]]; x = par[x]; }
            return x;
        }

        // One guard group's search against the skin: whether it is watched, its skin triangle,
        // barycentric weights, side and rest height.
        static void GuardSearchGroup(int gg, Vector3[] pts, int[] gFirst, Vector3[] gNormSum, Matrix4x4 toSrc,
                                     float reach, float sunk, BindGrid grid, Vector3[] gPts, int[] gTris, Vector3[] bNormals, ref int hint,
                                     bool[] sWatch, bool[] sFix, int[] sA, int[] sB, int[] sC, float[] sSgn, float[] sH0, Vector3[] sBar)
        {
            Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]);           // true position, no zone offset
            Vector3 ns = gNormSum[gg];
            Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
            int bt; Vector3 cp, bar; bool via;
            bool found = grid.NearestGatedWithin(q, nq, 0.35f, reach, hint, out bt, out cp, out bar, out via);
            if (found) hint = bt;
            bool watch = found && (q - cp).sqrMagnitude <= reach * reach;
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

        // 'follower guard': a sample of the groups (every 16th root) searched again the old way
        // (same registration, same points) and compared with what the faster search stored.
        // The first 3 binds of a session.
        static int guardChecks;
        static void GuardCheck(int nGlobal, bool[] gRoot, Vector3[] pts, int[] gFirst, Vector3[] gNormSum,
                               Matrix4x4 toSrc, float reach, float sunk, BindGrid grid, Vector3[] gPts, int[] gTris, Vector3[] bNormals,
                               bool[] sWatch, bool[] sFix, int[] sA, int[] sB, int[] sC, float[] sSgn, float[] sH0, Vector3[] sBar)
        {
            guardChecks++;
            int n = 0, bad = 0, seen = 0;
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (!gRoot[gg] || (seen++ & 15) != 0) continue;
                n++;
                Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]);
                Vector3 ns = gNormSum[gg];
                Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
                int bt; Vector3 cp, bar; bool via;
                bool watch = grid.NearestGatedWithinRef(q, nq, 0.35f, reach, out bt, out cp, out bar, out via)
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
                        fix = sunk > 0f && h0 < 0f && h0 >= -sunk;
                        if (h0 < -0.01f && !fix) watch = false;
                    }
                }
                if (!watch) { a = -1; b = -1; c = -1; fix = false; h0 = 0f; }
                bool same = watch == sWatch[gg] && fix == sFix[gg] && a == sA[gg] && b == sB[gg] && c == sC[gg]
                    && sgn == sSgn[gg] && h0 == sH0[gg]
                    && bar.x == sBar[gg].x && bar.y == sBar[gg].y && bar.z == sBar[gg].z;
                if (!same) bad++;
            }
            dbgGuardBad += bad;
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'follower guard': " + bad + " of " + n + " differ (largest "
                + (bad == 0 ? "0" : "?") + " m)");
        }

        // The grid over the body the skin guard searches (the old EnsureGuardGrid): made from the
        // job's clean body and normals when the last one is 2 s old.
        void MakeGuardState(BindJob J)
        {
            GuardState gs = J.gstate;
            Vector3[] gPts = J.body; int[] gTris = J.guardTrisIn; Vector3[] bn = J.bNormals;
            int nt = gTris.Length / 3;
            Vector3[] tn = new Vector3[nt];
            for (int t = 0; t < nt; t++)
            {
                Vector3 sN = bn[gTris[t * 3]] + bn[gTris[t * 3 + 1]] + bn[gTris[t * 3 + 2]];
                float m = sN.magnitude;
                tn[t] = m > 1e-9f ? sN / m : Vector3.up;
            }
            gs.pts = gPts; gs.tris = gTris;
            gs.grid = new BindGrid(gPts, gTris, 0.02f);
            gs.grid.SetNormals(tn);
            if (J.fullCheck)
            {
                gs.refGrid = new RemeshCage.TriGrid(gPts, gTris, 0.02f);
                gs.refGrid.triNormals = tn;
            }
        }

        void BuildSkinGuard(BindJob J, BindOut O, Follower f, Matrix4x4 toSrc, Vector3[] pts, int[] localOf, int[] tris)
        {
            f.kRep = null;
            long tg = SoftBodySuite.Field.FieldDiag.Stamp();
            if (J.guardRebuild) MakeGuardState(J);
            SoftBodySuite.Field.FieldDiag.Lap(ref tg, "m.bind.g.grid");
            GuardState gs = J.gstate;
            J.guardPtsFor = gs.pts; J.guardTrisFor = gs.tris;
            string meshName = J.name;
            float reach = Mathf.Clamp(J.guardReach, 0.005f, 0.3f);
            float sunk = Mathf.Clamp(J.guardSunk, 0f, 0.1f);
            int nSunk = 0, nWatch = 0;
            int nGlobal = J.nGlobal; int[] gOfGlobal = J.gOfGlobal, gFirst = J.gFirst; Vector3[] gNormSum = J.gNormSum;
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
            SoftBodySuite.Field.FieldDiag.Lap(ref tg, "m.bind.g.weld");
            int[] kOf = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) kOf[i] = -1;
            bool[] gRoot = new bool[nGlobal];
            int nRoot = 0;
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (UfFind(par, gg) != gg) continue;   // bound once, by its root
                int lg = localOf[gg];
                if (lg >= 0 && f.gIsl != null && f.gIsl[lg] >= 0) continue;   // rigid piece: has its own motion
                gRoot[gg] = true; nRoot++;
            }
            bool[] sWatch = new bool[nGlobal], sFix = new bool[nGlobal];
            int[] sA = new int[nGlobal], sB = new int[nGlobal], sC = new int[nGlobal];
            float[] sSgn = new float[nGlobal], sH0 = new float[nGlobal];
            Vector3[] sBar = new Vector3[nGlobal];
            BindGrid grid = gs.grid;
            int hintG = -1;
            for (int gg = 0; gg < nGlobal; gg++)
                if (gRoot[gg])
                    GuardSearchGroup(gg, pts, gFirst, gNormSum, toSrc, reach, sunk, grid, gs.pts, gs.tris, J.bNormals, ref hintG, sWatch, sFix, sA, sB, sC, sSgn, sH0, sBar);
            SoftBodySuite.Field.FieldDiag.Lap(ref tg, "m.bind.g.search");
            if (guardChecks < 3) GuardCheck(nGlobal, gRoot, pts, gFirst, gNormSum, toSrc, reach, sunk, grid, gs.pts, gs.tris, J.bNormals, sWatch, sFix, sA, sB, sC, sSgn, sH0, sBar);
            int K = nRoot;
            int[] rp = new int[K], ta = new int[K], tb = new int[K], tc = new int[K];
            Vector3[] br = new Vector3[K];
            float[] sg = new float[K], rs = new float[K];
            bool[] fx = new bool[K];
            int kk = 0;
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (!gRoot[gg]) continue;
                bool watch = sWatch[gg], fix = sFix[gg];
                float h0 = sH0[gg];
                if (fix) nSunk++;
                if (watch) nWatch++;
                kOf[gg] = kk;
                rp[kk] = gFirst[gg]; ta[kk] = sA[gg]; tb[kk] = sB[gg]; tc[kk] = sC[gg]; br[kk] = sBar[gg]; sg[kk] = sSgn[gg];
                rs[kk] = fix ? GUARD_LIFT : h0; fx[kk] = fix;
                kk++;
            }
            for (int gg = 0; gg < nGlobal; gg++) kOf[gg] = kOf[UfFind(par, gg)];
            SoftBodySuite.Field.FieldDiag.Lap(ref tg, "m.bind.g.lists");
            if (K == 0 || nWatch == 0) return;
            int[] cnt = new int[K];
            for (int i = 0; i < pts.Length; i++) { int k = kOf[gOfGlobal[i]]; if (k >= 0) cnt[k]++; }
            f.kMemStart = new int[K + 1];
            for (int k = 0; k < K; k++) f.kMemStart[k + 1] = f.kMemStart[k] + cnt[k];
            f.kMem = new int[f.kMemStart[K]];
            int[] cur = new int[K];
            for (int i = 0; i < pts.Length; i++) { int k = kOf[gOfGlobal[i]]; if (k >= 0) f.kMem[f.kMemStart[k] + cur[k]++] = i; }
            {
                int nTri = tris.Length / 3;
                int[] cg = new int[nTri * 3];
                for (int k = 0; k < cg.Length; k++) cg[k] = kOf[gOfGlobal[tris[k]]];
                int[] aStart, aCnt, aList;
                BuildAdjacency(cg, nTri, K, null, out aStart, out aCnt, out aList);
                f.kAdj = new int[K][];
                f.kAdjLen = new float[K][];
                for (int k = 0; k < K; k++)
                {
                    int[] nb = new int[aCnt[k]];
                    System.Array.Copy(aList, aStart[k], nb, 0, nb.Length);
                    f.kAdj[k] = nb;
                    float[] len = new float[nb.Length];
                    for (int j = 0; j < nb.Length; j++)   // Source space: the units pushes are measured in
                        len[j] = toSrc.MultiplyVector(pts[rp[k]] - pts[rp[nb[j]]]).magnitude;
                    f.kAdjLen[k] = len;
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref tg, "m.bind.g.adj");
            f.kHeap = new MinHeap(256);
            f.kTA = ta; f.kTB = tb; f.kTC = tc;
            f.kBar = br; f.kSign = sg; f.kRest = rs; f.kFix = fx;
            f.kCorr = new Vector3[K]; f.kCorr2 = new Vector3[K]; f.kNl = new Vector3[K]; f.kNs = new Vector3[K]; f.kNeed = new float[K];
            f.kSeed = new int[K];
            f.kWatched = nWatch;
            f.kAnyFix = nSunk > 0;   // nSunk counts exactly the true entries of kFix
            f.kRep = rp;
            if (J.tightFit) BuildTightFit(f, toSrc, pts, gs.pts, J.tightReach, J.tightGap, O.logs);
            SoftBodySuite.Field.FieldDiag.Lap(ref tg, "m.bind.g.tight");
            O.logs.Add("[FollowDiag] '" + meshName + "' skin guard watches " + nWatch + " groups (+" + (K - nWatch) + " that only carry its falloff) of " + nGlobal
                + " (within " + (reach * 1000f).ToString("0") + "mm of the skin, seams under "
                + (GUARD_WELD * 1000f).ToString("0") + "mm glued"
                + (sunk > 0f ? ", " + nSunk + " sunk up to " + (sunk * 1000f).ToString("0") + "mm will be lifted" : "") + ")");
        }

        // =====================================================================
        // 'follower build': the whole bind run again the old way over the same snapshot, every
        // array compared bit for bit. Once or twice per session, on the bind's own thread.
        // =====================================================================
        int cmpN, cmpBad; float cmpLargest;

        void CmpReset() { cmpN = 0; cmpBad = 0; cmpLargest = 0f; }
        void CmpNote(bool same, float gap) { cmpN++; if (!same) { cmpBad++; if (!(gap <= cmpLargest)) cmpLargest = gap; } }
        static bool SameF(float a, float b) { return a == b || (float.IsNaN(a) && float.IsNaN(b)); }
        void CmpArr(int[] a, int[] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++) CmpNote(a[i] == b[i], System.Math.Abs((float)a[i] - b[i]));
        }
        void CmpArr(bool[] a, bool[] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++) CmpNote(a[i] == b[i], 1f);
        }
        void CmpArr(float[] a, float[] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++) CmpNote(SameF(a[i], b[i]), System.Math.Abs(a[i] - b[i]));
        }
        void CmpArr(Vector3[] a, Vector3[] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++)
            {
                bool s = SameF(a[i].x, b[i].x) && SameF(a[i].y, b[i].y) && SameF(a[i].z, b[i].z);
                CmpNote(s, s ? 0f : (a[i] - b[i]).magnitude);
            }
        }
        void CmpArr(Quaternion[] a, Quaternion[] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++)
                CmpNote(SameF(a[i].x, b[i].x) && SameF(a[i].y, b[i].y) && SameF(a[i].z, b[i].z) && SameF(a[i].w, b[i].w), 1f);
        }
        void CmpArr(int[][] a, int[][] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++) CmpArr(a[i], b[i]);
        }
        void CmpArr(float[][] a, float[][] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++) CmpArr(a[i], b[i]);
        }

        // every array a bind makes, new against old; returns the number that differ
        int BindCompare(BindOut a, BindOut b, out int total, out float largest)
        {
            CmpReset();
            CmpNote(a.ok == b.ok, 1f);
            CmpArr(a.whyG, b.whyG); CmpArr(a.distG, b.distG); CmpArr(a.localOf, b.localOf);
            CmpArr(a.gOfGlobal, b.gOfGlobal); CmpArr(a.gFirst, b.gFirst); CmpArr(a.gNormSum, b.gNormSum);
            CmpNote(a.boneDead == b.boneDead && a.lastFleshCand == b.lastFleshCand, 1f);
            if (a.ok && b.ok)
            {
                Follower x = a.f, y = b.f;
                CmpArr(x.gRep, y.gRep); CmpArr(x.gA, y.gA); CmpArr(x.gB, y.gB); CmpArr(x.gC, y.gC);
                CmpArr(x.gwA, y.gwA); CmpArr(x.gwB, y.gwB); CmpArr(x.gwC, y.gwC); CmpArr(x.gFall, y.gFall);
                CmpArr(x.gIsFill, y.gIsFill); CmpNote(x.hasFill == y.hasFill && x.fillStart == y.fillStart, 1f);
                CmpArr(x.gOff, y.gOff); CmpArr(x.gOffRest, y.gOffRest);
                CmpArr(x.gMemStart, y.gMemStart); CmpArr(x.gMem, y.gMem);
                CmpArr(x.gAdj, y.gAdj); CmpArr(x.gInv1, y.gInv1); CmpArr(x.gInvH, y.gInvH);
                CmpArr(x.gIsl, y.gIsl); CmpNote(x.islN == y.islN && x.allRigid == y.allRigid, 1f);
                CmpArr(x.islMem, y.islMem); CmpArr(x.islBin, y.islBin);
                CmpArr(x.kRep, y.kRep); CmpArr(x.kMemStart, y.kMemStart); CmpArr(x.kMem, y.kMem);
                CmpArr(x.kAdj, y.kAdj); CmpArr(x.kAdjLen, y.kAdjLen);
                CmpArr(x.kTA, y.kTA); CmpArr(x.kTB, y.kTB); CmpArr(x.kTC, y.kTC);
                CmpArr(x.kBar, y.kBar); CmpArr(x.kSign, y.kSign); CmpArr(x.kRest, y.kRest); CmpArr(x.kFix, y.kFix);
                CmpNote(x.kWatched == y.kWatched && x.kAnyFix == y.kAnyFix, 1f);
                CmpArr(x.gSeam, y.gSeam); CmpArr(x.gBand, y.gBand);
                CmpArr(x.tA, y.tA); CmpArr(x.tB, y.tB); CmpArr(x.tC, y.tC); CmpArr(x.gTri, y.gTri);
                CmpArr(x.gTl, y.gTl); CmpArr(x.gWClip, y.gWClip);
                TightData p = x.tf, q = y.tf;
                if (p == null || q == null) CmpNote(p == q, 1f);
                else
                {
                    CmpNote(p.T == q.T, 1f);
                    CmpArr(p.k, q.k); CmpArr(p.ix, q.ix); CmpArr(p.cst, q.cst); CmpArr(p.fl, q.fl);
                    CmpArr(p.mStart, q.mStart); CmpArr(p.mem, q.mem); CmpArr(p.aStart, q.aStart); CmpArr(p.aList, q.aList);
                }
            }
            total = cmpN; largest = cmpLargest;
            return cmpBad;
        }

        void CmpArr(byte[] a, byte[] b)
        {
            if (a == null || b == null) { CmpNote(a == b, 0f); return; }
            if (a.Length != b.Length) { CmpNote(false, 0f); return; }
            for (int i = 0; i < a.Length; i++) CmpNote(a[i] == b[i], 1f);
        }

        public static int dbgFullBad, dbgFullN;

        void BindFullCheck(BindJob J)
        {
            bindFullDone++;
            int total, bad; float largest;
            try
            {
                BindOut R = BindComputeRef(J, J.refGrid, J.gstate != null ? J.gstate.refGrid : null);
                bad = BindCompare(J.O, R, out total, out largest);
            }
            catch (System.Exception ex)
            {
                SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'follower build': the old path threw " + ex.Message);
                return;   // the check failing says nothing about the bind itself
            }
            dbgFullBad += bad; dbgFullN += total;
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'follower build': " + bad + " of " + total + " differ (largest "
                + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }
    }
}
