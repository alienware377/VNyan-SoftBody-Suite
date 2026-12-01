using UnityEngine;

namespace SoftBodySuite.Field
{
    // Waves travelling out from an impact, along the normal.
    //
    // Deliberate choice: distance is geodesic, not Euclidean.
    // A proximity query against the collider
    // gives a straight-line distance, which is
    // simply wrong around a curved body: a wave from a slap on the front of a
    // thigh reappears on the back at the same phase because the two are close
    // through the air. We have CageGeodesic, so the distance runs over the
    // surface.
    //
    // Mode 0: continuous sine train. The original, simpler mode.
    //
    // Mode 1: single-wave inverted Ricker, and the default.
    //          Reconstructed from a one-line description, with no existing wavelet,
    //          no Wave Width or Wave Range control,
    //          and no rising-edge latch to start from. What is
    //          implemented here is the documented retarded-time form, with the
    //          documented defaults (Amplitude 0.23, Frequency 8.0, Wave
    //          Speed 4.0, Decay 1.5, Smoothing 10, Wave Width 0.10, Range 0.5).
    //
    // In the documented form the static footprint is not playback-gated, only the wave
    // was, and we have no playback concept at all, so there is no gate here.
    public class RippleSource : FieldSource
    {
        public override string Id { get { return "ripple"; } }
        public override int Order { get { return 600; } }

        // per-event geodesic fields, owned here so the lifetime is ours: one
        // solve when the event is pushed, never again while it lives.
        float[][] evDist;
        int[] evNode;
        float[] evAge;
        int cachedN;
        bool warnedNoField;

        // For each event slot, the nodes its field reaches, sorted into BandBuckets bins by
        // distance (a counting sort, done once when the event starts). The ring only touches
        // the nodes whose distance is within a few widths of the front, so each frame visits
        // those bins instead of every node of the cage. Every node still goes through the
        // same tests as before; the bins only decide which ones are looked at.
        const int BandBuckets = 64;
        int[][] evOrder;       // node indices, bin by bin
        int[][] evBStart;      // BandBuckets + 1 offsets into evOrder
        float[] evInvBw;       // bins per metre
        bool[] evOdd;          // the field holds a negative or NaN distance: no bins, walk every node
        int[] bFill;
        // test hook: false walks every node, the old way
        internal static bool UseBands = true;

        public override bool IsActive(FieldContext ctx)
        {
            if (ctx == null || ctx.p == null) return false;
            if (ctx.p.rippleEnable < 0.5f) return false;
            if (ctx.p.rippleAmplitude <= 0f) return false;
            return true;
        }

        public override void Prepare(FieldContext ctx)
        {
            EnsureCache(ctx.n);
            if (ctx.geo == null) return;

            DeformField f = ctx.field;
            if (f == null || f.events == null) return;

            // solve exactly once per event, the frame it appears
            for (int s = 0; s < f.events.Length && s < DeformField.MaxEvents; s++)
            {
                FieldEvent e = f.events[s];
                if (!e.live) { evNode[s] = -1; continue; }
                bool fresh = (evNode[s] != e.originNode) || (e.age < evAge[s]);
                evAge[s] = e.age;
                if (!fresh) continue;

                float[] src = ctx.geo.SolveSingle(e.originNode);
                if (src == null) { evNode[s] = -1; continue; }
                // copied into our own slot: SolveSingle may hand back a shared
                // scratch buffer, and a cache that aliases one is not a cache.
                float[] dst = evDist[s];
                int n = Mathf.Min(src.Length, dst.Length);
                for (int i = 0; i < n; i++) dst[i] = src[i];
                for (int i = n; i < dst.Length; i++) dst[i] = CageGeodesic.Unreached;
                evNode[s] = e.originNode;
                BuildBands(s);
            }
        }

        public override void Write(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            f.Require(FieldPostFlags.WaveSmooth);
            // Not CorrectiveSmooth: that is exactly the gate that would eat the
            // crests wherever a hand is touching.

            if (p.rippleMode < 0.5f) WriteTrain(ctx, f);
            else WriteSingle(ctx, f);
        }

