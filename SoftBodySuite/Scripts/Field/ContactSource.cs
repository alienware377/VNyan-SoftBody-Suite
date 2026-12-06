using System;
using System.Threading;
using UnityEngine;

namespace SoftBodySuite.Field
{
    // The flesh conform: the contact core, made of the flesh conform and the natural
    // squish core. Order 100, so it runs
    // first and every later source can read the contact reductions it publishes.
    //
    // Two passes:
    //   Pass 1, soft footprint: the conform vector is diffused (Shape Smoothing) before it is
    //           applied, so the footprint becomes the local average of the contact. Hard
    //           collider edges round off and the outer rim anticipates the dent instead of
    //           cutting dead. Volume piles on top of it: displaced material heaps up along the
    //           smoothed escape direction, scaled by the halo. Without the pile the radial
    //           escape stamps a flat shelf on the collider's face (measured).
    //   Pass 2, hard cleanup: a classic proximity conform at the already displaced position,
    //           scaled by Contact Hardness. Below 1 it leaves a slight overlap, which is what
    //           flesh does.
    //
    // The outer ring bulge and the lateral flow are not here: they are FieldPost's
    // pass (a), reading f.halo and f.seed, because they must run once for all sources.
    //
    // Cost, and what keeps it small. Almost every frame touches a handful of nodes or none:
    //   * the inside test is skipped for whole cells of the cage that no collider can reach
    //     (FindInside), so a frame with nothing near costs one sweep for the bounds;
    //   * only the nodes that are inside a collider run the conform, and they run it on
    //     several threads (FleshConformPure);
    //   * the two diffusions only visit the nodes the contact can reach in that many rounds
    //     (BandBlur): outside that ball the blurred value is exactly zero;
    //   * pass 2 only visits nodes pass 1 moved and nodes that start inside a collider, the
    //     only ones the conform can return anything for.
    // Prepare and Write keep the old code as PrepareRef / WriteRef for the self-check.
    public class ContactSource : FieldSource
    {
        public override string Id { get { return "contact"; } }
        public override int Order { get { return 100; } }

        // how many nodes the limiter caught last frame, for the telemetry line
        public static int clampedThisFrame;

        // test switches (the bench turns them off one at a time)
        internal static bool Banded = true;      // blur only the ball the contact can reach
        internal static bool CellCull = true;    // skip the inside test for cells no collider reaches
        internal static bool Threaded = true;    // conform sweep and pass 2 on the loop pool
        internal static bool UseCapsNear = true; // honour ctx.capsNear
        internal static bool ChecksOff;          // no self-check frames (the allocation test)
        // a ball bigger than this share of the cage is not worth the bookkeeping: full blur
        internal static float BailShare = 0.6f;
        // at least this many items before a loop of heavy per-node work goes to the pool
        internal static int CandPar = 384;
        internal static int ConfPar = 24;
        internal static int Pass2Par = 192;
        // test hook: where the self-check lines go (the plugin logs them when null)
        public static Action<string> CheckLog;

        // per-node scratch, grown only when the cage changes
        Vector3[] seedVec;      // pre-blur contact seed (conform * yield), zero outside the inside nodes
        float[] seedMag;        // |seedVec|
        Vector3[] soft;         // pass-1 diffused footprint, zero outside the last ball
        bool scratchDirty;      // seedVec / seedMag hold last frame's contact
        int ns;

        // the nodes inside a collider this frame, ascending, and what the inside test found
        int[] insList; int insCount;
        bool[] insideB;
        Vector3[] icp, icn;     // surface point and normal under the node (inside nodes only)
        bool[] ilimb;           // the deepest capsule was a limb

        // inside-test culling
        int[] candList; int candCount;
        byte[] cellState;       // 0 not looked at, 2 no collider can reach it, 3 one might
        float[] cellMargin;     // for a free cell: how much further than its own reach the nearest collider is
        int[] cellOfNode;       // the cell each node was put in (-1: none)
        bool gridOk;            // cellState / cellMargin / cellOfNode describe this frame
        const int MaxCells = 4096;
        internal static float CellSize = 0.06f;

        // pass-1 / pass-2 work list: the nodes the diffusions reached, then the inside nodes
        // pass 1 did not already have
        int[] work, mark; int markId;

        readonly BandBlur bbSoft = new BandBlur();
        readonly BandBlur bbHalo = new BandBlur();

        // loop bodies are built once; their inputs travel in the job fields below
        readonly Action<int, int> candBody, confBody, pass2Body;
        FieldCollider jCol;
        Vector3[] jPos, jNrm;
        float[] jMask;
        int[] jList;
        DeformField jF;
        Vector3 jPush, jCC;
        float jAxisQ, jSplay, jOffset, jFpScale, jIntensity, jDent, jMaxDent, jHardness;
        bool jFootprint;

        public ContactSource()
        {
            candBody = CandRange;
            confBody = ConfRange;
            pass2Body = Pass2Range;
        }

        public Vector3[] SeedVec { get { return seedVec; } }
        internal int InsideCount { get { return insCount; } }
        internal int dbgSoft, dbgHalo, dbgWork, dbgCand;

        void Ensure(int n)
        {
            if (ns == n && seedVec != null) return;
            ns = n;
            seedVec = new Vector3[n]; seedMag = new float[n]; soft = new Vector3[n];
            insList = new int[n]; insCount = 0;
            insideB = new bool[n]; icp = new Vector3[n]; icn = new Vector3[n]; ilimb = new bool[n];
            candList = new int[n]; candCount = 0;
            work = new int[n]; mark = new int[n]; markId = 0;
            cellState = new byte[MaxCells]; cellMargin = new float[MaxCells]; cellOfNode = new int[n];
            scratchDirty = false;
        }

        // The knob that switches the conform on is not the same one in every family, and
        // testing p.intensity everywhere made two of them unswitchable:
        //   footprint families (Ripple, Fat Jiggle) have no Intensity control at all; their
        //     footprint is clamp01(Mask * Dent Depth), so Dent Depth is the gate;
        //   Organic drives the core from Collision Strength through ctx.ovIntensity, and
        //     OrganicSource publishes that in its own IsActive, which runs after this one,
        //     so this has to read the region field directly rather than the override.
        public override bool IsActive(FieldContext ctx)
        {
            if (ctx == null || ctx.p == null || ctx.col == null) return false;
            if (!ctx.col.Any) return false;
            if (ctx.contactFootprint) return ctx.p.dentDepth > 0.0001f;
            if (ctx.family == FieldEffects.Organic)
                return ctx.p.organicEnable > 0.5f && ctx.p.collisionStrength > 0.0001f;
            return ctx.p.intensity > 0.0001f;
        }

        // ---------------------------------------------------------------- reductions
        // One sweep over the cage producing the three global contact statistics the
        // later passes read. Limitation, known and accepted:
        // these are global reductions. Two colliders pressing different parts of the same
        // paint mask blend their axes; axisQuality degrades that case toward the radial escape
        // rather than flattening along an invented direction. One contact per region is the
        // first-class supported case.
        public override void Prepare(FieldContext ctx)
        {
            DeformField f = ctx.field;
            int n = ctx.n;
            Ensure(n);

            float[] mask = (ctx.coreOverride && ctx.ovMask != null) ? ctx.ovMask : ctx.mask;
            Vector3[] pos = ctx.pos;
            Vector3[] nrm = ctx.nrm;
            FieldCollider col = ctx.col;

            long t0 = FieldDiag.Stamp();
            FindInside(col, pos, n, ctx.capsNear || !UseCapsNear);
            FieldDiag.Lap(ref t0, "contact.inside");

            // ascending order, same as the sweep over every node it replaces, so the sums
            // are the same floats
            float sumW = 0f;
            Vector3 accP = Vector3.zero, accN = Vector3.zero;
            for (int k = 0; k < insCount; k++)
            {
                int i = insList[k];
                float w = mask != null ? mask[i] : 1f;
                if (w <= 0f) continue;
                accP += pos[i] * w;
                accN += nrm[i] * w;
                sumW += w;
            }

            float invW = 1f / Mathf.Max(sumW, 1e-6f);
            Vector3 cContact = accP * invW;
            Vector3 nMean = accN * invW;
            Vector3 push = -nMean.normalized;
            // Axis quality: |mean(n*w)| * (1/mean_w) * 2, clamped to 1. The means
            // share the same divisor n, so the ratio is |SUM(n*w)| / SUM(w) * 2 exactly, which
            // is nMean.magnitude * 2, not nMean.magnitude/sumW*2. Coherent contact -> 1; an
            // enveloping grip or a pinch, where the normals cancel, -> 0 and the flattening
            // loses its vote to the radial spill.
            float axisQ = Mathf.Min(nMean.magnitude * 2f, 1f);

            ctx.contactCentroid = cContact;
            ctx.pushAxis = push;
            ctx.axisQuality = axisQ;
            ctx.contactActive = sumW > 1e-6f;

            f.contactCentroid = cContact;
            f.pushAxis = push;
            f.axisQuality = axisQ;
            f.contactWeightSum = sumW;
            FieldDiag.Lap(ref t0, "contact.reduce");

            if (CullCheckDue()) CullCheck(ctx, f, n);
        }

