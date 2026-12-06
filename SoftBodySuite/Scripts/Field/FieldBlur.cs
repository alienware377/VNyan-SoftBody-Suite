using System;
using UnityEngine;

namespace SoftBodySuite.Field
{
    // Diffusion over the cage graph, reproducing Blender's GeometryNodeBlurAttribute.
    // Each iteration mixes a node's value toward the mean of its topological neighbours by
    // `weight`; the vector footprint uses 0.85 and
    // the halo 0.9. Radius grows with the square root of the iteration count,
    // which is why FieldPost.ScaledIters multiplies by dens^2 and not dens.
    //
    // Boundary handling
    // -----------------
    // In Blender the blur runs over the whole mesh's edge graph. The attribute is zero
    // outside the painted mask, but those exterior vertices still take part, so a node at the
    // mask rim is pulled toward zero by its zero-valued neighbours: an absorbing boundary.
    // Our cage physically ends at the paint rim and has no exterior neighbours at all, so a
    // plain graph blur on it reflects instead, which is the opposite error and leaves the rim
    // hotter than a whole-mesh blur would.
    //
    // The reconstruction is a normalised convolution: diffuse x*w and w separately and divide
    // at the end, with w = the cage node's paint weight (cage.simWeight). That weight tapers
    // to zero at the rim by construction, because UnionWeights built the cage from it, so rim
    // nodes are down-weighted in the same proportion Blender's zero-valued exterior
    // down-weights them.
    //
    // This equivalence is derived, not yet compared against a Blender bake of the same
    // contact. Blender's own Weight socket is a per-element field used both as the neighbour
    // weighting and the self-mix factor, and the effect feeds it a constant, so our split
    // (constant mix factor, mask carried through the num/den channels) is a re-derivation,
    // not a transcription. BlurUnnormalised() is the unweighted variant of the same call,
    // kept for comparison.
    public class FieldBlur
    {
        CageGraph g;

        // scratch, sized on first use and reused forever, so no allocation per frame
        float[] num, num2, den, den2;
        Vector3[] vnum, vnum2;
        float[] ones;

        // The rounds of a blur are handed to ParallelLoop as a delegate. Building a fresh
        // anonymous delegate per round meant a closure object and a delegate object per
        // round per call; these three are built once and read their buffers from the
        // fields below, which are set just before the job.
        readonly Action<int, int, int> scalPass, vecPass, denPass;
        float[] jA, jA2, jD, jD2, jDn, jOutS;
        Vector3[] jV, jV2, jOutV;
        int jRounds;
        int[] jNs, jNi;
        float jWeight;

        public FieldBlur()
        {
            scalPass = ScalarPass;
            vecPass = VectorPass;
            denPass = DenPass;
        }

        // ------------------------------------------------------------ touched band
        // Most of what gets blurred is nonzero on a few nodes only (a contact footprint, a
        // handful of self-hit corrections). A round of the blur never makes a node nonzero
        // unless one of its neighbours was, so after r rounds the nonzero part lies within r
        // hops of the input's. The rounds then only visit that band, and everything outside it
        // is left at the zero the plain loops would have given. The arithmetic per visited
        // node is the plain loop's, so every number comes out the same.
        //
        // The nodes sit in bq in breadth-first order and bcnt[r] says how many lie within r
        // hops, so "the nodes within r hops" is the prefix bq[0 .. bcnt[r]). When the band
        // would cover most of the cage the plain loops win (they can go wide on the loop pool),
        // so the walk gives up early and the old path runs.
        internal static bool UseBand = true;
        internal static float BandFrac = 0.5f;      // band path only while its node-rounds stay under this share of rounds * n
        const int MaxBandRounds = 512;
        int[] bq, bmark, bcnt;
        int bstamp;
        // counters for the bench
        internal static int BandCalls, DenseCalls;