        // ---- mode 0: continuous sine train ----------------------------------
        void WriteTrain(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            // Solve it, do not just read it. ContactField is allocated by SetGraph and is
            // non-null and all-zero until somebody calls SolveMulti, and an all-zero distance
            // field puts every node at phase -t*spd: the whole cage pulsing in lockstep with no
            // travelling wave at all, and no warning, because the array was never null.
            float[] dist = (ctx.geo != null && ctx.field != null)
                ? ctx.geo.SolveMulti(ctx.field.seed, CageGeodesic.ContactSeedThreshold) : null;
            if (dist == null || !ctx.geo.ContactSeeded)
            {
                // Mode 0 measures from the contact.
                // With nothing touching, a sine train has no
                // origin to travel from: mode 1's per-event fields are what carries the
                // motion-only impulse.
                if (!warnedNoField)
                {
                    warnedNoField = true;
                    Debug.LogWarning("[SfxField] Ripple: no contact geodesic field this frame; the sine train has nothing to measure from. Mode 1 (single wave) does not need one.");
                }
                return;
            }

            int n = ctx.n;
            float[] ex = f.excite;
            float[] mask = ctx.mask;
            Vector3[] nrm = ctx.nrm;
            // ctx.rippleAmpM, not p.rippleAmplitude: the slider is a fraction of the
            // region's own radius by default and FieldProxy is where it becomes metres.
            float amp = ctx.rippleAmpM;
            float ws = Mathf.Max(ctx.waveScale, 1e-3f);
            float freq = p.rippleFrequency / ws;
            float spd = p.waveSpeedFx;
            float dec = p.rippleDecay / ws;
            float t = ctx.time;

            for (int i = 0; i < n; i++)
            {
                float e = ex[i];
                if (e <= 1e-5f) continue;
                float d = dist[i];
                if (d >= CageGeodesic.Unreached) continue;
                float phase = d * freq - t * spd;
                float att = Mathf.Exp(-d * dec);
                float wave = Mathf.Sin(phase) * amp * att * e * mask[i];
                if (wave == 0f) continue;
                f.AddDisp(i, nrm[i] * wave, FieldAcc.Wave);
            }
        }

        // ---- mode 1: single-wave inverted Ricker, in retarded time -----------
        // u = (waveSpeed*age - geoDist) / waveWidth
        // ricker = -(1 - 2u^2) * exp(-u^2)
        // Inverted because the leading edge of a real impact is a trough, not a
        // crest. The wavelet peaks at exactly 1 at u = 0, so Amplitude is metres.
        void WriteSingle(FieldContext ctx, DeformField f)
        {
            if (f.events == null) return;
            if (CheckDue(f))
            {
                int n = ctx.n;
                if (ckA == null || ckA.Length < n) { ckA = new Vector3[n]; ckB = new Vector3[n]; }
                System.Array.Clear(ckA, 0, n); System.Array.Clear(ckB, 0, n);
                WriteSingleInto(ctx, f, ckA, false);
                WriteSingleInto(ctx, f, ckB, true);
                CheckReport(n);
            }
            WriteSingleInto(ctx, f, f.dispWave, false);
        }

        // reference: true runs the walk as it was before the bins and the single exponential
        void WriteSingleInto(FieldContext ctx, DeformField f, Vector3[] dw, bool reference)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            float[] mask = ctx.mask;
            Vector3[] nrm = ctx.nrm;
            // ctx.rippleAmpM, not p.rippleAmplitude: the slider is a fraction of the
            // region's own radius by default and FieldProxy is where it becomes metres.
            float amp = ctx.rippleAmpM;
            float ws = Mathf.Max(ctx.waveScale, 1e-3f);
            float spd = p.waveSpeedFx * ws;                       // region sizes per second
            float dec = p.rippleDecay / ws;                       // falloff per region size
            float width = Mathf.Max(p.waveWidth * ws, 0.004f);    // ring thickness
            float range = Mathf.Max(p.waveRange * ws, 0.02f);     // how far it travels
            float invW = 1f / width;
            bool banded = UseBands && !reference && range < CageGeodesic.Unreached * 0.5f;

