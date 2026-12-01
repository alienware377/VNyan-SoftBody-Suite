using UnityEngine;

namespace SoftBodySuite.Field
{
    // 4D value noise, evaluated live: there is deliberately no precomputed
    // slice table. At the default Wobble Speed of 2.0-2.5 the field decorrelates
    // in roughly 0.2 s, so eight slices spread over 4 s would crossfade between
    // completely unrelated fields and read as a slow morph instead of a jiggle.
    // Live evaluation of one node is 96 lattice hashes (3 channels x 2 octaves x 16
    // corners), which is several milliseconds for a few thousand nodes, not the 0.1-0.2 ms
    // this note used to claim. VecNoiseTable (below) keeps the noise live but shares the
    // work between the nodes of one frame.
    //
    // Stands in for Blender's ShaderNodeTexNoise (4D, Detail 2.0, Roughness 0.55).
    // That node is Perlin, not value noise, and
    // its hash, gradient set, per-channel offsets and fBm normalisation are all
    // unrecorded, so an exact port is not possible. What is reproducible is the
    // statistic, and that is what the amplitude sliders were tuned against.
    //
    // Calibration procedure (re-run this against a Blender bake if the numbers
    // are ever questioned):
    //   1. In Blender, wire a 4D Noise Texture (Scale 2.2, Detail 2, Roughness
    //      0.55) into a Store Named Attribute, subtract 0.5, bake one frame.
    //   2. Take the RMS of one channel over every vertex of the painted region.
    //   3. Set RmsScale so this generator's RMS over a comparable sample equals
    //      that number.
    // The default targets 0.28868 = the RMS of a uniform [-0.5, 0.5],
    // which is what Blender's centred Color output measures to within a few
    // percent. It is measured, not normalised: a textbook fBm normalised to full
    // range swings 2-4x wider, and Glute Jiggle at Amplitude 0.06 would read as
    // violence rather than as fat.
    //
    // Allocation-free, thread-safe, static. Safe to call from worker threads.
    public static class ValueNoise
    {
        // measured: raw 2-octave/0.55 RMS is 0.19227, so 0.288675/0.19227 = 1.5014
        public static float RmsScale = 1.5014f;

        // Blender reads the noise node's Color output, which is three channels of
        // the same field sampled at different offsets. The exact offsets are not
        // recorded anywhere, so these are chosen: three
        // large, mutually irrational-ish lattice shifts that decorrelate the
        // channels without repeating for any plausible input range.
        internal const float ChanOffX = 0f;
        internal const float ChanOffY = 137.13f;
        internal const float ChanOffZ = 311.71f;

        public static float Value4D(float x, float y, float z, float w,
                                    float scale, int octaves, float roughness)
        {
            if (octaves < 1) octaves = 1;
            if (octaves > 4) octaves = 4;
            float px = x * scale, py = y * scale, pz = z * scale, pw = w * scale;
            float amp = 1f, freq = 1f, sum = 0f;
            for (int o = 0; o < octaves; o++)
            {
                sum += Octave(px * freq, py * freq, pz * freq, pw * freq, o * 1013) * amp;
                amp *= roughness;
                freq *= 2f;
            }
            return sum * RmsScale;
        }

        // three decorrelated channels of the same field: the Color output
        public static Vector3 Value4DVec(Vector3 p, float w, float scale)
        {
            float x = p.x * scale, y = p.y * scale, z = p.z * scale, ww = w * scale;
            Vector3 r;
            r.x = Fbm2(x + ChanOffX, y + ChanOffX, z + ChanOffX, ww);
            r.y = Fbm2(x + ChanOffY, y + ChanOffY, z + ChanOffY, ww);
            r.z = Fbm2(x + ChanOffZ, y + ChanOffZ, z + ChanOffZ, ww);
            return r;
        }

        // the fixed 2-octave / roughness 0.55 form the noise uses
        static float Fbm2(float x, float y, float z, float w)
        {
            float a = Octave(x, y, z, w, 0);
            float b = Octave(x * 2f, y * 2f, z * 2f, w * 2f, 1013);
            return (a + b * 0.55f) * RmsScale;
        }

