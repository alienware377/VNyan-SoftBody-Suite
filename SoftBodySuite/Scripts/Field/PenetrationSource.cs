using UnityEngine;

namespace SoftBodySuite.Field
{
    // Penetration channel. Order 400. Entirely stateless, by
    // design: axis inside -> walls out, axis gone -> rest, with no integrator to blow up.
    //
    //   Opening   the flesh conform against the axis (walls ride on the surface, never
    //             through it), scaled by the channel paint.
    //   Grip      the flesh follows the axis's per-frame displacement (ctx.dragVec): friction,
    //             not attraction. Pulling flesh toward the axis shrank the channel; following
    //             the direction of the push is what reads as tension.
    //   Clench    a sine pulse modulating the grip.
    //   Jiggle    4D value noise on the nearby flesh, scaled by the shared excitation envelope.
    //   Wetness   not computed per frame (see below).
    //
    // Cost shape
    // ----------
    // With nothing inside the flesh the channel does no per-node work beyond one bounding
    // scan: Prepare finds out which nodes can be inside a collider with a coarse grid (a
    // cell whose centre is further from every collider surface than the cell's own radius
    // holds no inside node, exactly), and Write returns at once because every term of the
    // opening is zero without a conform. With something inside, the conform runs on the
    // inside nodes only and the jiggle noise comes from one lattice table per frame.
    //
    // Why wetness is not worked out
    // --------------------------------------------------------
    // The wetness is meant as a named attribute for a shader to read as sheen. In
    // this runtime the only channel we could push it down is vertex colour, and vertex colour
    // is load-bearing for Poiyomi and MToon setups on real avatars, and writing it would silently
    // change how somebody's model looks the first time they touch this slider. Nothing reads
    // the value, so the per-node loop is gone; Wet builds the same array on request, from the
    // last Prepare, for a future consumer (a material property block, a float texture, an
    // explicit opt-in). This is in the handover: it is a deliberate gap, not a dropped feature.
    public class PenetrationSource : FieldSource
    {
        public override string Id { get { return "penetration"; } }
        public override int Order { get { return 400; } }

        const float TAU = 6.283185307f;
        const float NoiseScale = 6f;
        const float NoiseTime = 1.5f;

        Vector3[] conformV;     // flesh conform against the axis; zero except at the nodes of insList
        Vector3[] offs;         // dent + wrap + jiggle, pre-smoothing
        Vector3[] offsSm;
        int[] insList;          // painted nodes inside a collider this frame, ascending
        Vector3[] insCn;        // the collider's outward normal at each of them
        int insCount;
        int[] jIdx;             // nodes that shake this frame
        float[] jAmt;           // and by how much
        int jCount;
        int ns;

        float engagement;
        bool warnedEdge;

        // what the last Prepare saw, for Wet
        SoftBodySuite.FieldRegion lastP;
        float[] lastMask;
        float[] wet;

        // sums over the inside nodes, in node order
        float aPx, aPy, aPz, aNx, aNy, aNz, sumW;

        // coarse grid for the inside scan
        int[] cellOf;
        byte[] cellSt;          // 0 free, 1 holds nodes to test, 2 holds none that can be inside
        int[] cellUsed;
        byte[] coarseSt;        // 0 not tested, 1 may hold an inside node, 2 holds none
        int cellReserved;
        const int MaxCells = 1 << 15;
        const int MaxCoarse = 1 << 11;

        // scan statistics, read by the bench
        internal int StatTested, StatCells, StatCulled, StatCoarse, StatCoarseKept;
        internal int StatMode;

        // per-frame settings handed to the chunk bodies, kept on the source so the pool's
        // delegates are made once and the frame allocates nothing
        readonly VecNoiseTable table = new VecNoiseTable();
        bool useTable;
        float jigW;
        Vector3[] cPos, cNrm;
        FieldCollider cCol;
        Vector3 cPush, cCentre;
        float cAxisQ, cOffset;
        readonly System.Action<int, int> jigBody;

        // with the table a node of the noise is about 0.1 us, so the hand-off to the pool
        // only pays from a couple of thousand nodes (as in NoiseJiggleSource)
        internal static int ParMinJig = 2048;

        // the self-check writes through here when set (a test harness has no Unity log)
        internal static System.Action<string> CheckLog = null;

        public PenetrationSource()
        {
            jigBody = JigChunk;
        }

        public float[] Wet
        {
            get { FillWet(); return wet; }
        }
        public float Engagement { get { return engagement; } }

        void Ensure(int n)
        {
            if (ns == n && conformV != null) return;
            ns = n;
            conformV = new Vector3[n]; offs = new Vector3[n]; offsSm = new Vector3[n];
            insList = new int[n]; insCn = new Vector3[n]; insCount = 0;
            cellOf = new int[n];
            jIdx = new int[n]; jAmt = new float[n];
            wet = null;
        }

        public override bool IsActive(FieldContext ctx)
        {
            if (ctx == null || ctx.p == null || ctx.col == null) return false;
            if (!ctx.col.Any) return false;
            return ctx.p.penEnable > 0.5f;
        }