            for (int s = 0; s < f.events.Length && s < DeformField.MaxEvents; s++)
            {
                FieldEvent e = f.events[s];
                if (!e.live || evNode[s] < 0) continue;
                if (e.energy <= 1e-4f) continue;
                float[] dist = evDist[s];
                float front = spd * e.age;
                // once the crest has run past the far edge of its range the
                // event contributes nothing anywhere
                if (front - range > 3f * width) continue;

                float scale = amp * e.energy;
                // Bins only for ordinary data. A NaN front (age) or a field with a negative or
                // NaN distance goes through every node, as the plain loop always did.
                bool useBins = banded && !evOdd[s] && !float.IsNaN(front);
                // A node under a zero mask adds nothing, unless the wave itself is NaN or infinite:
                // then the plain loop adds a NaN there too, and so does this one.
                float fin = scale + dec + invW;
                bool skipZero = useBins && !float.IsNaN(fin) && !float.IsInfinity(fin);
                if (reference)
                {
                    for (int i = 0; i < n; i++)
                    {
                        float d = dist[i];
                        if (d > range) continue;
                        float u = (front - d) * invW;
                        if (u < -3f || u > 3f) continue;          // wavelet is dead past 3 sigma
                        float uu = u * u;
                        float ricker = -(1f - 2f * uu) * Mathf.Exp(-uu);
                        float w = ricker * scale * Mathf.Exp(-d * dec) * mask[i];
                        if (w == 0f) continue;
                        dw[i] += nrm[i] * w;
                    }
                    continue;
                }

                // The bins that can hold a node with |u| <= 3 and d <= range. The window is
                // a little wider than the test below, so a rounding error can never drop a
                // node; the exact tests then run on whatever the bins hand over.
                int k0 = 0, k1 = n;
                int[] ord = null;
                if (useBins)
                {
                    float pad = 0.02f * width + 1e-5f;
                    float dLo = front - 3f * width - pad;
                    float dHi = front + 3f * width + pad;
                    if (dHi > range) dHi = range;
                    if (dHi < 0f) continue;
                    if (dLo < 0f) dLo = 0f;
                    float ib = evInvBw[s];
                    int b0 = Bin(dLo, ib);
                    int b1 = Bin(dHi, ib);
                    ord = evOrder[s];
                    int[] bs = evBStart[s];
                    k0 = bs[b0]; k1 = bs[b1 + 1];
                }
                for (int q = k0; q < k1; q++)
                {
                    int i = useBins ? ord[q] : q;
                    float m = mask[i];
                    if (skipZero && m == 0f) continue;
                    float d = dist[i];
                    if (d > range) continue;
                    float u = (front - d) * invW;
                    if (u < -3f || u > 3f) continue;          // wavelet is dead past 3 sigma
                    float uu = u * u;
                    // one exponential for the wavelet and the fade together
                    float w = -(1f - 2f * uu) * Mathf.Exp(-uu - d * dec) * scale * m;
                    if (w == 0f) continue;
                    Vector3 nv = nrm[i];
                    Vector3 cur = dw[i];
                    dw[i] = new Vector3(cur.x + nv.x * w, cur.y + nv.y * w, cur.z + nv.z * w);
                }
            }
        }

        // Sorts the nodes the slot's field reaches into distance bins. Two passes over the
        // nodes, no allocation.
        void BuildBands(int s)
        {
            float[] d = evDist[s];
            int n = d.Length;
            int[] bs = evBStart[s];
            float maxD = 0f;
            bool odd = false;
            for (int i = 0; i < n; i++)
            {
                float v = d[i];
                if (!(v >= 0f)) odd = true;   // negative or NaN
                if (v < CageGeodesic.Unreached && v > maxD) maxD = v;
            }
            evOdd[s] = odd;
            if (odd) return;
            float ib = maxD > 0f ? BandBuckets / maxD : 1f;
            evInvBw[s] = ib;
            System.Array.Clear(bs, 0, bs.Length);
            for (int i = 0; i < n; i++)
            {
                float v = d[i];
                if (!(v < CageGeodesic.Unreached)) continue;
                int b = Bin(v, ib);
                bs[b + 1]++;
            }
            for (int b = 0; b < BandBuckets; b++) bs[b + 1] += bs[b];
            for (int b = 0; b < BandBuckets; b++) bFill[b] = bs[b];
            int[] ord = evOrder[s];
            for (int i = 0; i < n; i++)
            {
                float v = d[i];
                if (!(v < CageGeodesic.Unreached)) continue;
                int b = Bin(v, ib);
                ord[bFill[b]++] = i;
            }
        }

        // The bin of a distance: monotone in x, clamped to the table, and never an invalid
        // index whatever x is (a plain (int) cast of a huge or NaN float is undefined).
        static int Bin(float x, float ib)
        {
            float t = x * ib;
            if (!(t < BandBuckets - 1)) return BandBuckets - 1;
            if (t < 0f) return 0;
            return (int)t;
        }

