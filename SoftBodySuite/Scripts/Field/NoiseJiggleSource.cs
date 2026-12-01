using UnityEngine;

namespace SoftBodySuite.Field
{
    // Fat jiggle: 4D noise shaking the flesh, gated by the same excitation
    // envelope MotionExciter writes and attenuated over the same geodesic field
    // Ripple reads. That sharing is the whole point of the field architecture:
    // this file is short because the two expensive things it needs already exist.
    //
    // The one substitution is the noise
    // itself: 4D Perlin noise is replaced by ValueNoise, which is RMS-matched
    // rather than range-matched (see ValueNoise.cs for why).
    //
    // By design the sustained-contact case produces no tremor: a still hand
    // pressing gives a footprint and nothing else, because the envelope only
    // charges on relative speed.
    public class NoiseJiggleSource : FieldSource
    {
        public override string Id { get { return "fatjiggle"; } }
        public override int Order { get { return 700; } }

        bool warnedNoField;

        // per-frame work lists and settings, kept on the source so the pool's chunk
        // delegate is made once and the frame allocates nothing
        int[] act;             // nodes that shake this frame
        float[] actAmp;        // their amplitude in metres
        readonly VecNoiseTable table = new VecNoiseTable();
        bool useTable;
        Vector3[] fPos, fNrm, fDw;
        float fW, fScale, fLat, fNor;
        readonly System.Action<int, int> chunkBody;
        int checksDone;

        // the self-check writes through here when set (a test harness has no Unity log)
        internal static System.Action<string> CheckLog = null;
        internal static int ParMinTable = 2048;

        public NoiseJiggleSource()
        {
            chunkBody = Chunk;
        }

        public override bool IsActive(FieldContext ctx)
        {
            if (ctx == null || ctx.p == null) return false;
            if (ctx.p.jiggleEnable < 0.5f) return false;
            if (ctx.p.wobbleAmplitude <= 0f) return false;
            return true;
        }

        public override void Prepare(FieldContext ctx)
        {
            // nothing to prepare: the envelope and the distance field are shared
        }

        public override void Write(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            f.Require(FieldPostFlags.WaveSmooth);

            // Solve it, do not just read it. ContactField is allocated by SetGraph and is
            // non-null and all-ZERO until somebody calls SolveMulti, and exp(-0*decay) is 1,
            // so reading it raw made Wobble Decay a dead slider and gave every node full
            // amplitude no matter how far from the impact it was.
            float[] dist = (ctx.geo != null && ctx.field != null)
                ? ctx.geo.SolveMulti(ctx.field.seed, CageGeodesic.ContactSeedThreshold) : null;
            // With nothing touching, the envelope was charged by MotionExciter's motion path:
            // an extra beyond contact, and whole-mass lag shakes the painted region
            // evenly rather than radiating from a point. So no anchor means no falloff, not no
            // jiggle. Only a real contact gives Wobble Decay something to decay from.
            bool anchored = dist != null && ctx.geo.ContactSeeded;
            if (dist == null)
            {
                if (!warnedNoField)
                {
                    warnedNoField = true;
                    Debug.LogWarning("[SfxField] Fat Jiggle: no cage geodesic graph; the spatial falloff has nothing to measure from.");
                }
                return;
            }

            int n = ctx.n;
            Vector3[] pos = ctx.pos;
            float[] mask = ctx.mask;
            float[] ex = f.excite;

            float w = ctx.time * p.wobbleSpeed;
            float scale = p.wobbleScale;
            float dec = p.wobbleDecay / Mathf.Max(ctx.waveScale, 1e-3f);   // per region size
            // ctx.wobbleAmpM, not p.wobbleAmplitude: the slider is a fraction of the
            // region's own radius by default and FieldProxy is where it becomes metres.
            float baseAmp = ctx.wobbleAmpM;

            // Which nodes shake at all, and by how much. The gates and the amplitude do
            // not depend on the noise, so they are settled first: a node that is gated out
            // or ends up with zero amplitude never touches the noise. The box of scaled
            // positions of the nodes that remain tells the noise table how much lattice
            // there is to hash.
            if (act == null || act.Length < n) { act = new int[n]; actAmp = new float[n]; }
            int cnt = 0;
            float minx = float.MaxValue, miny = float.MaxValue, minz = float.MaxValue;
            float maxx = float.MinValue, maxy = float.MinValue, maxz = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                float e = ex[i];
                if (e <= 1e-5f) continue;
                float m = mask[i];
                if (m <= 0f) continue;
                float att = 1f;
                if (anchored)
                {
                    float d = dist[i];
                    if (d >= CageGeodesic.Unreached) continue;   // other side of a cage island
                    att = Mathf.Exp(-d * dec);
                }
                float amp = baseAmp * att * m * e;
                if (amp == 0f) continue;
                act[cnt] = i; actAmp[cnt] = amp; cnt++;
                float x = pos[i].x * scale, y = pos[i].y * scale, z = pos[i].z * scale;
                if (x < minx) minx = x;
                if (x > maxx) maxx = x;
                if (y < miny) miny = y;
                if (y > maxy) maxy = y;
                if (z < minz) minz = z;
                if (z > maxz) maxz = z;
            }
            if (cnt == 0) return;