        // one octave: quintic-smoothstepped 4D lattice interpolation
        static float Octave(float x, float y, float z, float w, int seed)
        {
            float fx = Mathf.Floor(x), fy = Mathf.Floor(y);
            float fz = Mathf.Floor(z), fw = Mathf.Floor(w);
            int xi = (int)fx, yi = (int)fy, zi = (int)fz, wi = (int)fw;
            float tx = Quintic(x - fx), ty = Quintic(y - fy);
            float tz = Quintic(z - fz), tw = Quintic(w - fw);

            float c000 = Lerp(Hash(xi, yi, zi, wi, seed), Hash(xi + 1, yi, zi, wi, seed), tx);
            float c100 = Lerp(Hash(xi, yi + 1, zi, wi, seed), Hash(xi + 1, yi + 1, zi, wi, seed), tx);
            float c010 = Lerp(Hash(xi, yi, zi + 1, wi, seed), Hash(xi + 1, yi, zi + 1, wi, seed), tx);
            float c110 = Lerp(Hash(xi, yi + 1, zi + 1, wi, seed), Hash(xi + 1, yi + 1, zi + 1, wi, seed), tx);
            float d000 = Lerp(Hash(xi, yi, zi, wi + 1, seed), Hash(xi + 1, yi, zi, wi + 1, seed), tx);
            float d100 = Lerp(Hash(xi, yi + 1, zi, wi + 1, seed), Hash(xi + 1, yi + 1, zi, wi + 1, seed), tx);
            float d010 = Lerp(Hash(xi, yi, zi + 1, wi + 1, seed), Hash(xi + 1, yi, zi + 1, wi + 1, seed), tx);
            float d110 = Lerp(Hash(xi, yi + 1, zi + 1, wi + 1, seed), Hash(xi + 1, yi + 1, zi + 1, wi + 1, seed), tx);

            float a0 = Lerp(Lerp(c000, c100, ty), Lerp(c010, c110, ty), tz);
            float a1 = Lerp(Lerp(d000, d100, ty), Lerp(d010, d110, ty), tz);
            return Lerp(a0, a1, tw);
        }

        internal static float Quintic(float t) { return t * t * t * (t * (t * 6f - 15f) + 10f); }
        internal static float Lerp(float a, float b, float t) { return a + (b - a) * t; }

        // integer hash -> uniform [-0.5, 0.5]
        internal static float Hash(int x, int y, int z, int w, int seed)
        {
            unchecked
            {
                uint n = (uint)(x * 374761393 + y * 668265263 + z * 2147483647
                                + w * 1274126177 + seed * 362437);
                n ^= n >> 13;
                n *= 1274126177u;
                n ^= n >> 16;
                return (n & 0xFFFFFFu) * (1f / 16777215f) - 0.5f;
            }
        }
    }

    // Value4DVec for a whole frame of nodes that share one w and one scale.
    //
    // Within a frame the time coordinate is the same for every node, and the painted
    // region is small next to a lattice cell, so only a few dozen lattice points are ever
    // touched. Build hashes each of those points once per (channel, octave) and blends the
    // two w layers into it (the w weight is the same for every node and a lerp is linear,
    // so blending first or last gives the same value). Eval is then a plain 3D
    // interpolation over eight stored values. The quintic weights, the channel offsets and
    // the octave-2 doubling are applied in the same order as Value4DVec, so the result
    // differs from it by float rounding only.
    //
    // Build is not thread-safe against Eval. Eval alone only reads, so any number of
    // threads may call it once Build has returned true.
    public sealed class VecNoiseTable
    {
        const int MaxDim = 96;          // points per axis; wider than that, evaluate live
        const int MaxPoints = 1 << 20;

        // One channel: its two octaves, each with its own box of lattice values. Plain
        // fields and one array per octave, so a lookup does no per-slot array indexing
        // (this runs three times a node and Mono bounds-checks every array read).
        sealed class Chan
        {
            public float off;
            public float[] v0 = new float[512], v1 = new float[512];
            public int lx0, ly0, lz0, nx0, ny0, nz0;
            public int lx1, ly1, lz1, nx1, ny1, nz1;

