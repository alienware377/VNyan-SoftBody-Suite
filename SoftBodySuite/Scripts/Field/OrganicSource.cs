using UnityEngine;

namespace SoftBodySuite.Field
{
    // Cartoon-flesh squash & stretch.
    //
    // It lives with the motion family and not with the contact family because
    // its squash is driven by the flesh centroid's velocity, not by a collider:
    // a running character squashes even with nothing touching it.
    // Nothing has to touch you for this to fire.
    //
    // Three parts:
    //   1. a softness field that replaces the paint mask inside the contact core,
    //      plus three core knobs derived from Collision Softness;
    //   2. a velocity squash decomposed around the soft-weighted centroid;
    //   3. a secondary post-impact wobble.
    //
    // Ordering: two things the driver must honour, both flagged to the
    // integrator rather than worked around here:
    //
    //   (a) The core substitution is published in IsActive, not in Prepare,
    //       because ContactSource is Order 100 and this is Order 300. The driver
    //       must therefore call IsActive on every source before it calls Prepare
    //       on any of them. That is the shape FieldContext was given
    //       (coreOverride / ovMask / ov*) and it is why those fields exist.
    //
    //   (b) The secondary wobble reads f.excite, which MotionExciter writes at
    //       Order 500, after this. It is therefore one frame behind, which is
    //       invisible on a secondary tremor, provided DeformField.BeginFrame does
    //       not zero `excite`. MotionExciter overwrites the whole array every
    //       frame, so it can never go stale by more than one frame.
    public class OrganicSource : FieldSource
    {
        public override string Id { get { return "organic"; } }
        public override int Order { get { return 300; } }

        float[] soft;
        Vector3[] offRaw;
        Vector3[] offSm;
        int cachedN;

        Vector3 centroid;
        Vector3 vdir;
        float speed;
        bool moving;

        // Settings and buffers for the loops below. They sit in fields so the chunk
        // delegates are made once and a frame allocates nothing.
        Vector3[] sPos;
        float sK, sDi, sVol;
        readonly System.Action<int, int> squashBody, jiggleBody;

        // nodes that shiver this frame, with their amplitude, and the noise table
        int[] act;
        float[] actAmp;
        readonly VecNoiseTable table = new VecNoiseTable();
        bool useTable;
        Vector3[] jPos, jNrm, jDw;
        float jW;

        // Pool bars. A squash node is a few dozen flops, so the loop only goes wide for a
        // big cage; a jiggle node through the table is a little over a tenth of a microsecond.
        internal static int ParMinSquash = 6000;
        internal static int ParMinJiggle = 2048;

        // self-checks: the first one on the third frame with something to check, then
        // every 600th, 8 in all, for each of the two loops
        int squashChecks, squashSince, jiggleChecks, jiggleSince;
        Vector3[] refOff;
        // the self-check writes through here when set (a test harness has no Unity log)
        internal static System.Action<string> CheckLog = null;

        public OrganicSource()
        {
            squashBody = SquashChunk;
            jiggleBody = JiggleChunk;
        }

        public override void Reset()
        {
            centroid = Vector3.zero; vdir = Vector3.zero;
            speed = 0f; moving = false;
        }

        // Also publishes the contact-core substitution. See note (a) above.
        public override bool IsActive(FieldContext ctx)
        {
            if (ctx == null || ctx.p == null) return false;
            SoftBodySuite.FieldRegion p = ctx.p;
            if (p.organicEnable < 0.5f) return false;

            Ensure(ctx.n);

            // Softness field: soft = clamp01(mask * (1 - stiffness)). This
            // replaces mask inside the contact core for this effect.
            float[] mask = ctx.mask;
            float inv = 1f - Mathf.Clamp01(p.stiffness01);
            int n = ctx.n;
            float[] sf = soft;
            if (mask != null)
                for (int i = 0; i < n; i++)
                {
                    float v = mask[i] * inv;
                    if (v < 0f) v = 0f; else if (v > 1f) v = 1f;
                    sf[i] = v;
                }

            // Collision Softness derives three of the core's knobs; Lateral Flow
            // and Splay are fixed calibrated constants with no slider of their
            // own.
            float s = Mathf.Clamp01(p.collisionSoftness);
            ctx.coreOverride = true;
            // the core Intensity is driven from Collision Strength.
            ctx.ovIntensity = p.collisionStrength;
            ctx.ovShapeSmoothing = 3f + s * 9f;
            ctx.ovSpread = 4f + s * 14f;
            ctx.ovContactHardness = 1f - s * 0.5f;
            ctx.ovLateralFlow = 0.5f;
            ctx.ovSplay = 0.5f;
            ctx.ovMask = soft;
            return true;
        }

