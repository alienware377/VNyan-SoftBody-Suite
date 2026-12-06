using UnityEngine;

namespace SoftBodySuite.Field
{
    // One finisher, run once for all sources, each pass gated on postFlags.
    //
    // The order is a fixed chain:
    //     sources -> self-contact -> corrective smooth -> anti-clip
    // and it is not negotiable. The corrective smooth re-sinks vertices into the
    // collider, so the hard guarantee has to be computed after it, from the position
    // the smooth actually produced, and written somewhere the smooth can never reach.
    //
    // The postFlags gate is the whole performance story: a frame where only
    // RippleSource wrote leaves VolumePreserve, Barrier and AntiClip clear, and those
    // passes are skipped outright rather than sweeping 4500 nodes of zeroes.
    //
    // Inside a pass that did run, each one only visits what can change its result: the
    // volume pass and the corrective smooth work from the halo (nodes with none are
    // skipped by the old code anyway, they are just not looked at any more), the smooth
    // blur only runs over the band its output is read from, the self-contact rays run on
    // a grid of flat arrays, the anti-clip builds normals only when some node is inside a
    // collider, and the wave smooth is skipped when the wave layer is all zero. Every one
    // of those gives the numbers the plain loops gave; the old loops are kept as the *Ref
    // methods for the self-checks.
    public static class FieldPost
    {
        // SELF_RANGE = 0.10 m, the self-hit cutoff
        public const float SelfRange = 0.10f;

        // Per region scratch. Each region has its own, so two Field meshes solving on two
        // threads never share a buffer. Nothing is allocated once the cage size is known.
        sealed class PostState
        {
            public int len;
            public Vector3[] defPos, corr, corrOut, smPos, smOut;
            public int[] volIdx, smIdx, inIdx, inStamp, modStamp;
            public int stamp;
            public readonly SelfHull hull = new SelfHull();
            // anti-clip loop parameters, set before the loop is handed to the pool
            public DeformField acF; public FieldCollider acCol; public float acSkin;
            public readonly System.Action<int, int> inBody, conBody, raysBody;
            // self-contact loop parameters
            public Vector3[] sDef, sNrm; public float[] sMask; public int sHits;
            // Second iteration: a node that is not near anything the first iteration moved, and
            // whose rays cannot reach the box around what moved, would shoot the very same rays at
            // the very same triangles, so it keeps the first iteration's answer (corr0).
            public bool sReuse;
            public Vector3[] corr0, def0;
            public int[] dStamp, dList;
            public float rx0, ry0, rz0, rx1, ry1, rz1;
            // self-check buffers, made on the first check
            public Vector3[] ckA, ckB, ckN;

            public PostState() { inBody = InRange; conBody = ConRange; raysBody = RaysRange; }

            // the self-contact detector over a range of nodes, on whichever thread the loop gives it
            void RaysRange(int lo, int hi)
            {
                RayScratch sc = Scratch(hull.TriCount);
                Vector3[] def = sDef, nrm = sNrm, cr = corr, c0 = corr0;
                float[] mask = sMask;
                int[] dst = dStamp; int cur = stamp;
                bool reuse = sReuse;
                float rx0 = this.rx0, ry0 = this.ry0, rz0 = this.rz0, rx1 = this.rx1, ry1 = this.ry1, rz1 = this.rz1;
                int local = 0;
                for (int i = lo; i < hi; i++)
                {
                    if (mask[i] <= 0f) continue;
                    if (reuse && dst[i] != cur)
                    {
                        // the two segments the rays can cover, as boxes
                        Vector3 pI = def[i], nn = nrm[i];
                        Vector3 oA = pI + nn * 0.002f, eA = oA + nn * 0.2005f;
                        Vector3 oB = pI - nn * 0.002f, eB = oB - nn * 0.0505f;
                        bool apart =
                            (oA.x < eA.x ? eA.x : oA.x) < rx0 || (oA.x < eA.x ? oA.x : eA.x) > rx1 ||
                            (oA.y < eA.y ? eA.y : oA.y) < ry0 || (oA.y < eA.y ? oA.y : eA.y) > ry1 ||
                            (oA.z < eA.z ? eA.z : oA.z) < rz0 || (oA.z < eA.z ? oA.z : eA.z) > rz1;
                        if (apart)
                            apart =
                                (oB.x < eB.x ? eB.x : oB.x) < rx0 || (oB.x < eB.x ? oB.x : eB.x) > rx1 ||
                                (oB.y < eB.y ? eB.y : oB.y) < ry0 || (oB.y < eB.y ? oB.y : eB.y) > ry1 ||
                                (oB.z < eB.z ? eB.z : oB.z) < rz0 || (oB.z < eB.z ? oB.z : eB.z) > rz1;
                        if (apart)
                        {
                            Vector3 k = c0[i];
                            cr[i] = k;
                            if (k.x != 0f || k.y != 0f || k.z != 0f) local++;
                            continue;
                        }
                    }
                    Vector3 c;
                    if (!SelfDetect(hull, sc, def[i], nrm[i], mask[i], out c)) continue;
                    cr[i] = c; local++;
                }
                if (local > 0) System.Threading.Interlocked.Add(ref sHits, local);
            }

            public void Ensure(int n)
            {
                if (len == n && defPos != null) return;
                defPos = new Vector3[n]; corr = new Vector3[n]; corrOut = new Vector3[n];
                smPos = new Vector3[n]; smOut = new Vector3[n];
                volIdx = new int[n]; smIdx = new int[n]; inIdx = new int[n];
                inStamp = new int[n]; modStamp = new int[n];
                corr0 = new Vector3[n]; def0 = new Vector3[n]; dStamp = new int[n]; dList = new int[n];
                stamp = 0; ckA = ckB = ckN = null;
                len = n;
            }

            public void NextStamp()
            {
                if (++stamp == int.MaxValue)
                {
                    System.Array.Clear(inStamp, 0, inStamp.Length);
                    System.Array.Clear(modStamp, 0, modStamp.Length);
                    System.Array.Clear(dStamp, 0, dStamp.Length);
                    stamp = 1;
                }
            }

            // phase 1 of the anti-clip: which nodes are inside a collider at all
            void InRange(int lo, int hi)
            {
                DeformField f = acF;
                Vector3[] pos = f.pos, dC = f.dispContact, dW = f.dispWave, dG = f.dispGuard;
                float[] mk = f.mask;
                int[] ins = inStamp; int st = stamp;
                FieldCollider col = acCol;
                for (int i = lo; i < hi; i++)
                {
                    float m = Mathf.Clamp01(mk[i] * 2f);
                    if (m <= 0f) continue;
                    Vector3 dp = pos[i] + dC[i] + dW[i] + dG[i];
                    float depth; Vector3 cp, cn;
                    if (col.InsideAnalytic(dp, out depth, out cp, out cn)) ins[i] = st;
                }
            }

            // phase 2: the conform itself, for the nodes phase 1 found
            void ConRange(int lo, int hi)
            {
                DeformField f = acF;
                Vector3[] pos = f.pos, dC = f.dispContact, dW = f.dispWave, dG = f.dispGuard, nr = f.nrm;
                float[] mk = f.mask;
                int[] idx = inIdx;
                FieldCollider col = acCol; float skin = acSkin;
                for (int t = lo; t < hi; t++)
                {
                    int i = idx[t];
                    float m = Mathf.Clamp01(mk[i] * 2f);
                    Vector3 dp = pos[i] + dC[i] + dW[i] + dG[i];
                    Vector3 cf; float pen;
                    if (!col.Conform(dp, nr[i], skin, out cf, out pen)) continue;
                    dG[i] += cf * m;
                }
            }
        }