        // Cages with at least this many nodes run their rounds on the loop pool, all the
        // rounds of one blur (and the final divide) as a single job (ParallelLoop.ForPasses:
        // a round starts when every node of the one before is done, so the numbers are those
        // of the plain loops). Below it they run on the calling thread in the same order.
        internal static int PoolMin = 2048;

        public void SetGraph(CageGraph graph)
        {
            g = graph;
            DenForget();
            if (g == null) return;
            if (num == null || num.Length != g.n)
            {
                num = new float[g.n]; num2 = new float[g.n];
                den = new float[g.n]; den2 = new float[g.n];
                vnum = new Vector3[g.n]; vnum2 = new Vector3[g.n];
                ones = new float[g.n];
                for (int i = 0; i < g.n; i++) ones[i] = 1f;
            }
            if (bq == null || bq.Length != g.n)
            {
                bq = new int[g.n]; bmark = new int[g.n]; bstamp = 0;
            }
            if (bcnt == null) bcnt = new int[MaxBandRounds + 2];
        }

        public CageGraph Graph { get { return g; } }

        void NextStamp()
        {
            if (++bstamp == int.MaxValue)
            {
                for (int i = 0; i < bmark.Length; i++) bmark[i] = 0;
                bstamp = 1;
            }
        }

        // Breadth-first levels outward from bq[0 .. seeds): bcnt[r] = nodes within r hops, for
        // r = 1 .. rounds (bcnt[0] = seeds). False when the rounds would visit more than BandFrac
        // of what the plain loops do.
        //   down false: round p visits level p + 1 (the nonzero part grows each round).
        //   down true:  round p visits level rounds - 1 - p (the output is wanted on a small set
        //               and every earlier round needs one more hop around it).
        bool Levels(int seeds, int rounds, bool down)
        {
            if (rounds > MaxBandRounds || rounds < 1) return false;
            int n = g.n;
            NextStamp();
            for (int q = 0; q < seeds; q++) bmark[bq[q]] = bstamp;
            int[] ns = g.nbrStart, ni = g.nbrIdx;
            int tail = seeds, head = 0;
            bcnt[0] = seeds;
            double lim = (double)BandFrac * rounds * n;
            double sum = down ? seeds : 0.0;
            for (int r = 1; r <= rounds; r++)
            {
                int end = tail;
                for (int q = head; q < end; q++)
                {
                    int i = bq[q];
                    int e = ns[i + 1];
                    for (int j = ns[i]; j < e; j++)
                    {
                        int m = ni[j];
                        if (bmark[m] == bstamp) continue;
                        bmark[m] = bstamp; bq[tail++] = m;
                    }
                }
                head = end;
                bcnt[r] = tail;
                if (down)
                {
                    if (r < rounds) { sum += tail; if (sum + (double)(rounds - 1 - r) * tail > lim) return false; }
                    else if (sum + tail > lim) return false;   // the input level, read by the first round
                }
                else
                {
                    sum += tail;
                    if (sum + (double)(rounds - r) * tail > lim) return false;
                }
            }
            return true;
        }

        // ------------------------------------------------------------ weight channel
        // The weight (denominator) channel of the normalised blur starts from the paint
        // mask and is diffused with the same graph, round count and mix factor as the
        // values, but it never looks at the values. For the same mask it is therefore
        // the same array every time. FieldPost blurs with the same mask, 4 rounds and
        // 0.85 up to three times a frame, so the finished channel is kept (a few of them,
        // by rounds and mix factor) and checked against the mask it was built from, value
        // by value: a mask that changed is simply rebuilt, never reused.
        const int DenSlots = 6;
        readonly float[][] cMask = new float[DenSlots][];
        readonly float[][] cDen = new float[DenSlots][];
        readonly int[] cIters = new int[DenSlots];
        readonly float[] cWeight = new float[DenSlots];
        readonly bool[] cValid = new bool[DenSlots];
        readonly int[] cUse = new int[DenSlots];
        int cClock;