        public override void Reset() { warnedEdge = false; engagement = 0f; }

        public override void Prepare(FieldContext ctx)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            Ensure(n);
            engagement = 0f;

            // The channel wants a finer cage than the default 8 mm: at 8 mm the 4 mm Collision
            // Offset is half an edge and the opening reads as faceted instead of smooth.
            if (!warnedEdge && ctx.usedEdge > 0.006f)
            {
                warnedEdge = true;
                Debug.LogWarning(string.Concat("[SfxField] Field/Penetration: cage edge is ",
                    (ctx.usedEdge * 1000f).ToString("0.0"), " mm but the channel is tuned for <= 6 mm ",
                    "(Collision Offset ", (p.penOffset * 1000f).ToString("0.0"),
                    " mm). Lower Remesh Size for this region or the opening will look faceted."));
            }

            // last frame's conform goes back to zero: only those nodes were ever written
            for (int k = 0; k < insCount; k++) conformV[insList[k]] = Vector3.zero;
            insCount = 0;
            lastP = p; lastMask = ctx.mask;

            // No capsule reaches this region: every inside test is false, so there is nothing
            // to scan and nothing is engaged. The channel keeps no state between frames (the
            // clench is a sine of the clock, the grip follows this frame's drag), so there is
            // nothing to decay either.
            if (!ctx.capsNear) return;

            float[] mask = ctx.mask;
            Vector3[] pos = ctx.pos;
            Vector3[] nrm = ctx.nrm;
            FieldCollider col = ctx.col;

            // own contact reductions: penetration must work with Contact intensity at 0, so it
            // cannot lean on ctx.pushAxis being filled in by ContactSource
            long t0 = FieldDiag.Stamp();
            ScanInside(ctx);
            if (t0 != 0L) FieldDiag.MarkSince("pen.inside", t0);
            if (insCount == 0) return;

            Vector3 accP = new Vector3(aPx, aPy, aPz), accN = new Vector3(aNx, aNy, aNz);
            float invW = 1f / Mathf.Max(sumW, 1e-6f);
            Vector3 cContact = accP * invW;
            Vector3 nMean = accN * invW;
            Vector3 push = -nMean.normalized;
            float axisQ = Mathf.Min(nMean.magnitude * 2f, 1f);

            // splay 0 here: a channel wall has nowhere to
            // spill sideways to.
            t0 = FieldDiag.Stamp();
            cCol = col; cPos = pos; cNrm = nrm;
            cPush = push; cCentre = cContact; cAxisQ = axisQ; cOffset = p.penOffset;
            ConformRange(0, insCount);
            cCol = null; cPos = null; cNrm = null;
            if (t0 != 0L) FieldDiag.MarkSince("pen.conform", t0);

            float maxStretch = 0f;
            for (int k = 0; k < insCount; k++)
            {
                int i = insList[k];
                float mi = mask != null ? mask[i] : 1f;
                Vector3 cv = conformV[i];
                float sq = cv.x * cv.x + cv.y * cv.y + cv.z * cv.z;
                float st = Mathf.Sqrt(sq);
                float sw = st * mi;
                if (sw > maxStretch) maxStretch = sw;
            }

            // Engagement is the max of stretch*mask over the cage, not the mean.
            // The peak stretch anywhere in the channel scales the drag of all the masked flesh,
            // so the whole region moves with the push instead of only the ring that is touched.
            engagement = Mathf.Min(maxStretch / 0.005f, 1.2f);
        }

        void ConformRange(int lo, int hi)
        {
            FieldCollider col = cCol;
            Vector3[] pos = cPos, nrm = cNrm;
            Vector3 push = cPush, cc = cCentre;
            float axisQ = cAxisQ, off = cOffset;
            int[] list = insList;
            for (int k = lo; k < hi; k++)
            {
                int i = list[k];
                conformV[i] = Conform(col, pos[i], nrm[i], push, cc, axisQ, off, insCn[k]);
            }
        }