        // Visited-triangle marks for one thread's rays. Every thread that runs rays has its own,
        // so the loop pool can split the nodes. Grows when a cage with more triangles shows up.
        internal sealed class RayScratch
        {
            public int[] stamp = new int[0];
            public int id;
            public void Ensure(int nt)
            {
                if (stamp.Length >= nt) return;
                stamp = new int[nt]; id = 0;
            }
        }

        [System.ThreadStatic] static RayScratch tlScratch;

        static RayScratch Scratch(int nt)
        {
            RayScratch s = tlScratch;
            if (s == null) { s = new RayScratch(); tlScratch = s; }
            s.Ensure(nt);
            return s;
        }

        // below this many nodes the rays stay on the calling thread
        internal static int SelfParMin = 1024;

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FieldContext, PostState> states =
            new System.Runtime.CompilerServices.ConditionalWeakTable<FieldContext, PostState>();
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FieldContext, PostState>.CreateValueCallback
            makeState = delegate (FieldContext k) { return new PostState(); };

        // radius ~= edge * sqrt(iters * dens^2): the Blur Attribute is diffusion, so a
        // pass's world-space radius grows with the square root of the iteration count.
        // Holding the radius constant on a mesh k times finer therefore costs k^2
        // iterations, not k: scaling linearly measured 28.3 mm -> 13.7 mm at Subsurf 2
        // and that under-smoothing is what sharpened the contact seam and doubled the
        // peaks. Capped at 400. On our cage dens is 1.0 by
        // construction, so this hands the raw slider straight back, which is the whole
        // reason for keeping the cage.
        public static int ScaledIters(float iterations, float dens)
        {
            return Mathf.RoundToInt(Mathf.Min(iterations * dens * dens, 400f));
        }

        // ---- self-checks: each fast pass against the loop it replaced, on the same input.
        // Due on the 3rd run of a pass in a session and then every 600th, the first 8 times.
        // Kinds: 0 volume, 1 self-contact, 2 corrective smooth, 3 anti-clip, 4 wave zero skip, 5 wave smooth.
        internal static int CheckFirst = 3, CheckEvery = 600, CheckMax = 8;
        static readonly int[] ckDone = new int[8], ckSince = new int[8];

        static bool Due(int k)
        {
            if (ckDone[k] >= CheckMax) return false;
            if (++ckSince[k] < (ckDone[k] == 0 ? CheckFirst : CheckEvery)) return false;
            return true;
        }

        static void Done(int k) { ckSince[k] = 0; ckDone[k]++; }

        // for the bench: start the schedule over
        internal static void ResetChecks()
        {
            for (int k = 0; k < ckDone.Length; k++) { ckDone[k] = 0; ckSince[k] = 0; }
        }