        // ---------------------------------------------------------------- inside test
        // Which nodes are inside a collider. The test is per node and costs about one
        // look at every capsule near it, and nearly every node of nearly every frame is
        // nowhere near any. So the cage is cut into cubes of a few centimetres, and a cube
        // whose centre is outside every collider and further from all of them than the
        // cube's own reach is skipped as a whole: every node in it is outside as well
        // (the distance to a capsule's surface changes by at most the distance moved).
        // The same argument is made once for the whole cage first. A cube that might be
        // reached falls back to the plain per-node test, so the answer is the old one.
        void FindInside(FieldCollider col, Vector3[] pos, int n, bool near)
        {
            // last frame's answer is cleared where it was set, not over the whole array
            for (int k = 0; k < insCount; k++) insideB[insList[k]] = false;
            insCount = 0;
            candCount = 0;
            gridOk = false;
            // No capsule reaches the region: every inside test would say no, so there is nothing
            // to look for (the reductions below then come out as for an empty contact).
            if (!near) return;

            bool cull = CellCull;
            float x0 = float.PositiveInfinity, y0 = x0, z0 = x0, x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
            if (cull)
            {
                for (int i = 0; i < n; i++)
                {
                    Vector3 p = pos[i];
                    if (p.x < x0) x0 = p.x; if (p.x > x1) x1 = p.x;
                    if (p.y < y0) y0 = p.y; if (p.y > y1) y1 = p.y;
                    if (p.z < z0) z0 = p.z; if (p.z > z1) z1 = p.z;
                }
                float ex = x1 - x0, ey = y1 - y0, ez = z1 - z0;
                // a NaN or a runaway node: no argument about distances holds, test every node
                if (!(ex < 1000f && ey < 1000f && ez < 1000f && ex >= 0f && ey >= 0f && ez >= 0f)) cull = false;
            }

            if (cull)
            {
                float ex = x1 - x0, ey = y1 - y0, ez = z1 - z0;
                // the whole cage inside one sphere
                float rAll = 0.5f * (float)Math.Sqrt(ex * ex + ey * ey + ez * ez) * 1.001f + 2e-4f;
                Vector3 cAll = new Vector3(x0 + ex * 0.5f, y0 + ey * 0.5f, z0 + ez * 0.5f);
                if (CellMargin(col, cAll, rAll) > 0f) return;

                float L = CellSize;
                int nx, ny, nz;
                while (true)
                {
                    nx = (int)(ex / L) + 1; ny = (int)(ey / L) + 1; nz = (int)(ez / L) + 1;
                    if ((long)nx * ny * nz <= MaxCells) break;
                    L *= 1.4f;
                }
                float inv = 1f / L;
                float rc = L * 0.8660254f * 1.001f + 2e-4f;
                int cells = nx * ny * nz;
                Array.Clear(cellState, 0, cells);
                byte[] cs = cellState;
                float[] cmg = cellMargin;
                int[] con = cellOfNode;
                int[] cl = candList;
                int cc = 0;
                for (int i = 0; i < n; i++)
                {
                    Vector3 p = pos[i];
                    float fx = (p.x - x0) * inv, fy = (p.y - y0) * inv, fz = (p.z - z0) * inv;
                    // a node that does not land in the grid (NaN) gets the plain test
                    if (!(fx >= 0f && fy >= 0f && fz >= 0f && fx < 1e6f && fy < 1e6f && fz < 1e6f)) { cl[cc++] = i; con[i] = -1; continue; }
                    int ix = (int)fx; if (ix >= nx) ix = nx - 1;
                    int iy = (int)fy; if (iy >= ny) iy = ny - 1;
                    int iz = (int)fz; if (iz >= nz) iz = nz - 1;
                    int id = (iz * ny + iy) * nx + ix;
                    con[i] = id;
                    byte st = cs[id];
                    if (st == 0)
                    {
                        Vector3 c = new Vector3(x0 + (ix + 0.5f) * L, y0 + (iy + 0.5f) * L, z0 + (iz + 0.5f) * L);
                        float mg = CellMargin(col, c, rc);
                        cmg[id] = mg;
                        st = mg > 0f ? (byte)2 : (byte)3;
                        cs[id] = st;
                    }
                    if (st == 3) cl[cc++] = i;
                }
                candCount = cc;
                gridOk = true;
            }
            else
            {
                int[] cl = candList;
                for (int i = 0; i < n; i++) cl[i] = i;
                candCount = n;
            }

            if (candCount == 0) return;
            jCol = col; jPos = pos;
            if (Threaded && candCount >= CandPar) ParallelLoop.For(candCount, CandPar, candBody);
            else CandRange(0, candCount);
            jCol = null; jPos = null;

            // candidates are ascending, so this is ascending too
            int[] cand = candList;
            for (int k = 0; k < candCount; k++)
            {
                int i = cand[k];
                if (insideB[i]) insList[insCount++] = i;
            }
        }

        // How far outside the nearest collider surface every point within r of c is, or 0 or less
        // when one might be inside (c is inside one, or a surface is closer than r).
        static float CellMargin(FieldCollider col, Vector3 c, float r)
        {
            float depth; Vector3 cp, cn;
            if (col.InsideAnalytic(c, out depth, out cp, out cn)) return -1f;
            Vector3 clp, cln; float dist;
            if (!col.ClosestAnalytic(c, out clp, out cln, out dist)) return -1f;
            return dist - r;
        }

        void CandRange(int lo, int hi)
        {
            int[] cand = candList;
            Vector3[] pos = jPos;
            FieldCollider col = jCol;
            bool[] ib = insideB;
            Vector3[] cpA = icp, cnA = icn;
            bool[] lm = ilimb;
            for (int k = lo; k < hi; k++)
            {
                int i = cand[k];
                float depth; Vector3 cp, cn; bool limb;
                if (!col.InsideAnalytic(pos[i], out depth, out cp, out cn, out limb)) continue;
                ib[i] = true; cpA[i] = cp; cnA[i] = cn; lm[i] = limb;
            }
        }

        // ---------------------------------------------------------------- write
        public override void Write(FieldContext ctx, DeformField f)
        {
            int n = ctx.n;
            Ensure(n);
            bool chk = insCount > 0 && WriteCheckDue();
            if (chk) WriteCheckBegin(f, n);
            WriteFast(ctx, f);
            if (chk) WriteCheckEnd(ctx, f, n);
        }