        // FieldCollider.FleshConform with splay 0 for a node already known to be inside (icn
        // is its inside normal), minus the work that cannot change the answer:
        //   the inside test is not repeated, and
        //   with splay 0 the sideways escape only gets a weight when the push ray found
        //   nothing or the axis is poor (axisQ < 1); otherwise its ray is not fired.
        // The arithmetic is the one in FleshConform, step for step.
        static Vector3 Conform(FieldCollider col, Vector3 p, Vector3 nrm, Vector3 push, Vector3 cContact,
                               float axisQ, float offset, Vector3 icn)
        {
            float tA = 0f; Vector3 posA = p, nrmA = nrm;
            bool hitA = push.sqrMagnitude > 1e-12f && col.Ray(p, push, FieldCollider.RayLength, out tA, out posA, out nrmA);
            if (!hitA) { tA = 0f; posA = p; }
            float validA = hitA ? 1f : 0f;

            float tR = 0f; Vector3 posR = p, nrmR = nrm;
            float validR = 0f;
            float wR = 0f;
            if (!hitA || axisQ < 1f)
            {
                Vector3 rel = p - cContact;
                Vector3 tang = rel - push * Vector3.Dot(rel, push);
                float tl = tang.magnitude;
                Vector3 rdir = tl > 1e-7f ? tang / tl : Vector3.zero;
                bool hitR = rdir.sqrMagnitude > 1e-12f && col.Ray(p, rdir, FieldCollider.RayLength, out tR, out posR, out nrmR);
                if (!hitR) { tR = 0f; posR = p; }
                validR = hitR ? 1f : 0f;

                // splay 0: the smooth-min weight is 0 and only the two fallbacks can raise it
                float dA2 = tA * tA;
                float dR2 = tR * tR;
                float fall = 1f / (1f + dR2 * 400f);
                float num = dA2 * 0f * fall;
                float den = num + dR2 * 1f + 1e-8f;
                wR = num / den;
                wR *= validR;
                float f1 = (1f - validA) * validR; if (f1 > wR) wR = f1;
                float f2 = (1f - axisQ) * validR; if (f2 > wR) wR = f2;
            }
            float anyHit = validA > validR ? validA : validR;

            Vector3 target = posA * (1f - wR) + posR * wR;

            Vector3 esc = target - p;
            float pen = esc.magnitude;
            if (FieldCollider.selfRangeGuard && pen > FieldCollider.SELF_RANGE)
            {
                FieldCollider.selfRangeRejects++;
                return Vector3.zero;
            }
            Vector3 escN = pen > 1e-7f ? esc / pen : icn;
            float ramp = Mathf.Min(pen / (offset * 2f + 1e-5f), 1f);
            Vector3 target2 = target + escN * (offset * ramp);
            return (target2 - p) * anyHit;
        }

        // ------------------------------------------------------------------ inside scan
        // Lists the painted nodes that are inside a collider, in node order, and sums
        // their position and normal weighted by paint (aP*, aN*, sumW).
        //
        // The inside test is an analytic walk over every collider, and a cage has thousands
        // of nodes, so most of the nodes are ruled out first, in two steps that cannot
        // rule out a node that is inside:
        //   a point c that is outside every collider and whose nearest collider surface is
        //   further away than R has no point inside any collider within R of it.
        // That is applied to the box round the painted nodes and then to the cells of a
        // coarse grid over that box; nodes of a ruled-out cell are not tested.
        void ScanInside(FieldContext ctx)
        {
            int n = ctx.n;
            float[] mask = ctx.mask;
            Vector3[] pos = ctx.pos, nrm = ctx.nrm;
            FieldCollider col = ctx.col;
            sumW = 0f; aPx = 0f; aPy = 0f; aPz = 0f; aNx = 0f; aNy = 0f; aNz = 0f;
            StatTested = 0; StatCells = 0; StatCulled = 0; StatCoarse = 0; StatCoarseKept = 0;

            int mode = Broad(ctx);
            StatMode = mode;
            if (mode == 0) return;
            int[] cof = cellOf;
            byte[] cst = cellSt;
            int[] list = insList;
            int cnt = 0, tested = 0;
            for (int i = 0; i < n; i++)
            {
                float w = mask != null ? mask[i] : 1f;
                if (w <= 0f) continue;
                if (mode == 2 && cst[cof[i]] == 2) continue;
                tested++;
                float depth; Vector3 cp, cn;
                if (!col.InsideAnalytic(pos[i], out depth, out cp, out cn)) continue;
                insCn[cnt] = cn;
                list[cnt++] = i;
                Vector3 pv = pos[i], nv = nrm[i];
                float mx = pv.x * w, my = pv.y * w, mz = pv.z * w;
                aPx = aPx + mx; aPy = aPy + my; aPz = aPz + mz;
                float qx = nv.x * w, qy = nv.y * w, qz = nv.z * w;
                aNx = aNx + qx; aNy = aNy + qy; aNz = aNz + qz;
                sumW += w;
            }
            insCount = cnt;
            StatTested = tested;
            if (mode == 2)
            {
                int[] used = cellUsed;
                for (int u = 0; u < StatCells; u++) cst[used[u]] = 0;
                cst[cellReserved] = 0;
            }
        }

        // c outside every collider, and every collider surface further than r from it
        static bool FarFromAll(FieldCollider col, Vector3 c, float r)
        {
            float depth; Vector3 cp, cn;
            if (col.InsideAnalytic(c, out depth, out cp, out cn)) return false;
            float dist;
            if (!col.ClosestAnalytic(c, out cp, out cn, out dist)) return true;   // no collider at all
            return dist > r;                                                      // NaN is not far
        }