        static void Report(string name, int bad, int n, float largest)
        {
            FieldDiag.Check("[SoftBody] pass2 check '" + name + "': " + bad + " of " + n
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        static Vector3[] Snap(Vector3[] src, ref Vector3[] dst, int n)
        {
            if (dst == null || dst.Length < n) dst = new Vector3[n];
            System.Array.Copy(src, dst, n);
            return dst;
        }

        static int CountGaps(Vector3[] a, Vector3[] b, int n, out float largest)
        {
            int bad = 0; largest = 0f;
            for (int i = 0; i < n; i++)
            {
                bool d = CkGap(a[i].x, b[i].x, ref largest) | CkGap(a[i].y, b[i].y, ref largest)
                       | CkGap(a[i].z, b[i].z, ref largest);
                if (d) bad++;
            }
            return bad;
        }

        // like CountGaps, but a gap of tol or less is rounding and is not counted (`largest` still sees it)
        static int CountGapsTol(Vector3[] a, Vector3[] b, int n, float tol, out float largest)
        {
            int bad = 0; largest = 0f;
            for (int i = 0; i < n; i++)
            {
                float here = 0f;
                if (!(CkGap(a[i].x, b[i].x, ref here) | CkGap(a[i].y, b[i].y, ref here) | CkGap(a[i].z, b[i].z, ref here))) continue;
                if (here > largest) largest = here;
                if (here > tol) bad++;   // NaN against a number reads as infinite, so it counts
            }
            return bad;
        }

        public static void Run(FieldContext ctx, DeformField f)
        {
            if (ctx == null || f == null || f.n == 0) return;
            int n = f.n;
            PostState st = states.GetValue(ctx, makeState);
            st.Ensure(n);
            st.NextStamp();
            SoftBodySuite.FieldRegion p = ctx.p;
            System.Diagnostics.Stopwatch sw = swPost;
            int flags = f.postFlags;

            // What the halo says is touched, found once: the volume pass and the corrective
            // smooth both start from it. A node with no halo is skipped by both loops, so
            // listing the others changes nothing they would have done.
            bool wantVol = (flags & FieldPostFlags.VolumePreserve) != 0;
            int smIters = 0;
            if ((flags & FieldPostFlags.CorrectiveSmooth) != 0 && ctx.blur != null)
                smIters = ScaledIters(p.correctiveSmooth, ctx.dens);
            int vc = 0, sc = 0;
            if (wantVol || smIters > 0)
            {
                float[] halo = f.halo, seed = f.seed;
                int[] vi = st.volIdx, si = st.smIdx;
                for (int i = 0; i < n; i++)
                {
                    float h = halo[i];
                    if (wantVol) { float basin = h - seed[i]; if (!(basin <= 0f)) vi[vc++] = i; }
                    if (smIters > 0) { float fac = Mathf.Min(h * 12f, 1f); if (!(fac <= 0f)) si[sc++] = i; }
                }
            }

            // ---- a) volume preservation: ring bulge + lateral flow ----
            // basin is the outer ring: the halo
            // (blurred contact magnitude) minus the seed (the contact itself), so the
            // bulge lands around the dent and not in it.
            if (wantVol)
            {
                sw.Reset(); sw.Start();
                bool chk = Due(0);
                if (chk) Snap(f.dispContact, ref st.ckA, n);
                VolumePass(ctx, f, st.volIdx, vc);
                if (chk)
                {
                    Snap(f.dispContact, ref st.ckB, n);
                    System.Array.Copy(st.ckA, f.dispContact, n);
                    VolumeRef(ctx, f, n);
                    float largest; int bad = CountGaps(f.dispContact, st.ckB, n, out largest);
                    System.Array.Copy(st.ckB, f.dispContact, n);
                    Done(0); Report("post volume", bad, n, largest);
                }
                sw.Stop();
                FieldDiag.Mark("post.volume", (float)sw.Elapsed.TotalMilliseconds);
            }

            // ---- b) self-contact: deformable-vs-deformable mutual separation ----
            // The main conform runs against the input
            // geometry, so it cannot see overlaps the deformation itself created:
            // two masses pushed together interpenetrate and the intersection seam
            // shows. This pass runs on the cage, after the sources, and resolves it.
            if ((flags & FieldPostFlags.SelfContact) != 0 && ctx.col != null && ctx.blur != null)
            {
                sw.Reset(); sw.Start();
                bool chk = Due(1);
                if (chk) { Snap(f.dispContact, ref st.ckA, n); }
                if (!SelfPass(ctx, f, st, n)) SelfRef(ctx, f, st, n);
                if (chk)
                {
                    Snap(f.dispContact, ref st.ckB, n);
                    Snap(f.nrm, ref st.ckN, n);
                    System.Array.Copy(st.ckA, f.dispContact, n);
                    SelfRef(ctx, f, st, n);
                    float l1, l2;
                    int bad = CountGapsTol(f.dispContact, st.ckB, n, 1e-6f, out l1);
                    int badN = CountGapsTol(f.nrm, st.ckN, n, 1e-6f, out l2);
                    System.Array.Copy(st.ckB, f.dispContact, n);
                    Done(1); Report("post self", bad, n, l1);
                    Report("post self normals", badN, n, l2);
                }
                sw.Stop();
                FieldDiag.Mark("post.self", (float)sw.Elapsed.TotalMilliseconds);
            }

            // ---- c) deformed normals, before the cleanup passes ----
            // The normal is re-evaluated after every position change. The
            // corrective smooth and the anti-clip both read a normal that already
            // includes the dent; feeding them the rest normal moves flesh the wrong way
            // on any contact steep enough to matter.
            // Of the passes below only the anti-clip reads f.nrm, and the anti-clip hands it to
            // the collider's conform, which only needs it once a node is inside a collider. So
            // the normals are built then, from the positions as they were here (before the
            // corrective smooth moved the contact layer; the smooth records which nodes it
            // changed and their old sums). A frame with nothing inside a collider builds none.
            bool anti = (flags & FieldPostFlags.AntiClip) != 0 && ctx.col != null;
            bool chkAnti = false;
            if (anti && Due(3))
            {
                chkAnti = true;
                BuildDeformed(f, st.defPos, n);
                RecomputeDeformedNormals(ctx, f, st.defPos);
                Snap(f.nrm, ref st.ckN, n);
            }

            // ---- d) corrective smooth ----
            // Blurs the positions, not the displacement, then mixes back only inside the
            // halo. The halo gate applies to dispContact
            // only. dispWave is not touched by this pass at all: that is the entire
            // reason the third accumulator exists. Gating dispWave by min(halo*12,1)
            // would eat the ripple crests exactly where a hand is touching, which is
            // the flagship Squish+Ripple case.
            if (smIters > 0)
            {
                sw.Reset(); sw.Start();
                bool chk = Due(2);
                if (chk) Snap(f.dispContact, ref st.ckA, n);
                SmoothPass(ctx, f, st, n, smIters, sc);
                if (chk)
                {
                    Snap(f.dispContact, ref st.ckB, n);
                    System.Array.Copy(st.ckA, f.dispContact, n);
                    SmoothRef(ctx, f, st, n, smIters);
                    float largest; int bad = CountGaps(f.dispContact, st.ckB, n, out largest);
                    System.Array.Copy(st.ckB, f.dispContact, n);
                    Done(2); Report("post smooth", bad, n, largest);
                }
                sw.Stop();
                FieldDiag.Mark("post.smooth", (float)sw.Elapsed.TotalMilliseconds);
            }

            // ---- e) anti-clip: the hard guarantee, last ----
            // Everything above is soft flesh: the conform
            // is blurred, the cleanup is scaled by Contact Hardness (<1 permits overlap)
            // and the corrective smooth re-blurs positions back inside the collider.
            // Here, as the last operation on the already-deformed mesh, the conform is
            // recomputed at full strength and anything still inside is expelled to the
            // surface plus skin. The 1.5 mm skin floor is not negotiable: at Offset 0 a
            // thin collider's tip otherwise z-fights through and pokes out.
            // The result goes to dispGuard, not dispContact, so nothing downstream can
            // smooth the guarantee away.
            if (anti)
            {
                sw.Reset(); sw.Start();
                float skin = Mathf.Max(p.collisionOffset, 0.0015f);
                if (chkAnti) Snap(f.dispGuard, ref st.ckA, n);
                bool built = AntiClipPass(ctx, f, st, n, skin);
                if (chkAnti)
                {
                    Snap(f.dispGuard, ref st.ckB, n);
                    System.Array.Copy(st.ckA, f.dispGuard, n);
                    AntiClipRef(ctx, f, st, n, skin);
                    float l1, l2 = 0f;
                    int bad = CountGaps(f.dispGuard, st.ckB, n, out l1);
                    // when the new path built normals they have to be the ones built before the smooth
                    if (built) bad += CountGaps(f.nrm, st.ckN, n, out l2);
                    System.Array.Copy(st.ckB, f.dispGuard, n);
                    Done(3); Report("post anticlip", bad, n, l1 > l2 ? l1 : l2);
                }
                sw.Stop();
                FieldDiag.Mark("post.anticlip", (float)sw.Elapsed.TotalMilliseconds);
            }

            // ---- f) wave smoothing, on dispWave alone ----
            // Ideally footprint and wave would be smoothed together
            // and we cannot: the footprint has already been smoothed through a halo gate
            // the waves must never see. So the waves get their own pass here.
            //
            // Tension, stated rather than hidden: Ripple, Fat Jiggle and Penetration all
            // land in dispWave and each was tuned with a separate Smoothing slider.
            // One shared pass can only have one iteration count, so the largest enabled
            // one wins: under-smoothing spikes, over-smoothing only softens.
            if ((flags & FieldPostFlags.WaveSmooth) != 0 && ctx.blur != null)
            {
                // Only channels that actually write dispWave get a vote. Penetration used to be
                // polled here and must not be: it blurs itself at penSmoothing and lands in
                // dispContact, so its slider was silently re-smoothing other channels' crests
                // while owning nothing in this accumulator.
                float sm = 0f;
                if (p.rippleEnable > 0.5f && p.rippleSmoothing > sm) sm = p.rippleSmoothing;
                if (p.jiggleEnable > 0.5f && p.wobbleSmoothing > sm) sm = p.wobbleSmoothing;
                // Squish Organic's secondary wobble is the third dispWave writer and has no
                // smoothing slider of its own, because it is meant to be finished by the effect's
                // shared corrective smooth at 3 iterations. Ours
                // cannot use that pass: it is halo-gated and the gate is exactly what must not
                // touch a wave, so the 3 is carried here. Without it, Organic on its own flagged
                // WaveSmooth, left sm at 0, and the pass silently did nothing.
                if (p.organicEnable > 0.5f && p.organicJiggle > 0f && 3f > sm) sm = 3f;
                int wi = ScaledIters(sm, ctx.dens);
                if (wi > 0)
                {
                    // Sources ask for this pass whether or not they wrote a wave this frame, and
                    // smoothing a layer of zeros gives zeros, so an all-zero layer needs nothing.
                    // (-0 counts as zero, a NaN does not.) The flag stays set: the sleep gate reads it.
                    if (WaveIsZero(f.dispWave, n))
                    {
                        if (Due(4)) WaveZeroCheck(ctx, f, st, wi, n);
                    }
                    else
                    {
                        bool check = WaveCheckBegin(f.dispWave, n);
                        sw.Reset(); sw.Start();
                        // in place: the blur reads its input once, before the first round
                        ctx.blur.Blur(f.dispWave, f.mask, wi, 0.85f, f.dispWave);
                        sw.Stop();
                        FieldDiag.Mark("post.wavesmooth", (float)sw.Elapsed.TotalMilliseconds);
                        if (check) WaveCheckEnd(ctx, f, wi, n);
                    }
                }
            }

            // SkinRamp is not a pass. It lives inside every conform
            // and FieldCollider.Conform owns it.
            // The flag exists only so a source can record that it used one, and this is
            // the only place that reads it.
            if ((flags & FieldPostFlags.SkinRamp) != 0) FieldDiag.Mark("post.skinramp(flagged)", 0f);
        }

        static readonly System.Diagnostics.Stopwatch swPost = new System.Diagnostics.Stopwatch();

        // ------------------------------------------------------------ a) volume
        static void VolumePass(FieldContext ctx, DeformField f, int[] idx, int count)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            Vector3 centroid = f.contactCentroid;
            float volP = p.volumePreservation;
            // The ring bulge and the lateral flow are part of the contact core: the only
            // reason they live here and not in ContactSource is that they have to run once
            // for every source. So the core override has to reach them too: OrganicSource
            // publishes a calibrated Lateral Flow of 0.5
            // alongside the four knobs ContactSource already honours, and reading p.lateralFlow
            // unconditionally left that value written and never read.
            float latF = ctx.coreOverride ? ctx.ovLateralFlow : p.lateralFlow;
            for (int t = 0; t < count; t++)
            {
                int i = idx[t];
                float basin = f.halo[i] - f.seed[i];
                Vector3 nn = f.nrm[i];
                Vector3 radial = f.pos[i] - centroid;
                float rdotn = Vector3.Dot(radial, nn);
                Vector3 tang = radial - nn * rdotn;
                // the 1e-6 guards are not decoration: the contact centroid can land
                // exactly on a vertex, and it does on a flat head-on press
                float tlen = Mathf.Max(tang.magnitude, 1e-6f);
                Vector3 tdir = tang / tlen;
                float m = f.mask[i];
                float ampN = basin * volP * m;
                float ampT = basin * latF * m;
                f.AddDisp(i, nn * ampN + tdir * ampT, FieldAcc.Contact);
            }
        }

        // the loop as it was: every node, skipping the ones without a basin
        static void VolumeRef(FieldContext ctx, DeformField f, int n)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            Vector3 centroid = f.contactCentroid;
            float volP = p.volumePreservation;
            float latF = ctx.coreOverride ? ctx.ovLateralFlow : p.lateralFlow;
            for (int i = 0; i < n; i++)
            {
                float basin = f.halo[i] - f.seed[i];
                if (basin <= 0f) continue;
                Vector3 nn = f.nrm[i];
                Vector3 radial = f.pos[i] - centroid;
                float rdotn = Vector3.Dot(radial, nn);
                Vector3 tang = radial - nn * rdotn;
                float tlen = Mathf.Max(tang.magnitude, 1e-6f);
                Vector3 tdir = tang / tlen;
                float m = f.mask[i];
                float ampN = basin * volP * m;
                float ampT = basin * latF * m;
                f.AddDisp(i, nn * ampN + tdir * ampT, FieldAcc.Contact);
            }
        }

