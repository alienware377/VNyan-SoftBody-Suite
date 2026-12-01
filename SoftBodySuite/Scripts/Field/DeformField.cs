using System;
using UnityEngine;

namespace SoftBodySuite.Field
{
    // Which accumulator a source's displacement lands in. The split is by destiny,
    // not by source: FieldPost runs once for everybody and has no way to ask "who
    // wrote this node" (postFlags is an or across sources), so each source has to
    // declare up front how its contribution is allowed to be finished.
    public enum FieldAcc { Contact = 0, Wave = 1, Guard = 2 }

    // A source ORs these into field.postFlags in Write(); FieldPost reads them to
    // decide which passes run at all. This is the short-circuit: a frame where only
    // RippleSource wrote leaves VolumePreserve/Barrier/AntiClip clear, and those
    // passes are then skipped entirely instead of sweeping a zero field.
    public static class FieldPostFlags
    {
        public const int VolumePreserve   = 1;
        public const int CorrectiveSmooth = 2;
        public const int SkinRamp         = 4;
        public const int Barrier          = 8;
        public const int AntiClip         = 16;
        public const int SelfContact      = 32;
        public const int WaveSmooth       = 64;
    }

    // One impulse. Ripple's expanding ring and the jiggle envelope both read these
    // rather than each keeping their own history: one impact, one event, however
    // many effects are listening.
    public struct FieldEvent
    {
        public int originNode;
        public Vector3 originPos;   // proxy-local
        public float age;           // seconds since push
        public float energy;
        public float width;
        public bool live;
    }

    // The shared per-cage-node state every FieldSource reads and writes. A plain data
    // holder plus three cheap helpers: it allocates in Ensure() and nowhere else, so
    // a frame costs no GC no matter how many sources are live.
    public class DeformField
    {
        public const int MaxEvents = 8;

        public int n;

        // Three accumulators, not two:
        //   dispContact: smoothed by the halo gate, volume-preserved, barriered
        //   dispWave: never touched by the halo gate (ripple/jiggle crests); the
        //                 min(halo*12,1) gate would eat exactly the crests under a
        //                 hand, which is the one case Squish+Ripple has to survive
        //   dispGuard: written by FieldPost's anti-clip only, applied last, never
        //                 smoothed: a smoothed guarantee is not a guarantee. It has to
        //                 be its own bucket because the corrective smooth re-sinks
        //                 vertices into the collider, which is why the hard anti-clip
        //                 runs dead last.
        public Vector3[] dispContact;
        public Vector3[] dispWave;
        public Vector3[] dispGuard;

        // typed channels
        public Vector3[] dir;      // normalised escape/push direction per node
        public float[] clear;      // penetration / clearance depth, metres
        public float[] halo;       // blur(|seed|, Spread)
        public float[] seed;       // |contact seed| pre-blur (basin = halo - seed)
        public bool[] seedLimb;    // that seed came from a hand / finger / arm capsule
        public float[] limbDepth;  // Raw depth of a limb in this node: not capped at Max Dent,
                                   // and kept even when SELF_RANGE rejected the conform
        public float[] excite;     // One shared excitation envelope, per node
        public float[] mask;       // cage paint weight (copy of cage.simWeight)

        // cage state this frame (proxy-local)
        public Vector3[] pos;
        public Vector3[] nrm;

        public float usedEdge;
        public float dens;         // clamp(0.008 / usedEdge, 1, 6)
        public float cageArea;
        public float renderArea;

        public int postFlags;
        public float dt;
        public float time;

        public FieldEvent[] events;
        public int eventCount;

        // contact reductions, filled by ContactSource.Prepare
        public Vector3 contactCentroid;
        public Vector3 pushAxis;
        public float axisQuality;
        public float contactWeightSum;

        // The only allocation site in this file. Called once per cage build.
        public void Ensure(int nodes)
        {
            if (n == nodes && dispContact != null) return;
            dispContact = new Vector3[nodes];
            dispWave = new Vector3[nodes];
            dispGuard = new Vector3[nodes];
            dir = new Vector3[nodes];
            clear = new float[nodes];
            halo = new float[nodes];
            seed = new float[nodes];
            seedLimb = new bool[nodes];
            limbDepth = new float[nodes];
            excite = new float[nodes];
            mask = new float[nodes];
            pos = new Vector3[nodes];
            nrm = new Vector3[nodes];
            events = new FieldEvent[MaxEvents];
            n = nodes;
        }