        // 0: no painted node can be inside a collider. 1: no usable bound, test every painted
        // node. 2: cellOf / cellSt say which fine cells can hold an inside node.
        //
        // Three levels, each only looked at when the one above could not rule the nodes out:
        // the box round the painted nodes, coarse cells of 3 x 3 x 3 fine cells (tested all
        // together, so a far-away collider costs a few dozen tests), then the fine cells that
        // hold painted nodes.
        int Broad(FieldContext ctx)
        {
            int n = ctx.n;
            float[] mask = ctx.mask;
            Vector3[] pos = ctx.pos;
            FieldCollider col = ctx.col;

            float x0 = float.PositiveInfinity, y0 = x0, z0 = x0;
            float x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
            float chk = 0f;
            bool any = false;
            for (int i = 0; i < n; i++)
            {
                float w = mask != null ? mask[i] : 1f;
                if (w <= 0f) continue;
                any = true;
                Vector3 pv = pos[i];
                float x = pv.x, y = pv.y, z = pv.z;
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                if (z < z0) z0 = z; if (z > z1) z1 = z;
                chk += x + y + z;
            }
            if (!any) return 0;
            // a NaN or infinite position is "inside" to the plain test; leave those to it
            if (float.IsNaN(chk) || float.IsInfinity(chk)) return 1;
            float ex = x1 - x0, ey = y1 - y0, ez = z1 - z0;
            if (ex > 100f || ey > 100f || ez > 100f) return 1;

            float hx = ex * 0.5f, hy = ey * 0.5f, hz = ez * 0.5f;
            Vector3 centre = new Vector3(x0 + hx, y0 + hy, z0 + hz);
            float rBox = Mathf.Sqrt(hx * hx + hy * hy + hz * hz) + 1e-4f;
            if (FarFromAll(col, centre, rBox)) return 0;

            // fine cell edge; coarse cells are three fine cells wide
            float edge = Mathf.Clamp(ctx.usedEdge * 4f, 0.015f, 0.05f);
            int nx, ny, nz, cnx, cny, cnz;
            for (;;)
            {
                nx = (int)(ex / edge) + 1; ny = (int)(ey / edge) + 1; nz = (int)(ez / edge) + 1;
                cnx = (nx + 2) / 3; cny = (ny + 2) / 3; cnz = (nz + 2) / 3;
                if ((long)nx * ny * nz < MaxCells && (long)cnx * cny * cnz <= MaxCoarse) break;
                edge *= 1.5f;
            }
            int cells = nx * ny * nz, ccells = cnx * cny * cnz;
            if (cellSt == null || cellSt.Length < cells + 1) { cellSt = new byte[cells + 1]; cellUsed = new int[cells]; }
            if (coarseSt == null || coarseSt.Length < ccells) coarseSt = new byte[ccells];
            byte[] cst = cellSt, kst = coarseSt;
            System.Array.Clear(kst, 0, ccells);

            // coarse cells: all of them, whether or not a node is in them
            float rCoarse = edge * 3f * 0.8660254f + 1e-4f;
            float ce = edge * 3f;
            int keep = 0;
            for (int cz = 0; cz < cnz; cz++)
                for (int cy = 0; cy < cny; cy++)
                    for (int cx = 0; cx < cnx; cx++)
                    {
                        Vector3 c = new Vector3(x0 + (cx + 0.5f) * ce, y0 + (cy + 0.5f) * ce, z0 + (cz + 0.5f) * ce);
                        int id = (cz * cny + cy) * cnx + cx;
                        if (FarFromAll(col, c, rCoarse)) kst[id] = 2; else keep++;
                    }
            StatCoarse = ccells; StatCoarseKept = keep;
            if (keep == 0) return 0;

            // the nodes of the coarse cells that stay, into fine cells; the last slot of cst
            // stands for "ruled out already"
            int[] used = cellUsed, cof = cellOf;
            cst[cells] = 2;
            cellReserved = cells;
            float inv = 1f / edge;
            int nu = 0;
            for (int i = 0; i < n; i++)
            {
                float w = mask != null ? mask[i] : 1f;
                if (w <= 0f) continue;
                Vector3 pv = pos[i];
                int cx = (int)((pv.x - x0) * inv), cy = (int)((pv.y - y0) * inv), cz = (int)((pv.z - z0) * inv);
                if (cx >= nx) cx = nx - 1; if (cx < 0) cx = 0;
                if (cy >= ny) cy = ny - 1; if (cy < 0) cy = 0;
                if (cz >= nz) cz = nz - 1; if (cz < 0) cz = 0;
                if (kst[((cz / 3) * cny + cy / 3) * cnx + cx / 3] == 2) { cof[i] = cells; continue; }
                int cell = (cz * ny + cy) * nx + cx;
                cof[i] = cell;
                if (cst[cell] == 0) { cst[cell] = 1; used[nu++] = cell; }
            }

            // the fine cells that hold nodes
            float rCell = edge * 0.8660254f + 1e-4f;
            int culled = 0;
            for (int u = 0; u < nu; u++)
            {
                int cell = used[u];
                int cx = cell % nx, t = cell / nx;
                int cy = t % ny, cz = t / ny;
                Vector3 c = new Vector3(x0 + (cx + 0.5f) * edge, y0 + (cy + 0.5f) * edge, z0 + (cz + 0.5f) * edge);
                if (FarFromAll(col, c, rCell)) { cst[cell] = 2; culled++; }
            }
            StatCells = nu; StatCulled = culled;
            if (culled == nu)
            {
                for (int u = 0; u < nu; u++) cst[used[u]] = 0;
                cst[cells] = 0;
                StatCells = 0;
                return 0;
            }
            return 2;
        }