        // ------------------------------------------------------------ b) self-contact
        // False when the grid cannot be built (a cage far larger than any real one); the
        // caller then runs the old path, which has no such limit.
        static bool SelfPass(FieldContext ctx, DeformField f, PostState st, int n)
        {
            SelfHull h = st.hull;
            Vector3[] def = st.defPos, corr = st.corr, corrOut = st.corrOut;
            int[] tris = ctx.cageTris;
            float[] mask = f.mask;
            int blurIters = ScaledIters(4f, ctx.dens);
            CageGraph g = ctx.blur.Graph;
            bool reuse = g != null && g.n == n;
            int dCount = 0;
            // Twice: with only one side of a pair masked, a single iteration moves
            // half the overlap, so the second cuts the residual to a quarter.
            for (int iter = 0; iter < 2; iter++)
            {
                BuildDeformed(f, def, n);
                if (tris != null) FastNormals(def, f.nrm, tris, n);
                // iteration 0 sorts the triangles into the grid from the positions it is about to
                // shoot at. Iteration 1 reuses those buckets deliberately: it only has to resolve
                // the residual half of an overlap iteration 0 already moved.
                if (iter == 0 && !h.Build(def, tris, n)) return false;
                h.Refresh(def);
                System.Array.Clear(corr, 0, n);
                // The second iteration only has to look again where the first one moved something:
                // the box around those nodes (before and after) and their neighbours is the one
                // place a triangle changed, so a node outside that set whose rays cannot reach the
                // box sees exactly what it saw before.
                st.sReuse = false;
                if (iter == 1 && reuse)
                {
                    float x0 = float.MaxValue, y0 = x0, z0 = x0, x1 = float.MinValue, y1 = x1, z1 = x1;
                    int[] dl = st.dList; Vector3[] d0 = st.def0;
                    for (int t = 0; t < dCount; t++)
                    {
                        int j = dl[t];
                        Vector3 a = d0[j], b = def[j];
                        if (a.x < x0) x0 = a.x; if (a.x > x1) x1 = a.x; if (b.x < x0) x0 = b.x; if (b.x > x1) x1 = b.x;
                        if (a.y < y0) y0 = a.y; if (a.y > y1) y1 = a.y; if (b.y < y0) y0 = b.y; if (b.y > y1) y1 = b.y;
                        if (a.z < z0) z0 = a.z; if (a.z > z1) z1 = a.z; if (b.z < z0) z0 = b.z; if (b.z > z1) z1 = b.z;
                    }
                    const float pad = 1e-3f;
                    st.rx0 = x0 - pad; st.ry0 = y0 - pad; st.rz0 = z0 - pad;
                    st.rx1 = x1 + pad; st.ry1 = y1 + pad; st.rz1 = z1 + pad;
                    st.sReuse = !(float.IsNaN(x0 + y0 + z0 + x1 + y1 + z1) || float.IsInfinity(x0 + y0 + z0 + x1 + y1 + z1));
                }
                // every node's two rays are independent and each writes its own corr slot
                st.sDef = def; st.sNrm = f.nrm; st.sMask = mask; st.sHits = 0;
                ParallelLoop.For(n, SelfParMin, st.raysBody);
                int hits = st.sHits;
                st.sDef = null; st.sNrm = null; st.sMask = null; st.sReuse = false;
                // nothing hit: the blur of zeros is zeros, nothing is added, and the next
                // iteration would see the very same positions
                if (hits == 0) break;
                if (iter == 0 && reuse) { System.Array.Copy(corr, st.corr0, n); System.Array.Copy(def, st.def0, n); }
                ctx.blur.Blur(corr, mask, blurIters, 0.85f, corrOut);
                if (iter == 0 && reuse)
                {
                    // the nodes that move, and every node next to one of them
                    int[] dl = st.dList, ds = st.dStamp; int cur = st.stamp;
                    int[] ns = g.nbrStart, ni = g.nbrIdx;
                    for (int i = 0; i < n; i++)
                    {
                        if (!(corrOut[i].sqrMagnitude > 0f)) continue;
                        f.AddDisp(i, corrOut[i], FieldAcc.Contact);
                        if (ds[i] != cur) { ds[i] = cur; dl[dCount++] = i; }
                        for (int j = ns[i], e = ns[i + 1]; j < e; j++)
                        {
                            int m = ni[j];
                            if (ds[m] != cur) { ds[m] = cur; dl[dCount++] = m; }
                        }
                    }
                    // nothing moved: the next iteration would shoot the same rays and add nothing
                    if (dCount == 0) break;
                }
                else
                {
                    for (int i = 0; i < n; i++)
                        if (corrOut[i].sqrMagnitude > 0f) f.AddDisp(i, corrOut[i], FieldAcc.Contact);
                }
            }
            return true;
        }

