using UnityEngine;

namespace SoftBodySuite.Jello
{
    // The triangle grid the follower bind searches the body with. It registers the triangles in
    // the same 2 cm cells as RemeshCage.TriGrid and walks the cells in the same order (ring by
    // ring, x then y then z, each cell's triangles in ascending order), so a tie between two
    // equally near triangles is settled the same way. What it adds is skipping: every cell keeps
    // the box around its triangles and a cone around their normals, every triangle its box, and
    // a cell or triangle that cannot change the answer (farther than the range, farther than the
    // best so far, or facing away from the query) is passed over without the closest-point test.
    // The points are given per use (SetPoints), so one registration serves a whole follower
    // generation while the body pose moves, as the plain grid's live point array did.
    public sealed class BindGrid
    {
        readonly float cell;
        readonly int[] T;
        long[] cKey; int[] cSlot; int cMask;
        int[] cStart;
        int[] cTris;
        int cells;
        float[] cCone;            // per cell: mean normal xyz, cos and sin of the widest angle to it
        float[] cBox;             // per cell: min xyz, max xyz of its triangles
        float[] tBox;             // per triangle (index / 3): min xyz, max xyz
        Vector3[] P, P0;          // P0: the points the cells were made from (never written afterwards)
        float drift;              // how far any point has moved from P0
        Vector3[] triNormals;
        // blocks of 4 x 4 x 4 cells: a far query skips an empty or distant block without looking at its 64 cells
        int[] cBlk;               // per cell: its block
        long[] bKey; int[] bSlot; int bMask; int blocks;
        float[] bBox, bCone;      // per block: box of its triangles; mean normal, cos and sin of the widest angle
        int[] bStartCell, bCells; // per block: the cells in it (CSR)
        // scratch of one query's cells for one ring
        int[] candKey = new int[256], candId = new int[256];

        const float PruneRel = 1.01f, PruneAbs = 1e-8f;

        public int Cells { get { return cells; } }
        public Vector3[] Points { get { return P; } }

        public BindGrid(Vector3[] p, int[] t, float cellSize)
        {
            P = p; P0 = p; T = t; cell = Mathf.Max(cellSize, 0.001f);
            int nt = T.Length / 3;
            int size = 64; while (size < nt * 2) size <<= 1;
            cKey = new long[size]; cSlot = new int[size]; cMask = size - 1;
            long[] ids = new long[System.Math.Max(64, nt)];
            int[] idx = new int[ids.Length], idy = new int[ids.Length], idz = new int[ids.Length];
            int[] pairCell = new int[System.Math.Max(64, nt * 3)];
            int[] pairTri = new int[pairCell.Length];
            int np = 0;
            for (int i = 0; i + 2 < T.Length; i += 3)
            {
                Vector3 a = P[T[i]], b = P[T[i + 1]], c = P[T[i + 2]];
                Vector3 mn = Vector3.Min(a, Vector3.Min(b, c)), mx = Vector3.Max(a, Vector3.Max(b, c));
                int x0 = Mathf.FloorToInt(mn.x / cell), x1 = Mathf.FloorToInt(mx.x / cell);
                int y0 = Mathf.FloorToInt(mn.y / cell), y1 = Mathf.FloorToInt(mx.y / cell);
                int z0 = Mathf.FloorToInt(mn.z / cell), z1 = Mathf.FloorToInt(mx.z / cell);
                if ((long)x1 - x0 > 96 || (long)y1 - y0 > 96 || (long)z1 - z0 > 96) continue;   // degenerate/NaN
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            long k = CKey(x, y, z);
                            int s = Slot(k);
                            int id = cSlot[s] - 1;
                            if (id < 0)
                            {
                                if (cells == ids.Length)
                                {
                                    System.Array.Resize(ref ids, cells * 2); System.Array.Resize(ref idx, cells * 2);
                                    System.Array.Resize(ref idy, cells * 2); System.Array.Resize(ref idz, cells * 2);
                                }
                                id = cells++; ids[id] = k; idx[id] = x; idy[id] = y; idz[id] = z; cKey[s] = k; cSlot[s] = id + 1;
                                if (cells * 2 > cMask) Rehash(ids);
                            }
                            if (np == pairCell.Length)
                            {
                                System.Array.Resize(ref pairCell, np * 2); System.Array.Resize(ref pairTri, np * 2);
                            }
                            pairCell[np] = id; pairTri[np] = i; np++;
                        }
            }
            cStart = new int[cells + 1];
            for (int q = 0; q < np; q++) cStart[pairCell[q] + 1]++;
            for (int c = 0; c < cells; c++) cStart[c + 1] += cStart[c];
            cTris = new int[np];
            int[] fillAt = new int[cells];
            for (int c = 0; c < cells; c++) fillAt[c] = cStart[c];
            for (int q = 0; q < np; q++) cTris[fillAt[pairCell[q]]++] = pairTri[q];
            MakeBlocks(idx, idy, idz);
            SetPoints(p);
        }