        // ------------------------------------------------------------------ write
        public override void Write(FieldContext ctx, DeformField f)
        {
            // The penetration effect has no corrective smooth and no volume-preserve
            // stage; it does its own blur and ends. Only the hard anti-clip guarantee is
            // asked for, because that is the promise the channel is making.
            f.Require(FieldPostFlags.AntiClip);

            bool check = CheckDue(insCount > 0);
            long t0 = FieldDiag.Stamp();
            bool did = Solve(ctx, f);
            if (did) ApplyTo(ctx, f);
            if (t0 != 0L) FieldDiag.MarkSince("pen.write", t0);
            if (check) CheckAgainstRef(ctx, f, did);
        }

        // Fills offsSm. False when nothing was done because every term is zero: without a
        // conform the engagement is 0, so grip and jiggle are zero too, and the dent of a
        // node without a conform is zero.
        bool Solve(FieldContext ctx, DeformField f)
        {
            if (engagement <= 0f) return false;
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            float[] mask = ctx.mask;
            Vector3[] pos = ctx.pos;

            float pulse = 1f + Mathf.Sin(ctx.time * p.clenchSpeed * TAU) * p.clenchAmount;
            float tight = 0.3f + p.tightness * 0.7f;
            float cap = Mathf.Max(p.reach * 2f, 0.006f);          // skin stretches, then slips
            Vector3 drag = ctx.dragVec;
            float jigBase = p.penJiggle * 0.02f;                  // noise is +-0.5, scale to mm
            float grip = p.gripIntensity;
            float eng = engagement;
            float[] ex = f.excite;
            bool jigOn = jigBase != 0f && ex != null;
            bool dragZero = drag.x == 0f && drag.y == 0f && drag.z == 0f;
            float dgx = drag.x, dgy = drag.y, dgz = drag.z;

            Vector3[] cv = conformV;
            Vector3[] o = offs;
            int[] ji = jIdx; float[] ja = jAmt;
            int jc = 0;
            float bx0 = float.MaxValue, by0 = float.MaxValue, bz0 = float.MaxValue;
            float bx1 = float.MinValue, by1 = float.MinValue, bz1 = float.MinValue;

            for (int i = 0; i < n; i++)
            {
                float mi = mask != null ? mask[i] : 1f;
                if (mi <= 0f) { o[i] = Vector3.zero; continue; }

                float cm = Mathf.Clamp01(mi);
                Vector3 c = cv[i];
                float dx = c.x * cm, dy = c.y * cm, dz = c.z * cm;

                float ox, oy, oz;
                if (dragZero)
                {
                    ox = dx; oy = dy; oz = dz;
                }
                else
                {
                    float follow = grip * eng * tight * pulse * mi;
                    float wx = dgx * follow, wy = dgy * follow, wz = dgz * follow;
                    float sq = wx * wx + wy * wy + wz * wz;
                    float wm = Mathf.Sqrt(sq);
                    if (wm > cap && wm > 1e-6f)
                    {
                        float k = cap / wm;
                        wx = wx * k; wy = wy * k; wz = wz * k;
                    }
                    ox = dx + wx; oy = dy + wy; oz = dz + wz;
                }
                o[i] = new Vector3(ox, oy, oz);

                if (jigOn)
                {
                    float amt = jigBase * ex[i] * mi * eng;
                    if (amt > 1e-9f)
                    {
                        ji[jc] = i; ja[jc] = amt; jc++;
                        Vector3 pv = pos[i];
                        float sx = pv.x * NoiseScale, sy = pv.y * NoiseScale, sz = pv.z * NoiseScale;
                        if (sx < bx0) bx0 = sx; if (sx > bx1) bx1 = sx;
                        if (sy < by0) by0 = sy; if (sy > by1) by1 = sy;
                        if (sz < bz0) bz0 = sz; if (sz > bz1) bz1 = sz;
                    }
                }
            }
            jCount = jc;

            if (jc > 0)
            {
                long t1 = FieldDiag.Stamp();
                // One hash of a lattice point serves every node around it (see VecNoiseTable);
                // live evaluation is 96 hashes a node. A region so wide that the table would
                // cost as much as evaluating live keeps the live path.
                jigW = ctx.time * NoiseTime;
                int pts = VecNoiseTable.Estimate(bx0, by0, bz0, bx1, by1, bz1);
                useTable = pts >= 0 && (long)pts * 2 <= (long)jc * 40
                    && table.Build(jigW, NoiseScale, bx0, by0, bz0, bx1, by1, bz1);
                cPos = pos;
                int parMin = useTable ? ParMinJig : 4096;
                if (jc >= parMin) ParallelLoop.For(jc, parMin, jigBody);
                else JigChunk(0, jc);
                cPos = null;
                if (t1 != 0L) FieldDiag.MarkSince("pen.noise", t1);
            }

            int it = FieldPost.ScaledIters(p.penSmoothing, ctx.dens);
            ctx.blur.Blur(offs, mask, it, 0.85f, offsSm);
            return true;
        }