            // (a + b * 0.55) of the two octaves, before RmsScale; false if the point is
            // outside the built box
            public bool Eval(float px, float py, float pz, out float r)
            {
                r = 0f;
                float x = px + off, y = py + off, z = pz + off;

                // octave 1
                int fx = (int)x; if (x < fx) fx--;
                int fy = (int)y; if (y < fy) fy--;
                int fz = (int)z; if (z < fz) fz--;
                int ix = fx - lx0, iy = fy - ly0, iz = fz - lz0;
                if ((uint)ix >= (uint)(nx0 - 1) || (uint)iy >= (uint)(ny0 - 1) || (uint)iz >= (uint)(nz0 - 1)) return false;
                float tx = x - (float)fx, ty = y - (float)fy, tz = z - (float)fz;
                tx = tx * tx * tx * (tx * (tx * 6f - 15f) + 10f);
                ty = ty * ty * ty * (ty * (ty * 6f - 15f) + 10f);
                tz = tz * tz * tz * (tz * (tz * 6f - 15f) + 10f);
                float[] v = v0;
                int sx = nx0, dz = sx * ny0;
                int i0 = iz * dz + iy * sx + ix;
                int i1 = i0 + sx, i2 = i0 + dz, i3 = i2 + sx;
                float p = v[i0], q = v[i1], s = v[i2], u = v[i3];
                float c000 = p + (v[i0 + 1] - p) * tx;
                float c100 = q + (v[i1 + 1] - q) * tx;
                float c010 = s + (v[i2 + 1] - s) * tx;
                float c110 = u + (v[i3 + 1] - u) * tx;
                float e0 = c000 + (c100 - c000) * ty;
                float e1 = c010 + (c110 - c010) * ty;
                float a = e0 + (e1 - e0) * tz;

                // octave 2, on the doubled coordinates
                x = x * 2f; y = y * 2f; z = z * 2f;
                fx = (int)x; if (x < fx) fx--;
                fy = (int)y; if (y < fy) fy--;
                fz = (int)z; if (z < fz) fz--;
                ix = fx - lx1; iy = fy - ly1; iz = fz - lz1;
                if ((uint)ix >= (uint)(nx1 - 1) || (uint)iy >= (uint)(ny1 - 1) || (uint)iz >= (uint)(nz1 - 1)) return false;
                tx = x - (float)fx; ty = y - (float)fy; tz = z - (float)fz;
                tx = tx * tx * tx * (tx * (tx * 6f - 15f) + 10f);
                ty = ty * ty * ty * (ty * (ty * 6f - 15f) + 10f);
                tz = tz * tz * tz * (tz * (tz * 6f - 15f) + 10f);
                v = v1;
                sx = nx1; dz = sx * ny1;
                i0 = iz * dz + iy * sx + ix;
                i1 = i0 + sx; i2 = i0 + dz; i3 = i2 + sx;
                p = v[i0]; q = v[i1]; s = v[i2]; u = v[i3];
                c000 = p + (v[i0 + 1] - p) * tx;
                c100 = q + (v[i1 + 1] - q) * tx;
                c010 = s + (v[i2 + 1] - s) * tx;
                c110 = u + (v[i3 + 1] - u) * tx;
                e0 = c000 + (c100 - c000) * ty;
                e1 = c010 + (c110 - c010) * ty;
                float b = e0 + (e1 - e0) * tz;

                r = a + b * 0.55f;
                return true;
            }
        }

        readonly Chan[] chans = new Chan[3];

        // lattice points of the last successful Build
        public int Points;

        public VecNoiseTable()
        {
            for (int c = 0; c < 3; c++) { chans[c] = new Chan(); chans[c].off = ChanOff(c); }
        }

        static float ChanOff(int ch)
        {
            return ch == 0 ? ValueNoise.ChanOffX : (ch == 1 ? ValueNoise.ChanOffY : ValueNoise.ChanOffZ);
        }

        // Floor as an int, without a call into Math.Floor (a real call per use under
        // Mono). Same value as (int)Mathf.Floor(v) for every finite v inside the int range;
        // NaN and out-of-range values give int.MinValue, which the range test rejects.
        static int FloorInt(float v)
        {
            int i = (int)v;
            if (v < i) i--;
            return i;
        }