        void WriteFast(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;

            float[] mask = (ctx.coreOverride && ctx.ovMask != null) ? ctx.ovMask : ctx.mask;
            float shapeSm = ctx.coreOverride ? ctx.ovShapeSmoothing : p.shapeSmoothing;
            float spread = ctx.coreOverride ? ctx.ovSpread : p.spread;
            float hardness = ctx.coreOverride ? ctx.ovContactHardness : p.contactHardness;
            float splay = ctx.coreOverride ? ctx.ovSplay : p.splay;
            float offset = p.collisionOffset;
            float intensity = ctx.coreOverride ? ctx.ovIntensity : p.intensity;
            // Ripple declares fx_dentdepth but must not re-implement the conform, and by
            // Order 600 dispContact also holds Inflate/Organic/Penetration. So the dent
            // multiplier is applied here, on the conform contribution it actually means.
            float dent = p.dentDepth;
            float maxDent = p.maxDent;
            float volPres = p.volumePreservation;

            Vector3[] pos = ctx.pos;
            Vector3[] nrm = ctx.nrm;
            FieldCollider col = ctx.col;
            Vector3 push = ctx.pushAxis;
            Vector3 cContact = ctx.contactCentroid;
            float axisQ = ctx.axisQuality;

            // Ripple / Fat Jiggle / Penetration are not built on the core. Their contact is
            // the bare flesh conform scaled by clamp01(Mask * Dent Depth) and nothing else:
            // no Shape Smoothing
            // diffusion, no volume pile, no Contact Hardness cleanup. coreOverride is the
            // Organic family, which does use the core, so it can never be footprint mode.
            bool footprint = ctx.contactFootprint && !ctx.coreOverride;
            // Strictly, all three footprint families would use a literal 0.0 for splay,
            // as they have no Splay control of their own.
            // Here it is kept, because the
            // panel shows a Splay slider whatever the effect, and a slider that silently
            // does nothing under Ripple / Fat Jiggle reads as broken. Default is 0, so the
            // look is unchanged until someone moves it.
            // if (footprint) splay = 0f;
            float fpScale = (footprint && ctx.contactFootprintDent) ? dent : 1f;

            // What this source owns starts at zero. A node outside every collider used to be
            // written zero one by one; now the whole array is cleared and only the nodes inside
            // a collider are written.
            Array.Clear(f.seed, 0, n);
            Array.Clear(f.clear, 0, n);
            Array.Clear(f.halo, 0, n);
            if (scratchDirty)
            {
                Array.Clear(seedVec, 0, n); Array.Clear(seedMag, 0, n);
                scratchDirty = false;
            }

            if (insCount == 0)
            {
                // Nothing is inside a collider: no seed, no halo, and pass 2 can only act on a
                // node that is inside one. The flags are still required, as before.
                RequireFlags(p, f, footprint);
                return;
            }
            scratchDirty = true;
            long tm = FieldDiag.Stamp();

            // ---- conform sweep: only the nodes inside a collider cost anything
            jCol = col; jPos = pos; jNrm = nrm; jMask = mask; jF = f;
            jPush = push; jCC = cContact; jAxisQ = axisQ; jSplay = splay; jOffset = offset;
            jFootprint = footprint; jFpScale = fpScale; jIntensity = intensity; jDent = dent; jMaxDent = maxDent;
            if (Threaded && insCount >= ConfPar) ParallelLoop.For(insCount, ConfPar, confBody);
            else ConfRange(0, insCount);
            FieldDiag.Lap(ref tm, "contact.conform");

            if (footprint)
            {
                // The halo is still produced: FieldPost's corrective smooth gates on it, and a
                // footprint with no halo would be smoothed nowhere. It is the only part of the
                // core these three families keep.
                int itH = FieldPost.ScaledIters(spread, ctx.dens);
                BlurS(ctx, bbHalo, seedMag, mask, itH, 0.9f, f.halo);
                FieldDiag.Lap(ref tm, "contact.blur");
                for (int k = 0; k < insCount; k++)
                {
                    int i = insList[k];
                    Vector3 sv = seedVec[i];
                    if (sv.sqrMagnitude <= 1e-18f) continue;
                    f.AddDisp(i, sv, FieldAcc.Contact);
                    f.dir[i] = sv.normalized;
                }
                jCol = null; jF = null;
                // Not VolumePreserve: pass (a) is the core's ring bulge and lateral flow, and
                // none of these three families has it. AntiClip stays: it is the hard no-clipping
                // guarantee, not a look.
                RequireFlags(p, f, true);
                return;
            }

            // ---- pass 1: soft footprint + halo
            int itSoft = FieldPost.ScaledIters(shapeSm, ctx.dens);
            bool softBand = BlurV(ctx, bbSoft, seedVec, mask, itSoft, 0.85f, soft);
            int itHalo = FieldPost.ScaledIters(spread, ctx.dens);
            bool haloBand = BlurS(ctx, bbHalo, seedMag, mask, itHalo, 0.9f, f.halo);
            FieldDiag.Lap(ref tm, "contact.blur");

            Vector3[] dc = f.dispContact;
            float[] halo = f.halo;
            Vector3[] fdir = f.dir;
            bool all = !(softBand && haloBand);
            dbgSoft = softBand ? bbSoft.count : -1; dbgHalo = haloBand ? bbHalo.count : -1; dbgCand = candCount;
            int u1, u2;
            if (all)
            {
                for (int i = 0; i < n; i++)
                {
                    Vector3 s = soft[i];
                    if (s.sqrMagnitude <= 1e-18f && halo[i] <= 0f) continue;
                    float mi = mask != null ? mask[i] : 1f;
                    Vector3 dir = s.normalized;
                    // 0.35 is a fixed constant. The pile rides the smoothed escape direction, which
                    // points away from the collider face the vertex landed on, so it can never
                    // reintroduce penetration.
                    Vector3 pile = dir * (halo[i] * 0.35f * volPres * mi);
                    dc[i] += s + pile;
                    fdir[i] = dir;
                }
                u1 = u2 = n;
            }
            else
            {
                // The nodes either diffusion reached, each once. Everywhere else both the soft
                // footprint and the halo are exactly zero and the loop below would skip the node.
                if (++markId == int.MaxValue) { Array.Clear(mark, 0, n); markId = 1; }
                int w = 0;
                int[] bl = bbSoft.list;
                for (int k = 0; k < bbSoft.count; k++) { int i = bl[k]; mark[i] = markId; work[w++] = i; }
                bl = bbHalo.list;
                for (int k = 0; k < bbHalo.count; k++) { int i = bl[k]; if (mark[i] == markId) continue; mark[i] = markId; work[w++] = i; }
                u1 = w;
                for (int k = 0; k < u1; k++)
                {
                    int i = work[k];
                    Vector3 s = soft[i];
                    if (s.sqrMagnitude <= 1e-18f && halo[i] <= 0f) continue;
                    float mi = mask != null ? mask[i] : 1f;
                    Vector3 dir = s.normalized;
                    Vector3 pile = dir * (halo[i] * 0.35f * volPres * mi);
                    dc[i] += s + pile;
                    fdir[i] = dir;
                }
                // the nodes that start inside a collider but were not reached (a zero seed)
                for (int k = 0; k < insCount; k++) { int i = insList[k]; if (mark[i] == markId) continue; mark[i] = markId; work[w++] = i; }
                u2 = w;
                dbgWork = u2;
            }

            // soft is read: put it back to all zero for the next frame
            if (softBand)
            {
                int[] bl = bbSoft.list;
                for (int k = 0; k < bbSoft.count; k++) soft[bl[k]] = Vector3.zero;
            }
            else Array.Clear(soft, 0, n);
            FieldDiag.Lap(ref tm, "contact.pass1");

            // ---- pass 2: hard cleanup at the deformed position
            // FieldPost.RecomputeNormals has not run yet, so the deformed position is derived
            // here from the contact accumulator. ContactSource is Order 100 and the first
            // writer, so dispContact holds exactly pass 1 at this point.
            // It runs over every painted node the soft footprint moved, not only the ones that
            // started inside: the soft footprint drags neighbours in, and those are exactly the
            // ones that would be left clipped if the cleanup only revisited the original contact
            // set. A node pass 1 did not move and that is not inside a collider sits where it
            // started, outside, and the conform has nothing to say about it.
            if (hardness > 0.0001f)
            {
                jHardness = hardness;
                jList = all ? null : work;
                int cnt = all ? n : u2;
                if (Threaded && cnt >= Pass2Par) ParallelLoop.For(cnt, Pass2Par, pass2Body);
                else Pass2Range(0, cnt);
                jList = null;
            }
            jCol = null; jF = null; jMask = null;
            FieldDiag.Lap(ref tm, "contact.pass2");

            RequireFlags(p, f, false);
        }

        static void RequireFlags(SoftBodySuite.FieldRegion p, DeformField f, bool footprint)
        {
            if (footprint)
                f.Require(FieldPostFlags.CorrectiveSmooth | FieldPostFlags.SkinRamp | FieldPostFlags.AntiClip);
            else
                f.Require(FieldPostFlags.VolumePreserve | FieldPostFlags.CorrectiveSmooth
                          | FieldPostFlags.SkinRamp | FieldPostFlags.AntiClip);
            if (p.selfCollision > 0.5f) f.Require(FieldPostFlags.SelfContact);
        }