        // A miss with every slot taken only replaces one on every EvictEvery-th miss. A mask that
        // changes every call, or more (rounds, mix) pairs than slots, then costs one array copy
        // now and then instead of two on every call, and the entries that are being hit stay.
        const int EvictEvery = 16;
        int sinceEvict;

        // test hook: false rebuilds the channel on every call, the old way
        internal static bool CacheDen = true;
        // counters for the bench
        internal static int DenHits, DenMisses;

        void DenForget()
        {
            for (int s = 0; s < DenSlots; s++) { cValid[s] = false; cUse[s] = 0; }
        }

        // The finished weight channel for (mask, rounds, mix). Valid until the next call.
        float[] DenFor(float[] w, int iters, float weight)
        {
            int n = g.n;
            if (w == null) w = ones;
            int slot = -1;   // where the finished channel is kept, or -1 for not at all
            if (CacheDen)
            {
                for (int s = 0; s < DenSlots; s++)
                {
                    if (!cValid[s] || cIters[s] != iters || cWeight[s] != weight) continue;
                    float[] m = cMask[s];
                    if (m == null || m.Length != n) continue;
                    int i = 0;
                    for (; i < n; i++) if (m[i] != w[i]) break;
                    if (i == n) { DenHits++; cUse[s] = ++cClock; return cDen[s]; }
                }
                // miss: a free slot first; with none free, the least recently used one goes, but
                // only every EvictEvery-th miss, so one used every frame is never pushed out
                for (int s = 0; s < DenSlots; s++) if (!cValid[s]) { slot = s; break; }
                if (slot < 0 && ++sinceEvict >= EvictEvery)
                {
                    sinceEvict = 0;
                    slot = 0;
                    for (int s = 1; s < DenSlots; s++) if (cUse[s] < cUse[slot]) slot = s;
                }
                if (slot >= 0 && (cMask[slot] == null || cMask[slot].Length != n))
                {
                    cMask[slot] = new float[n];
                    cDen[slot] = new float[n];
                }
            }
            DenMisses++;

            for (int i = 0; i < n; i++) den[i] = w[i];
            jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight;
            jD = den; jD2 = den2;
            ParallelLoop.ForPasses(iters, n, PoolMin, denPass);
            if ((iters & 1) != 0) { float[] t = den; den = den2; den2 = t; }
            if (slot < 0) return den;
            Array.Copy(w, cMask[slot], n);
            Array.Copy(den, cDen[slot], n);
            cIters[slot] = iters; cWeight[slot] = weight; cValid[slot] = true; cUse[slot] = ++cClock;
            return cDen[slot];
        }

        // round p reads one buffer and writes the other; they swap every round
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

        // ---------------------------------------------------------------- scalar
        public void Blur(float[] x, float[] w, int iters, float weight, float[] outp)
        {
            if (g == null || outp == null || x == null) return;
            int n = g.n;
            if (num == null || num.Length != n) SetGraph(g);
            if (iters <= 0)
            {
                for (int i = 0; i < n; i++) outp[i] = x[i];
                return;
            }
            int sup;
            if (!InitScalar(x, w, out sup))
            {
                for (int i = 0; i < n; i++) outp[i] = 0f;
                return;
            }
            float[] dn = DenFor(w, iters, weight);
            if (UseBand && (long)sup * 4 <= n && BandScalar(sup, iters, weight, dn, x, w, outp)) return;
            RunDenseScalar(dn, iters, weight, outp);
        }

        // the values start as x * mask. All zero stays all zero through every round
        // (0 + (0 - 0) * mix), and 0 / weight is 0, so that frame needs no rounds.
        // The nonzero nodes are listed at the front of bq.
        bool InitScalar(float[] x, float[] w, out int sup)
        {
            int n = g.n;
            int[] q = bq;
            int c = 0;
            for (int i = 0; i < n; i++)
            {
                float wi = w != null ? w[i] : 1f;
                float v = x[i] * wi;
                num[i] = v;
                if (v != 0f) q[c++] = i;
            }
            sup = c;
            return c > 0;
        }