        // How many lattice points a Build over this box would hash, or -1 if the box is
        // unusable (not finite, or too wide on an axis). Lets the caller choose between the
        // table and live evaluation before any hashing is done. The coordinates are the
        // scaled ones (position * scale), as Value4DVec uses them.
        public static int Estimate(float minx, float miny, float minz, float maxx, float maxy, float maxz)
        {
            long total = 0;
            for (int ch = 0; ch < 3; ch++)
            {
                float o = ChanOff(ch);
                for (int oct = 0; oct < 2; oct++)
                {
                    float m = oct == 0 ? 1f : 2f;
                    int a, b, c;
                    if (!Span((minx + o) * m, (maxx + o) * m, out a)) return -1;
                    if (!Span((miny + o) * m, (maxy + o) * m, out b)) return -1;
                    if (!Span((minz + o) * m, (maxz + o) * m, out c)) return -1;
                    total += (long)a * b * c;
                }
            }
            return total > MaxPoints ? -1 : (int)total;
        }

        // lattice points needed along one axis for coordinates in [lo, hi]
        static bool Span(float lo, float hi, out int pts)
        {
            pts = 0;
            if (!(lo > -1e8f && hi < 1e8f && lo <= hi)) return false;   // also rejects NaN
            int d = FloorInt(hi) - FloorInt(lo) + 2;
            if (d > MaxDim) return false;
            pts = d;
            return true;
        }

        // w is the unscaled time coordinate and scale the one passed to Value4DVec. The box
        // is the min and max of position * scale over every node that will be evaluated.
        // False means the box is unusable and the caller must use Value4DVec instead.
        public bool Build(float w, float scale, float minx, float miny, float minz, float maxx, float maxy, float maxz)
        {
            Points = 0;
            if (Estimate(minx, miny, minz, maxx, maxy, maxz) < 0) return false;
            float ww = w * scale;
            if (!(ww > -1e8f && ww < 1e8f)) return false;

            int total = 0;
            for (int c = 0; c < 3; c++)
            {
                Chan h = chans[c];
                float o = h.off;
                for (int oct = 0; oct < 2; oct++)
                {
                    float m = oct == 0 ? 1f : 2f;
                    int a, b, d;
                    Span((minx + o) * m, (maxx + o) * m, out a);
                    Span((miny + o) * m, (maxy + o) * m, out b);
                    Span((minz + o) * m, (maxz + o) * m, out d);
                    int x0 = FloorInt((minx + o) * m), y0 = FloorInt((miny + o) * m), z0 = FloorInt((minz + o) * m);
                    int pts = a * b * d;
                    total += pts;
                    float[] v = oct == 0 ? h.v0 : h.v1;
                    if (v.Length < pts)
                    {
                        v = new float[Mathf.Max(pts, v.Length * 2)];
                        if (oct == 0) h.v0 = v; else h.v1 = v;
                    }
                    if (oct == 0) { h.lx0 = x0; h.ly0 = y0; h.lz0 = z0; h.nx0 = a; h.ny0 = b; h.nz0 = d; }
                    else { h.lx1 = x0; h.ly1 = y0; h.lz1 = z0; h.nx1 = a; h.ny1 = b; h.nz1 = d; }

                    // octave 2 runs on doubled coordinates (w included) with its own seed
                    float wo = oct == 0 ? ww : ww * 2f;
                    int seed = oct == 0 ? 0 : 1013;
                    float fw = Mathf.Floor(wo);
                    int wi = (int)fw;
                    float tw = ValueNoise.Quintic(wo - fw);
                    int k = 0;
                    for (int iz = 0; iz < d; iz++)
                        for (int iy = 0; iy < b; iy++)
                            for (int ix = 0; ix < a; ix++)
                                v[k++] = ValueNoise.Lerp(ValueNoise.Hash(x0 + ix, y0 + iy, z0 + iz, wi, seed),
                                                         ValueNoise.Hash(x0 + ix, y0 + iy, z0 + iz, wi + 1, seed), tw);
                }
            }
            Points = total;
            return true;
        }

        // The three channels at a point given as position * scale. False (and a zero
        // result) if the point lies outside the box Build was given; the caller then uses
        // Value4DVec for that node.
        public bool Eval(float px, float py, float pz, out float rx, out float ry, out float rz)
        {
            float rs = ValueNoise.RmsScale;
            float a, b, c;
            rx = 0f; ry = 0f; rz = 0f;
            if (!chans[0].Eval(px, py, pz, out a)) return false;
            if (!chans[1].Eval(px, py, pz, out b)) return false;
            if (!chans[2].Eval(px, py, pz, out c)) return false;
            rx = a * rs; ry = b * rs; rz = c * rs;
            return true;
        }
    }
}