        // inside nodes insList[lo..hi): the conform. Each node writes only its own slots.
        void ConfRange(int lo, int hi)
        {
            int[] il = insList;
            FieldCollider col = jCol;
            Vector3[] pos = jPos, nrm = jNrm;
            float[] mask = jMask;
            Vector3[] sv = seedVec;
            float[] sm = seedMag;
            DeformField f = jF;
            float[] fSeed = f.seed, fClear = f.clear, fLimbD = f.limbDepth;
            bool[] fLimb = f.seedLimb;
            Vector3[] cpA = icp, cnA = icn;
            bool[] lm = ilimb;
            Vector3 push = jPush, cContact = jCC;
            float axisQ = jAxisQ, splay = jSplay, offset = jOffset, fpScale = jFpScale;
            float intensity = jIntensity, dent = jDent, maxDent = jMaxDent;
            bool footprint = jFootprint;
            int clamped = 0, rejects = 0;
            for (int k = lo; k < hi; k++)
            {
                int i = il[k];
                float mi = mask != null ? mask[i] : 1f;
                // yield is clamp01(Mask * Strength). In footprint mode the scale is
                // clamp01(Mask * Dent Depth) instead (clamp01(Mask) for Penetration, which
                // has no Dent Depth), and Intensity is not one of those families' controls at all.
                float yi = footprint ? Mathf.Clamp01(mi * fpScale) : Mathf.Clamp01(mi * intensity);
                Vector3 conform; float pen, deep; bool rej;
                FleshConformPure(col, pos[i], nrm[i], push, cContact, axisQ, splay, offset,
                                 cpA[i], cnA[i], out conform, out pen, out deep, out rej);
                if (rej) rejects++;
                bool limb = lm[i];
                if (fLimb != null) fLimb[i] = limb;
                if (fLimbD != null) fLimbD[i] = limb ? (pen > 0f ? pen : deep) : 0f;
                Vector3 v = footprint ? conform * yi : conform * (yi * dent);
                // ---- penetration limiter ----
                // Clamp the dent, not the whole pipeline: past maxDent the flesh "gives
                // way" rather than following the collider in arbitrarily deep. The older
                // stages spend the excess on evacuation; the field stage has no evacuation
                // layer, so here it is simply dropped, which is still strictly better than
                // a 139 mm dent, and leaves the anti-clip with a few mm to fix instead of
                // seventy.
                if (maxDent > 0f)
                {
                    float sm0 = v.magnitude;
                    if (sm0 > maxDent) { v *= maxDent / sm0; clamped++; }
                }
                sv[i] = v;
                float mag = v.magnitude;
                sm[i] = mag;
                fSeed[i] = mag;
                fClear[i] = pen;
            }
            if (clamped != 0) Interlocked.Add(ref clampedThisFrame, clamped);
            if (rejects != 0) Interlocked.Add(ref FieldCollider.selfRangeRejects, rejects);
        }

        // Pass 2 over jList[lo..hi) (or the nodes lo..hi when there is no list).
        void Pass2Range(int lo, int hi)
        {
            int[] wl = jList;
            FieldCollider col = jCol;
            Vector3[] pos = jPos, nrm = jNrm, dc = jF.dispContact;
            float[] mask = jMask;
            float offset = jOffset, intensity = jIntensity, hardness = jHardness;
            // A node in a cell that every collider is `margin` clear of cannot be inside one
            // after moving less than `margin`, and the conform has nothing to say about a
            // node that is outside.
            bool grid = gridOk;
            int[] con = cellOfNode;
            float[] cmg = cellMargin;
            for (int k = lo; k < hi; k++)
            {
                int i = wl != null ? wl[k] : k;
                float mi = mask != null ? mask[i] : 1f;
                float yf = Mathf.Clamp01(mi * intensity);
                if (yf <= 0f) continue;
                if (grid)
                {
                    int cid = con[i];
                    if (cid >= 0)
                    {
                        float mg = cmg[cid];
                        if (mg > 0f && dc[i].sqrMagnitude < mg * mg * 0.98f) continue;
                    }
                }
                Vector3 dp = pos[i] + dc[i];
                Vector3 c2; float pen2;
                if (!col.Conform(dp, nrm[i], offset, out c2, out pen2)) continue;
                dc[i] += c2 * (yf * hardness);   // own slot only
            }
        }

        // FieldCollider.FleshConform for a node already known to be inside, with nothing stored
        // on the collider (that method keeps lastLimb and lastDeepPen there, which made it
        // single-threaded). The inside test's own answer (surface point and normal under the
        // node) comes in as arguments instead of being asked a second time. Same maths, same
        // order; the self-check below runs the original beside it.
        static void FleshConformPure(FieldCollider col, Vector3 p, Vector3 nrm, Vector3 push, Vector3 cContact,
                                     float axisQ, float splay, float offset, Vector3 icp, Vector3 icn,
                                     out Vector3 conform, out float pen, out float deepPen, out bool rejected)
        {
            deepPen = 0f; rejected = false;

            // escape 1: flattening along the push axis
            float tA = 0f; Vector3 posA = p, nrmA = nrm;
            bool hitA = push.sqrMagnitude > 1e-12f && col.Ray(p, push, FieldCollider.RayLength, out tA, out posA, out nrmA);
            if (!hitA) { tA = 0f; posA = p; }
            float validA = hitA ? 1f : 0f;

            // escape 2: radial spill, perpendicular to the axis, away from the centroid
            Vector3 rel = p - cContact;
            Vector3 tang = rel - push * Vector3.Dot(rel, push);
            float tl = tang.magnitude;
            Vector3 rdir = tl > 1e-7f ? tang / tl : Vector3.zero;
            float tR = 0f; Vector3 posR = p, nrmR = nrm;
            bool hitR = rdir.sqrMagnitude > 1e-12f && col.Ray(p, rdir, FieldCollider.RayLength, out tR, out posR, out nrmR);
            if (!hitR) { tR = 0f; posR = p; }
            float validR = hitR ? 1f : 0f;

            // round colliders: the way round the curve is the sideways escape when it is shorter
            if (splay > 0f)
            {
                float tS = (icp - p).magnitude;
                if (!hitR || tS < tR)
                {
                    tR = tS; posR = icp; nrmR = icn; validR = 1f; hitR = true;
                }
            }

            // splay-biased smooth-min: the short escape wins, continuously.
            float dA2 = tA * tA;
            float dR2 = tR * tR;
            float fall = 1f / (1f + dR2 * 400f);
            float num = dA2 * splay * fall;
            float den = num + dR2 * (1f - splay) + 1e-8f;
            float wR = num / den;
            wR *= validR;
            float f1 = (1f - validA) * validR; if (f1 > wR) wR = f1;
            float f2 = (1f - axisQ) * validR; if (f2 > wR) wR = f2;
            float anyHit = validA > validR ? validA : validR;

            Vector3 target = posA * (1f - wR) + posR * wR;

            Vector3 esc = target - p;
            pen = esc.magnitude;
            // an escape longer than SELF_RANGE is the inside test gone wrong: not a contact
            if (FieldCollider.selfRangeGuard && pen > FieldCollider.SELF_RANGE)
            {
                rejected = true;
                deepPen = pen;
                conform = Vector3.zero; pen = 0f;
                return;
            }

            Vector3 escN = pen > 1e-7f ? esc / pen : icn;
            float ramp = Mathf.Min(pen / (offset * 2f + 1e-5f), 1f);
            Vector3 target2 = target + escN * (offset * ramp);
            conform = (target2 - p) * anyHit;
        }

        // ---------------------------------------------------------------- diffusion
        // Both return true when the answer is the ball in bb (the output array is zero
        // everywhere else) and false when the full blur filled the whole output array.
        bool BlurV(FieldContext ctx, BandBlur bb, Vector3[] x, float[] w, int iters, float weight, Vector3[] outp)
        {
            CageGraph g = ctx.blur != null ? ctx.blur.Graph : null;
            if (!Banded || g == null || g.n != ctx.n)
            {
                ctx.blur.Blur(x, w, iters, weight, outp);
                return false;
            }
            if (iters <= 0)
            {
                // the blur with no rounds hands the input back; it is zero off the inside nodes
                for (int k = 0; k < insCount; k++) { int i = insList[k]; outp[i] = x[i]; }
                bb.SetList(insList, insCount);
                return true;
            }
            if (bb.Vec(g, x, w, insList, insCount, iters, weight, (int)(g.n * BailShare), outp)) return true;
            ctx.blur.Blur(x, w, iters, weight, outp);
            return false;
        }

        bool BlurS(FieldContext ctx, BandBlur bb, float[] x, float[] w, int iters, float weight, float[] outp)
        {
            CageGraph g = ctx.blur != null ? ctx.blur.Graph : null;
            if (!Banded || g == null || g.n != ctx.n)
            {
                ctx.blur.Blur(x, w, iters, weight, outp);
                return false;
            }
            if (iters <= 0)
            {
                for (int k = 0; k < insCount; k++) { int i = insList[k]; outp[i] = x[i]; }
                bb.SetList(insList, insCount);
                return true;
            }
            if (bb.Scal(g, x, w, insList, insCount, iters, weight, (int)(g.n * BailShare), outp)) return true;
            ctx.blur.Blur(x, w, iters, weight, outp);
            return false;
        }