        // the noise on the nodes of the jiggle list, added to what the dent and grip left
        void JigChunk(int lo, int hi)
        {
            int[] ji = jIdx; float[] ja = jAmt;
            Vector3[] pos = cPos, o = offs;
            VecNoiseTable tb = table;
            bool tab = useTable;
            float w = jigW;
            for (int k = lo; k < hi; k++)
            {
                int i = ji[k];
                float amt = ja[k];
                Vector3 pv = pos[i];
                float wx, wy, wz;
                if (!tab || !tb.Eval(pv.x * NoiseScale, pv.y * NoiseScale, pv.z * NoiseScale, out wx, out wy, out wz))
                {
                    Vector3 nv = ValueNoise.Value4DVec(pv, w, NoiseScale);
                    wx = nv.x; wy = nv.y; wz = nv.z;
                }
                float jx = wx * amt, jy = wy * amt, jz = wz * amt;
                Vector3 cur = o[i];
                o[i] = new Vector3(cur.x + jx, cur.y + jy, cur.z + jz);
            }
        }

        void ApplyTo(FieldContext ctx, DeformField f)
        {
            int n = ctx.n;
            Vector3[] sm = offsSm;
            Vector3[] dc = f.dispContact;
            for (int i = 0; i < n; i++)
            {
                Vector3 s = sm[i];
                float sq = s.x * s.x + s.y * s.y + s.z * s.z;
                if (sq <= 1e-18f) continue;
                Vector3 d = dc[i];
                dc[i] = new Vector3(d.x + s.x, d.y + s.y, d.z + s.z);
            }
        }

        // ------------------------------------------------------------------ wetness
        // wet where the axis penetrates or stretches locally, by paint weight. Only on request.
        void FillWet()
        {
            if (conformV == null || lastP == null) return;
            if (wet == null || wet.Length != ns) wet = new float[ns];
            else System.Array.Clear(wet, 0, ns);
            for (int k = 0; k < insCount; k++)
            {
                int i = insList[k];
                float mi = lastMask != null ? lastMask[i] : 1f;
                Vector3 cv = conformV[i];
                float st = Mathf.Sqrt(cv.x * cv.x + cv.y * cv.y + cv.z * cv.z);
                wet[i] = Mathf.Clamp01(1f + st / 0.003f) * lastP.wetness * mi;
            }
        }

        // ------------------------------------------------------------------ self-check
        // The channel as it was before the inside scan, the conform list and the noise table:
        // every node tested, the arrays cleared and filled in full, the noise evaluated live.
        // Due on the third frame with something inside and then every 600th, the first 8
        // times; a frame with nothing inside is checked now and then too (the inside scan
        // must not miss a node the plain test finds).
        static int liveChecks, liveSince, idleChecks, idleSince;

        static bool CheckDue(bool live)
        {
            if (live)
            {
                if (liveChecks >= 8) return false;
                return ++liveSince >= (liveChecks == 0 ? 3 : 600);
            }
            if (idleChecks >= 2) return false;
            return ++idleSince >= (idleChecks == 0 ? 60 : 1200);
        }

        internal float LastConformGap;
        Vector3[] rConform, rOffs, rSm;
        float[] rInside;
        int[] rList;

        void CheckAgainstRef(FieldContext ctx, DeformField f, bool did)
        {
            bool live = insCount > 0;
            if (live) { liveSince = 0; liveChecks++; } else { idleSince = 0; idleChecks++; }
            int n = ctx.n;
            if (rConform == null || rConform.Length != n)
            {
                rConform = new Vector3[n]; rOffs = new Vector3[n]; rSm = new Vector3[n];
                rInside = new float[n]; rList = new int[n];
            }
            int rc;
            float rEng = RefSolve(ctx, f, out rc);

            int bad = 0;
            float largest = 0f;
            // the same nodes found inside
            bool sameSet = rc == insCount;
            for (int k = 0; sameSet && k < rc; k++) if (rList[k] != insList[k]) sameSet = false;
            if (!sameSet) { bad++; largest = float.PositiveInfinity; }
            float de = Mathf.Abs(rEng - engagement);
            if (de > 1e-6f || float.IsNaN(de)) { bad++; if (de > largest || float.IsNaN(de)) largest = de; }
            // the conform of every node found inside, against the one FleshConform gives
            float cLargest = 0f;
            for (int k = 0; sameSet && k < rc; k++)
            {
                int i = insList[k];
                Vector3 a = conformV[i], b = rConform[i];
                float d = Mathf.Max(Mathf.Abs(a.x - b.x), Mathf.Max(Mathf.Abs(a.y - b.y), Mathf.Abs(a.z - b.z)));
                if (d > cLargest || float.IsNaN(d)) cLargest = d;
                if (d > 1e-6f || float.IsNaN(d)) bad++;
            }
            if (cLargest > largest) largest = cLargest;
            LastConformGap = cLargest;
            for (int i = 0; i < n; i++)
            {
                Vector3 a = Vector3.zero, b = Vector3.zero;
                if (did) { Vector3 s = offsSm[i]; if (s.sqrMagnitude > 1e-18f) a = s; }
                Vector3 r = rSm[i];
                if (r.sqrMagnitude > 1e-18f) b = r;
                float d = Mathf.Max(Mathf.Abs(a.x - b.x), Mathf.Max(Mathf.Abs(a.y - b.y), Mathf.Abs(a.z - b.z)));
                if (d > largest || float.IsNaN(d)) largest = d;
                if (d > 1e-6f || float.IsNaN(d)) bad++;
            }
            string msg = "[SoftBody] pass2 check 'penetration channel" + (live ? "" : " idle") + "': " + bad + " of " + (n + 2)
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
            if (CheckLog != null) CheckLog(msg); else FieldDiag.Check(msg);
            if (liveChecks >= 8 && idleChecks >= 2) { rConform = null; rOffs = null; rSm = null; rInside = null; rList = null; }
        }