        void RunDenseScalar(float[] dn, int iters, float weight, float[] outp)
        {
            DenseCalls++;
            // Each round reads only the previous round (num -> num2), so the nodes are
            // independent within a round and the round can run on every core.
            jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight;
            jA = num; jA2 = num2; jDn = dn; jOutS = outp; jRounds = iters;
            ParallelLoop.ForPasses(iters + 1, g.n, PoolMin, scalPass);
        }

        // Rounds over the band only. num holds x * mask everywhere (zero outside the support);
        // num2 is cleared, so a node a round has not reached yet reads as the zero it is.
        bool BandScalar(int sup, int iters, float weight, float[] dn, float[] x, float[] w, float[] outp)
        {
            int n = g.n;
            if (!Levels(sup, iters, false)) return false;
            bool chk = BandCheckDue();
            if (chk) { if (ckS == null || ckS.Length != n) { ckS = new float[n]; ckS2 = new float[n]; } Array.Copy(x, ckS, n); }
            BandCalls++;
            int[] ns = g.nbrStart, ni = g.nbrIdx, q = bq;
            float[] A0 = num, A1 = num2;
            Array.Clear(A1, 0, n);
            for (int p = 0; p < iters; p++)
            {
                float[] A = (p & 1) == 0 ? A0 : A1, A2 = (p & 1) == 0 ? A1 : A0;
                int cnt = bcnt[p + 1];
                for (int t = 0; t < cnt; t++)
                {
                    int i = q[t];
                    int s = ns[i], e = ns[i + 1];
                    int k = e - s;
                    if (k <= 0) { A2[i] = A[i]; continue; }
                    float an = 0f;
                    for (int j = s; j < e; j++) an += A[ni[j]];
                    float inv = 1f / k;
                    A2[i] = A[i] + (an * inv - A[i]) * weight;
                }
            }
            float[] R = (iters & 1) == 0 ? A0 : A1;
            Array.Clear(outp, 0, n);
            int fin = bcnt[iters];
            for (int t = 0; t < fin; t++) { int i = q[t]; outp[i] = R[i] / Mathf.Max(dn[i], 1e-6f); }
            if (chk)
            {
                int sup2; InitScalar(ckS, w, out sup2);
                float[] dn2 = DenFor(w, iters, weight);
                RunDenseScalar(dn2, iters, weight, ckS2);
                BandCheckReport("scalar", n, CountDiff(outp, ckS2, n, null, 0));
            }
            return true;
        }

        void ScalarPass(int pass, int lo, int hi)
        {
            if (pass == jRounds)
            {
                // the last pass divides by the weight channel and writes the result
                float[] R = (pass & 1) == 0 ? jA : jA2, dn = jDn, o = jOutS;
                for (int i = lo; i < hi; i++) o[i] = R[i] / Mathf.Max(dn[i], 1e-6f);
                return;
            }
            int[] ns = jNs, ni = jNi;
            float[] A = (pass & 1) == 0 ? jA : jA2, A2 = (pass & 1) == 0 ? jA2 : jA;
            float weight = jWeight;
            for (int i = lo; i < hi; i++)
            {
                int s = ns[i], e = ns[i + 1];
                int k = e - s;
                if (k <= 0) { A2[i] = A[i]; continue; }
                float an = 0f;
                for (int j = s; j < e; j++) an += A[ni[j]];
                float inv = 1f / k;
                A2[i] = A[i] + (an * inv - A[i]) * weight;
            }
        }