        public override void Prepare(FieldContext ctx)
        {
            Ensure(ctx.n);

            // Without real movement there is no block at all: rest is bit-perfect.
            Vector3 vel = ctx.fleshVel;
            speed = vel.magnitude;
            moving = speed > 1e-3f;
            if (!moving) { vdir = Vector3.zero; return; }
            vdir = vel / speed;

            // Soft-weighted centroid: the squash pivots on the centre of the
            // painted zone, not on the object origin.
            int n = ctx.n;
            Vector3[] pos = ctx.pos;
            float[] sf = soft;
            float ax = 0f, ay = 0f, az = 0f;
            float w = 0f;
            for (int i = 0; i < n; i++)
            {
                float m = sf[i];
                if (m <= 0f) continue;
                ax += pos[i].x * m; ay += pos[i].y * m; az += pos[i].z * m;
                w += m;
            }
            if (w > 1e-6f) centroid = new Vector3(ax / w, ay / w, az / w);
            else moving = false;
        }

        public override void Write(FieldContext ctx, DeformField f)
        {
            if (moving) WriteSquash(ctx, f);
            WriteJiggle(ctx, f);
        }

        // Velocity squash around the centroid, softened by one blur and added to the contact
        // layer.
        void WriteSquash(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;

            float di = p.directionInfluence;
            float k = p.squishIntensity * p.velocityInfluence * speed * 0.15f;

            // No squash at all (Direction Influence, Intensity or Velocity Influence at 0):
            // every node would only get float rounding noise, a millionth of a millimetre.
            // Skipping it also skips the blur and the add.
            if (di == 0f || k == 0f) return;

            long t0 = FieldDiag.Stamp();
            sPos = ctx.pos;
            sK = k; sDi = di; sVol = Mathf.Clamp01(p.volumePreservation);
            if (n >= ParMinSquash) ParallelLoop.For(n, ParMinSquash, squashBody);
            else SquashChunk(0, n);
            FieldDiag.Lap(ref t0, "organic.squash");

            if (squashChecks < 8 && ++squashSince >= (squashChecks == 0 ? 3 : 600)) CheckSquash(ctx);

            Vector3[] dc = f.dispContact;
            int iters = FieldPost.ScaledIters(3f, ctx.dens);
            Vector3[] src = offRaw;
            if (ctx.blur != null && iters > 0)
            {
                ctx.blur.Blur(offRaw, ctx.mask, iters, 0.85f, offSm);
                src = offSm;
                FieldDiag.Lap(ref t0, "organic.blur");
            }
            for (int i = 0; i < n; i++)
            {
                Vector3 d = dc[i];
                d.x += src[i].x; d.y += src[i].y; d.z += src[i].z;
                dc[i] = d;
            }
            FieldDiag.Lap(ref t0, "organic.add");
        }