        void MakeBlocks(int[] idx, int[] idy, int[] idz)
        {
            int size = 64; while (size < cells * 2) size <<= 1;
            bKey = new long[size]; bSlot = new int[size]; bMask = size - 1;
            cBlk = new int[cells];
            int[] first = new int[cells];   // a block's id is made at its first cell
            for (int c = 0; c < cells; c++)
            {
                long k = CKey(idx[c] >> 2, idy[c] >> 2, idz[c] >> 2);
                int s = (int)((ulong)k * 11400714819323198485UL >> 32) & bMask;
                while (bSlot[s] != 0 && bKey[s] != k) s = (s + 1) & bMask;
                if (bSlot[s] == 0) { bSlot[s] = ++blocks; bKey[s] = k; }
                cBlk[c] = bSlot[s] - 1;
            }
            bStartCell = new int[blocks + 1];
            for (int c = 0; c < cells; c++) bStartCell[cBlk[c] + 1]++;
            for (int b = 0; b < blocks; b++) bStartCell[b + 1] += bStartCell[b];
            bCells = new int[cells];
            int[] at = new int[blocks];
            for (int c = 0; c < cells; c++) { int b = cBlk[c]; bCells[bStartCell[b] + at[b]++] = c; }
        }

        int BlockOf(int x, int y, int z)
        {
            long k = CKey(x, y, z);
            int s = (int)((ulong)k * 11400714819323198485UL >> 32) & bMask;
            for (; ; )
            {
                int v = bSlot[s];
                if (v == 0) return -1;
                if (bKey[s] == k) return v - 1;
                s = (s + 1) & bMask;
            }
        }