        // ---- self-check: the wave walk as it was against the one in use, each into its own
        // empty buffer, on the same events. Due on the third frame with a live wave and then
        // every 600th, the first 8 times.
        static int rippleChecks, rippleSince;
        // per thread: each Field mesh solves on its own thread, and two checks must not share buffers
        [System.ThreadStatic] static Vector3[] ckA;
        [System.ThreadStatic] static Vector3[] ckB;

        static bool CheckDue(DeformField f)
        {
            if (rippleChecks >= 8) return false;
            bool live = false;
            for (int s = 0; s < f.events.Length && s < DeformField.MaxEvents; s++)
                if (f.events[s].live && f.events[s].energy > 1e-4f) { live = true; break; }
            if (!live) return false;
            return ++rippleSince >= (rippleChecks == 0 ? 3 : 600);
        }

        static void CheckReport(int n)
        {
            rippleSince = 0; rippleChecks++;
            int bad = 0; float largest = 0f;
            for (int i = 0; i < n; i++)
            {
                bool d = Gap(ckA[i].x, ckB[i].x, ref largest) | Gap(ckA[i].y, ckB[i].y, ref largest)
                       | Gap(ckA[i].z, ckB[i].z, ref largest);
                if (d) bad++;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field ripple wave': " + bad + " of " + n
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            if (rippleChecks >= 8) { ckA = null; ckB = null; }
        }

        static bool Gap(float a, float b, ref float largest)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return false;
            float d = Mathf.Abs(a - b);
            if (float.IsNaN(d)) d = float.PositiveInfinity;
            if (d > largest) largest = d;
            return true;
        }

        void EnsureCache(int n)
        {
            if (cachedN == n && evDist != null) return;
            cachedN = n;
            evDist = new float[DeformField.MaxEvents][];
            evNode = new int[DeformField.MaxEvents];
            evAge = new float[DeformField.MaxEvents];
            evOrder = new int[DeformField.MaxEvents][];
            evBStart = new int[DeformField.MaxEvents][];
            evInvBw = new float[DeformField.MaxEvents];
            evOdd = new bool[DeformField.MaxEvents];
            bFill = new int[BandBuckets];
            for (int s = 0; s < DeformField.MaxEvents; s++)
            {
                evDist[s] = new float[n];
                evOrder[s] = new int[n];
                evBStart[s] = new int[BandBuckets + 1];
                evNode[s] = -1;
                evAge[s] = 0f;
            }
        }

        public override void Reset()
        {
            if (evNode != null)
                for (int s = 0; s < evNode.Length; s++) { evNode[s] = -1; evAge[s] = 0f; }
        }