        // offRaw[lo..hi): where each node goes under the squash, minus where it is. Every
        // node writes only its own slot. Vector arithmetic is spelled out per component, in
        // the order the Vector3 operators use (Mono does not inline them).
        void SquashChunk(int lo, int hi)
        {
            Vector3[] pos = sPos, off = offRaw;
            float[] sf = soft;
            float k = sK, di = sDi, volPres = sVol;
            float cx = centroid.x, cy = centroid.y, cz = centroid.z;
            float vx = vdir.x, vy = vdir.y, vz = vdir.z;
            for (int i = lo; i < hi; i++)
            {
                float m = sf[i];
                if (m <= 0f) { off[i] = new Vector3(0f, 0f, 0f); continue; }

                // s in [0.4, 1]: at 2 m/s with Intensity 1 and soft 1 this is
                // about 0.77, cartoon range without stamping it flat.
                float drive = k * m;
                float s = 1f / (1f + drive);
                if (s < 0.4f) s = 0.4f;
                // s^-0.5 as a square root: the same number to the last bit of a double, and
                // not a call into pow. With no volume preservation the lateral scale is 1.
                float sLat = 1f;
                if (volPres != 0f) sLat = 1f + ((float)(1.0 / System.Math.Sqrt((double)s)) - 1f) * volPres;

                float px = pos[i].x, py = pos[i].y, pz = pos[i].z;
                float rx = px - cx, ry = py - cy, rz = pz - cz;
                float axLen = rx * vx + ry * vy + rz * vz;
                float ax = vx * axLen, ay = vy * axLen, az = vz * axLen;
                float lx = rx - ax, ly = ry - ay, lz = rz - az;
                // the casts keep each step rounded to a float, as the Vector3 operators did
                float dx = (float)(cx + (float)(ax * s)) + (float)(lx * sLat);
                float dy = (float)(cy + (float)(ay * s)) + (float)(ly * sLat);
                float dz = (float)(cz + (float)(az * s)) + (float)(lz * sLat);

                // Direction Influence scales the directional squash against
                // rest, not against a uniform compression, on purpose: mixing
                // with a uniform compression measured 1.004 instead of 1.037
                // on the lateral axis at DI 0.7 and lost 10% of the volume.
                off[i] = new Vector3((dx - px) * di, (dy - py) * di, (dz - pz) * di);
            }
        }

        // The squash as it was written before: one node at a time through Vector3 operators
        // and Mathf.Pow. Kept for the self-check only.
        void SquashRef(int n, Vector3[] outp)
        {
            float di = sDi, volPres = sVol, k = sK;
            Vector3[] pos = sPos;
            for (int i = 0; i < n; i++)
            {
                float m = soft[i];
                if (m <= 0f) { outp[i] = Vector3.zero; continue; }
                float drive = k * m;
                float s = 1f / (1f + drive);
                if (s < 0.4f) s = 0.4f;
                float sLat = 1f + (Mathf.Pow(s, -0.5f) - 1f) * volPres;
                Vector3 pRel = pos[i] - centroid;
                float axLen = pRel.x * vdir.x + pRel.y * vdir.y + pRel.z * vdir.z;
                Vector3 axial = vdir * axLen;
                Vector3 lateral = pRel - axial;
                Vector3 pDir = centroid + axial * s + lateral * sLat;
                outp[i] = (pDir - pos[i]) * di;
            }
        }

        void CheckSquash(FieldContext ctx)
        {
            squashChecks++; squashSince = 0;
            int n = ctx.n;
            if (refOff == null || refOff.Length < n) refOff = new Vector3[n];
            SquashRef(n, refOff);
            int bad = 0; float largest = 0f;
            for (int i = 0; i < n; i++)
            {
                float d = Mathf.Max(Mathf.Abs(refOff[i].x - offRaw[i].x),
                          Mathf.Max(Mathf.Abs(refOff[i].y - offRaw[i].y), Mathf.Abs(refOff[i].z - offRaw[i].z)));
                if (d > largest || float.IsNaN(d)) largest = d;
                if (d > 1e-6f || float.IsNaN(d)) bad++;
            }
            Report("organic squash", bad, n, largest, false);
        }