        // Detector: +N ray from 2 mm above the surface. Leaving through a
        // near back face means this node sits inside other flesh; a fold
        // of its own does not trigger (its opposite face is seen from the
        // front, dot < 0). The 2*SELF_RANGE bound throws away far exits,
        // without it a node under the chin "exited" through the crown.
        // Resolution: -N ray back to the surface it entered through. The
        // 0.5*SELF_RANGE bound keeps this to real contact penetrations:
        // the exit through the far side of the same mass is further away
        // and must not count, or the thin periphery self-attracts.
        static bool SelfDetect(SelfHull h, RayScratch sc, Vector3 pI, Vector3 nn, float mask, out Vector3 corrV)
        {
            corrV = Vector3.zero;
            float tA; Vector3 hnA;
            if (!h.Ray(pI + nn * 0.002f, nn, SelfRange * 2f, sc, out tA, out hnA)) return false;
            if (Vector3.Dot(hnA, nn) <= 0f) return false;
            if (tA >= SelfRange * 2f) return false;
            Vector3 dB = -nn;
            float tB; Vector3 hnB;
            if (!h.Ray(pI - nn * 0.002f, dB, SelfRange * 0.5f, sc, out tB, out hnB)) return false;
            if (Vector3.Dot(hnB, dB) <= 0f) return false;
            if (tB >= SelfRange * 0.5f) return false;
            corrV = dB * (tB * 0.5f * mask);
            return true;
        }

        // the pass as it was, on the collider's own grid
        static void SelfRef(FieldContext ctx, DeformField f, PostState st, int n)
        {
            Vector3[] corr = st.corr, corrOut = st.corrOut;
            for (int iter = 0; iter < 2; iter++)
            {
                BuildDeformed(f, st.defPos, n);
                RecomputeDeformedNormals(ctx, f, st.defPos);
                ctx.col.SetCageForSelf(st.defPos, ctx.cageTris, ctx.time, iter == 0);
                System.Array.Clear(corr, 0, n);
                for (int i = 0; i < n; i++)
                {
                    if (f.mask[i] <= 0f) continue;
                    Vector3 nn = f.nrm[i];
                    Vector3 pI = st.defPos[i];
                    float tA; Vector3 hpA, hnA;
                    if (!ctx.col.RayCage(pI + nn * 0.002f, nn, SelfRange * 2f, out tA, out hpA, out hnA)) continue;
                    if (Vector3.Dot(hnA, nn) <= 0f) continue;
                    if (tA >= SelfRange * 2f) continue;
                    Vector3 dB = -nn;
                    float tB; Vector3 hpB, hnB;
                    if (!ctx.col.RayCage(pI - nn * 0.002f, dB, SelfRange * 0.5f, out tB, out hpB, out hnB)) continue;
                    if (Vector3.Dot(hnB, dB) <= 0f) continue;
                    if (tB >= SelfRange * 0.5f) continue;
                    corr[i] = dB * (tB * 0.5f * f.mask[i]);
                }
                ctx.blur.Blur(corr, f.mask, ScaledIters(4f, ctx.dens), 0.85f, corrOut);
                for (int i = 0; i < n; i++)
                    if (corrOut[i].sqrMagnitude > 0f) f.AddDisp(i, corrOut[i], FieldAcc.Contact);
            }
        }

        // ------------------------------------------------------------ d) corrective smooth
        // Only the nodes with a halo take the result (the mix below skips the rest), and a
        // node's blurred value depends on the nodes within `iters` hops, so the blur runs over
        // that neighbourhood only. With no halo anywhere there is nothing to do at all.
        static void SmoothPass(FieldContext ctx, DeformField f, PostState st, int n, int iters, int count)
        {
            if (count == 0) return;
            int[] idx = st.smIdx;
            Vector3[] smOut = st.smOut, smPos = st.smPos;
            if (!ctx.blur.BlurNeeded(f.pos, f.dispContact, f.mask, iters, 0.85f, smOut, idx, count))
            {
                for (int i = 0; i < n; i++) smPos[i] = f.pos[i] + f.dispContact[i];
                ctx.blur.Blur(smPos, f.mask, iters, 0.85f, smOut);
            }
            for (int t = 0; t < count; t++)
            {
                int i = idx[t];
                float fac = Mathf.Min(f.halo[i] * 12f, 1f);
                Vector3 sp = f.pos[i] + f.dispContact[i];
                smPos[i] = sp;
                Vector3 mixed = sp + (smOut[i] - sp) * fac;
                f.dispContact[i] = mixed - f.pos[i];
                st.modStamp[i] = st.stamp;
            }
        }

        static void SmoothRef(FieldContext ctx, DeformField f, PostState st, int n, int iters)
        {
            Vector3[] smPos = st.smPos, smOut = st.smOut;
            for (int i = 0; i < n; i++) smPos[i] = f.pos[i] + f.dispContact[i];
            ctx.blur.Blur(smPos, f.mask, iters, 0.85f, smOut);
            for (int i = 0; i < n; i++)
            {
                float fac = Mathf.Min(f.halo[i] * 12f, 1f);
                if (fac <= 0f) continue;
                Vector3 mixed = smPos[i] + (smOut[i] - smPos[i]) * fac;
                f.dispContact[i] = mixed - f.pos[i];
            }
        }

        // ------------------------------------------------------------ e) anti-clip
        // Phase 1 finds the nodes that are inside a collider (the collider's conform returns
        // false for every other node before it looks at anything else), phase 2 runs the
        // conform on those. Normals are only built when there is such a node. Returns whether
        // they were built.
        static bool AntiClipPass(FieldContext ctx, DeformField f, PostState st, int n, float skin)
        {
            FieldCollider col = ctx.col;
            if (!col.Any) return false;   // no primitives: nothing is inside
            st.acF = f; st.acCol = col; st.acSkin = skin;
            ParallelLoop.For(n, st.inBody);
            int[] ins = st.inStamp, idx = st.inIdx;
            int s = st.stamp, c = 0;
            for (int i = 0; i < n; i++) if (ins[i] == s) idx[c++] = i;
            bool built = false;
            if (c > 0)
            {
                // the positions the normals are taken at: the layer sum as it stood before the
                // corrective smooth, which the smooth recorded for the nodes it changed
                Vector3[] def = st.defPos;
                int[] ms = st.modStamp;
                for (int i = 0; i < n; i++)
                {
                    Vector3 a = ms[i] == s ? st.smPos[i] : f.pos[i] + f.dispContact[i];
                    def[i] = a + f.dispWave[i] + f.dispGuard[i];
                }
                if (ctx.cageTris != null) { FastNormals(def, f.nrm, ctx.cageTris, n); built = true; }
                ParallelLoop.For(c, 1024, st.conBody);
            }
            st.acF = null; st.acCol = null;
            return built;
        }