        // the old Prepare and Write bodies, into the r* arrays; returns the engagement and
        // leaves the smoothed result in rSm (zero when nothing is engaged)
        float RefSolve(FieldContext ctx, DeformField f, out int listCount)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            float[] mask = ctx.mask;
            Vector3[] pos = ctx.pos;
            Vector3[] nrm = ctx.nrm;
            FieldCollider col = ctx.col;

            float sw0 = 0f;
            Vector3 accP = Vector3.zero, accN = Vector3.zero;
            listCount = 0;
            for (int i = 0; i < n; i++)
            {
                float depth; Vector3 cp, cn;
                bool inside = col.InsideAnalytic(pos[i], out depth, out cp, out cn);
                rInside[i] = inside ? 1f : 0f;
                if (!inside) continue;
                float w = mask != null ? mask[i] : 1f;
                if (w <= 0f) continue;
                rList[listCount++] = i;
                accP += pos[i] * w; accN += nrm[i] * w; sw0 += w;
            }
            float invW = 1f / Mathf.Max(sw0, 1e-6f);
            Vector3 cContact = accP * invW;
            Vector3 nMean = accN * invW;
            Vector3 push = -nMean.normalized;
            float axisQ = Mathf.Min(nMean.magnitude * 2f, 1f);

            float maxStretch = 0f;
            for (int i = 0; i < n; i++)
            {
                float mi = mask != null ? mask[i] : 1f;
                if (rInside[i] <= 0f) { rConform[i] = Vector3.zero; continue; }
                Vector3 conform; float pen; Vector3 escDir;
                col.FleshConform(pos[i], nrm[i], push, cContact, axisQ, 0f, p.penOffset,
                                 out conform, out pen, out escDir);
                rConform[i] = conform;
                float st = conform.magnitude;
                float sw = st * mi;
                if (sw > maxStretch) maxStretch = sw;
            }
            float eng = Mathf.Min(maxStretch / 0.005f, 1.2f);

            float pulse = 1f + Mathf.Sin(ctx.time * p.clenchSpeed * TAU) * p.clenchAmount;
            float tight = 0.3f + p.tightness * 0.7f;
            float cap = Mathf.Max(p.reach * 2f, 0.006f);
            Vector3 drag = ctx.dragVec;
            float jigBase = p.penJiggle * 0.02f;

            for (int i = 0; i < n; i++)
            {
                float mi = mask != null ? mask[i] : 1f;
                if (mi <= 0f) { rOffs[i] = Vector3.zero; continue; }

                Vector3 dent = rConform[i] * Mathf.Clamp01(mi);

                float follow = p.gripIntensity * eng * tight * pulse * mi;
                Vector3 wrap = drag * follow;
                float wm = wrap.magnitude;
                if (wm > cap && wm > 1e-6f) wrap *= cap / wm;

                Vector3 jig = Vector3.zero;
                float ex = f.excite != null ? f.excite[i] : 0f;
                float jigAmt = jigBase * ex * mi * eng;
                if (jigAmt > 1e-9f)
                    jig = ValueNoise.Value4DVec(pos[i], ctx.time * NoiseTime, NoiseScale) * jigAmt;

                rOffs[i] = dent + wrap + jig;
            }