            fPos = pos; fNrm = ctx.nrm; fDw = f.dispWave;
            fW = w; fScale = scale; fLat = p.lateralMotion; fNor = p.normalMotion;

            // One hash of a lattice point serves every node around it, and within a frame
            // every node shares w, so the corner values are hashed and blended over w once
            // (see VecNoiseTable). Live evaluation is 96 hashes a node; the table is a few
            // hundred hashes for the whole region. If the region spans so many lattice
            // cells that the table would cost about as much as evaluating live (a huge
            // region or a very high Wobble Scale), keep the live path.
            int pts = VecNoiseTable.Estimate(minx, miny, minz, maxx, maxy, maxz);
            useTable = pts >= 0 && (long)pts * 2 <= (long)cnt * 40
                && table.Build(w, scale, minx, miny, minz, maxx, maxy, maxz);

            // Every node writes only its own wave slot, so the loop may be spread over the
            // worker pool. With the table a node is about 0.1 us, so the hand-off only pays
            // from a couple of thousand nodes (ParMinTable); the live fallback keeps the old
            // 4096 bar. Inside a pool chunk ParallelLoop runs it serially anyway.
            int parMin = useTable ? ParMinTable : 4096;
            if (cnt >= parMin) ParallelLoop.For(cnt, parMin, chunkBody);
            else Chunk(0, cnt);

            if (checksDone < 6) CheckAgainstLive(cnt);
        }

        // nodes act[lo..hi): the noise, split into surface-tangent and normal parts, added
        // to the wave layer
        void Chunk(int lo, int hi)
        {
            int[] a = act; float[] ap = actAmp;
            Vector3[] pos = fPos, nrm = fNrm, dw = fDw;
            float sc = fScale, lat = fLat, nor = fNor;
            VecNoiseTable tb = table;
            bool tab = useTable;
            for (int k = lo; k < hi; k++)
            {
                int i = a[k];
                float wx, wy, wz;
                // the table path inline (same arithmetic as NodeJiggle): one call fewer a node
                if (!tab || !tb.Eval(pos[i].x * sc, pos[i].y * sc, pos[i].z * sc, out wx, out wy, out wz))
                {
                    float jx, jy, jz;
                    NodeJiggle(k, tab, out jx, out jy, out jz);
                    Vector3 d0 = dw[i];
                    d0.x += jx; d0.y += jy; d0.z += jz;
                    dw[i] = d0;
                    continue;
                }
                float nx = nrm[i].x, ny = nrm[i].y, nz = nrm[i].z;
                float wn = wx * nx + wy * ny + wz * nz;
                float nn = wn * nor;
                float amp = ap[k];
                Vector3 dwi = dw[i];
                dwi.x += ((wx - nx * wn) * lat + nx * nn) * amp;
                dwi.y += ((wy - ny * wn) * lat + ny * nn) * amp;
                dwi.z += ((wz - nz * wn) * lat + nz * nn) * amp;
                dw[i] = dwi;
            }
        }