        // the pass as it was: deformed position of every node, one conform per painted node
        static void AntiClipRef(FieldContext ctx, DeformField f, PostState st, int n, float skin)
        {
            BuildDeformed(f, st.defPos, n);
            FieldCollider colA = ctx.col;
            Vector3[] dp = st.defPos, nr = st.ckN, dg = f.dispGuard;
            float[] mk = f.mask;
            for (int i = 0; i < n; i++)
            {
                float m = Mathf.Clamp01(mk[i] * 2f);
                if (m <= 0f) continue;
                Vector3 cf; float pen;
                if (!colA.Conform(dp[i], nr[i], skin, out cf, out pen)) continue;
                dg[i] += cf * m;
            }
        }

        // ------------------------------------------------------------ f) wave smooth
        static bool WaveIsZero(Vector3[] w, int n)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 v = w[i];
                if (v.x != 0f || v.y != 0f || v.z != 0f) return false;
            }
            return true;
        }

        // the skipped case against the real thing: the old loop over a layer of zeros must
        // give zeros (it runs on a copy, dispWave is not touched)
        static void WaveZeroCheck(FieldContext ctx, DeformField f, PostState st, int iters, int n)
        {
            Vector3[] outp = st.ckB != null && st.ckB.Length >= n ? st.ckB : (st.ckB = new Vector3[n]);
            for (int i = 0; i < n; i++) outp[i] = new Vector3(1f, 1f, 1f);
            ctx.blur.BlurRef(f.dispWave, f.mask, iters, 0.85f, outp);
            int bad = 0; float largest = 0f;
            for (int i = 0; i < n; i++)
            {
                bool d = CkGap(outp[i].x, 0f, ref largest) | CkGap(outp[i].y, 0f, ref largest) | CkGap(outp[i].z, 0f, ref largest);
                if (d) bad++;
            }
            Done(4); Report("post wave zero skip", bad, n, largest);
        }

        // ---- self-check of the wave smoothing: the blur as it was (both channels in one
        // loop, nothing kept between calls) against the one in use, on the same input.
        // Due on the third smoothing of a session and then every 600th, the first 8 times,
        // and only on a frame with some wave in it (an empty field proves nothing).
        // per thread: each Field mesh solves on its own thread, and two checks must not share buffers
        [System.ThreadStatic] static Vector3[] ckWaveIn;
        [System.ThreadStatic] static Vector3[] ckWaveRef;

        static bool WaveCheckBegin(Vector3[] disp, int n)
        {
            if (!Due(5)) return false;
            if (ckWaveIn == null || ckWaveIn.Length < n) { ckWaveIn = new Vector3[n]; ckWaveRef = new Vector3[n]; }
            System.Array.Copy(disp, ckWaveIn, n);
            return true;
        }

        static void WaveCheckEnd(FieldContext ctx, DeformField f, int iters, int n)
        {
            Done(5);
            ctx.blur.BlurRef(ckWaveIn, f.mask, iters, 0.85f, ckWaveRef);
            int bad = 0; float largest = 0f;
            Vector3[] got = f.dispWave;
            for (int i = 0; i < n; i++)
            {
                bool d = CkGap(ckWaveRef[i].x, got[i].x, ref largest) | CkGap(ckWaveRef[i].y, got[i].y, ref largest)
                       | CkGap(ckWaveRef[i].z, got[i].z, ref largest);
                if (d) bad++;
            }
            Report("field wave smooth", bad, n, largest);
            if (ckDone[5] >= CheckMax) { ckWaveIn = null; ckWaveRef = null; }
        }

        // float == (so -0 matches +0); two NaNs count as the same
        static bool CkGap(float a, float b, ref float largest)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return false;
            float d = System.Math.Abs(a - b);
            if (float.IsNaN(d)) d = float.PositiveInfinity;
            if (d > largest) largest = d;
            return true;
        }

        // pos + everything written so far: the geometry a later pass would be looking at
        // after every displacement so far. dispGuard is included because a second anti-clip
        // read must see the first one's push.
        static void BuildDeformed(DeformField f, Vector3[] defPos, int n)
        {
            for (int i = 0; i < n; i++)
                defPos[i] = f.pos[i] + f.dispContact[i] + f.dispWave[i] + f.dispGuard[i];
        }

        // f.RecomputeNormals reads f.pos by contract, and f.pos is the undeformed cage.
        // Rather than duplicate the normal maths, swap the deformed buffer in for the
        // length of the call and put the original array reference straight back: every
        // alias (ctx.pos) is the same object again before anything else can look. No
        // allocation, and only one implementation of the normal accumulation exists.
        // (The fast path below has its own copy of the arithmetic; this one stays for the
        // self-checks to compare against.)
        static void RecomputeDeformedNormals(FieldContext ctx, DeformField f, Vector3[] defPos)
        {
            if (ctx.cageTris == null) return;
            Vector3[] keep = f.pos;
            f.pos = defPos;
            f.RecomputeNormals(ctx.cageTris);
            f.pos = keep;
        }

        // DeformField.RecomputeNormals with the vector maths written out: the same products and
        // sums in the same order (so the same bits), without a Vector3 call per step.
        internal static void FastNormals(Vector3[] pos, Vector3[] nrm, int[] tris, int n)
        {
            System.Array.Clear(nrm, 0, n);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                if (a >= n || b >= n || c >= n) continue;
                Vector3 pa = pos[a], pb = pos[b], pc = pos[c];
                float ux = pb.x - pa.x, uy = pb.y - pa.y, uz = pb.z - pa.z;
                float vx = pc.x - pa.x, vy = pc.y - pa.y, vz = pc.z - pa.z;
                float cx = uy * vz - uz * vy;
                float cy = uz * vx - ux * vz;
                float cz = ux * vy - uy * vx;
                nrm[a].x += cx; nrm[a].y += cy; nrm[a].z += cz;
                nrm[b].x += cx; nrm[b].y += cy; nrm[b].z += cz;
                nrm[c].x += cx; nrm[c].y += cy; nrm[c].z += cz;
            }
            for (int i = 0; i < n; i++)
            {
                float m = nrm[i].magnitude;
                nrm[i] = m > 1e-9f ? nrm[i] / m : Vector3.up;
            }
        }

        // ------------------------------------------------------------ self hull
        // The deformed cage triangles in a uniform grid, for the self-contact rays. It does what
        // FieldCollider.SetCageForSelf / RayCage do (the same cell size, the same cells per
        // triangle, the same walk along the ray, the same arithmetic for the triangle test and
        // the same order of tests inside a cell), on flat arrays instead of a dictionary of
        // lists, so a rebuild allocates nothing and a cell lookup is an array read. Two things
        // are added that cannot change an answer: a triangle whose box does not meet the ray's
        // box is not tested (a hit has to lie in both), and the walk stops once it has left the
        // grid's box going away from it (every cell past that point is empty).
        internal sealed class SelfHull
        {
            const int MaxCells = 1 << 21;
            const float BoxPad = 1e-5f;   // rounding slack on the triangle boxes

            bool empty = true;
            float cell;
            int gx0, gy0, gz0, gx1, gy1, gz1, ny, nz;
            int[] cellStart, cursor, cellTris;
            int[] triRange;      // 6 ints per triangle, x0 > x1 when it is not in the grid
            float[] td;          // 15 floats per triangle: v0, e1, e2, box min, box max
            int ntri;
            int[] tri;

            // Mathf.FloorToInt for the ranges that occur here, without the double-precision call
            static int FloorI(float v)
            {
                int i = (int)v;
                return v < i ? i - 1 : i;
            }

            void EnsureTri(int nt)
            {
                if (triRange != null && triRange.Length >= nt * 6) return;
                triRange = new int[nt * 6]; td = new float[nt * 15];
            }

            // false: the grid would be too big; the caller uses the collider's own
            public bool Build(Vector3[] P, int[] T, int n)
            {
                tri = T;
                if (P == null || T == null || T.Length < 3) { empty = true; ntri = 0; return true; }
                ntri = T.Length / 3;
                EnsureTri(ntri);

                // cell = ~2 mean triangle edges, the same rule RemeshCage uses for its own grids
                float acc = 0f; int cnt = 0;
                int stride = Mathf.Max(3, (T.Length / 3 / 256) * 3);
                for (int i = 0; i + 2 < T.Length; i += stride)
                {
                    int ia = T[i], ib = T[i + 1];
                    if (ia < 0 || ia >= n || ib < 0 || ib >= n) continue;
                    acc += (P[ib] - P[ia]).magnitude; cnt++;
                }
                cell = cnt > 0 ? Mathf.Clamp(acc / cnt * 2f, 0.004f, 0.08f) : 0.02f;

                int x0m = int.MaxValue, y0m = int.MaxValue, z0m = int.MaxValue;
                int x1m = int.MinValue, y1m = int.MinValue, z1m = int.MinValue;
                int included = 0;
                for (int t = 0; t < ntri; t++)
                {
                    int r = t * 6;
                    triRange[r] = 1; triRange[r + 3] = 0;   // not in the grid
                    int ia = T[t * 3], ib = T[t * 3 + 1], ic = T[t * 3 + 2];
                    if (ia < 0 || ia >= n || ib < 0 || ib >= n || ic < 0 || ic >= n) continue;
                    Vector3 a = P[ia], b = P[ib], c = P[ic];
                    float s9 = a.x + a.y + a.z + b.x + b.y + b.z + c.x + c.y + c.z;
                    if (float.IsNaN(s9) || float.IsInfinity(s9)) continue;
                    float mnx = a.x < b.x ? a.x : b.x; if (c.x < mnx) mnx = c.x;
                    float mny = a.y < b.y ? a.y : b.y; if (c.y < mny) mny = c.y;
                    float mnz = a.z < b.z ? a.z : b.z; if (c.z < mnz) mnz = c.z;
                    float mxx = a.x > b.x ? a.x : b.x; if (c.x > mxx) mxx = c.x;
                    float mxy = a.y > b.y ? a.y : b.y; if (c.y > mxy) mxy = c.y;
                    float mxz = a.z > b.z ? a.z : b.z; if (c.z > mxz) mxz = c.z;
                    int x0 = FloorI(mnx / cell), x1 = FloorI(mxx / cell);
                    int y0 = FloorI(mny / cell), y1 = FloorI(mxy / cell);
                    int z0 = FloorI(mnz / cell), z1 = FloorI(mxz / cell);
                    if ((long)x1 - x0 > 96 || (long)y1 - y0 > 96 || (long)z1 - z0 > 96) continue;   // degenerate
                    triRange[r] = x0; triRange[r + 1] = y0; triRange[r + 2] = z0;
                    triRange[r + 3] = x1; triRange[r + 4] = y1; triRange[r + 5] = z1;
                    if (x0 < x0m) x0m = x0; if (y0 < y0m) y0m = y0; if (z0 < z0m) z0m = z0;
                    if (x1 > x1m) x1m = x1; if (y1 > y1m) y1m = y1; if (z1 > z1m) z1m = z1;
                    included++;
                }
                if (included == 0) { empty = true; return true; }
                long nxl = (long)x1m - x0m + 1, nyl = (long)y1m - y0m + 1, nzl = (long)z1m - z0m + 1;
                if (nxl * nyl * nzl > MaxCells) { empty = true; return false; }
                gx0 = x0m; gy0 = y0m; gz0 = z0m; gx1 = x1m; gy1 = y1m; gz1 = z1m;
                ny = (int)nyl; nz = (int)nzl;
                int ncell = (int)(nxl * nyl * nzl);
                if (cellStart == null || cellStart.Length < ncell + 1) { cellStart = new int[ncell + 1]; cursor = new int[ncell + 1]; }
                System.Array.Clear(cellStart, 0, ncell + 1);
                for (int t = 0; t < ntri; t++)
                {
                    int r = t * 6;
                    if (triRange[r] > triRange[r + 3]) continue;
                    for (int x = triRange[r]; x <= triRange[r + 3]; x++)
                        for (int y = triRange[r + 1]; y <= triRange[r + 4]; y++)
                        {
                            int rowBase = ((x - gx0) * ny + (y - gy0)) * nz - gz0;
                            for (int z = triRange[r + 2]; z <= triRange[r + 5]; z++) cellStart[rowBase + z + 1]++;
                        }
                }
                for (int c = 0; c < ncell; c++) cellStart[c + 1] += cellStart[c];
                int total = cellStart[ncell];
                if (cellTris == null || cellTris.Length < total) cellTris = new int[total + total / 4 + 16];
                System.Array.Copy(cellStart, cursor, ncell);
                for (int t = 0; t < ntri; t++)   // ascending, so each cell lists its triangles in index order
                {
                    int r = t * 6;
                    if (triRange[r] > triRange[r + 3]) continue;
                    for (int x = triRange[r]; x <= triRange[r + 3]; x++)
                        for (int y = triRange[r + 1]; y <= triRange[r + 4]; y++)
                        {
                            int rowBase = ((x - gx0) * ny + (y - gy0)) * nz - gz0;
                            for (int z = triRange[r + 2]; z <= triRange[r + 5]; z++) cellTris[cursor[rowBase + z]++] = t;
                        }
                }
                empty = false;
                return true;
            }

            // the per-triangle numbers the ray test reads, from the positions as they are now
            // (the buckets may date from an earlier iteration, the geometry does not)
            public void Refresh(Vector3[] P)
            {
                if (empty) return;
                int n = P.Length;
                int[] T = tri;
                for (int t = 0; t < ntri; t++)
                {
                    int ia = T[t * 3], ib = T[t * 3 + 1], ic = T[t * 3 + 2];
                    if (ia < 0 || ia >= n || ib < 0 || ib >= n || ic < 0 || ic >= n) continue;
                    Vector3 a = P[ia], b = P[ib], c = P[ic];
                    int d = t * 15;
                    td[d] = a.x; td[d + 1] = a.y; td[d + 2] = a.z;
                    td[d + 3] = b.x - a.x; td[d + 4] = b.y - a.y; td[d + 5] = b.z - a.z;
                    td[d + 6] = c.x - a.x; td[d + 7] = c.y - a.y; td[d + 8] = c.z - a.z;
                    float lx = a.x, ly = a.y, lz = a.z, hx = lx, hy = ly, hz = lz;
                    if (b.x < lx) lx = b.x; if (b.x > hx) hx = b.x; if (c.x < lx) lx = c.x; if (c.x > hx) hx = c.x;
                    if (b.y < ly) ly = b.y; if (b.y > hy) hy = b.y; if (c.y < ly) ly = c.y; if (c.y > hy) hy = c.y;
                    if (b.z < lz) lz = b.z; if (b.z > hz) hz = b.z; if (c.z < lz) lz = c.z; if (c.z > hz) hz = c.z;
                    td[d + 9] = lx - BoxPad; td[d + 10] = ly - BoxPad; td[d + 11] = lz - BoxPad;
                    td[d + 12] = hx + BoxPad; td[d + 13] = hy + BoxPad; td[d + 14] = hz + BoxPad;
                }
            }

            // 3D DDA (Amanatides & Woo) along the ray, testing each cell's triangles once. Hits are
            // double-sided. hn is the raw geometric normal of the nearest hit.
            public int TriCount { get { return ntri; } }

            public bool Ray(Vector3 o, Vector3 d, float maxLen, RayScratch sc, out float tHit, out Vector3 hn)
            {
                tHit = 0f; hn = Vector3.up;
                if (empty) return false;
                float dl = d.magnitude;
                if (dl < 1e-7f) return false;
                Vector3 dir = d / dl;

                if (++sc.id == int.MaxValue) { System.Array.Clear(sc.stamp, 0, sc.stamp.Length); sc.id = 1; }
                int id = sc.id;
                int[] stamp = sc.stamp;

                int cx = FloorI(o.x / cell), cy = FloorI(o.y / cell), cz = FloorI(o.z / cell);
                int sx = dir.x > 0f ? 1 : (dir.x < 0f ? -1 : 0);
                int sy = dir.y > 0f ? 1 : (dir.y < 0f ? -1 : 0);
                int sz = dir.z > 0f ? 1 : (dir.z < 0f ? -1 : 0);
                float tmx = AxisTMax(o.x, dir.x, cx, sx), tdx = AxisTDelta(dir.x);
                float tmy = AxisTMax(o.y, dir.y, cy, sy), tdy = AxisTDelta(dir.y);
                float tmz = AxisTMax(o.z, dir.z, cz, sz), tdz = AxisTDelta(dir.z);

                float dx = dir.x, dy = dir.y, dz = dir.z;
                float ox = o.x, oy = o.y, oz = o.z;
                float best = maxLen; bool hit = false; int bestTri = -1;
                float ex = ox + dx * best, ey = oy + dy * best, ez = oz + dz * best;
                float bx0 = ox < ex ? ox : ex, bx1 = ox < ex ? ex : ox;
                float by0 = oy < ey ? oy : ey, by1 = oy < ey ? ey : oy;
                float bz0 = oz < ez ? oz : ez, bz1 = oz < ez ? ez : oz;
                int[] cs = cellStart, ct = cellTris;
                float[] dd = td;

                for (int step = 0; step < 512; step++)
                {
                    // past the grid and heading away from it on some axis: no cell further along has triangles
                    if ((cx < gx0 && sx <= 0) || (cx > gx1 && sx >= 0) ||
                        (cy < gy0 && sy <= 0) || (cy > gy1 && sy >= 0) ||
                        (cz < gz0 && sz <= 0) || (cz > gz1 && sz >= 0)) break;
                    if (cx >= gx0 && cx <= gx1 && cy >= gy0 && cy <= gy1 && cz >= gz0 && cz <= gz1)
                    {
                        int ci = ((cx - gx0) * ny + (cy - gy0)) * nz + (cz - gz0);
                        for (int j = cs[ci], je = cs[ci + 1]; j < je; j++)
                        {
                            int tr = ct[j];
                            if (stamp[tr] == id) continue;
                            stamp[tr] = id;
                            int b = tr * 15;
                            if (dd[b + 9] > bx1 || dd[b + 12] < bx0 || dd[b + 10] > by1 || dd[b + 13] < by0
                                || dd[b + 11] > bz1 || dd[b + 14] < bz0) continue;
                            float e2x = dd[b + 6], e2y = dd[b + 7], e2z = dd[b + 8];
                            float pvx = dy * e2z - dz * e2y;
                            float pvy = dz * e2x - dx * e2z;
                            float pvz = dx * e2y - dy * e2x;
                            float e1x = dd[b + 3], e1y = dd[b + 4], e1z = dd[b + 5];
                            float det = e1x * pvx + e1y * pvy + e1z * pvz;
                            if (det > -1e-12f && det < 1e-12f) continue;
                            float inv = 1f / det;
                            float tvx = ox - dd[b], tvy = oy - dd[b + 1], tvz = oz - dd[b + 2];
                            float u = (tvx * pvx + tvy * pvy + tvz * pvz) * inv;
                            if (u < 0f || u > 1f) continue;
                            float qvx = tvy * e1z - tvz * e1y;
                            float qvy = tvz * e1x - tvx * e1z;
                            float qvz = tvx * e1y - tvy * e1x;
                            float v = (dx * qvx + dy * qvy + dz * qvz) * inv;
                            if (v < 0f || u + v > 1f) continue;
                            float tt = (e2x * qvx + e2y * qvy + e2z * qvz) * inv;
                            if (tt <= 0f) continue;
                            if (tt <= 1e-6f || tt >= best) continue;
                            best = tt; bestTri = tr; hit = true;
                            ex = ox + dx * best; ey = oy + dy * best; ez = oz + dz * best;
                            bx0 = ox < ex ? ox : ex; bx1 = ox < ex ? ex : ox;
                            by0 = oy < ey ? oy : ey; by1 = oy < ey ? ey : oy;
                            bz0 = oz < ez ? oz : ez; bz1 = oz < ez ? ez : oz;
                        }
                    }
                    float tNext = tmx < tmy ? (tmx < tmz ? tmx : tmz) : (tmy < tmz ? tmy : tmz);
                    if (hit && best <= tNext) break;          // provably nearest: nothing further can win
                    if (tNext > maxLen) break;
                    if (tmx <= tmy && tmx <= tmz) { cx += sx; tmx += tdx; }
                    else if (tmy <= tmz) { cy += sy; tmy += tdy; }
                    else { cz += sz; tmz += tdz; }
                    if (sx == 0 && sy == 0 && sz == 0) break;
                }
                if (!hit) return false;
                tHit = best;
                int bb = bestTri * 15;
                Vector3 e1 = new Vector3(dd[bb + 3], dd[bb + 4], dd[bb + 5]);
                Vector3 e2 = new Vector3(dd[bb + 6], dd[bb + 7], dd[bb + 8]);
                hn = Vector3.Cross(e1, e2).normalized;
                return true;
            }

            float AxisTMax(float p, float dv, int c, int s)
            {
                if (s == 0) return float.MaxValue;
                float border = (s > 0 ? (c + 1) : c) * cell;
                return (border - p) / dv;
            }

            float AxisTDelta(float dv)
            {
                float a = dv < 0f ? -dv : dv;
                return a < 1e-9f ? float.MaxValue : cell / a;
            }
        }
    }
}
