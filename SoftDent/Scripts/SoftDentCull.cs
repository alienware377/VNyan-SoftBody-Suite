using System;
using UnityEngine;

namespace SoftDent
{
    // Bounding spheres for the capsule groups (probe ball, each hand, leftovers) that the dent hook
    // (SoftDentHook.cs in Material Studio, hook v3) uses to skip vertices no capsule can move.
    // The spheres must hold everything the hook's dent and ring maths can reach, or the hook would
    // cull a vertex that should have moved. That maths and this bound go together:
    //
    //   hook (HLSL, SoftDentHeight)                          here
    //   maxPress = Q.w > 0 ? Q.w : 0.03                      M
    //   normal sample step = Q.y > 0 ? Q.y : 0.002           e
    //   sdK = max(max(P.x, 0.7 max(-s, 0)), 1e-4), and a     K = max(soft, 0.7 (r + M), 1e-4)
    //     capsule is skipped when s < -(r + maxPress)           (the widest sdK once s >= -(r + M))
    //   ring reach: x < 2.5 max(sdK, r max(Q.x, 0.05))       L = max(K, r max(reach, 0.05))
    //   ring needs P.y > 0 and pd (B.w) > 0                   D = (bulge > 0 && pd > 0) ? 2.5 L : K
    //   dent needs s < r, ring needs s < r + sdK              |s| <= r + max(M, K), dl < r + D
    //   (s = along the normal, dl = across it)
    //   => R = sqrt((r + max(M, K))^2 + (r + D)^2) from the segment, plus e for the two normal samples.
    //
    // Group sphere: centre c = middle of the box round the finite endpoints, radius
    //   max over capsules of (max(|a - c|, |b - c|) + R) + e, made a little wider for float rounding
    //   (relative 1e-4, 1e-4 m, and 1e-6 of |c| for an avatar far from the origin).
    // The hook compares dot(wp - c, wp - c) < w, with w = radius squared (w < 0 = empty group).
    public static class SoftDentCull
    {
        public const int MaxGroups = 4;

        static bool Finite(float v) { return !float.IsNaN(v) && !float.IsInfinity(v); }

        /// <summary>How far from its segment a capsule can still move the surface (not counting the sample step).</summary>
        public static float Reach(float r, float pd, float soft, float bulge, float reach, float maxPress)
        {
            float K = Math.Max(Math.Max(soft, 0.7f * (r + maxPress)), 1e-4f);
            float L = Math.Max(K, r * Math.Max(reach, 0.05f));
            float D = (bulge > 0f && pd > 0f) ? 2.5f * L : K;
            float m = Math.Max(maxPress, K);
            float p = r + m, q = r + D;
            return (float)Math.Sqrt(p * p + q * q);
        }

        /// <summary>
        /// Fills g (4 entries: xyz centre, w squared radius) and ge (end index of each group) for the
        /// capsules a[i] (xyz start, w radius) and b[i] (xyz end, w press depth). ends[k] is the
        /// exclusive end of group k (groups = how many, 1 to 4, each starting where the last ended).
        /// soft, bulge, reach, maxPress and normalStep are the same values that go to the hook in P and Q.
        /// Returns false when the numbers cannot be bounded (then do not cull).
        /// </summary>
        public static bool Groups(Vector4[] a, Vector4[] b, int[] ends, int groups, float soft, float bulge, float reach,
                                  float maxPress, float normalStep, Vector4[] g, out Vector4 ge)
        {
            ge = Vector4.zero;
            for (int k = 0; k < MaxGroups; k++) g[k] = new Vector4(0f, 0f, 0f, -1f);
            if (groups < 1 || groups > MaxGroups) return false;
            if (!Finite(soft) || !Finite(bulge) || !Finite(reach) || !Finite(maxPress) || !Finite(normalStep)) return false;
            float M = maxPress > 0f ? maxPress : 0.03f;
            float e = normalStep > 0f ? normalStep : 0.002f;
            int start = 0;
            for (int k = 0; k < groups; k++)
            {
                int end = Math.Min(ends[k], a.Length);
                g[k] = Sphere(a, b, start, end, soft, bulge, reach, M, e);
                // a sphere too big for the hook's float maths (or unbounded) culls nothing safely: no cull at all
                if (!(g[k].w < 1e12f)) { for (int j = 0; j < MaxGroups; j++) g[j] = new Vector4(0f, 0f, 0f, -1f); ge = Vector4.zero; return false; }
                start = Math.Max(start, end);
            }
            float last = ends[groups - 1];
            ge = new Vector4(ends[0], groups > 1 ? ends[1] : last, groups > 2 ? ends[2] : last, groups > 3 ? ends[3] : last);
            return true;
        }

        static Vector4 Sphere(Vector4[] a, Vector4[] b, int from, int to, float soft, float bulge, float reach, float M, float e)
        {
            float x0 = float.PositiveInfinity, y0 = x0, z0 = x0, x1 = float.NegativeInfinity, y1 = x1, z1 = x1;
            bool any = false;
            for (int i = from; i < to; i++)
            {
                Vector4 p = a[i], q = b[i];
                float r = p.w;
                if (!(r > 0f)) continue;   // the hook skips it (a NaN radius gives it no dent either)
                // a NaN anywhere in the segment means the hook's maths comes out NaN and moves nothing
                if (AnyNaN(p, q)) continue;
                if (!Finite(p.x) || !Finite(p.y) || !Finite(p.z) || !Finite(q.x) || !Finite(q.y) || !Finite(q.z) || !Finite(r)) return new Vector4(0f, 0f, 0f, float.PositiveInfinity);   // not boundable: never cull this group
                if (!Finite(Reach(r, q.w, soft, bulge, reach, M))) return new Vector4(0f, 0f, 0f, float.PositiveInfinity);
                any = true;
                x0 = Math.Min(x0, Math.Min(p.x, q.x)); x1 = Math.Max(x1, Math.Max(p.x, q.x));
                y0 = Math.Min(y0, Math.Min(p.y, q.y)); y1 = Math.Max(y1, Math.Max(p.y, q.y));
                z0 = Math.Min(z0, Math.Min(p.z, q.z)); z1 = Math.Max(z1, Math.Max(p.z, q.z));
            }
            if (!any) return new Vector4(0f, 0f, 0f, -1f);
            float cx = 0.5f * (x0 + x1), cy = 0.5f * (y0 + y1), cz = 0.5f * (z0 + z1);
            float S = 0f;
            for (int i = from; i < to; i++)
            {
                Vector4 p = a[i], q = b[i];
                float r = p.w;
                if (!(r > 0f)) continue;
                if (AnyNaN(p, q)) continue;
                float da = Dist(p.x - cx, p.y - cy, p.z - cz), db = Dist(q.x - cx, q.y - cy, q.z - cz);
                S = Math.Max(S, Math.Max(da, db) + Reach(r, q.w, soft, bulge, reach, M));
            }
            S += e;
            float cl = Dist(cx, cy, cz);
            float rad = S * (1f + 1e-4f) + 1e-4f + 1e-6f * cl;
            return new Vector4(cx, cy, cz, rad * rad);
        }

        static bool AnyNaN(Vector4 p, Vector4 q)
        {
            return float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z) || float.IsNaN(q.x) || float.IsNaN(q.y) || float.IsNaN(q.z);
        }

        static float Dist(float x, float y, float z) { return (float)Math.Sqrt(x * x + y * y + z * z); }
    }
}