        public override void Describe(UiSchema schema)
        {
            const string sec = "Field - Ripple";
            schema.AddSection(sec);

            schema.AddToggle(sec, "fx_ripple_on", "Ripple", false, GetOn, SetOn);
            schema.Tooltip("fx_ripple_on",
                "On: a touch or a jolt sends waves across the skin from where it starts. Off: no waves. Needs "
                + "Amplitude above 0 and at least one start switched on below. Works together with: Impact "
                + "Sensitivity and Motion Sensitivity (Field \u00b7 Impulse), which set how strong the waves are.");

            schema.AddToggle(sec, "fx_rip_outer", "Start: outermost point (on a jolt)", true, GetOuter, SetOuter);
            schema.Tooltip("fx_rip_outer",
                "On: when she jolts or stops, a wave starts at the outermost point of the flesh, on the side "
                + "it swings toward, and runs across. Off: jolts start no wave from there. Works together with: "
                + "Motion Sensitivity (Field \u00b7 Impulse): it does nothing while that is 0.");
            schema.AddToggle(sec, "fx_rip_touch", "Start: where it's touched", true, GetTouch, SetTouch);
            schema.Tooltip("fx_rip_touch",
                "On: the moment a collider first touches the flesh, a wave starts at the touch point. Off: "
                + "touching starts no wave. The wave is stronger with a faster touch. Works together with: "
                + "Impact Sensitivity (Field \u00b7 Impulse): at 0 no wave starts.");
            schema.AddToggle(sec, "fx_rip_nip", "Start: nipples (auto-detect)", false, GetNip, SetNip);
            schema.Tooltip("fx_rip_nip",
                "On: waves also start at the nipples, on a jolt or a touch. They are found from the breast "
                + "bones, or from the shape when there are none. Pink dots show where they landed while picking "
                + "or while colliders are shown. Off: no start there.");
            schema.AddToggle(sec, "fx_rip_pick", "Start: my picked points", false, GetPick, SetPick);
            schema.Tooltip("fx_rip_pick",
                "On: waves also start at the points you picked with the pick button below, on a jolt or a "
                + "touch. Off: picked points are kept but not used. Needs at least one picked point.");
            schema.AddButton(sec, "fx_ripplepick", "Pick ripple points (click the body)");
            schema.Tooltip("fx_ripplepick",
                "Press, then click the body to add a wave start point, up to 6 per region. Click a dot again "
                + "to remove it. Press again when done. Paint mode switches off while picking, and the Field "
                + "stage must be on for the mesh. Cyan dots are yours, pink dots are the found nipples.");
            schema.AddButton(sec, "fx_rippleclear", "Clear picked points (this region)");
            schema.Tooltip("fx_rippleclear",
                "Removes every picked ripple point from the selected region. The points only start waves "
                + "while Start: my picked points is on.");

            schema.AddSlider(sec, "fx_ripplemode", "Wave Mode", 0f, 1f, 1f, GetMode, SetMode)
                  .wholeNumbers = true;
            schema.Tooltip("fx_ripplemode",
                "0 = a steady stream of waves while something touches the flesh. 1 = one expanding ring per "
                + "hit, which is what a slap looks like. Frequency only works in mode 0, and Wave Width and "
                + "Wave Range only in mode 1.");

            schema.AddSlider(sec, "fx_rippleamp", "Amplitude", 0f, 5f, 0.23f, GetAmp, SetAmp);
            schema.Tooltip("fx_rippleamp",
                "How tall the waves are, as a fraction of the painted region's radius. 0.23 is a bit under a "
                + "quarter, about 2 cm on a region with a 10 cm radius. Higher: bigger waves. 0 = no waves. Too "
                + "high: the skin folds through itself. Works together with: Impact Sensitivity (Field \u00b7 "
                + "Impulse), which scales every wave.");

            schema.AddSlider(sec, "fx_ripplefreq", "Frequency", 0f, 100f, 8f, GetFreq, SetFreq);
            schema.Tooltip("fx_ripplefreq",
                "Wave Mode 0 only: how many waves fit along the skin. Higher: tighter, closer waves. Lower: "
                + "wide, lazy waves. 0 = the whole region pulses together instead of rippling. Does nothing in "
                + "Wave Mode 1.");

            schema.AddSlider(sec, "fx_ripplespeed", "Wave Speed", -20f, 20f, 3f, GetSpeed, SetSpeed);
            schema.Tooltip("fx_ripplespeed",
                "How fast the wave crosses the flesh, in region sizes per second. 3 crosses the region in "
                + "under a second. Much faster looks like the whole region pulsing. In Wave Mode 1, 0 or below "
                + "shows no travelling wave. In Wave Mode 0 it is how fast the pattern slides, and below 0 it "
                + "runs inward.");

            schema.AddSlider(sec, "fx_rippledecay", "Decay", 0f, 10f, 0.8f, GetDecay, SetDecay);
            schema.Tooltip("fx_rippledecay",
                "How fast the wave fades as it travels. Higher: it dies out close to where it started. Lower: "
                + "it reaches the far side. 0 = no fading. Measured per region size, so big and small regions "
                + "behave alike.");

            schema.AddSlider(sec, "fx_wavewidth", "Wave Width", 0.02f, 0.5f, 0.10f, GetWidth, SetWidth);
            schema.Tooltip("fx_wavewidth",
                "Wave Mode 1 only: how thick the travelling ring is, as a fraction of the painted region's "
                + "size. Smaller: a thin, sharp ring. Larger: a broad, soft swell. Does nothing in Wave Mode 0.");

            schema.AddSlider(sec, "fx_waverange", "Wave Range", 0.05f, 4f, 2.2f, GetRange, SetRange);
            schema.Tooltip("fx_waverange",
                "Wave Mode 1 only: how far the ring travels before it stops, as a multiple of the region's "
                + "radius. About 2 reaches the opposite side. Lower: the wave stops short. Does nothing in Wave "
                + "Mode 0.");

            schema.AddSlider(sec, "fx_dentdepth", "Dent Depth", 0f, 2f, 1f, GetDent, SetDent);
            schema.Tooltip("fx_dentdepth",
                "How deep the press-in dent is, for every effect except Penetration. Higher: deeper dents. "
                + "Lower: shallower. 0 = no dent. It sits in this section but acts everywhere: in the Ripple "
                + "and Fat Jiggle looks it is the only dent control, elsewhere it scales Intensity (Field "
                + "\u00b7 Contact).");

            schema.AddSlider(sec, "fx_ripplesm", "Smoothing", 0f, 10f, 10f, GetSm, SetSm);
            schema.Tooltip("fx_ripplesm",
                "Smooths the waves only, not the dent. Higher: soft, rounded waves. Lower: crisp, but can "
                + "look jagged. 0 = unsmoothed. Works together with: Smoothing (Field \u00b7 Fat Jiggle): one pass "
                + "is shared, and the larger of the two values that are switched on is used for both.");
        }