        // ---------------------------------------------------------------- vector
        // x and outp may be the same array: x is read once, up front.
        public void Blur(Vector3[] x, float[] w, int iters, float weight, Vector3[] outp)
        {
            if (g == null || outp == null || x == null) return;
            int n = g.n;
            if (num == null || num.Length != n) SetGraph(g);
            if (iters <= 0)
            {
                for (int i = 0; i < n; i++) outp[i] = x[i];
                return;
            }
            int sup;
            if (!InitVector(x, w, out sup))
            {
                for (int i = 0; i < n; i++) outp[i] = Vector3.zero;
                return;
            }
            float[] dn = DenFor(w, iters, weight);
            if (UseBand && (long)sup * 4 <= n && BandVector(sup, iters, weight, dn, x, w, outp)) return;
            RunDenseVector(dn, iters, weight, outp);
        }

        bool InitVector(Vector3[] x, float[] w, out int sup)
        {
            int n = g.n;
            int[] q = bq;
            int c = 0;
            for (int i = 0; i < n; i++)
            {
                float wi = w != null ? w[i] : 1f;
                Vector3 v = x[i] * wi;
                vnum[i] = v;
                if (v.x != 0f || v.y != 0f || v.z != 0f) q[c++] = i;
            }
            sup = c;
            return c > 0;
        }

        void RunDenseVector(float[] dn, int iters, float weight, Vector3[] outp)
        {
            DenseCalls++;
            jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight;
            jV = vnum; jV2 = vnum2; jDn = dn; jOutV = outp; jRounds = iters;
            ParallelLoop.ForPasses(iters + 1, g.n, PoolMin, vecPass);
        }

        bool BandVector(int sup, int iters, float weight, float[] dn, Vector3[] x, float[] w, Vector3[] outp)
        {
            int n = g.n;
            if (!Levels(sup, iters, false)) return false;
            bool chk = BandCheckDue();
            if (chk) { if (ckV == null || ckV.Length != n) { ckV = new Vector3[n]; ckV2 = new Vector3[n]; } Array.Copy(x, ckV, n); }
            BandCalls++;
            int[] ns = g.nbrStart, ni = g.nbrIdx, q = bq;
            Vector3[] A0 = vnum, A1 = vnum2;
            Array.Clear(A1, 0, n);
            for (int p = 0; p < iters; p++)
            {
                Vector3[] V = (p & 1) == 0 ? A0 : A1, V2 = (p & 1) == 0 ? A1 : A0;
                int cnt = bcnt[p + 1];
                for (int t = 0; t < cnt; t++) StepNode(q[t], ns, ni, V, V2, weight);
            }
            Vector3[] R = (iters & 1) == 0 ? A0 : A1;
            Array.Clear(outp, 0, n);
            int fin = bcnt[iters];
            for (int t = 0; t < fin; t++) { int i = q[t]; outp[i] = R[i] / Mathf.Max(dn[i], 1e-6f); }
            if (chk)
            {
                int sup2; InitVector(ckV, w, out sup2);
                float[] dn2 = DenFor(w, iters, weight);
                RunDenseVector(dn2, iters, weight, ckV2);
                BandCheckReport("vector", n, CountDiff(outp, ckV2, n, null, 0));
            }
            return true;
        }

        // one node of one round, the same arithmetic as VectorPass
        static void StepNode(int i, int[] ns, int[] ni, Vector3[] V, Vector3[] V2, float weight)
        {
            int s = ns[i], e = ns[i + 1];
            int k = e - s;
            if (k <= 0) { V2[i] = V[i]; return; }
            float ax = 0f, ay = 0f, az = 0f;
            for (int j = s; j < e; j++) { Vector3 v = V[ni[j]]; ax += v.x; ay += v.y; az += v.z; }
            float inv = 1f / k;
            Vector3 c = V[i];
            V2[i] = new Vector3(c.x + (ax * inv - c.x) * weight,
                                c.y + (ay * inv - c.y) * weight,
                                c.z + (az * inv - c.z) * weight);
        }