        // Diffusion over the cage graph that visits only the nodes a seed can reach.
        // FieldBlur's round is  v' = v + (mean(neighbours) - v) * weight  on x * mask, divided
        // at the end by the same diffusion of the mask. A node more than r hops from every
        // non-zero input still holds exactly zero after r rounds (0 + (0 - 0) * weight), so
        // round r only has to be computed on the nodes within r hops, and the result is zero
        // beyond `iters` hops. The visited nodes are kept in the order a breadth-first walk
        // finds them, so the ball of round r is a prefix of the list. The arithmetic of every
        // node is FieldBlur's, line for line; the weight channel comes from a full-cage copy
        // that is kept until the mask changes.
        sealed class BandBlur
        {
            int cap;
            int[] stamp; int stampId;
            public int[] list; public int count;
            int[] ballLen = new int[64];
            Vector3[] vA, vB;
            float[] sA, sB;

            // the weight channel, whole cage
            float[] cMask, cDen, dA, dB, ones;
            int cIters = -1; float cWeight; CageGraph cGraph; bool cOk;

            // this many nodes before the rounds go to the loop pool
            public static int PoolBand = 2500;

            // job fields of the pooled rounds
            int[] jNs, jNi; float jWeight; int jIters; float[] jDn; Vector3[] jOutV; float[] jOutS;
            float[] jD, jD2;
            readonly Action<int, int, int> vecPassD, scalPassD, denPassD;

            public BandBlur()
            {
                vecPassD = VecPass; scalPassD = ScalPass; denPassD = DenPass;
            }

            void Begin(int n)
            {
                if (cap != n)
                {
                    cap = n; stamp = new int[n]; stampId = 0; list = new int[n];
                    vA = vB = null; sA = sB = null;
                }
                if (++stampId == int.MaxValue) { Array.Clear(stamp, 0, n); stampId = 1; }
                count = 0;
            }

            public void SetList(int[] src, int c)
            {
                if (list == null || list.Length < c) list = new int[Math.Max(c, cap)];
                Array.Copy(src, list, c);
                count = c;
            }

            // breadth-first walk out to `iters` hops; ballLen[r] = nodes within r hops
            bool Expand(CageGraph g, int iters, int limit)
            {
                if (ballLen.Length < iters + 2) ballLen = new int[iters + 2];
                int[] ns = g.nbrStart, ni = g.nbrIdx, st = stamp, li = list;
                int id = stampId;
                int cnt = count;
                ballLen[0] = cnt;
                int lo = 0, hi = cnt;
                for (int r = 1; r <= iters; r++)
                {
                    for (int q = lo; q < hi; q++)
                    {
                        int i = li[q];
                        int e = ns[i + 1];
                        for (int j = ns[i]; j < e; j++)
                        {
                            int k = ni[j];
                            if (st[k] != id) { st[k] = id; li[cnt++] = k; }
                        }
                    }
                    lo = hi; hi = cnt;
                    ballLen[r] = cnt;
                    if (cnt > limit) { count = cnt; return false; }
                    if (lo == hi)
                    {
                        for (int q = r + 1; q <= iters; q++) ballLen[q] = cnt;
                        break;
                    }
                }
                count = cnt;
                return true;
            }

            // ---- weight channel
            float[] Den(CageGraph g, float[] w, int iters, float weight)
            {
                int n = g.n;
                if (w == null)
                {
                    if (ones == null || ones.Length != n) { ones = new float[n]; for (int i = 0; i < n; i++) ones[i] = 1f; }
                    w = ones;
                }
                if (cOk && ReferenceEquals(cGraph, g) && cIters == iters && cWeight == weight && cMask.Length == n)
                {
                    int i = 0;
                    for (; i < n; i++) if (cMask[i] != w[i]) break;
                    if (i == n) return cDen;
                }
                if (dA == null || dA.Length != n)
                {
                    dA = new float[n]; dB = new float[n]; cMask = new float[n]; cDen = new float[n];
                    cOk = false;
                }
                Array.Copy(w, dA, n);
                jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight; jD = dA; jD2 = dB;
                ParallelLoop.ForPasses(iters, n, FieldBlur.PoolMin, denPassD);
                float[] res = (iters & 1) != 0 ? dB : dA;
                Array.Copy(w, cMask, n);
                Array.Copy(res, cDen, n);
                cIters = iters; cWeight = weight; cGraph = g; cOk = true;
                return cDen;
            }

            void DenPass(int pass, int lo, int hi)
            {
                int[] ns = jNs, ni = jNi;
                float[] D = (pass & 1) == 0 ? jD : jD2, D2 = (pass & 1) == 0 ? jD2 : jD;
                float weight = jWeight;
                for (int i = lo; i < hi; i++)
                {
                    int s = ns[i], e = ns[i + 1];
                    int k = e - s;
                    if (k <= 0) { D2[i] = D[i]; continue; }
                    float ad = 0f;
                    for (int j = s; j < e; j++) ad += D[ni[j]];
                    float inv = 1f / k;
                    D2[i] = D[i] + (ad * inv - D[i]) * weight;
                }
            }

            // ---- vector
            // seeds: the candidates whose x * mask is not zero
            public bool Vec(CageGraph g, Vector3[] x, float[] w, int[] cand, int nc, int iters, float weight,
                            int limit, Vector3[] outp)
            {
                int n = g.n;
                Begin(n);
                for (int s = 0; s < nc; s++)
                {
                    int i = cand[s];
                    float wi = w != null ? w[i] : 1f;
                    Vector3 v = x[i] * wi;
                    if (v.x != 0f || v.y != 0f || v.z != 0f) { stamp[i] = stampId; list[count++] = i; }
                }
                if (count == 0) return true;
                if (!Expand(g, iters, limit)) return false;
                float[] dn = Den(g, w, iters, weight);
                if (vA == null) { vA = new Vector3[n]; vB = new Vector3[n]; }
                int seeds = ballLen[0];
                for (int q = 0; q < seeds; q++)
                {
                    int i = list[q];
                    float wi = w != null ? w[i] : 1f;
                    vA[i] = x[i] * wi;
                }
                int total = count;
                if (total >= PoolBand)
                {
                    jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight; jIters = iters; jDn = dn; jOutV = outp;
                    ParallelLoop.ForPasses(iters + 1, total, PoolBand, vecPassD);
                    jOutV = null;
                }
                else
                {
                    int[] ns = g.nbrStart, ni = g.nbrIdx, li = list;
                    for (int r = 0; r < iters; r++)
                    {
                        Vector3[] V = (r & 1) == 0 ? vA : vB, V2 = (r & 1) == 0 ? vB : vA;
                        int m = ballLen[r + 1];
                        for (int q = 0; q < m; q++)
                        {
                            int i = li[q];
                            int s = ns[i], e = ns[i + 1];
                            int k = e - s;
                            if (k <= 0) { V2[i] = V[i]; continue; }
                            float ax = 0f, ay = 0f, az = 0f;
                            for (int j = s; j < e; j++) { Vector3 v = V[ni[j]]; ax += v.x; ay += v.y; az += v.z; }
                            float inv = 1f / k;
                            Vector3 c = V[i];
                            V2[i] = new Vector3(c.x + (ax * inv - c.x) * weight,
                                                c.y + (ay * inv - c.y) * weight,
                                                c.z + (az * inv - c.z) * weight);
                        }
                    }
                    Vector3[] R = (iters & 1) == 0 ? vA : vB;
                    for (int q = 0; q < total; q++)
                    {
                        int i = li[q];
                        outp[i] = R[i] / Mathf.Max(dn[i], 1e-6f);
                    }
                }
                // both buffers back to all zero over what was touched
                for (int q = 0; q < total; q++) { int i = list[q]; vA[i] = Vector3.zero; vB[i] = Vector3.zero; }
                return true;
            }

            void VecPass(int pass, int lo, int hi)
            {
                if (pass == jIters)
                {
                    int top = count; if (hi > top) hi = top;
                    Vector3[] R = (pass & 1) == 0 ? vA : vB, o = jOutV;
                    float[] dn = jDn;
                    int[] li = list;
                    for (int q = lo; q < hi; q++) { int i = li[q]; o[i] = R[i] / Mathf.Max(dn[i], 1e-6f); }
                    return;
                }
                int m = ballLen[pass + 1]; if (hi > m) hi = m;
                int[] ns = jNs, ni = jNi, lst = list;
                Vector3[] V = (pass & 1) == 0 ? vA : vB, V2 = (pass & 1) == 0 ? vB : vA;
                float weight = jWeight;
                for (int q = lo; q < hi; q++)
                {
                    int i = lst[q];
                    int s = ns[i], e = ns[i + 1];
                    int k = e - s;
                    if (k <= 0) { V2[i] = V[i]; continue; }
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = s; j < e; j++) { Vector3 v = V[ni[j]]; ax += v.x; ay += v.y; az += v.z; }
                    float inv = 1f / k;
                    Vector3 c = V[i];
                    V2[i] = new Vector3(c.x + (ax * inv - c.x) * weight,
                                        c.y + (ay * inv - c.y) * weight,
                                        c.z + (az * inv - c.z) * weight);
                }
            }

