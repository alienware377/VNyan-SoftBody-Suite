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
        }

        public CageGraph Graph { get { return g; } }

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
            // the values start as x * mask. All zero stays all zero through every round
            // (0 + (0 - 0) * mix), and 0 / weight is 0, so that frame needs no rounds.
            bool any = false;
            for (int i = 0; i < n; i++)
            {
                float wi = w != null ? w[i] : 1f;
                float v = x[i] * wi;
                num[i] = v;
                if (v != 0f) any = true;
            }
            if (!any)
            {
                for (int i = 0; i < n; i++) outp[i] = 0f;
                return;
            }
            float[] dn = DenFor(w, iters, weight);
            // Each round reads only the previous round (num -> num2), so the nodes are
            // independent within a round and the round can run on every core.
            jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight;
            jA = num; jA2 = num2; jDn = dn; jOutS = outp; jRounds = iters;
            ParallelLoop.ForPasses(iters + 1, n, PoolMin, scalPass);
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
            bool any = false;
            for (int i = 0; i < n; i++)
            {
                float wi = w != null ? w[i] : 1f;
                Vector3 v = x[i] * wi;
                vnum[i] = v;
                if (v.x != 0f || v.y != 0f || v.z != 0f) any = true;
            }
            if (!any)
            {
                for (int i = 0; i < n; i++) outp[i] = Vector3.zero;
                return;
            }
            float[] dn = DenFor(w, iters, weight);
            jNs = g.nbrStart; jNi = g.nbrIdx; jWeight = weight;
            jV = vnum; jV2 = vnum2; jDn = dn; jOutV = outp; jRounds = iters;
            ParallelLoop.ForPasses(iters + 1, n, PoolMin, vecPass);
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