        // ---------------------------------------------------------------- output wanted on a few nodes
        // out[i] for the nodes in need[0 .. count), as Blur of (a + b) would give them; nothing
        // else in outp is written. The corrective smooth reads its blur only where the halo is
        // above zero, and a node's value after r rounds depends on the nodes within r hops
        // only, so round p is run on the nodes within (rounds - 1 - p) hops of that set and
        // the init on those within `rounds` hops. False: the band is not worth it (or the
        // arguments are not usable) and nothing was written; the caller runs Blur.
        public bool BlurNeeded(Vector3[] a, Vector3[] b, float[] w, int iters, float weight,
                               Vector3[] outp, int[] need, int count)
        {
            if (g == null || outp == null || a == null || b == null || need == null) return false;
            int n = g.n;
            if (num == null || num.Length != n) SetGraph(g);
            if (!UseBand || iters <= 0 || count <= 0 || count > n) return false;
            if ((long)count * 4 > n) return false;
            Array.Copy(need, bq, count);
            if (!Levels(count, iters, true)) return false;
            bool chk = BandCheckDue();
            if (chk)
            {
                if (ckV == null || ckV.Length != n) { ckV = new Vector3[n]; ckV2 = new Vector3[n]; }
            }
            BandCalls++;
            float[] dn = DenFor(w, iters, weight);
            int[] ns = g.nbrStart, ni = g.nbrIdx, q = bq;
            Vector3[] A0 = vnum, A1 = vnum2;
            int init = bcnt[iters];
            for (int t = 0; t < init; t++)
            {
                int i = q[t];
                float wi = w != null ? w[i] : 1f;
                A0[i] = (a[i] + b[i]) * wi;
            }
            for (int p = 0; p < iters; p++)
            {
                Vector3[] V = (p & 1) == 0 ? A0 : A1, V2 = (p & 1) == 0 ? A1 : A0;
                int cnt = bcnt[iters - 1 - p];
                for (int t = 0; t < cnt; t++) StepNode(q[t], ns, ni, V, V2, weight);
            }
            Vector3[] R = (iters & 1) == 0 ? A0 : A1;
            for (int t = 0; t < count; t++) { int i = q[t]; outp[i] = R[i] / Mathf.Max(dn[i], 1e-6f); }
            if (chk)
            {
                for (int i = 0; i < n; i++) ckV[i] = a[i] + b[i];
                int sup2; bool any = InitVector(ckV, w, out sup2);
                float[] dn2 = DenFor(w, iters, weight);
                if (any) RunDenseVector(dn2, iters, weight, ckV2);
                else Array.Clear(ckV2, 0, n);
                BandCheckReport("needed", n, CountDiff(outp, ckV2, n, need, count));
            }
            return true;
        }

        // ---------------------------------------------------------------- band self-check
        // Due on the 3rd band call and then every 600th, the first 8 times, per blur. The band
        // result is compared with the plain loops on the same input.
        int bandChecks, bandSince;
        float[] ckS, ckS2; Vector3[] ckV, ckV2;
        float ckLargest;

        bool BandCheckDue()
        {
            if (bandChecks >= 8) return false;
            if (++bandSince < (bandChecks == 0 ? 3 : 600)) return false;
            return true;
        }

        void BandCheckReport(string kind, int n, int bad)
        {
            bandSince = 0; bandChecks++;
            FieldDiag.Check("[SoftBody] pass2 check 'field blur band " + kind + "': " + bad + " of " + n
                + " differ (largest " + ckLargest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            if (bandChecks >= 8) { ckS = ckS2 = null; ckV = ckV2 = null; }
        }

        // values that differ (-0 equals +0, two NaNs count as the same); idx null = all nodes
        int CountDiff(Vector3[] a, Vector3[] b, int n, int[] idx, int cnt)
        {
            int bad = 0; ckLargest = 0f;
            int m = idx == null ? n : cnt;
            for (int t = 0; t < m; t++)
            {
                int i = idx == null ? t : idx[t];
                if (Gap(a[i].x, b[i].x) | Gap(a[i].y, b[i].y) | Gap(a[i].z, b[i].z)) bad++;
            }
            return bad;
        }

        int CountDiff(float[] a, float[] b, int n, int[] idx, int cnt)
        {
            int bad = 0; ckLargest = 0f;
            for (int i = 0; i < n; i++) if (Gap(a[i], b[i])) bad++;
            return bad;
        }

        bool Gap(float a, float b)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return false;
            float d = Math.Abs(a - b);
            if (float.IsNaN(d)) d = float.PositiveInfinity;
            if (d > ckLargest) ckLargest = d;
            return true;
        }