        // Secondary post-impact wobble: only freshly struck flesh (halo gate) and
        // only while there is impulse energy.
        void WriteJiggle(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            if (p.organicJiggle <= 0f) return;
            float[] ex = f.excite;
            float[] halo = f.halo;
            if (ex == null || halo == null) return;

            f.Require(FieldPostFlags.WaveSmooth);

            int n = ctx.n;
            Vector3[] pos = ctx.pos;
            float w = ctx.time * 2f;
            float jg = p.organicJiggle;

            // Which nodes shiver, and by how much. None of that needs the noise, so it is
            // settled first: a body at rest has no energy, and a node with no fresh contact
            // never reaches the noise. The box of the remaining nodes (position * the noise
            // scale of 5) says how much lattice the noise table has to hash.
            long t0 = FieldDiag.Stamp();
            if (act == null || act.Length < n) { act = new int[n]; actAmp = new float[n]; }
            float[] sf = soft;
            int[] a = act; float[] ap = actAmp;
            int cnt = 0;
            float minx = float.MaxValue, miny = float.MaxValue, minz = float.MaxValue;
            float maxx = float.MinValue, maxy = float.MinValue, maxz = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                float e = ex[i];
                if (e <= 1e-5f) continue;
                float m = sf[i];
                if (m <= 0f) continue;
                float contact = halo[i] * 6f;
                if (contact > 1f) contact = 1f;
                if (contact <= 0f) continue;
                float amp = jg * e * m * contact * 0.05f;
                if (amp == 0f) continue;
                a[cnt] = i; ap[cnt] = amp; cnt++;
                float x = pos[i].x * 5f, y = pos[i].y * 5f, z = pos[i].z * 5f;
                if (x < minx) minx = x;
                if (x > maxx) maxx = x;
                if (y < miny) miny = y;
                if (y > maxy) maxy = y;
                if (z < minz) minz = z;
                if (z > maxz) maxz = z;
            }
            if (cnt == 0) { FieldDiag.Lap(ref t0, "organic.jiggle"); return; }

            jPos = pos; jNrm = ctx.nrm; jDw = f.dispWave; jW = w;

            // One hash of a lattice point serves every node around it, and every node shares
            // the time coordinate (see VecNoiseTable). Live evaluation is 96 hashes a node;
            // when the box spans so many lattice cells that the table would cost about as
            // much, the live path stays.
            int pts = VecNoiseTable.Estimate(minx, miny, minz, maxx, maxy, maxz);
            useTable = pts >= 0 && (long)pts * 2 <= (long)cnt * 40
                && table.Build(w, 5f, minx, miny, minz, maxx, maxy, maxz);

            int parMin = useTable ? ParMinJiggle : 4096;
            bool due = jiggleChecks < 8 && ++jiggleSince >= (jiggleChecks == 0 ? 3 : 600);
            if (due) SnapshotWave(cnt);
            if (cnt >= parMin) ParallelLoop.For(cnt, parMin, jiggleBody);
            else JiggleChunk(0, cnt);
            if (due) CheckJiggle(cnt);
            FieldDiag.Lap(ref t0, "organic.jiggle");
        }

        // nodes act[lo..hi): the noise as a tangent shiver plus a normal part, added to the
        // wave layer. The table path is written out here (one call fewer a node); NodeJiggle
        // is the same thing for the live fallback.
        void JiggleChunk(int lo, int hi)
        {
            int[] a = act; float[] ap = actAmp;
            Vector3[] pos = jPos, nrm = jNrm, dw = jDw;
            VecNoiseTable tb = table;
            bool tab = useTable;
            for (int k = lo; k < hi; k++)
            {
                int i = a[k];
                float wx, wy, wz;
                if (!tab || !tb.Eval(pos[i].x * 5f, pos[i].y * 5f, pos[i].z * 5f, out wx, out wy, out wz))
                {
                    float jx, jy, jz;
                    NodeJiggle(k, false, out jx, out jy, out jz);
                    Vector3 d0 = dw[i];
                    d0.x += jx; d0.y += jy; d0.z += jz;
                    dw[i] = d0;
                    continue;
                }
                float nx = nrm[i].x, ny = nrm[i].y, nz = nrm[i].z;
                float wn = wx * nx + wy * ny + wz * nz;
                float wn6 = wn * 0.6f;
                float amp = ap[k];
                Vector3 d = dw[i];
                d.x += ((wx - nx * wn) + nx * wn6) * amp;
                d.y += ((wy - ny * wn) + ny * wn6) * amp;
                d.z += ((wz - nz * wn) + nz * wn6) * amp;
                dw[i] = d;
            }
        }