            int it = FieldPost.ScaledIters(p.penSmoothing, ctx.dens);
            ctx.blur.Blur(rOffs, mask, it, 0.85f, rSm);
            return eng;
        }

        public override void Describe(UiSchema schema)
        {
            const string S = "Field · Penetration";
            schema.AddSection(S);

            schema.AddToggle(S, "fx_pen_on", "Penetration", false, GetOn, SetOn);
            schema.Tooltip("fx_pen_on",
                "On: an object pushed into the flesh opens a channel whose walls hug it and drag along with "
                + "movement. Off: no channel effect. Needs a collider inside the painted region. Works together "
                + "with: Cage Edge (Field · Cage): it works best at 6 mm or finer, or the opening looks "
                + "faceted.");

            schema.AddSlider(S, "fx_grip", "Grip Intensity", 0f, 2f, 1.5f, GetGrip, SetGrip);
            schema.Tooltip("fx_grip",
                "While something is inside the opening, the flesh around it is dragged back against her own "
                + "movement, like skin lagging behind. Higher: more drag. 0 = no drag (the opening still "
                + "forms). It only shows while she moves. Tightness scales it and Reach limits it.");

            schema.AddSlider(S, "fx_tight", "Tightness", 0f, 1f, 0.9f, GetTight, SetTight);
            schema.Tooltip("fx_tight",
                "How firmly the flesh around the opening holds. Higher: a stronger grip. Lower: looser. 0 = "
                + "it still keeps about a third of the grip, it never lets go fully. Works together with: Grip "
                + "Intensity, which it multiplies.");

            schema.AddSlider(S, "fx_reach", "Reach", 0.002f, 0.3f, 0.025f, GetReach, SetReach);
            schema.Tooltip("fx_reach",
                "The most the skin is dragged before it slips, in metres: double this value, never less than "
                + "6 mm. 0.025 = up to 5 cm. Higher: skin follows further. Lower: it slips sooner. It rarely "
                + "shows unless she moves fast, because each frame's drag is small.");

            schema.AddSlider(S, "fx_clench", "Clench Amount", 0f, 1f, 0.5f, GetClench, SetClench);
            schema.Tooltip("fx_clench",
                "A pulsing squeeze on the grip. Higher: stronger pulses. 0 = a steady grip. It works on the "
                + "drag, so it only shows while she moves. The pulse rate is set by Clench Speed.");

            schema.AddSlider(S, "fx_clenchspd", "Clench Speed", 0f, 20f, 5f, GetClenchSpd, SetClenchSpd);
            schema.Tooltip("fx_clenchspd",
                "How fast the squeeze pulses, in pulses per second. 5 = five pulses a second. 0 = no pulsing. "
                + "Only matters when Clench Amount is above 0.");

            schema.AddSlider(S, "fx_penjig", "Jiggle", 0f, 2f, 0.3f, GetJiggle, SetJiggle);
            schema.Tooltip("fx_penjig",
                "A small shiver of the flesh near the opening after something pushes in. Higher: more shiver. "
                + "0 = off. Works together with: Impact Sensitivity (Field · Impulse): it rides on that shake "
                + "energy, which only exists with a Penetration preset or when Ripple or Fat Jiggle is on.");

            schema.AddSlider(S, "fx_wet", "Wetness", 0f, 1f, 0.4f, GetWet, SetWet);
            schema.Tooltip("fx_wet",
                "Meant to give a wet look, but it changes nothing you can see yet: the value is worked out "
                + "and nothing uses it. Moving it up or down makes no difference to the avatar.");

            schema.AddSlider(S, "fx_penoffset", "Collision Offset", 0f, 0.2f, 0.004f, GetOffset, SetOffset);
            schema.Tooltip("fx_penoffset",
                "Space kept between the flesh and the object inside, in metres. 0.004 = 4 mm. Higher: a wider "
                + "opening. Lower: walls hug the object closely. 0 = flesh touches it. Too high: a big hole. "
                + "Needs a fine cage (Cage Edge, Field · Cage) or tiny values look faceted.");

            schema.AddSlider(S, "fx_pensm", "Smoothing", 0f, 10f, 3f, GetSmoothing, SetSmoothing);
            schema.Tooltip("fx_pensm",
                "Smooths the whole channel. Higher: rounder, softer walls but less sharp detail. 0 = off. "
                + "Costs a little fps at high values.");
        }

        static float GetOn(SoftBodySuite.FieldRegion r) { return r.penEnable; }
        static void SetOn(SoftBodySuite.FieldRegion r, float v) { r.penEnable = v; }
        static float GetGrip(SoftBodySuite.FieldRegion r) { return r.gripIntensity; }
        static void SetGrip(SoftBodySuite.FieldRegion r, float v) { r.gripIntensity = v; }
        static float GetTight(SoftBodySuite.FieldRegion r) { return r.tightness; }
        static void SetTight(SoftBodySuite.FieldRegion r, float v) { r.tightness = v; }
        static float GetReach(SoftBodySuite.FieldRegion r) { return r.reach; }
        static void SetReach(SoftBodySuite.FieldRegion r, float v) { r.reach = v; }
        static float GetClench(SoftBodySuite.FieldRegion r) { return r.clenchAmount; }
        static void SetClench(SoftBodySuite.FieldRegion r, float v) { r.clenchAmount = v; }
        static float GetClenchSpd(SoftBodySuite.FieldRegion r) { return r.clenchSpeed; }
        static void SetClenchSpd(SoftBodySuite.FieldRegion r, float v) { r.clenchSpeed = v; }
        static float GetJiggle(SoftBodySuite.FieldRegion r) { return r.penJiggle; }
        static void SetJiggle(SoftBodySuite.FieldRegion r, float v) { r.penJiggle = v; }
        static float GetWet(SoftBodySuite.FieldRegion r) { return r.wetness; }
        static void SetWet(SoftBodySuite.FieldRegion r, float v) { r.wetness = v; }
        static float GetOffset(SoftBodySuite.FieldRegion r) { return r.penOffset; }
        static void SetOffset(SoftBodySuite.FieldRegion r, float v) { r.penOffset = v; }
        static float GetSmoothing(SoftBodySuite.FieldRegion r) { return r.penSmoothing; }
        static void SetSmoothing(SoftBodySuite.FieldRegion r, float v) { r.penSmoothing = v; }
    }
}