        // One node's contribution to the wave layer; returns the node's index. viaTable =
        // false is the old path, one Value4DVec call per node, kept for the self-check and
        // as the fallback. The vector arithmetic is spelled out per component (the same
        // operations in the same order as the Vector3 operators, so the same bits): Mono
        // does not inline those operators.
        int NodeJiggle(int k, bool viaTable, out float jx, out float jy, out float jz)
        {
            int i = act[k];
            Vector3 pv = fPos[i];
            float wx, wy, wz;
            if (!viaTable || !table.Eval(pv.x * fScale, pv.y * fScale, pv.z * fScale, out wx, out wy, out wz))
            {
                Vector3 wob = ValueNoise.Value4DVec(pv, fW, fScale);
                wx = wob.x; wy = wob.y; wz = wob.z;
            }
            Vector3 nv = fNrm[i];
            float wn = wx * nv.x + wy * nv.y + wz * nv.z;
            float nn = wn * fNor;
            float amp = actAmp[k];
            jx = ((wx - nv.x * wn) * fLat + nv.x * nn) * amp;
            jy = ((wy - nv.y * wn) * fLat + nv.y * nn) * amp;
            jz = ((wz - nv.z * wn) * fLat + nv.z * nn) * amp;
            return i;
        }

        // The first few frames that have anything to shake: every node's contribution from
        // the table against the same node evaluated live.
        void CheckAgainstLive(int cnt)
        {
            checksDone++;
            int bad = 0;
            float largest = 0f;
            for (int k = 0; k < cnt; k++)
            {
                float ax, ay, az, bx, by, bz;
                NodeJiggle(k, useTable, out ax, out ay, out az);
                NodeJiggle(k, false, out bx, out by, out bz);
                float d = Mathf.Max(Mathf.Abs(ax - bx), Mathf.Max(Mathf.Abs(ay - by), Mathf.Abs(az - bz)));
                if (d > largest || float.IsNaN(d)) largest = d;
                if (d > 1e-6f || float.IsNaN(d)) bad++;
            }
            string msg = "[SoftBody] pass2 check 'fat jiggle noise': " + bad + " of " + cnt
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)"
                + (useTable ? "" : " [live path in use]");
            if (CheckLog != null) CheckLog(msg); else FieldDiag.Check(msg);
        }

        public override void Describe(UiSchema schema)
        {
            const string sec = "Field - Fat Jiggle";
            schema.AddSection(sec);

            schema.AddToggle(sec, "fx_jiggle_on", "Fat Jiggle", false, GetOn, SetOn);
            schema.Tooltip("fx_jiggle_on",
                "On: after a hit or jolt the flesh shakes like soft fat, then settles back. Off: no shake. "
                + "Needs Amplitude above 0. Works together with: Impact Sensitivity and Motion Sensitivity "
                + "(Field \u00b7 Impulse): no shake energy means no shake.");

            schema.AddSlider(sec, "fx_wobamp", "Amplitude", 0f, 2f, 0.06f, GetAmp, SetAmp);
            schema.Tooltip("fx_wobamp",
                "How far the flesh shakes, as a fraction of the painted region's radius. 0.06 is already "
                + "generous, about 6 mm on a region with a 10 cm radius. Higher: bigger shake. 0 = no shake. "
                + "Too high: the skin folds through itself.");

            schema.AddSlider(sec, "fx_wobscale", "Wobble Scale", 0.1f, 20f, 2.2f, GetScale, SetScale);
            schema.Tooltip("fx_wobscale",
                "How big the wobbling lumps are. Lower: a few large masses swaying together. Higher: fine, "
                + "busy shivering. Too high: it looks like fizz or noise.");

            schema.AddSlider(sec, "fx_wobspeed", "Wobble Speed", 0f, 20f, 2.5f, GetSpeed, SetSpeed);
            schema.Tooltip("fx_wobspeed",
                "How fast the shaking pattern changes. Higher: quick, nervous churning. Lower: a slow, lazy "
                + "sway. 0 = the pattern freezes in one shape and only fades away.");

            schema.AddSlider(sec, "fx_latmotion", "Lateral Motion", 0f, 2f, 1.2f, GetLat, SetLat);
            schema.Tooltip("fx_latmotion",
                "How much the flesh slides sideways along the skin while it shakes. Higher: more sloshing "
                + "across the surface. 0 = no sideways slosh. With Normal Motion also at 0 there is no visible "
                + "shake.");

            schema.AddSlider(sec, "fx_nrmmotion", "Normal Motion", 0f, 2f, 0.5f, GetNrm, SetNrm);
            schema.Tooltip("fx_nrmmotion",
                "How much the flesh pumps in and out while it shakes. Higher: more in and out. 0 = no in and "
                + "out. With Lateral Motion also at 0 there is no visible shake.");

            schema.AddSlider(sec, "fx_wobdecay", "Decay", 0f, 20f, 1f, GetDecay, SetDecay);
            schema.Tooltip("fx_wobdecay",
                "How quickly the shake fades with distance from the touch spot, per region size. Higher: only "
                + "flesh near the touch shakes. Lower: the whole region shakes. 0 = the same everywhere. With "
                + "no touch, only a jolt, it does nothing and the region shakes evenly.");

            schema.AddSlider(sec, "fx_wobsm", "Smoothing", 0f, 10f, 3f, GetSm, SetSm);
            schema.Tooltip("fx_wobsm",
                "Smooths the shaking. Higher: softer, rounder movement. Lower: sharper, can look spiky. 0 = "
                + "unsmoothed. Works together with: Smoothing (Field \u00b7 Ripple): one pass is shared, and the "
                + "larger of the two values that are switched on is used for both.");
        }

        static float GetOn(SoftBodySuite.FieldRegion r) { return r.jiggleEnable; }
        static void SetOn(SoftBodySuite.FieldRegion r, float v) { r.jiggleEnable = v; }
        static float GetAmp(SoftBodySuite.FieldRegion r) { return r.wobbleAmplitude; }
        static void SetAmp(SoftBodySuite.FieldRegion r, float v) { r.wobbleAmplitude = v; }
        static float GetScale(SoftBodySuite.FieldRegion r) { return r.wobbleScale; }
        static void SetScale(SoftBodySuite.FieldRegion r, float v) { r.wobbleScale = v; }
        static float GetSpeed(SoftBodySuite.FieldRegion r) { return r.wobbleSpeed; }
        static void SetSpeed(SoftBodySuite.FieldRegion r, float v) { r.wobbleSpeed = v; }
        static float GetLat(SoftBodySuite.FieldRegion r) { return r.lateralMotion; }
        static void SetLat(SoftBodySuite.FieldRegion r, float v) { r.lateralMotion = v; }
        static float GetNrm(SoftBodySuite.FieldRegion r) { return r.normalMotion; }
        static void SetNrm(SoftBodySuite.FieldRegion r, float v) { r.normalMotion = v; }
        static float GetDecay(SoftBodySuite.FieldRegion r) { return r.wobbleDecay; }
        static void SetDecay(SoftBodySuite.FieldRegion r, float v) { r.wobbleDecay = v; }
        static float GetSm(SoftBodySuite.FieldRegion r) { return r.wobbleSmoothing; }
        static void SetSm(SoftBodySuite.FieldRegion r, float v) { r.wobbleSmoothing = v; }
    }
}