        static float GetOuter(SoftBodySuite.FieldRegion r) { return r.rippleFromOuter; }
        static void SetOuter(SoftBodySuite.FieldRegion r, float v) { r.rippleFromOuter = v; }
        static float GetTouch(SoftBodySuite.FieldRegion r) { return r.rippleFromTouch; }
        static void SetTouch(SoftBodySuite.FieldRegion r, float v) { r.rippleFromTouch = v; }
        static float GetNip(SoftBodySuite.FieldRegion r) { return r.rippleFromNipples; }
        static void SetNip(SoftBodySuite.FieldRegion r, float v) { r.rippleFromNipples = v; }
        static float GetPick(SoftBodySuite.FieldRegion r) { return r.rippleFromPicked; }
        static void SetPick(SoftBodySuite.FieldRegion r, float v) { r.rippleFromPicked = v; }
        static float GetOn(SoftBodySuite.FieldRegion r) { return r.rippleEnable; }
        static void SetOn(SoftBodySuite.FieldRegion r, float v) { r.rippleEnable = v; }
        static float GetMode(SoftBodySuite.FieldRegion r) { return r.rippleMode; }
        static void SetMode(SoftBodySuite.FieldRegion r, float v) { r.rippleMode = v; }
        static float GetAmp(SoftBodySuite.FieldRegion r) { return r.rippleAmplitude; }
        static void SetAmp(SoftBodySuite.FieldRegion r, float v) { r.rippleAmplitude = v; }
        static float GetFreq(SoftBodySuite.FieldRegion r) { return r.rippleFrequency; }
        static void SetFreq(SoftBodySuite.FieldRegion r, float v) { r.rippleFrequency = v; }
        static float GetSpeed(SoftBodySuite.FieldRegion r) { return r.waveSpeedFx; }
        static void SetSpeed(SoftBodySuite.FieldRegion r, float v) { r.waveSpeedFx = v; }
        static float GetDecay(SoftBodySuite.FieldRegion r) { return r.rippleDecay; }
        static void SetDecay(SoftBodySuite.FieldRegion r, float v) { r.rippleDecay = v; }
        static float GetWidth(SoftBodySuite.FieldRegion r) { return r.waveWidth; }
        static void SetWidth(SoftBodySuite.FieldRegion r, float v) { r.waveWidth = v; }
        static float GetRange(SoftBodySuite.FieldRegion r) { return r.waveRange; }
        static void SetRange(SoftBodySuite.FieldRegion r, float v) { r.waveRange = v; }
        // Note for the integrator: dentDepth must scale ContactSource's conform
        // contribution. Ripple owns the slider (it is a ripple-family control)
        // but must not re-implement the conform, and it cannot scale
        // f.dispContact here because by Order 600 that accumulator also holds
        // Inflate, Organic and Penetration. One line in ContactSource.Write.
        static float GetDent(SoftBodySuite.FieldRegion r) { return r.dentDepth; }
        static void SetDent(SoftBodySuite.FieldRegion r, float v) { r.dentDepth = v; }
        static float GetSm(SoftBodySuite.FieldRegion r) { return r.rippleSmoothing; }
        static void SetSm(SoftBodySuite.FieldRegion r, float v) { r.rippleSmoothing = v; }
    }
}