        // Start of a frame. Clears what is re-derived from scratch and deliberately
        // leaves alone what is not:
        //   excite: an integrator with memory; MotionExciter and ContactSource decay
        //            it themselves, and zeroing it here would kill every envelope
        //   mask/pos/nrm: refilled wholesale by FieldProxy from the cage
        //   events: aged out separately by AgeEvents, which runs before the sources
        public void BeginFrame(float deltaTime, float now)
        {
            if (dispContact == null) return;
            System.Array.Clear(dispContact, 0, n);
            System.Array.Clear(dispWave, 0, n);
            System.Array.Clear(dispGuard, 0, n);
            System.Array.Clear(dir, 0, n);
            System.Array.Clear(clear, 0, n);
            System.Array.Clear(halo, 0, n);
            System.Array.Clear(seed, 0, n);
            System.Array.Clear(seedLimb, 0, n);
            System.Array.Clear(limbDepth, 0, n);
            dt = deltaTime;
            time = now;
            postFlags = 0;
            contactCentroid = Vector3.zero;
            pushAxis = Vector3.zero;
            axisQuality = 0f;
            contactWeightSum = 0f;
        }

        // ~4500 nodes x ~6 sources a frame: a plain switch, no delegates, no bounds
        // games, nothing that a JIT without inlining would turn into a call.
        public void AddDisp(int i, Vector3 d, FieldAcc acc)
        {
            switch (acc)
            {
                case FieldAcc.Contact: dispContact[i] += d; break;
                case FieldAcc.Wave: dispWave[i] += d; break;
                case FieldAcc.Guard: dispGuard[i] += d; break;
            }
        }

        public void Require(int flags)
        {
            postFlags |= flags;
        }

        // Free slot first; when the ring is full the weakest event is the one that
        // loses its slot, not the oldest: a big new impact must never be dropped
        // because eight taps are still ringing.
        public int PushEvent(int originNode, Vector3 originPos, float energy, float width)
        {
            if (events == null || events.Length == 0) return -1;
            int slot = -1;
            for (int i = 0; i < events.Length; i++)
                if (!events[i].live) { slot = i; break; }
            if (slot < 0)
            {
                float worst = float.MaxValue;
                for (int i = 0; i < events.Length; i++)
                    if (events[i].energy < worst) { worst = events[i].energy; slot = i; }
            }
            events[slot].originNode = originNode;
            events[slot].originPos = originPos;
            events[slot].age = 0f;
            events[slot].energy = energy;
            events[slot].width = width;
            events[slot].live = true;
            int live = 0;
            for (int i = 0; i < events.Length; i++) if (events[i].live) live++;
            eventCount = live;
            return slot;
        }

        // FieldProxy calls this once per frame, before the sources run, so every
        // source sees the same event ages for the whole frame.
        public void AgeEvents(float deltaTime, float maxAge)
        {
            if (events == null) return;
            int live = 0;
            for (int i = 0; i < events.Length; i++)
            {
                if (!events[i].live) continue;
                events[i].age += deltaTime;
                if (events[i].age > maxAge) { events[i].live = false; continue; }
                live++;
            }
            eventCount = live;
        }

        // Area-weighted vertex normals of the deformed cage. Not decoration: the normal
        // must be re-evaluated after every position change, so the pass-2
        // hard cleanup and the anti-clip both read a normal that already includes the
        // dent. FieldPost calls this between passes. Accumulates straight into nrm
        // (the un-normalised cross product is 2*area*n, which is the area weighting)
        // so there is no scratch buffer and no allocation.
        public void RecomputeNormals(int[] tris)
        {
            if (tris == null || nrm == null || pos == null) return;
            System.Array.Clear(nrm, 0, n);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                if (a >= n || b >= n || c >= n) continue;
                Vector3 pa = pos[a], pb = pos[b], pc = pos[c];
                Vector3 cr = Vector3.Cross(pb - pa, pc - pa);
                nrm[a] += cr; nrm[b] += cr; nrm[c] += cr;
            }
            for (int i = 0; i < n; i++)
            {
                float m = nrm[i].magnitude;
                nrm[i] = m > 1e-9f ? nrm[i] / m : Vector3.up;
            }
        }