            // ---- scalar
            public bool Scal(CageGraph g, float[] x, float[] w, int[] cand, int nc, int iters, float weight,
                             int limit, float[] outp)
            {
                int n = g.n;
                Begin(n);
                for (int s = 0; s < nc; s++)
                {
                    int i = cand[s];
                    float wi = w != null ? w[i] : 1f;
                    float v = x[i] * wi;
                    if (v != 0f) { stamp[i] = stampId; list[count++] = i; }
                }
                if (count == 0) return true;
                if (!Expand(g, iters, limit)) return false;
                float[] dn = Den(g, w, iters, weight);
                if (sA == null) { sA = new float[n]; sB = new float[n]; }
                int seeds = ballLen[0];
                for (int q = 0; q < seeds; q++)
                {
                    int i = list[q];
                    float wi = w != null ? w[i] : 1f;
                    sA[i] = x[i] * wi;
                }
                int total = count;
                if (total >= PoolBand)
                {
                    jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight; jIters = iters; jDn = dn; jOutS = outp;
                    ParallelLoop.ForPasses(iters + 1, total, PoolBand, scalPassD);
                    jOutS = null;
                }
                else
                {
                    int[] ns = g.nbrStart, ni = g.nbrIdx, li = list;
                    for (int r = 0; r < iters; r++)
                    {
                        float[] A = (r & 1) == 0 ? sA : sB, A2 = (r & 1) == 0 ? sB : sA;
                        int m = ballLen[r + 1];
                        for (int q = 0; q < m; q++)
                        {
                            int i = li[q];
                            int s = ns[i], e = ns[i + 1];
                            int k = e - s;
                            if (k <= 0) { A2[i] = A[i]; continue; }
                            float an = 0f;
                            for (int j = s; j < e; j++) an += A[ni[j]];
                            float inv = 1f / k;
                            A2[i] = A[i] + (an * inv - A[i]) * weight;
                        }
                    }
                    float[] R = (iters & 1) == 0 ? sA : sB;
                    for (int q = 0; q < total; q++)
                    {
                        int i = li[q];
                        outp[i] = R[i] / Mathf.Max(dn[i], 1e-6f);
                    }
                }
                for (int q = 0; q < total; q++) { int i = list[q]; sA[i] = 0f; sB[i] = 0f; }
                return true;
            }

            void ScalPass(int pass, int lo, int hi)
            {
                if (pass == jIters)
                {
                    int top = count; if (hi > top) hi = top;
                    float[] R = (pass & 1) == 0 ? sA : sB, o = jOutS, dn = jDn;
                    int[] li = list;
                    for (int q = lo; q < hi; q++) { int i = li[q]; o[i] = R[i] / Mathf.Max(dn[i], 1e-6f); }
                    return;
                }
                int m = ballLen[pass + 1]; if (hi > m) hi = m;
                int[] ns = jNs, ni = jNi, lst = list;
                float[] A = (pass & 1) == 0 ? sA : sB, A2 = (pass & 1) == 0 ? sB : sA;
                float weight = jWeight;
                for (int q = lo; q < hi; q++)
                {
                    int i = lst[q];
                    int s = ns[i], e = ns[i + 1];
                    int k = e - s;
                    if (k <= 0) { A2[i] = A[i]; continue; }
                    float an = 0f;
                    for (int j = s; j < e; j++) an += A[ni[j]];
                    float inv = 1f / k;
                    A2[i] = A[i] + (an * inv - A[i]) * weight;
                }
            }
        }

        // ================================================================ the old code
        // Prepare and Write as they were before the passes above, on their own scratch. Only
        // the self-check and the bench call them.
        float[] rIns, rYield; Vector3[] rSeedVec, rSoft; float[] rSeedMag; int rn;

        void EnsureRef(int n)
        {
            if (rn == n && rSeedVec != null) return;
            rn = n;
            rSeedVec = new Vector3[n]; rSeedMag = new float[n]; rSoft = new Vector3[n];
            rIns = new float[n]; rYield = new float[n];
        }

        internal void PrepareRef(FieldContext ctx)
        {
            DeformField f = ctx.field;
            int n = ctx.n;
            EnsureRef(n);

            float[] mask = (ctx.coreOverride && ctx.ovMask != null) ? ctx.ovMask : ctx.mask;
            Vector3[] pos = ctx.pos;
            Vector3[] nrm = ctx.nrm;
            FieldCollider col = ctx.col;

            float[] ins = rIns;
            ParallelLoop.For(n, delegate (int lo, int hi)
            {
                for (int i = lo; i < hi; i++)
                {
                    float depth; Vector3 cp, cn;
                    ins[i] = col.InsideAnalytic(pos[i], out depth, out cp, out cn) ? 1f : 0f;
                }
            });
            float sumW = 0f;
            Vector3 accP = Vector3.zero, accN = Vector3.zero;
            for (int i = 0; i < n; i++)
            {
                bool inside = rIns[i] > 0f;
                if (!inside) continue;
                float w = mask != null ? mask[i] : 1f;
                if (w <= 0f) continue;
                accP += pos[i] * w;
                accN += nrm[i] * w;
                sumW += w;
            }

            float invW = 1f / Mathf.Max(sumW, 1e-6f);
            Vector3 cContact = accP * invW;
            Vector3 nMean = accN * invW;
            Vector3 push = -nMean.normalized;
            float axisQ = Mathf.Min(nMean.magnitude * 2f, 1f);

            ctx.contactCentroid = cContact;
            ctx.pushAxis = push;
            ctx.axisQuality = axisQ;
            ctx.contactActive = sumW > 1e-6f;

            f.contactCentroid = cContact;
            f.pushAxis = push;
            f.axisQuality = axisQ;
            f.contactWeightSum = sumW;
        }

        internal void WriteRef(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            EnsureRef(n);

            float[] mask = (ctx.coreOverride && ctx.ovMask != null) ? ctx.ovMask : ctx.mask;
            float shapeSm = ctx.coreOverride ? ctx.ovShapeSmoothing : p.shapeSmoothing;
            float spread = ctx.coreOverride ? ctx.ovSpread : p.spread;
            float hardness = ctx.coreOverride ? ctx.ovContactHardness : p.contactHardness;
            float splay = ctx.coreOverride ? ctx.ovSplay : p.splay;
            float offset = p.collisionOffset;
            float intensity = ctx.coreOverride ? ctx.ovIntensity : p.intensity;
            float dent = p.dentDepth;
            float maxDent = p.maxDent;
            float volPres = p.volumePreservation;

            Vector3[] pos = ctx.pos;
            Vector3[] nrm = ctx.nrm;
            FieldCollider col = ctx.col;
            Vector3 push = ctx.pushAxis;
            Vector3 cContact = ctx.contactCentroid;
            float axisQ = ctx.axisQuality;

            Vector3[] rseedVec = rSeedVec, rsoft = rSoft;
            float[] rseedMag = rSeedMag, insideF = rIns, yieldF = rYield;

            bool footprint = ctx.contactFootprint && !ctx.coreOverride;
            float fpScale = (footprint && ctx.contactFootprintDent) ? dent : 1f;

            for (int i = 0; i < n; i++)
            {
                float mi = mask != null ? mask[i] : 1f;
                yieldF[i] = footprint ? Mathf.Clamp01(mi * fpScale) : Mathf.Clamp01(mi * intensity);
                if (insideF[i] <= 0f)
                {
                    rseedVec[i] = Vector3.zero; rseedMag[i] = 0f;
                    f.seed[i] = 0f; f.clear[i] = 0f;
                    continue;
                }
                Vector3 conform; float pen; Vector3 escDir;
                col.FleshConform(pos[i], nrm[i], push, cContact, axisQ, splay, offset,
                                 out conform, out pen, out escDir);
                if (f.seedLimb != null) f.seedLimb[i] = col.lastLimb;
                if (f.limbDepth != null) f.limbDepth[i] = col.lastLimb ? (pen > 0f ? pen : col.lastDeepPen) : 0f;
                rseedVec[i] = footprint ? conform * yieldF[i] : conform * (yieldF[i] * dent);
                if (maxDent > 0f)
                {
                    float sm0 = rseedVec[i].magnitude;
                    if (sm0 > maxDent) { rseedVec[i] *= maxDent / sm0; clampedThisFrame++; }
                }
                rseedMag[i] = rseedVec[i].magnitude;
                f.seed[i] = rseedMag[i];
                f.clear[i] = pen;
            }

            if (footprint)
            {
                int itH = FieldPost.ScaledIters(spread, ctx.dens);
                ctx.blur.Blur(rseedMag, mask, itH, 0.9f, f.halo);
                for (int i = 0; i < n; i++)
                {
                    Vector3 sv = rseedVec[i];
                    if (sv.sqrMagnitude <= 1e-18f) continue;
                    f.AddDisp(i, sv, FieldAcc.Contact);
                    f.dir[i] = sv.normalized;
                }
                f.Require(FieldPostFlags.CorrectiveSmooth | FieldPostFlags.SkinRamp
                          | FieldPostFlags.AntiClip);
                if (p.selfCollision > 0.5f) f.Require(FieldPostFlags.SelfContact);
                return;
            }

            int itSoft = FieldPost.ScaledIters(shapeSm, ctx.dens);
            ctx.blur.Blur(rseedVec, mask, itSoft, 0.85f, rsoft);
            int itHalo = FieldPost.ScaledIters(spread, ctx.dens);
            ctx.blur.Blur(rseedMag, mask, itHalo, 0.9f, f.halo);

            for (int i = 0; i < n; i++)
            {
                Vector3 s = rsoft[i];
                if (s.sqrMagnitude <= 1e-18f && f.halo[i] <= 0f) continue;
                float mi = mask != null ? mask[i] : 1f;
                Vector3 dir = s.normalized;
                Vector3 pile = dir * (f.halo[i] * 0.35f * volPres * mi);
                f.AddDisp(i, s + pile, FieldAcc.Contact);
                f.dir[i] = dir;
            }

            if (hardness > 0.0001f)
            {
                Vector3[] dc = f.dispContact;
                float[] yf = yieldF;
                ParallelLoop.For(n, delegate (int lo, int hi)
                {
                    for (int i = lo; i < hi; i++)
                    {
                        if (yf[i] <= 0f) continue;
                        Vector3 dp = pos[i] + dc[i];
                        Vector3 c2; float pen2;
                        if (!col.Conform(dp, nrm[i], offset, out c2, out pen2)) continue;
                        dc[i] += c2 * (yf[i] * hardness);   // own slot only
                    }
                });
            }

            f.Require(FieldPostFlags.VolumePreserve | FieldPostFlags.CorrectiveSmooth
                      | FieldPostFlags.SkinRamp | FieldPostFlags.AntiClip);
            if (p.selfCollision > 0.5f) f.Require(FieldPostFlags.SelfContact);
        }