        // One node's contribution to the wave layer, noise evaluated live when viaTable is
        // false. Same operations in the same order as the Vector3 maths it replaced.
        void NodeJiggle(int k, bool viaTable, out float jx, out float jy, out float jz)
        {
            int i = act[k];
            Vector3 pv = jPos[i];
            float wx, wy, wz;
            if (!viaTable || !table.Eval(pv.x * 5f, pv.y * 5f, pv.z * 5f, out wx, out wy, out wz))
            {
                Vector3 jv = ValueNoise.Value4DVec(pv, jW, 5f);
                wx = jv.x; wy = jv.y; wz = jv.z;
            }
            Vector3 nv = jNrm[i];
            float wn = wx * nv.x + wy * nv.y + wz * nv.z;
            float wn6 = wn * 0.6f;
            float amp = actAmp[k];
            jx = ((wx - nv.x * wn) + nv.x * wn6) * amp;
            jy = ((wy - nv.y * wn) + nv.y * wn6) * amp;
            jz = ((wz - nv.z * wn) + nv.z * wn6) * amp;
        }

        // The old per-node form, with the Vector3 operators, for the self-check.
        Vector3 JiggleRef(int k)
        {
            int i = act[k];
            Vector3 jv = ValueNoise.Value4DVec(jPos[i], jW, 5f);
            Vector3 nv = jNrm[i];
            float wn = jv.x * nv.x + jv.y * nv.y + jv.z * nv.z;
            Vector3 tang = jv - nv * wn;
            Vector3 jig = tang + nv * (wn * 0.6f);
            return jig * actAmp[k];
        }

        // The self-check compares what the loop really added to the wave layer (its value
        // after minus before, node by node) with the old per-node form.
        Vector3[] waveBefore;

        void SnapshotWave(int cnt)
        {
            if (waveBefore == null || waveBefore.Length < cnt) waveBefore = new Vector3[cnt];
            for (int k = 0; k < cnt; k++) waveBefore[k] = jDw[act[k]];
        }

        void CheckJiggle(int cnt)
        {
            jiggleChecks++; jiggleSince = 0;
            int bad = 0; float largest = 0f;
            for (int k = 0; k < cnt; k++)
            {
                Vector3 got = jDw[act[k]] - waveBefore[k];
                Vector3 r = JiggleRef(k);
                float d = Mathf.Max(Mathf.Abs(got.x - r.x), Mathf.Max(Mathf.Abs(got.y - r.y), Mathf.Abs(got.z - r.z)));
                if (d > largest || float.IsNaN(d)) largest = d;
                if (d > 1e-6f || float.IsNaN(d)) bad++;
            }
            Report("organic jiggle noise", bad, cnt, largest, !useTable);
        }