        // The sleep path's "is there anything left to do" test. Residual excitation
        // counts: a jiggle that is still ringing must keep the proxy awake even with
        // every collider long gone.
        public bool AnyActive
        {
            get
            {
                if (postFlags != 0) return true;
                if (events != null && eventCount > 0)
                    for (int i = 0; i < events.Length; i++)
                        if (events[i].live) return true;
                if (excite != null)
                    for (int i = 0; i < n; i++)
                        if (excite[i] > 1e-5f) return true;
                return false;
            }
        }

        // Reset / rebind: zero everything, excite and the event ring included.
        public void ClearAll()
        {
            if (dispContact == null) return;
            System.Array.Clear(dispContact, 0, n);
            System.Array.Clear(dispWave, 0, n);
            System.Array.Clear(dispGuard, 0, n);
            System.Array.Clear(dir, 0, n);
            System.Array.Clear(clear, 0, n);
            System.Array.Clear(halo, 0, n);
            System.Array.Clear(seed, 0, n);
            System.Array.Clear(seedLimb, 0, n);
            System.Array.Clear(limbDepth, 0, n);
            System.Array.Clear(excite, 0, n);
            for (int i = 0; i < events.Length; i++) events[i].live = false;
            eventCount = 0;
            postFlags = 0;
            contactCentroid = Vector3.zero;
            pushAxis = Vector3.zero;
            axisQuality = 0f;
            contactWeightSum = 0f;
        }
    }

    // The render verts the field can move, for the arrays that hold a per-render-vertex
    // displacement (the published field and the worker's copy of it). RemeshCage.Project
    // adds into those arrays only at its projection targets, so everywhere else they are
    // zero and the per-frame add, copy and sweep can visit the targets alone instead of the
    // whole body (about 8,000 of 64,000 verts on the painted-region setups).
    //
    // After a change of targets (a cage was rebuilt) an array may still hold the old cage's
    // values outside the new set until a full copy has replaced it, so for the next two
    // publishes `Dense` is true and the callers run the plain whole-array loops.
    public sealed class DispTouch
    {
        public int[] idx;          // ascending, each vert once; null = not built yet
        int[][] from;
        int dense;

        bool locked;

        // true for the rest of the session once a guard found a displacement outside the set
        public bool Locked { get { return locked; } }

        public bool Dense { get { return locked || dense > 0 || idx == null; } }

        public void Reset() { idx = null; from = null; dense = 0; }

        // The plain whole-array loops from now on, whatever the targets say
        public void Lock() { locked = true; }

        // Index of the first vert outside the set whose entry in `a` is not exactly zero (a NaN
        // counts), or -1. The invariant the sparse loops rely on, checked directly.
        public int FirstOutside(Vector3[] a)
        {
            int[] ti = idx;
            if (ti == null || a == null) return -1;
            int k = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (k < ti.Length && ti[k] == i) { k++; continue; }
                Vector3 p = a[i];
                if (!(p.x == 0f && p.y == 0f && p.z == 0f)) return i;
            }
            return -1;
        }

        // `targets`: each region's projection targets (null for a region without a cage).
        // Looks at the arrays' identity first and rebuilds only when one differs.
        public void Refresh(int[][] targets, int count, int n)
        {
            bool same = idx != null && from != null && from.Length == count;
            for (int i = 0; same && i < count; i++)
                if (!ReferenceEquals(from[i], targets[i])) same = false;
            if (same) return;
            int[][] f = new int[count][];
            for (int i = 0; i < count; i++) f[i] = targets[i];
            int[] ix = Union(f, count, n);
            idx = ix; from = f;
            dense = 2;
        }

        // every vert of the given sets once, ascending (entries outside [0, n) are dropped)
        public static int[] Union(int[][] sets, int count, int n)
        {
            bool[] seen = new bool[n];
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                int[] pv = sets[i];
                if (pv == null) continue;
                for (int k = 0; k < pv.Length; k++)
                {
                    int v = pv[k];
                    if (v >= 0 && v < n && !seen[v]) { seen[v] = true; total++; }
                }
            }
            int[] ix = new int[total];
            for (int v = 0, w = 0; v < n; v++) if (seen[v]) ix[w++] = v;
            return ix;
        }

        // verts[i] += disp[i] * js (or += disp[i] when js is 1) for the verts that can move.
        // Counts one dense publish off.
        public void Add(Vector3[] verts, Vector3[] disp, float js)
        {
            if (Dense)
            {
                if (dense > 0) dense--;
                if (js != 1f) for (int i = 0; i < verts.Length; i++) verts[i] += disp[i] * js;
                else for (int i = 0; i < verts.Length; i++) verts[i] += disp[i];
                return;
            }
            int[] ti = idx;
            if (js != 1f) for (int k = 0; k < ti.Length; k++) { int v = ti[k]; verts[v] += disp[v] * js; }
            else for (int k = 0; k < ti.Length; k++) { int v = ti[k]; verts[v] += disp[v]; }
        }

        // dst = src over the whole array, or over the verts that can move
        public void Copy(Vector3[] src, Vector3[] dst)
        {
            if (Dense) { System.Array.Copy(src, dst, dst.Length); return; }
            int[] ti = idx;
            for (int k = 0; k < ti.Length; k++) { int v = ti[k]; dst[v] = src[v]; }
        }

        // The telemetry's sweep: largest magnitude, sum of magnitudes and how many are
        // above 1 mm. The same numbers as the whole-array loop, in the same order.
        public void Sweep(Vector3[] disp, out float mx, out float sum, out int mov)
        {
            mx = 0f; sum = 0f; mov = 0;
            if (Dense)
            {
                for (int i = 0; i < disp.Length; i++)
                {
                    float m = disp[i].magnitude;
                    sum += m;
                    if (m > mx) mx = m;
                    if (m > 0.001f) mov++;
                }
                return;
            }
            int[] ti = idx;
            for (int k = 0; k < ti.Length; k++)
            {
                float m = disp[ti[k]].magnitude;
                sum += m;
                if (m > mx) mx = m;
                if (m > 0.001f) mov++;
            }
        }
    }

    // The tight box around an array of positions (what Mesh.RecalculateBounds computes), by a
    // plain min/max scan. Mesh.RecalculateBounds measured 0.30 ms on the 64320-vert body; the
    // scan is 0.16 ms on one thread and about a quarter of that split over the loop pool.
    // Min and max do not depend on the order verts are visited in, so the split gives the
    // same box as the single-thread loop.
    public sealed class PosBox
    {
        public Vector3 min, max;
        public bool valid;

        readonly Action<int, int> rangeBody;
        readonly object mergeLock = new object();
        Vector3[] src;

        readonly Action<int, int> addBody;

        public PosBox() { rangeBody = ScanRange; addBody = AddRange; }

        public Bounds Bounds
        {
            get
            {
                Bounds b = new Bounds();
                b.SetMinMax(min, max);
                return b;
            }
        }

        // the loop pool for a big array (it is idle when this runs: before the solve is
        // kicked, after the last stage's loops), one thread for a small one
        public void ScanAll(Vector3[] a)
        {
            valid = false;
            if (a == null || a.Length == 0) return;
            src = a;
            Reset();
            ParallelLoop.For(a.Length, 8192, rangeBody);
            src = null;
            valid = Finite();
        }

        // verts[v] += disp[v] * js (or += disp[v] when js is 1) at the ascending, distinct
        // indices idx, then the box of all of verts: one hand-off to the loop pool for both.
        // Every chunk of the split owns the verts in its own range [lo, hi), adds to its share
        // of idx first and scans after, so no vert is touched by two chunks and each is
        // scanned after its add. Same numbers as the add followed by ScanAll.
        public void AddAndScan(Vector3[] verts, Vector3[] disp, int[] idx, float js)
        {
            valid = false;
            if (verts == null || verts.Length == 0) return;
            src = verts; addDisp = disp; addIdx = idx; addJs = js;
            Reset();
            ParallelLoop.For(verts.Length, 8192, addBody);
            src = null; addDisp = null; addIdx = null;
            valid = Finite();
        }

        // A box with an infinite or NaN side (every vert NaN, or an infinite one) is not
        // used: the caller falls back to Mesh.RecalculateBounds, as before the scan existed.
        bool Finite()
        {
            return min.x <= max.x && min.y <= max.y && min.z <= max.z
                && !float.IsInfinity(min.x) && !float.IsInfinity(min.y) && !float.IsInfinity(min.z)
                && !float.IsInfinity(max.x) && !float.IsInfinity(max.y) && !float.IsInfinity(max.z)
                && !float.IsNaN(min.x + min.y + min.z + max.x + max.y + max.z);
        }

        Vector3[] addDisp;
        int[] addIdx;
        float addJs;

        void AddRange(int lo, int hi)
        {
            int[] ix = addIdx;
            Vector3[] verts = src, disp = addDisp;
            // first index at or above lo
            int a = 0, b = ix.Length;
            while (a < b) { int m = (a + b) >> 1; if (ix[m] < lo) a = m + 1; else b = m; }
            int k = a;
            if (addJs != 1f)
            {
                float js = addJs;
                for (; k < ix.Length && ix[k] < hi; k++) { int v = ix[k]; verts[v] += disp[v] * js; }
            }
            else
                for (; k < ix.Length && ix[k] < hi; k++) { int v = ix[k]; verts[v] += disp[v]; }
            ScanRangeOf(verts, lo, hi);
        }

        public void ScanSerial(Vector3[] a)
        {
            valid = false;
            if (a == null || a.Length == 0) return;
            Reset();
            ScanRangeOf(a, 0, a.Length);
            valid = Finite();
        }

        void Reset()
        {
            min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            valid = true;
        }

        void ScanRange(int lo, int hi) { ScanRangeOf(src, lo, hi); }

        void ScanRangeOf(Vector3[] a, int lo, int hi)
        {
            float x0 = float.PositiveInfinity, y0 = x0, z0 = x0, x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
            for (int i = lo; i < hi; i++)
            {
                Vector3 p = a[i];
                if (p.x < x0) x0 = p.x; if (p.x > x1) x1 = p.x;
                if (p.y < y0) y0 = p.y; if (p.y > y1) y1 = p.y;
                if (p.z < z0) z0 = p.z; if (p.z > z1) z1 = p.z;
            }
            lock (mergeLock)
            {
                if (x0 < min.x) min.x = x0; if (x1 > max.x) max.x = x1;
                if (y0 < min.y) min.y = y0; if (y1 > max.y) max.y = y1;
                if (z0 < min.z) min.z = z0; if (z1 > max.z) max.z = z1;
            }
        }
    }

    // The verts the solve reads out of its copy of the body: the union of every cage's bind
    // verts. Only those are copied to the worker's arrays each frame; the rest of the copy is
    // never looked at (RemeshCage.InterpBaked is the only reader). The copy is split over
    // the loop pool: every index writes its own slot.
    public sealed class VertGather
    {
        public int[] idx;          // ascending, each vert once; null = not built yet
        int[][] from;
        readonly Action<int, int> body;
        Vector3[] sa, da, sb, db;

        public VertGather() { body = Range; }

        public void Reset() { idx = null; from = null; }

        public void Refresh(int[][] sets, int count, int n)
        {
            bool same = idx != null && from != null && from.Length == count;
            for (int i = 0; same && i < count; i++)
                if (!ReferenceEquals(from[i], sets[i])) same = false;
            if (same) return;
            int[][] f = new int[count][];
            for (int i = 0; i < count; i++) f[i] = sets[i];
            idx = DispTouch.Union(f, count, n);
            from = f;
        }

        // dstA[v] = srcA[v] and dstB[v] = srcB[v] for the verts in idx (srcB null: only A)
        public void Copy(Vector3[] srcA, Vector3[] dstA, Vector3[] srcB, Vector3[] dstB)
        {
            sa = srcA; da = dstA; sb = srcB; db = dstB;
            ParallelLoop.For(idx.Length, 4096, body);
            sa = da = sb = db = null;
        }

        void Range(int lo, int hi)
        {
            int[] ix = idx;
            Vector3[] a = sa, b = da, c = sb, d = db;
            if (c != null)
                for (int k = lo; k < hi; k++) { int v = ix[k]; b[v] = a[v]; d[v] = c[v]; }
            else
                for (int k = lo; k < hi; k++) { int v = ix[k]; b[v] = a[v]; }
        }
    }
}