        static long CKey(int x, int y, int z)
        { return ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF); }

        int Slot(long k)
        {
            int s = (int)((ulong)k * 11400714819323198485UL >> 32) & cMask;
            while (cSlot[s] != 0 && cKey[s] != k) s = (s + 1) & cMask;
            return s;
        }

        void Rehash(long[] ids)
        {
            int size = (cMask + 1) * 2;
            cKey = new long[size]; cSlot = new int[size]; cMask = size - 1;
            for (int id = 0; id < cells; id++)
            {
                int s = Slot(ids[id]);
                cKey[s] = ids[id]; cSlot[s] = id + 1;
            }
        }

        // the cell's id + 1 (0 = none) and its entry range
        int CellOf(int x, int y, int z, out int from, out int to)
        {
            long k = CKey(x, y, z);
            int s = (int)((ulong)k * 11400714819323198485UL >> 32) & cMask;
            for (; ; )
            {
                int v = cSlot[s];
                if (v == 0) { from = to = 0; return 0; }
                if (cKey[s] == k) { from = cStart[v - 1]; to = cStart[v]; return v; }
                s = (s + 1) & cMask;
            }
        }

        // the points the next queries read: the same array the grid was made from, or one with
        // the same length (a later pose). Rebuilds the boxes.
        public void SetPoints(Vector3[] p)
        {
            P = p;
            // A triangle is listed in the cells of where it was; it may have moved since. The walk
            // skips cells by their distance from the query, so it needs to know how far things can
            // have moved: a triangle near the query is then listed in a cell no farther in rings.
            float d2 = 0f;
            if (!ReferenceEquals(p, P0))
                for (int i = 0; i < p.Length; i++)
                {
                    float dx = p[i].x - P0[i].x, dy = p[i].y - P0[i].y, dz = p[i].z - P0[i].z;
                    float m = dx * dx + dy * dy + dz * dz;
                    if (m > d2 || float.IsNaN(m)) d2 = m;
                }
            drift = float.IsNaN(d2) ? 1e6f : (float)System.Math.Sqrt(d2) * 1.001f + 1e-5f;
            int nt = T.Length / 3;
            if (tBox == null) tBox = new float[nt * 6];
            for (int t = 0; t < nt; t++)
            {
                Vector3 a = p[T[t * 3]], b = p[T[t * 3 + 1]], c = p[T[t * 3 + 2]];
                int o = t * 6;
                float lo = a.x < b.x ? a.x : b.x; if (c.x < lo) lo = c.x;
                float hi = a.x > b.x ? a.x : b.x; if (c.x > hi) hi = c.x;
                tBox[o] = lo; tBox[o + 3] = hi;
                lo = a.y < b.y ? a.y : b.y; if (c.y < lo) lo = c.y;
                hi = a.y > b.y ? a.y : b.y; if (c.y > hi) hi = c.y;
                tBox[o + 1] = lo; tBox[o + 4] = hi;
                lo = a.z < b.z ? a.z : b.z; if (c.z < lo) lo = c.z;
                hi = a.z > b.z ? a.z : b.z; if (c.z > hi) hi = c.z;
                tBox[o + 2] = lo; tBox[o + 5] = hi;
            }
            if (cBox == null) cBox = new float[cells * 6];
            for (int c = 0; c < cells; c++)
            {
                float x0 = float.PositiveInfinity, y0 = x0, z0 = x0, x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
                for (int j = cStart[c]; j < cStart[c + 1]; j++)
                {
                    int o = (cTris[j] / 3) * 6;
                    if (tBox[o] < x0) x0 = tBox[o]; if (tBox[o + 1] < y0) y0 = tBox[o + 1]; if (tBox[o + 2] < z0) z0 = tBox[o + 2];
                    if (tBox[o + 3] > x1) x1 = tBox[o + 3]; if (tBox[o + 4] > y1) y1 = tBox[o + 4]; if (tBox[o + 5] > z1) z1 = tBox[o + 5];
                }
                int q = c * 6;
                cBox[q] = x0; cBox[q + 1] = y0; cBox[q + 2] = z0; cBox[q + 3] = x1; cBox[q + 4] = y1; cBox[q + 5] = z1;
            }
            if (bBox == null) bBox = new float[blocks * 6];
            for (int b = 0; b < blocks; b++)
            {
                float x0 = float.PositiveInfinity, y0 = x0, z0 = x0, x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
                for (int j = bStartCell[b]; j < bStartCell[b + 1]; j++)
                {
                    int q = bCells[j] * 6;
                    if (cBox[q] < x0) x0 = cBox[q]; if (cBox[q + 1] < y0) y0 = cBox[q + 1]; if (cBox[q + 2] < z0) z0 = cBox[q + 2];
                    if (cBox[q + 3] > x1) x1 = cBox[q + 3]; if (cBox[q + 4] > y1) y1 = cBox[q + 4]; if (cBox[q + 5] > z1) z1 = cBox[q + 5];
                }
                int o = b * 6;
                bBox[o] = x0; bBox[o + 1] = y0; bBox[o + 2] = z0; bBox[o + 3] = x1; bBox[o + 4] = y1; bBox[o + 5] = z1;
            }
        }

        // the facing gate's normals, indexed by triangle / 3 (fixed for the grid's life)
        public void SetNormals(Vector3[] tn)
        {
            triNormals = tn;
            cCone = new float[cells * 5];
            for (int c = 0; c < cells; c++)
            {
                float sx = 0f, sy = 0f, sz = 0f;
                for (int j = cStart[c]; j < cStart[c + 1]; j++)
                {
                    Vector3 n = tn[cTris[j] / 3];
                    sx += n.x; sy += n.y; sz += n.z;
                }
                float m = (float)System.Math.Sqrt(sx * sx + sy * sy + sz * sz);
                int o = c * 5;
                if (!(m > 1e-6f)) { cCone[o] = 1f; cCone[o + 3] = -1f; cCone[o + 4] = 0f; continue; }   // no direction: never rules a cell out
                sx /= m; sy /= m; sz /= m;
                float cosMin = 1f;
                for (int j = cStart[c]; j < cStart[c + 1]; j++)
                {
                    Vector3 n = tn[cTris[j] / 3];
                    float d = n.x * sx + n.y * sy + n.z * sz;
                    if (d < cosMin) cosMin = d;
                }
                if (!(cosMin > -1f)) cosMin = -1f;
                cCone[o] = sx; cCone[o + 1] = sy; cCone[o + 2] = sz;
                cCone[o + 3] = cosMin;
                cCone[o + 4] = (float)System.Math.Sqrt(System.Math.Max(0.0, 1.0 - (double)cosMin * cosMin));
            }
            bCone = new float[blocks * 5];
            for (int b = 0; b < blocks; b++)
            {
                float sx = 0f, sy = 0f, sz = 0f;
                for (int k = bStartCell[b]; k < bStartCell[b + 1]; k++)
                {
                    int c = bCells[k];
                    for (int j = cStart[c]; j < cStart[c + 1]; j++)
                    {
                        Vector3 n = tn[cTris[j] / 3];
                        sx += n.x; sy += n.y; sz += n.z;
                    }
                }
                float m = (float)System.Math.Sqrt(sx * sx + sy * sy + sz * sz);
                int o = b * 5;
                if (!(m > 1e-6f)) { bCone[o] = 1f; bCone[o + 3] = -1f; bCone[o + 4] = 0f; continue; }
                sx /= m; sy /= m; sz /= m;
                float cosMin = 1f;
                for (int k = bStartCell[b]; k < bStartCell[b + 1]; k++)
                {
                    int c = bCells[k];
                    for (int j = cStart[c]; j < cStart[c + 1]; j++)
                    {
                        Vector3 n = tn[cTris[j] / 3];
                        float d = n.x * sx + n.y * sy + n.z * sz;
                        if (d < cosMin) cosMin = d;
                    }
                }
                if (!(cosMin > -1f)) cosMin = -1f;
                bCone[o] = sx; bCone[o + 1] = sy; bCone[o + 2] = sz;
                bCone[o + 3] = cosMin;
                bCone[o + 4] = (float)System.Math.Sqrt(System.Math.Max(0.0, 1.0 - (double)cosMin * cosMin));
            }
        }

        // true when no triangle of the cell can face the query closely enough (dot >= tau). The
        // margin is far above the rounding of the cone numbers, so a cell that could pass never fails.
        bool ConeFails(int cid, Vector3 nq, float tau)
        {
            int o = cid * 5;
            float ca = nq.x * cCone[o] + nq.y * cCone[o + 1] + nq.z * cCone[o + 2];
            if (ca >= cCone[o + 3]) return false;
            float sa = (float)System.Math.Sqrt(System.Math.Max(0.0, 1.0 - (double)ca * ca));
            return ca * cCone[o + 3] + sa * cCone[o + 4] < tau - 0.002f;
        }

        bool BlockConeFails(int b, Vector3 nq, float tau)
        {
            int o = b * 5;
            float ca = nq.x * bCone[o] + nq.y * bCone[o + 1] + nq.z * bCone[o + 2];
            if (ca >= bCone[o + 3]) return false;
            float sa = (float)System.Math.Sqrt(System.Math.Max(0.0, 1.0 - (double)ca * ca));
            return ca * bCone[o + 3] + sa * bCone[o + 4] < tau - 0.002f;
        }

        // smallest gap, in distance, from the query's cell to any cell with an offset in [o0, o1] along one axis
        float GapRange(int o0, int o1)
        {
            if (o0 <= 1 && o1 >= -1) return 0f;
            int m = o0 > 0 ? o0 : -o1;   // the offset nearest zero
            float g = (m - 1) * cell - drift;
            return g > 0f ? g : 0f;
        }

        static int MinAbs(int o0, int o1) { return (o0 <= 0 && o1 >= 0) ? 0 : (o0 > 0 ? o0 : -o1); }
        static int MaxAbs(int o0, int o1) { int a = o0 < 0 ? -o0 : o0, b = o1 < 0 ? -o1 : o1; return a > b ? a : b; }

        void GrowCand()
        {
            int n = candKey.Length * 2;
            System.Array.Resize(ref candKey, n); System.Array.Resize(ref candId, n);
        }

        static float BoxDist2(Vector3 q, float[] box, int o)
        {
            float d, s = 0f;
            float lo = box[o], hi = box[o + 3];
            if (q.x < lo) { d = lo - q.x; s += d * d; } else if (q.x > hi) { d = q.x - hi; s += d * d; }
            lo = box[o + 1]; hi = box[o + 4];
            if (q.y < lo) { d = lo - q.y; s += d * d; } else if (q.y > hi) { d = q.y - hi; s += d * d; }
            lo = box[o + 2]; hi = box[o + 5];
            if (q.z < lo) { d = lo - q.z; s += d * d; } else if (q.z > hi) { d = q.z - hi; s += d * d; }
            return s;
        }

        float Gap(int d)
        {
            if (d < 0) d = -d;
            float g = d > 1 ? (d - 1) * cell - drift : 0f;
            return g > 0f ? g : 0f;
        }

        public bool NearestGatedWithin(Vector3 q, Vector3 nq, float tau, float maxDist,
                                       out int tri, out Vector3 cp, out Vector3 bar, out bool viaGate)
        {
            return NearestGatedWithin(q, nq, tau, maxDist, -1, out tri, out cp, out bar, out viaGate);
        }

        // true when triangle t is in the entry list of the cell holding point c: the walk would
        // meet it there
        bool ListedAt(Vector3 c, int t, int maxRing, int cx, int cy, int cz)
        {
            int x = Mathf.FloorToInt(c.x / cell), y = Mathf.FloorToInt(c.y / cell), z = Mathf.FloorToInt(c.z / cell);
            int ring = System.Math.Max(System.Math.Abs(x - cx), System.Math.Max(System.Math.Abs(y - cy), System.Math.Abs(z - cz)));
            if (ring > maxRing) return false;
            int from, to;
            if (CellOf(x, y, z, out from, out to) == 0) return false;
            while (from < to)
            {
                int mid = (from + to) >> 1;
                int v = cTris[mid];
                if (v == t) return true;
                if (v < t) from = mid + 1; else to = mid;
            }
            return false;
        }

        // Same answer as RemeshCage.TriGrid.NearestGatedWithin on the same triangles and points.
        // hint: a triangle likely to be near (the last query's answer), or -1. It only tightens the
        // distance beyond which a cell or triangle is passed over, and only when the walk would
        // really meet that triangle, so what the hint is makes no difference to the result.
        public bool NearestGatedWithin(Vector3 q, Vector3 nq, float tau, float maxDist, int hint,
                                       out int tri, out Vector3 cp, out Vector3 bar, out bool viaGate)
        {
            viaGate = false;
            tri = -1; cp = q; bar = new Vector3(1f, 0f, 0f);
            bool gate = triNormals != null && nq.sqrMagnitude >= 0.5f;
            int triAny = -1; Vector3 cpAny = q;
            float best = float.MaxValue, bestAny = float.MaxValue;
            float maxD2 = maxDist * maxDist;
            float maxB = maxD2 * PruneRel + PruneAbs;
            // a cell or triangle whose box is farther than this cannot change the nearest (anyB)
            // or the nearest facing one (gateB, -1 when there is no gate)
            float anyB = maxB, gateB = gate ? maxB : -1f;
            float bMax = maxB;
            int maxRing = Mathf.Clamp(Mathf.CeilToInt(maxDist / cell) + 1, 1, 24);
            int cx = Mathf.FloorToInt(q.x / cell), cy = Mathf.FloorToInt(q.y / cell), cz = Mathf.FloorToInt(q.z / cell);
            float[] cb = cBox, tb = tBox;
            float qx = q.x, qy = q.y, qz = q.z;
            Vector3[] p = P; int[] tt = T;
            if (hint >= 0 && hint + 2 < tt.Length)
            {
                Vector3 hc = ClosestPointTriangle(q, p[tt[hint]], p[tt[hint + 1]], p[tt[hint + 2]]);
                float hd = (q - hc).sqrMagnitude;
                if (hd <= maxD2 && ListedAt(hc, hint, maxRing, cx, cy, cz))
                {
                    float hb = hd * PruneRel + PruneAbs;
                    if (hb < anyB) anyB = hb;
                    if (gate && hb < gateB && Vector3.Dot(nq, triNormals[hint / 3]) >= tau) gateB = hb;
                    bMax = anyB > gateB ? anyB : gateB;
                }
            }
            for (int ring = 0; ring <= maxRing; ring++)
            {
                // ---- the cells of this ring that can matter, in the walk's order (x, then y, then z)
                int nc = 0;
                if (ring <= 1 || bBox == null)
                {
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        float gx = Gap(dx); float lbx = gx * gx;
                        if (lbx > bMax) continue;
                        bool fx = dx == -ring || dx == ring;
                        for (int dy = -ring; dy <= ring; dy++)
                        {
                            float gy = Gap(dy); float lbxy = lbx + gy * gy;
                            if (lbxy > bMax) continue;
                            int step = (fx || dy == -ring || dy == ring) ? 1 : 2 * ring;
                            for (int dz = -ring; dz <= ring; dz += step)
                            {
                                float gz = Gap(dz);
                                if (lbxy + gz * gz > bMax) continue;
                                int from, to;
                                int cid1 = CellOf(cx + dx, cy + dy, cz + dz, out from, out to);
                                if (cid1 == 0) continue;
                                if (nc == candId.Length) GrowCand();
                                candId[nc] = cid1 - 1; nc++;
                            }
                        }
                    }
                }
                else
                {
                    // blocks of 4 cells a side that touch this ring's shell; one that is empty, or too far, or
                    // faces away from the query, takes its cells with it
                    int bx0 = (cx - ring) >> 2, bx1 = (cx + ring) >> 2, by0 = (cy - ring) >> 2, by1 = (cy + ring) >> 2, bz0 = (cz - ring) >> 2, bz1 = (cz + ring) >> 2;
                    for (int bx = bx0; bx <= bx1; bx++)
                    {
                        int ox0 = bx * 4 - cx, ox1 = ox0 + 3;
                        int lox = System.Math.Max(ox0, -ring), hix = System.Math.Min(ox1, ring);
                        float gbx = GapRange(ox0, ox1);
                        for (int by = by0; by <= by1; by++)
                        {
                            int oy0 = by * 4 - cy, oy1 = oy0 + 3;
                            int loy = System.Math.Max(oy0, -ring), hiy = System.Math.Min(oy1, ring);
                            float gby = GapRange(oy0, oy1);
                            for (int bz = bz0; bz <= bz1; bz++)
                            {
                                int oz0 = bz * 4 - cz, oz1 = oz0 + 3;
                                int loz = System.Math.Max(oz0, -ring), hiz = System.Math.Min(oz1, ring);
                                // does the block reach the shell at all (some cell with its largest offset equal to ring)?
                                int nearest = System.Math.Max(MinAbs(ox0, ox1), System.Math.Max(MinAbs(oy0, oy1), MinAbs(oz0, oz1)));
                                int farthest = System.Math.Max(MaxAbs(ox0, ox1), System.Math.Max(MaxAbs(oy0, oy1), MaxAbs(oz0, oz1)));
                                if (nearest > ring || farthest < ring) continue;
                                float gbz = GapRange(oz0, oz1);
                                if (gbx * gbx + gby * gby + gbz * gbz > bMax) continue;
                                int bid = BlockOf(bx, by, bz);
                                if (bid < 0) continue;
                                float bxd = BoxDist2(q, bBox, bid * 6);
                                if (bxd > anyB && (!gate || bxd > gateB || BlockConeFails(bid, nq, tau))) continue;
                                for (int dx = lox; dx <= hix; dx++)
                                {
                                    float gx = Gap(dx); float lbx = gx * gx;
                                    bool fx = dx == -ring || dx == ring;
                                    for (int dy = loy; dy <= hiy; dy++)
                                    {
                                        float gy = Gap(dy); float lbxy = lbx + gy * gy;
                                        bool fxy = fx || dy == -ring || dy == ring;
                                        for (int dz = loz; dz <= hiz; dz++)
                                        {
                                            if (!fxy && dz != -ring && dz != ring) continue;
                                            float gz = Gap(dz);
                                            if (lbxy + gz * gz > bMax) continue;
                                            int from, to;
                                            int cid1 = CellOf(cx + dx, cy + dy, cz + dz, out from, out to);
                                            if (cid1 == 0) continue;
                                            if (nc == candId.Length) GrowCand();
                                            candKey[nc] = ((dx + 24) * 49 + (dy + 24)) * 49 + (dz + 24);
                                            candId[nc] = cid1 - 1; nc++;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (nc > 1) System.Array.Sort(candKey, candId, 0, nc);
                }
                // ---- walk them
                for (int ci = 0; ci < nc; ci++)
                {
                    int cid = candId[ci], from = cStart[cid], to = cStart[cid + 1];
                    float bxc = BoxDist2(q, cb, cid * 6);
                    bool skipGate = !gate || bxc > gateB || ConeFails(cid, nq, tau);
                    if (bxc > anyB && skipGate) continue;
                    for (int j = from; j < to; j++)
                    {
                        int t = cTris[j];
                        int o = (t / 3) * 6;
                        // BoxDist2 written out
                        float bx = 0f, dd = tb[o] - qx;
                        if (dd > 0f) bx += dd * dd; else { dd = qx - tb[o + 3]; if (dd > 0f) bx += dd * dd; }
                        dd = tb[o + 1] - qy;
                        if (dd > 0f) bx += dd * dd; else { dd = qy - tb[o + 4]; if (dd > 0f) bx += dd * dd; }
                        dd = tb[o + 2] - qz;
                        if (dd > 0f) bx += dd * dd; else { dd = qz - tb[o + 5]; if (dd > 0f) bx += dd * dd; }
                        if (bx > anyB && (skipGate || bx > gateB)) continue;
                        float ccx, ccy, ccz;
                        float d = ClosestSq(qx, qy, qz, p[tt[t]], p[tt[t + 1]], p[tt[t + 2]], out ccx, out ccy, out ccz);
                        if (d > maxD2) continue;
                        if (d < bestAny)
                        {
                            bestAny = d; triAny = t; cpAny = new Vector3(ccx, ccy, ccz);
                            float ab = bestAny * PruneRel + PruneAbs;
                            anyB = ab < maxB ? ab : maxB;
                            bMax = anyB > gateB ? anyB : gateB;
                        }
                        if (gate && d < best && Vector3.Dot(nq, triNormals[t / 3]) >= tau)
                        {
                            best = d; tri = t; cp = new Vector3(ccx, ccy, ccz);
                            float gb = best * PruneRel + PruneAbs;
                            gateB = gb < maxB ? gb : maxB;
                            bMax = anyB > gateB ? anyB : gateB;
                        }
                    }
                }
                if (tri >= 0 && best <= (ring * cell) * (ring * cell)) break;
                if (!gate && triAny >= 0 && bestAny <= (ring * cell) * (ring * cell)) break;
            }
            if (tri >= 0) { viaGate = true; bar = Bary(cp, p[tt[tri]], p[tt[tri + 1]], p[tt[tri + 2]]); return true; }
            if (triAny < 0) return false;
            tri = triAny; cp = cpAny;
            bar = Bary(cp, p[tt[tri]], p[tt[tri + 1]], p[tt[tri + 2]]);
            return true;
        }

        // The plain walk, as RemeshCage.TriGrid does it, over this registration and these
        // points: the reference the faster query is checked against.
        public bool NearestGatedWithinRef(Vector3 q, Vector3 nq, float tau, float maxDist,
                                          out int tri, out Vector3 cp, out Vector3 bar, out bool viaGate)
        {
            viaGate = false;
            tri = -1; cp = q; bar = new Vector3(1f, 0f, 0f);
            bool gate = triNormals != null && nq.sqrMagnitude >= 0.5f;
            int triAny = -1; Vector3 cpAny = q;
            float best = float.MaxValue, bestAny = float.MaxValue;
            float maxD2 = maxDist * maxDist;
            int maxRing = Mathf.Clamp(Mathf.CeilToInt(maxDist / cell) + 1, 1, 24);
            int cx = Mathf.FloorToInt(q.x / cell), cy = Mathf.FloorToInt(q.y / cell), cz = Mathf.FloorToInt(q.z / cell);
            for (int ring = 0; ring <= maxRing; ring++)
            {
                for (int dx = -ring; dx <= ring; dx++)
                {
                    bool fx = dx == -ring || dx == ring;
                    for (int dy = -ring; dy <= ring; dy++)
                    {
                        int step = (fx || dy == -ring || dy == ring) ? 1 : 2 * ring;
                        for (int dz = -ring; dz <= ring; dz += step)
                        {
                            int from, to;
                            if (CellOf(cx + dx, cy + dy, cz + dz, out from, out to) == 0) continue;
                            for (int j = from; j < to; j++)
                            {
                                int t = cTris[j];
                                float bx = BoxD2(q, t);
                                if (bx > bestAny * PruneRel + PruneAbs && (!gate || bx > best * PruneRel + PruneAbs)) continue;
                                Vector3 c2 = ClosestPointTriangle(q, P[T[t]], P[T[t + 1]], P[T[t + 2]]);
                                float d = (q - c2).sqrMagnitude;
                                if (d > maxD2) continue;
                                if (d < bestAny) { bestAny = d; triAny = t; cpAny = c2; }
                                if (gate && d < best && Vector3.Dot(nq, triNormals[t / 3]) >= tau) { best = d; tri = t; cp = c2; }
                            }
                        }
                    }
                }
                if (tri >= 0 && best <= (ring * cell) * (ring * cell)) break;
                if (!gate && triAny >= 0 && bestAny <= (ring * cell) * (ring * cell)) break;
            }
            if (tri >= 0) { viaGate = true; bar = Bary(cp, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]]); return true; }
            if (triAny < 0) return false;
            tri = triAny; cp = cpAny;
            bar = Bary(cp, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]]);
            return true;
        }

        float BoxD2(Vector3 q, int t)
        {
            Vector3 a = P[T[t]], b = P[T[t + 1]], c = P[T[t + 2]];
            float d, s = 0f;
            float lo = a.x < b.x ? a.x : b.x; if (c.x < lo) lo = c.x;
            if (q.x < lo) { d = lo - q.x; s += d * d; }
            else { float hi = a.x > b.x ? a.x : b.x; if (c.x > hi) hi = c.x; if (q.x > hi) { d = q.x - hi; s += d * d; } }
            lo = a.y < b.y ? a.y : b.y; if (c.y < lo) lo = c.y;
            if (q.y < lo) { d = lo - q.y; s += d * d; }
            else { float hi = a.y > b.y ? a.y : b.y; if (c.y > hi) hi = c.y; if (q.y > hi) { d = q.y - hi; s += d * d; } }
            lo = a.z < b.z ? a.z : b.z; if (c.z < lo) lo = c.z;
            if (q.z < lo) { d = lo - q.z; s += d * d; }
            else { float hi = a.z > b.z ? a.z : b.z; if (c.z > hi) hi = c.z; if (q.z > hi) { d = q.z - hi; s += d * d; } }
            return s;
        }

        static Vector3 Bary(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 v0 = b - a, v1 = c - a, v2 = p - a;
            float d00 = Vector3.Dot(v0, v0), d01 = Vector3.Dot(v0, v1), d11 = Vector3.Dot(v1, v1);
            float d20 = Vector3.Dot(v2, v0), d21 = Vector3.Dot(v2, v1);
            float den = d00 * d11 - d01 * d01;
            if (den < 1e-12f) return new Vector3(1f, 0f, 0f);
            float v = Mathf.Clamp01((d11 * d20 - d01 * d21) / den);
            float w = Mathf.Clamp01((d00 * d21 - d01 * d20) / den);
            float u = Mathf.Clamp01(1f - v - w);
            float s = u + v + w;
            return s < 1e-9f ? new Vector3(1f, 0f, 0f) : new Vector3(u / s, v / s, w / s);
        }

        // ClosestPointTriangle with the Vector3 operators written out. Mono keeps a float expression
        // in wider precision until it is stored, and the operators store each result, so every
        // operator result is a float local here: the same roundings in the same order, the same bits.
        // Returns the squared distance from p to the closest point.
        static float ClosestSq(float px, float py, float pz, Vector3 a, Vector3 b, Vector3 c, out float rx, out float ry, out float rz)
        {
            float abx = b.x - a.x, aby = b.y - a.y, abz = b.z - a.z;
            float acx = c.x - a.x, acy = c.y - a.y, acz = c.z - a.z;
            float apx = px - a.x, apy = py - a.y, apz = pz - a.z;
            float d1 = abx * apx + aby * apy + abz * apz, d2 = acx * apx + acy * apy + acz * apz;
            if (d1 <= 0f && d2 <= 0f) { rx = a.x; ry = a.y; rz = a.z; return Sq(px - rx, py - ry, pz - rz); }
            float bpx = px - b.x, bpy = py - b.y, bpz = pz - b.z;
            float d3 = abx * bpx + aby * bpy + abz * bpz, d4 = acx * bpx + acy * bpy + acz * bpz;
            if (d3 >= 0f && d4 <= d3) { rx = b.x; ry = b.y; rz = b.z; return Sq(px - rx, py - ry, pz - rz); }
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float s = d1 / (d1 - d3);
                float mx = abx * s, my = aby * s, mz = abz * s;
                rx = a.x + mx; ry = a.y + my; rz = a.z + mz;
                return Sq(px - rx, py - ry, pz - rz);
            }
            float cpx = px - c.x, cpy = py - c.y, cpz = pz - c.z;
            float d5 = abx * cpx + aby * cpy + abz * cpz, d6 = acx * cpx + acy * cpy + acz * cpz;
            if (d6 >= 0f && d5 <= d6) { rx = c.x; ry = c.y; rz = c.z; return Sq(px - rx, py - ry, pz - rz); }
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float s = d2 / (d2 - d6);
                float mx = acx * s, my = acy * s, mz = acz * s;
                rx = a.x + mx; ry = a.y + my; rz = a.z + mz;
                return Sq(px - rx, py - ry, pz - rz);
            }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            {
                float s = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                float ex = c.x - b.x, ey = c.y - b.y, ez = c.z - b.z;
                float mx = ex * s, my = ey * s, mz = ez * s;
                rx = b.x + mx; ry = b.y + my; rz = b.z + mz;
                return Sq(px - rx, py - ry, pz - rz);
            }
            float den = 1f / (va + vb + vc);
            float t1 = vb * den, t2 = vc * den;
            float m1x = abx * t1, m1y = aby * t1, m1z = abz * t1;
            float s1x = a.x + m1x, s1y = a.y + m1y, s1z = a.z + m1z;
            float m2x = acx * t2, m2y = acy * t2, m2z = acz * t2;
            rx = s1x + m2x; ry = s1y + m2y; rz = s1z + m2z;
            return Sq(px - rx, py - ry, pz - rz);
        }

        static float Sq(float x, float y, float z) { float r = x * x + y * y + z * z; return r; }

        // Ericson, Real-Time Collision Detection 5.1.5
        static Vector3 ClosestPointTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            Vector3 cp2 = p - c;
            float d5 = Vector3.Dot(ab, cp2), d6 = Vector3.Dot(ac, cp2);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
                return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float den = 1f / (va + vb + vc);
            return a + ab * (vb * den) + ac * (vc * den);
        }
    }
}