        // ================================================================ self-check
        // Due on the third call of a session and then every 600th, the first 8 times. The
        // inside-test check runs on any frame; the write check only on a frame with a contact
        // in it (an empty one proves nothing). Per thread buffers: every Field mesh solves
        // on its own thread.
        static int cullChecks, cullSince, writeChecks, writeSince;
        [ThreadStatic] static Vector3[] ckV0, ckV1, ckV2, ckV3;
        [ThreadStatic] static float[] ckF0, ckF1, ckF2, ckF3, ckF4, ckF5, ckF6;
        [ThreadStatic] static bool[] ckB0, ckB1;
        [ThreadStatic] static int ckClamped, ckRejects;
        [ThreadStatic] static int ckFlags;

        static bool CullCheckDue()
        {
            if (ChecksOff || cullChecks >= 8) return false;
            if (++cullSince < (cullChecks == 0 ? 3 : 600)) return false;
            return true;
        }

        static bool WriteCheckDue()
        {
            if (ChecksOff || writeChecks >= 8) return false;
            if (++writeSince < (writeChecks == 0 ? 3 : 600)) return false;
            return true;
        }

        static void Report(string msg)
        {
            if (CheckLog != null) CheckLog(msg); else FieldDiag.Check(msg);
        }

        static string G6(float v) { return v.ToString("G6", System.Globalization.CultureInfo.InvariantCulture); }