        void VectorPass(int pass, int lo, int hi)
        {
            if (pass == jRounds)
            {
                // the last pass divides by the weight channel and writes the result
                Vector3[] R = (pass & 1) == 0 ? jV : jV2, o = jOutV;
                float[] dn = jDn;
                for (int i = lo; i < hi; i++) o[i] = R[i] / Mathf.Max(dn[i], 1e-6f);
                return;
            }
            int[] ns = jNs, ni = jNi;
            Vector3[] V = (pass & 1) == 0 ? jV : jV2, V2 = (pass & 1) == 0 ? jV2 : jV;
            float weight = jWeight;
            for (int i = lo; i < hi; i++)
            {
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

        // ---------------------------------------------------------------- reference
        // The blur as it was before the rounds were split from the weight channel: both
        // channels in the same loop, a closure per round, no caching, no early out. Kept
        // only so the self-check can run old against new on the same input. Own scratch,
        // so it cannot disturb a blur in flight.
        float[] rNum, rNum2, rDen, rDen2;
        Vector3[] rVnum, rVnum2;

        void RefScratch(int n)
        {
            if (rNum != null && rNum.Length == n) return;
            rNum = new float[n]; rNum2 = new float[n]; rDen = new float[n]; rDen2 = new float[n];
            rVnum = new Vector3[n]; rVnum2 = new Vector3[n];
        }

        public void BlurRef(Vector3[] x, float[] w, int iters, float weight, Vector3[] outp)
        {
            if (g == null || outp == null || x == null) return;
            int n = g.n;
            RefScratch(n);
            Vector3[] vn = rVnum, vn2 = rVnum2; float[] dd = rDen, dd2 = rDen2;
            if (iters <= 0)
            {
                for (int i = 0; i < n; i++) outp[i] = x[i];
                return;
            }
            for (int i = 0; i < n; i++)
            {
                float wi = w != null ? w[i] : 1f;
                vn[i] = x[i] * wi; dd[i] = wi;
            }
            int[] ns = g.nbrStart, ni = g.nbrIdx;
            for (int it = 0; it < iters; it++)
            {
                Vector3[] V = vn, V2 = vn2; float[] D = dd, D2 = dd2;
                ParallelLoop.For(n, delegate (int lo, int hi)
                {
                    for (int i = lo; i < hi; i++)
                    {
                        int s = ns[i], e = ns[i + 1];
                        int k = e - s;
                        if (k <= 0) { V2[i] = V[i]; D2[i] = D[i]; continue; }
                        float ax = 0f, ay = 0f, az = 0f, ad = 0f;
                        for (int j = s; j < e; j++) { int q = ni[j]; Vector3 v = V[q]; ax += v.x; ay += v.y; az += v.z; ad += D[q]; }
                        float inv = 1f / k;
                        Vector3 c = V[i];
                        V2[i] = new Vector3(c.x + (ax * inv - c.x) * weight,
                                            c.y + (ay * inv - c.y) * weight,
                                            c.z + (az * inv - c.z) * weight);
                        D2[i] = D[i] + (ad * inv - D[i]) * weight;
                    }
                });
                Vector3[] tv = vn; vn = vn2; vn2 = tv;
                float[] t = dd; dd = dd2; dd2 = t;
            }
            for (int i = 0; i < n; i++) outp[i] = vn[i] / Mathf.Max(dd[i], 1e-6f);
        }

        public void BlurRef(float[] x, float[] w, int iters, float weight, float[] outp)
        {
            if (g == null || outp == null || x == null) return;
            int n = g.n;
            RefScratch(n);
            float[] an0 = rNum, an2 = rNum2, dd = rDen, dd2 = rDen2;
            if (iters <= 0)
            {
                for (int i = 0; i < n; i++) outp[i] = x[i];
                return;
            }
            for (int i = 0; i < n; i++)
            {
                float wi = w != null ? w[i] : 1f;
                an0[i] = x[i] * wi; dd[i] = wi;
            }
            int[] ns = g.nbrStart, ni = g.nbrIdx;
            for (int it = 0; it < iters; it++)
            {
                float[] A = an0, A2 = an2, D = dd, D2 = dd2;
                ParallelLoop.For(n, delegate (int lo, int hi)
                {
                    for (int i = lo; i < hi; i++)
                    {
                        int s = ns[i], e = ns[i + 1];
                        int k = e - s;
                        if (k <= 0) { A2[i] = A[i]; D2[i] = D[i]; continue; }
                        float an = 0f, ad = 0f;
                        for (int j = s; j < e; j++) { int q = ni[j]; an += A[q]; ad += D[q]; }
                        float inv = 1f / k;
                        A2[i] = A[i] + (an * inv - A[i]) * weight;
                        D2[i] = D[i] + (ad * inv - D[i]) * weight;
                    }
                });
                float[] t = an0; an0 = an2; an2 = t;
                t = dd; dd = dd2; dd2 = t;
            }
            for (int i = 0; i < n; i++) outp[i] = an0[i] / Mathf.Max(dd[i], 1e-6f);
        }

        // ---------------------------------------------------------------- A/B variants
        // Plain graph diffusion, no mask weighting: what a literal whole-mesh blur does
        // once the cage has replaced the render mesh. Kept so the boundary argument above can
        // be settled by measurement instead of prose.
        public void BlurUnnormalised(float[] x, int iters, float weight, float[] outp)
        {
            if (g == null || outp == null || x == null) return;
            int n = g.n;
            if (num == null || num.Length != n) SetGraph(g);
            for (int i = 0; i < n; i++) num[i] = x[i];
            for (int it = 0; it < iters; it++)
            {
                for (int i = 0; i < n; i++)
                {
                    int s = g.nbrStart[i], e = g.nbrStart[i + 1];
                    int k = e - s;
                    if (k <= 0) { num2[i] = num[i]; continue; }
                    float an = 0f;
                    for (int j = s; j < e; j++) an += num[g.nbrIdx[j]];
                    num2[i] = num[i] + (an / k - num[i]) * weight;
                }
                float[] t = num; num = num2; num2 = t;
            }
            for (int i = 0; i < n; i++) outp[i] = num[i];
        }

        public void BlurUnnormalised(Vector3[] x, int iters, float weight, Vector3[] outp)
        {
            if (g == null || outp == null || x == null) return;
            int n = g.n;
            if (num == null || num.Length != n) SetGraph(g);
            for (int i = 0; i < n; i++) vnum[i] = x[i];
            for (int it = 0; it < iters; it++)
            {
                for (int i = 0; i < n; i++)
                {
                    int s = g.nbrStart[i], e = g.nbrStart[i + 1];
                    int k = e - s;
                    if (k <= 0) { vnum2[i] = vnum[i]; continue; }
                    Vector3 an = Vector3.zero;
                    for (int j = s; j < e; j++) an += vnum[g.nbrIdx[j]];
                    vnum2[i] = vnum[i] + (an / k - vnum[i]) * weight;
                }
                Vector3[] tv = vnum; vnum = vnum2; vnum2 = tv;
            }
            for (int i = 0; i < n; i++) outp[i] = vnum[i];
        }
    }
}
