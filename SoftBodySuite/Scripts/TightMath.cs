using System;
using System.Runtime.CompilerServices;

namespace SoftBodySuite.Jello
{
    // The plain arithmetic behind the tight fit on clothes follow (see TightFit.cs). No Unity
    // types in here, so the rules can be run and checked on their own.
    public static class TightMath
    {
        // sag allowance never exceeds this (m): noisy or folded skin normals must not lift cloth far
        public const float SagMax = 0.004f;
        // a rebuilt spot this far from where the normal follow left the vert is used in full
        // up to FadeFrom, then fades out, and is dropped past FadeTo (m)
        public const float FadeFrom = 0.010f;
        public const float FadeTo = 0.020f;

        // 1 for cloth resting close to the skin, easing to 0 at `reach` (h = rest height, m)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Weight(float h, float reach)
        {
            float lo = 0.5f * reach;
            if (h <= lo) return 1f;
            if (h >= reach) return 0f;
            float u = (h - lo) / (reach - lo);
            return 1f - u * u * (3f - 2f * u);
        }

        // how much of the rebuilt spot to use, by how far it is from the follow's result (m)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Fade(float dist)
        {
            if (dist <= FadeFrom) return 1f;
            if (dist >= FadeTo) return 0f;
            float u = (dist - FadeFrom) / (FadeTo - FadeFrom);
            return 1f - u * u * (3f - 2f * u);
        }

        // Height above the skin for one vert.
        //   h0   rest height (negative = sunk into the skin on the model itself)
        //   fix  sunk cloth that is to be lifted clear
        //   gap  the least gap to keep (tightGap)
        //   sag  extra room the curvature around this vert needs (already clamped)
        // The floor is the least gap, but never more than the cloth rested at (a cloth that sat
        // 0.3 mm off is not pushed to 1 mm for nothing), plus the sag. Cloth that already sits
        // higher than that floor keeps its rest height.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Height(float h0, bool fix, float gap, float sag)
        {
            float floor = (fix ? gap : (h0 < gap ? h0 : gap)) + sag;
            return h0 > floor ? h0 : floor;
        }

        // Bending of the skin along one cloth edge. dn = difference of the two skin normals,
        // de = the vector between the two skin points. For a circular arc of curvature k over
        // a chord L, (dn . de) = L*L*k and the middle of a flat edge drops L*L*k/8. Concave
        // skin (negative) leaves the cloth floating and needs no room.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EdgeSag(float dnx, float dny, float dnz, float dex, float dey, float dez)
        {
            float s = dnx * dex + dny * dey + dnz * dez;
            return s > 0f ? s : 0f;
        }

        // The room to leave: the worst edge's bending over 6 (a triangle's middle drops a third
        // more than an edge's, and a crease is worse than a smooth arc), scaled by `curve`.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float SagAllowance(float worstEdge, float curve)
        {
            float s = worstEdge * (curve / 6f);
            return s > SagMax ? SagMax : s;
        }

        // First tangent of a skin triangle's frame: the edge A->B with its normal part removed.
        public static void Frame(float ex, float ey, float ez, float nx, float ny, float nz,
                                 out float tx, out float ty, out float tz)
        {
            float d = ex * nx + ey * ny + ez * nz;
            float ax = ex - nx * d, ay = ey - ny * d, az = ez - nz * d;
            float m = (float)Math.Sqrt(ax * ax + ay * ay + az * az);
            if (m < 1e-9f)
            {
                // degenerate edge: any tangent will do
                if (Math.Abs(nx) < 0.9f) { ax = 0f; ay = nz; az = -ny; }
                else { ax = -nz; ay = 0f; az = nx; }
                m = (float)Math.Sqrt(ax * ax + ay * ay + az * az);
                if (m < 1e-9f) { tx = 1f; ty = 0f; tz = 0f; return; }
            }
            tx = ax / m; ty = ay / m; tz = az / m;
        }

        // the rest offset of a vert (d = vert minus its skin point) along the two tangents
        public static void Offset(float dx, float dy, float dz, float nx, float ny, float nz,
                                  float tx, float ty, float tz, out float ox, out float oy)
        {
            ox = dx * tx + dy * ty + dz * tz;
            float sx = ny * tz - nz * ty, sy = nz * tx - nx * tz, sz = nx * ty - ny * tx;
            oy = dx * sx + dy * sy + dz * sz;
        }

        // the vert's place on the skin now: skin point + normal * height + the rest offset
        public static void Place(float cx, float cy, float cz, float nx, float ny, float nz, float height,
                                 float tx, float ty, float tz, float ox, float oy,
                                 out float px, out float py, out float pz)
        {
            float sx = ny * tz - nz * ty, sy = nz * tx - nx * tz, sz = nx * ty - ny * tx;
            px = cx + nx * height + tx * ox + sx * oy;
            py = cy + ny * height + ty * ox + sy * oy;
            pz = cz + nz * height + tz * ox + sz * oy;
        }
    }
}