        // float == (so -0 matches +0); two NaNs count as the same
        static bool Gap(float a, float b, ref float largest)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return false;
            float d = Math.Abs(a - b);
            if (float.IsNaN(d)) d = float.PositiveInfinity;
            if (d > largest) largest = d;
            return true;
        }

        static bool Gap3(Vector3 a, Vector3 b, ref float largest)
        {
            bool x = Gap(a.x, b.x, ref largest), y = Gap(a.y, b.y, ref largest), z = Gap(a.z, b.z, ref largest);
            return x | y | z;
        }

        // inside flags and the three reductions, the culled sweep against every node
        void CullCheck(FieldContext ctx, DeformField f, int n)
        {
            cullSince = 0; cullChecks++;
            Vector3 c = ctx.contactCentroid, pa = ctx.pushAxis; float aq = ctx.axisQuality; bool act = ctx.contactActive;
            float sw = f.contactWeightSum;
            PrepareRef(ctx);
            int bad = 0; float largest = 0f;
            for (int i = 0; i < n; i++) if ((rIns[i] > 0f) != insideB[i]) bad++;
            if (Gap3(c, ctx.contactCentroid, ref largest)) bad++;
            if (Gap3(pa, ctx.pushAxis, ref largest)) bad++;
            if (Gap(aq, ctx.axisQuality, ref largest)) bad++;
            if (Gap(sw, f.contactWeightSum, ref largest)) bad++;
            if (act != ctx.contactActive) bad++;
            ctx.contactCentroid = c; ctx.pushAxis = pa; ctx.axisQuality = aq; ctx.contactActive = act;
            f.contactCentroid = c; f.pushAxis = pa; f.axisQuality = aq; f.contactWeightSum = sw;
            Report("[SoftBody] pass2 check 'contact inside test': " + bad + " of " + (n + 5)
                + " differ (largest " + G6(largest) + " m)" + (insCount == 0 ? " [no node inside]" : ""));
        }

        // What Write has to leave behind, kept before the fast path runs so the old path can
        // start from the same state.
        void WriteCheckBegin(DeformField f, int n)
        {
            if (ckV0 == null || ckV0.Length < n)
            {
                ckV0 = new Vector3[n]; ckV1 = new Vector3[n]; ckV2 = new Vector3[n]; ckV3 = new Vector3[n];
                ckF0 = new float[n]; ckF1 = new float[n]; ckF2 = new float[n]; ckF3 = new float[n];
                ckF4 = new float[n]; ckF5 = new float[n]; ckF6 = new float[n];
                ckB0 = new bool[n]; ckB1 = new bool[n];
            }
            Array.Copy(f.dispContact, ckV0, n); Array.Copy(f.dir, ckV1, n);
            Array.Copy(f.halo, ckF0, n); Array.Copy(f.seed, ckF1, n); Array.Copy(f.clear, ckF2, n);
            Array.Copy(f.seedLimb, ckB0, n); Array.Copy(f.limbDepth, ckF3, n);
            ckClamped = clampedThisFrame;
            ckRejects = FieldCollider.selfRangeRejects;
            ckFlags = f.postFlags;
        }

        void WriteCheckEnd(FieldContext ctx, DeformField f, int n)
        {
            writeSince = 0; writeChecks++;
            // the fast path's results, aside
            Array.Copy(f.dispContact, ckV2, n); Array.Copy(f.dir, ckV3, n);
            Array.Copy(f.halo, ckF4, n); Array.Copy(f.seed, ckF5, n); Array.Copy(f.clear, ckF6, n);
            Array.Copy(f.seedLimb, ckB1, n);
            float[] limbNew = new float[n];
            Array.Copy(f.limbDepth, limbNew, n);
            int clampedNew = clampedThisFrame, rejectsNew = FieldCollider.selfRangeRejects, flagsNew = f.postFlags;
            Vector3 c = ctx.contactCentroid, pa = ctx.pushAxis; float aq = ctx.axisQuality; bool act = ctx.contactActive;
            float sw = f.contactWeightSum;

            // the old path, from the state the fast one started from
            Array.Copy(ckV0, f.dispContact, n); Array.Copy(ckV1, f.dir, n);
            Array.Copy(ckF0, f.halo, n); Array.Copy(ckF1, f.seed, n); Array.Copy(ckF2, f.clear, n);
            Array.Copy(ckB0, f.seedLimb, n); Array.Copy(ckF3, f.limbDepth, n);
            clampedThisFrame = ckClamped;
            f.postFlags = ckFlags;
            PrepareRef(ctx);
            WriteRef(ctx, f);

            int bad = 0; float largest = 0f;
            for (int i = 0; i < n; i++)
            {
                bool d = Gap3(ckV2[i], f.dispContact[i], ref largest);
                d |= Gap3(ckV3[i], f.dir[i], ref largest);
                d |= Gap(ckF4[i], f.halo[i], ref largest);
                d |= Gap(ckF5[i], f.seed[i], ref largest);
                d |= Gap(ckF6[i], f.clear[i], ref largest);
                d |= Gap(limbNew[i], f.limbDepth[i], ref largest);
                d |= ckB1[i] != f.seedLimb[i];
                if (d) bad++;
            }
            if (clampedNew != clampedThisFrame) bad++;
            if (flagsNew != f.postFlags) bad++;
            if (rejectsNew - ckRejects != FieldCollider.selfRangeRejects - rejectsNew) bad++;

            // keep what the fast path produced
            Array.Copy(ckV2, f.dispContact, n); Array.Copy(ckV3, f.dir, n);
            Array.Copy(ckF4, f.halo, n); Array.Copy(ckF5, f.seed, n); Array.Copy(ckF6, f.clear, n);
            Array.Copy(ckB1, f.seedLimb, n); Array.Copy(limbNew, f.limbDepth, n);
            clampedThisFrame = clampedNew;
            FieldCollider.selfRangeRejects = rejectsNew;
            f.postFlags = flagsNew;
            ctx.contactCentroid = c; ctx.pushAxis = pa; ctx.axisQuality = aq; ctx.contactActive = act;
            f.contactCentroid = c; f.pushAxis = pa; f.axisQuality = aq; f.contactWeightSum = sw;
            Report("[SoftBody] pass2 check 'contact write': " + bad + " of " + n
                + " differ (largest " + G6(largest) + " m), " + insCount + " nodes inside");
        }

        // ---------------------------------------------------------------- ui
        public override void Describe(UiSchema schema)
        {
            const string S = "Field · Contact";
            schema.AddSection(S);

            schema.AddSlider(S, "fx_intensity", "Intensity", 0f, 2f, 2.0f, GetIntensity, SetIntensity);
            schema.Tooltip("fx_intensity",
                "How far painted flesh gives way when a collider presses it. Higher: deeper dent. Lower: "
                + "flesh barely gives. 0 = no dent at all. Fully painted flesh already gives all the way at 1, "
                + "so above 1 only helps lightly painted spots. The Ripple and Fat Jiggle presets ignore it and "
                + "use Dent Depth. Works together with: Dent Depth (Field \u00b7 Ripple): it scales the dent again.");

            schema.AddSlider(S, "fx_shapesm", "Shape Smoothing", 0f, 15f, 15f, GetShapeSm, SetShapeSm);
            schema.Tooltip("fx_shapesm",
                "How round and soft the dent looks. Higher: a wide, rounded dent that hides the collider's "
                + "outline. Lower: the dent follows the collider's exact shape. 0 = no rounding. Costs a little "
                + "fps at high values. Squish Organic ignores it and uses Collision Softness (Field \u00b7 Organic) "
                + "instead.");

            schema.AddSlider(S, "fx_spread", "Spread", 0f, 25f, 1f, GetSpread, SetSpread);
            schema.Tooltip("fx_spread",
                "How far the zone around the dent reaches. Higher: a wider zone gets the bulge ring, the "
                + "sideways slide and the smoothing. Lower: only a thin zone next to the dent. 0 = no bulge "
                + "ring and no sideways slide. Costs a little fps at high values. Works together with: Volume "
                + "Preservation and Lateral Flow, which only show inside this zone.");

            schema.AddSlider(S, "fx_volpres", "Volume Preservation", 0f, 2f, 0.21f, GetVolPres, SetVolPres);
            schema.Tooltip("fx_volpres",
                "How much of the pressed-in flesh heaps up again in a rim around the dent. Higher: a taller "
                + "rim (1.4 bulges hard). Lower: the pressed flesh just vanishes under the collider. 0 = no "
                + "rim. Too high: a puffy, lumpy rim. Needs Spread above 0 for the rim to show.");

            schema.AddSlider(S, "fx_latflow", "Lateral Flow", 0f, 1f, 0.291667f, GetLatFlow, SetLatFlow);
            schema.Tooltip("fx_latflow",
                "How much the flesh around the dent slides sideways, away from the pressed spot. Higher: "
                + "flesh visibly smears outward. Lower: it stays put. 0 = no sliding. Only inside the zone set "
                + "by Spread. Squish Organic uses a fixed value and ignores this slider; Ripple, Fat Jiggle and "
                + "Penetration looks have no sliding.");

            schema.AddSlider(S, "fx_hardness", "Contact Hardness", 0f, 1f, 0.518519f, GetHardness, SetHardness);
            schema.Tooltip("fx_hardness",
                "How firmly skin is held out of the collider after the dent is shaped. Higher: skin sits "
                + "right on the surface. Lower: softer contact with a slight overlap. 0 = that cleanup step is "
                + "skipped. A last safety step still keeps painted flesh out of the collider, so the change is "
                + "subtle. Squish Organic sets it from Collision Softness instead.");

            schema.AddSlider(S, "fx_corrsm", "Corrective Smooth", 0f, 10f, 4f, GetCorrSm, SetCorrSm);
            schema.Tooltip("fx_corrsm",
                "Smooths the zone around the dent to remove crinkles and sharp creases. Higher: smoother and "
                + "rounder, but fine detail blurs. 0 = off. It only touches the zone around the contact (see "
                + "Spread), never the ripple or jiggle waves. Costs a little fps at high values.");

            schema.AddSlider(S, "fx_coloffset", "Collision Offset", 0f, 0.05f, 0f, GetColOffset, SetColOffset);
            schema.Tooltip("fx_coloffset",
                "Thickness of skin kept between the flesh and the collider, in metres. 0.005 = 5 mm. Higher: "
                + "flesh sits further off the collider, like padded skin. 0 = flesh touches it, although a "
                + "final step always keeps at least 1.5 mm. A light graze gets less than this, so flesh does "
                + "not stick. Too high: a visible gap.");

            schema.AddSlider(S, "fx_splay", "Splay", 0f, 1f, 0f, GetSplay, SetSplay);
            schema.Tooltip("fx_splay",
                "Where pressed flesh goes. 0 = it is pushed straight back and flattens under the collider. "
                + "Higher: flesh near the sides slides round the collider and bulges up beside it. Mostly "
                + "visible with round colliders such as arms and fingers. It only slides sideways within about "
                + "5 cm of an edge.");

            schema.AddToggle(S, "fx_selfcol", "Self Collision", false, GetSelfCol, SetSelfCol);
            schema.Tooltip("fx_selfcol",
                "On: flesh of this region that gets pressed against other flesh of the same region, like two "
                + "breasts squeezed together, is pushed apart so they do not poke through each other. Off: they "
                + "can overlap. Costs fps, more on bigger regions. Only runs while a contact is running "
                + "(colliders set up, Intensity above 0).");
        }

        // C# 5: no expression-bodied members, so the schema accessors are named methods.
        static float GetIntensity(SoftBodySuite.FieldRegion r) { return r.intensity; }
        static void SetIntensity(SoftBodySuite.FieldRegion r, float v) { r.intensity = v; }
        static float GetShapeSm(SoftBodySuite.FieldRegion r) { return r.shapeSmoothing; }
        static void SetShapeSm(SoftBodySuite.FieldRegion r, float v) { r.shapeSmoothing = v; }
        static float GetSpread(SoftBodySuite.FieldRegion r) { return r.spread; }
        static void SetSpread(SoftBodySuite.FieldRegion r, float v) { r.spread = v; }
        static float GetVolPres(SoftBodySuite.FieldRegion r) { return r.volumePreservation; }
        static void SetVolPres(SoftBodySuite.FieldRegion r, float v) { r.volumePreservation = v; }
        static float GetLatFlow(SoftBodySuite.FieldRegion r) { return r.lateralFlow; }
        static void SetLatFlow(SoftBodySuite.FieldRegion r, float v) { r.lateralFlow = v; }
        static float GetHardness(SoftBodySuite.FieldRegion r) { return r.contactHardness; }
        static void SetHardness(SoftBodySuite.FieldRegion r, float v) { r.contactHardness = v; }
        static float GetCorrSm(SoftBodySuite.FieldRegion r) { return r.correctiveSmooth; }
        static void SetCorrSm(SoftBodySuite.FieldRegion r, float v) { r.correctiveSmooth = v; }
        static float GetColOffset(SoftBodySuite.FieldRegion r) { return r.collisionOffset; }
        static void SetColOffset(SoftBodySuite.FieldRegion r, float v) { r.collisionOffset = v; }
        static float GetSplay(SoftBodySuite.FieldRegion r) { return r.splay; }
        static void SetSplay(SoftBodySuite.FieldRegion r, float v) { r.splay = v; }
        static float GetSelfCol(SoftBodySuite.FieldRegion r) { return r.selfCollision; }
        static void SetSelfCol(SoftBodySuite.FieldRegion r, float v) { r.selfCollision = v; }
    }
}