        static void Report(string name, int bad, int n, float largest, bool live)
        {
            string msg = "[SoftBody] pass2 check '" + name + "': " + bad + " of " + n
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)"
                + (live ? " [live path in use]" : "");
            if (CheckLog != null) CheckLog(msg); else FieldDiag.Check(msg);
        }

        void Ensure(int n)
        {
            if (cachedN == n && soft != null) return;
            cachedN = n;
            soft = new float[n];
            offRaw = new Vector3[n];
            offSm = new Vector3[n];
        }

        public override void Describe(UiSchema schema)
        {
            const string sec = "Field - Organic";
            schema.AddSection(sec);

            schema.AddToggle(sec, "fx_organic_on", "Organic Squash", false, GetOn, SetOn);
            schema.Tooltip("fx_organic_on",
                "On: the painted flesh squashes and stretches like cartoon flesh as the body moves, even with "
                + "nothing touching it, and colliders dent it in a softer way. Off: no squash. While on, "
                + "Collision Strength and Collision Softness take over from the Field \u00b7 Contact settings "
                + "Intensity, Shape Smoothing, Spread, Contact Hardness and Lateral Flow.");

            schema.AddSlider(sec, "fx_sqintensity", "Squish Intensity", 0f, 2f, 1.2f, GetSq, SetSq);
            schema.Tooltip("fx_sqintensity",
                "How hard the flesh squashes along the way the body is moving, and bulges sideways. Higher: "
                + "stronger cartoon squash. Lower: calmer. 0 = no squash. It never squashes below 40 percent of "
                + "its size. A body that stands still shows nothing. Works together with: Velocity Influence "
                + "and Direction Influence, which scale it too.");

            schema.AddSlider(sec, "fx_dirinf", "Direction Influence", 0f, 1f, 0.7f, GetDir, SetDir);
            schema.Tooltip("fx_dirinf",
                "How much of the squash and stretch is actually applied. Higher: the full directional squash. "
                + "Lower: a weaker version. 0 = no squash at all. It scales the same movement as Squish "
                + "Intensity and Velocity Influence.");

            schema.AddSlider(sec, "fx_colstrength", "Collision Strength", 0f, 2f, 1.2f, GetColStr, SetColStr);
            schema.Tooltip("fx_colstrength",
                "How deep flesh gives way when a collider presses it while Organic Squash is on. It takes the "
                + "place of Intensity (Field \u00b7 Contact). Higher: deeper dent. 0 = colliders leave no dent. "
                + "Works together with: Stiffness, which cuts how much of this the flesh actually gives.");

            schema.AddSlider(sec, "fx_colsoftness", "Collision Softness", 0f, 1f, 0.55f, GetColSoft, SetColSoft);
            schema.Tooltip("fx_colsoftness",
                "How soft and wide the press-in feels while Organic Squash is on. Higher: a rounder, wider "
                + "dent, a wider ring around it and a little overlap allowed. Lower: a tight, firm dent. It "
                + "sets Shape Smoothing, Spread and Contact Hardness (Field \u00b7 Contact) for this effect.");

            schema.AddSlider(sec, "fx_stiffness01", "Stiffness", 0f, 1f, 0.6f, GetStiff, SetStiff);
            schema.Tooltip("fx_stiffness01",
                "How firm the flesh is under Organic Squash. Lower: soft fat that squashes and dents easily. "
                + "Higher: firmer, moves less. 1 = rigid: no squash, no dent and no jiggle from this effect. It "
                + "scales down Squish Intensity, Collision Strength and Jiggle.");

            schema.AddSlider(sec, "fx_velinf", "Velocity Influence", 0f, 1f, 1f, GetVel, SetVel);
            schema.Tooltip("fx_velinf",
                "How much her body speed feeds the squash. Higher: faster movement squashes more. Lower: "
                + "speed matters less. 0 = no squash from movement (colliders still dent the flesh). It "
                + "multiplies Squish Intensity.");

            schema.AddSlider(sec, "fx_orgjig", "Jiggle", 0f, 2f, 0.5f, GetJig, SetJig);
            schema.Tooltip("fx_orgjig",
                "A small shiver in flesh that was just struck, after a hit. Higher: more shiver. 0 = off. It "
                + "only appears near a contact and rides on shake energy. Works together with: Impact "
                + "Sensitivity (Field \u00b7 Impulse): that energy only exists with the Cartoon Flesh preset, or "
                + "when Ripple or Fat Jiggle is switched on.");
        }

        static float GetOn(SoftBodySuite.FieldRegion r) { return r.organicEnable; }
        static void SetOn(SoftBodySuite.FieldRegion r, float v) { r.organicEnable = v; }
        static float GetSq(SoftBodySuite.FieldRegion r) { return r.squishIntensity; }
        static void SetSq(SoftBodySuite.FieldRegion r, float v) { r.squishIntensity = v; }
        static float GetDir(SoftBodySuite.FieldRegion r) { return r.directionInfluence; }
        static void SetDir(SoftBodySuite.FieldRegion r, float v) { r.directionInfluence = v; }
        static float GetColStr(SoftBodySuite.FieldRegion r) { return r.collisionStrength; }
        static void SetColStr(SoftBodySuite.FieldRegion r, float v) { r.collisionStrength = v; }
        static float GetColSoft(SoftBodySuite.FieldRegion r) { return r.collisionSoftness; }
        static void SetColSoft(SoftBodySuite.FieldRegion r, float v) { r.collisionSoftness = v; }
        static float GetStiff(SoftBodySuite.FieldRegion r) { return r.stiffness01; }
        static void SetStiff(SoftBodySuite.FieldRegion r, float v) { r.stiffness01 = v; }
        static float GetVel(SoftBodySuite.FieldRegion r) { return r.velocityInfluence; }
        static void SetVel(SoftBodySuite.FieldRegion r, float v) { r.velocityInfluence = v; }
        static float GetJig(SoftBodySuite.FieldRegion r) { return r.organicJiggle; }
        static void SetJig(SoftBodySuite.FieldRegion r, float v) { r.organicJiggle = v; }
    }
}
