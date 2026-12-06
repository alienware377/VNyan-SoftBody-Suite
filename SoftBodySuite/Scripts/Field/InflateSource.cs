using UnityEngine;

namespace SoftBodySuite.Field
{
    // Internal pressure (the "Squish & Inflate" tail). Order 200,
    // so it runs on the halo ContactSource has already written. It inflates away from the
    // contact: the flesh the collider is not touching bulges out because the squashed part
    // has to go somewhere, with a ring weight that keeps a little of the swell just outside
    // the contact edge.
    //
    // Domain fix
    // ----------
    // The pressure is defined as the mean of d_cap over the
    // whole input geometry (the entire mesh, painted or not). Our cage only covers
    // the paint, so the same mean is computed over a much smaller, entirely-contacted
    // population and comes out far larger. This is the one unratioed statistic in the whole
    // field, and leaving it unratioed makes Soft Balloon inflate roughly by the
    // paint-coverage factor too hard.
    //
    // The conversion is the area ratio cageArea / renderArea. Note that the mean itself
    // is vertex-count weighted, not area weighted, and a VRM's vertex
    // density is wildly non-uniform (a dense face, a sparse thigh), so a vertex-count ratio
    // and an area ratio give different numbers on a real avatar. The area ratio is the
    // physically meaningful one, so it is the one used; the discrepancy is logged at
    // first use rather than buried.
    public class InflateSource : FieldSource
    {
        public override string Id { get { return "inflate"; } }
        public override int Order { get { return 200; } }

        float pressure;
        bool loggedRatio;

        public override bool IsActive(FieldContext ctx)
        {
            if (ctx == null || ctx.p == null) return false;
            return ctx.p.inflateEnable > 0.5f && ctx.p.inflatePressure > 0.0001f;
        }

        public override void Reset() { loggedRatio = false; pressure = 0f; }

        // Nothing here, on purpose.
        // The pressure statistic is the mean of f.seed, and f.seed does not exist yet at
        // Prepare time: DeformField.BeginFrame zeroes it every frame and ContactSource is
        // the only writer, filling it in its write (ContactSource.cs:156), not its Prepare.
        // FieldRegistry runs every Prepare before any Write, so a mean taken here was a mean
        // of a freshly-cleared array: exactly 0, every frame, forever, which zeroed pressure
        // and made Write return on its first line. The source was structurally inert:
        // no parameter value could ever have switched it on.
        // The mean now happens at the top of Write, where Order 200 > 100 guarantees
        // ContactSource.Write has already filled the seed.
        public override void Prepare(FieldContext ctx) { }

        public override void Write(FieldContext ctx, DeformField f)
        {
            int n = ctx.n;
            if (n <= 0) { pressure = 0f; return; }

            // ---- pressure ----
            // Mean of d_cap over every point, times Inflate Pressure, times a literal 8.
            // d_cap is LENGTH(seed) and f.seed is exactly that.
            float acc = 0f;
            for (int i = 0; i < n; i++) acc += f.seed[i];
            float meanD = acc / n;

            // A zero renderArea means FieldProxy has not measured the render mesh yet; fall
            // back to 1 rather than dividing by the epsilon, which would inflate by ~1e6.
            float ratio = (f.cageArea > 0f && f.renderArea > 1e-6f) ? f.cageArea / f.renderArea : 1f;
            pressure = meanD * ratio * ctx.p.inflatePressure * 8f;   // the 8 is literal

            if (!loggedRatio)
            {
                loggedRatio = true;
                Debug.Log(string.Concat("[SfxField] Field/Inflate: cage/render area ratio ",
                    ratio.ToString("0.0000"), "  (cage ", f.cageArea.ToString("0.00000"),
                    " m2, render ", f.renderArea.ToString("0.00000"),
                    " m2); pressure is scaled by this so it matches a mean taken over the whole mesh."));
            }

            if (pressure <= 0f) return;
            float[] mask = ctx.mask;
            Vector3[] nrm = ctx.nrm;
            Vector3[] dc = f.dispContact;
            float[] hl = f.halo;
            float press = pressure;

            bool chk = checksDone < 8 && (workFrames++ % 600) == 0;
            if (chk)
            {
                if (chkSnap == null || chkSnap.Length != n) chkSnap = new Vector3[n];
                System.Array.Copy(dc, chkSnap, n);
            }

            // Most nodes are far from the dent (halo exactly 0): there the swell is
            // pressure * 0.25 * mask, the same numbers the general line gives, with the
            // min/min/mul chain left out. The vector is added per component (the Vector3
            // operators are calls on Mono).
            float calm = press * 0.25f;
            for (int i = 0; i < n; i++)
            {
                float mi = mask != null ? mask[i] : 1f;
                if (mi <= 0f) continue;
                float halo = hl[i];
                float amt;
                if (halo == 0f) amt = calm * mi;
                else
                {
                    float contactZone = halo * 6f;
                    if (contactZone > 1f) contactZone = 1f;
                    float away = 1f - contactZone;
                    if (away <= 0f) continue;                   // under the collider: no swell
                    float near = halo * 2.5f;
                    if (near > 1f) near = 1f;
                    float ringW = 0.25f + 0.75f * near;         // a little extra just outside the dent
                    amt = press * away * ringW * mi;
                }
                dc[i].x += nrm[i].x * amt;
                dc[i].y += nrm[i].y * amt;
                dc[i].z += nrm[i].z * amt;
            }

            f.Require(FieldPostFlags.VolumePreserve | FieldPostFlags.CorrectiveSmooth
                      | FieldPostFlags.AntiClip);
            if (chk) CheckRef(ctx, f);
        }

        int workFrames, checksDone;
        Vector3[] chkSnap, chkRef;

        // The loop as it was before the per-component rewrite, adding into `outDc`.
        internal void WriteRef(FieldContext ctx, DeformField f, Vector3[] outDc)
        {
            int n = ctx.n;
            float[] mask = ctx.mask;
            Vector3[] nrm = ctx.nrm;
            for (int i = 0; i < n; i++)
            {
                float mi = mask != null ? mask[i] : 1f;
                if (mi <= 0f) continue;
                float halo = f.halo[i];
                float contactZone = Mathf.Min(halo * 6f, 1f);
                float away = 1f - contactZone;
                if (away <= 0f) continue;
                float near = Mathf.Min(halo * 2.5f, 1f);
                float ringW = 0.25f + 0.75f * near;
                float amt = pressure * away * ringW * mi;
                outDc[i] += nrm[i] * amt;
            }
        }

        void CheckRef(FieldContext ctx, DeformField f)
        {
            checksDone++;
            int n = ctx.n;
            if (chkRef == null || chkRef.Length != n) chkRef = new Vector3[n];
            System.Array.Clear(chkRef, 0, n);
            WriteRef(ctx, f, chkRef);
            CarryCheck.Report("inflate", f.dispContact, chkSnap, chkRef, n);
        }

        public override void Describe(UiSchema schema)
        {
            const string S = "Field · Inflate";
            schema.AddSection(S);

            schema.AddToggle(S, "fx_inflate_on", "Inflate", false, GetOn, SetOn);
            schema.Tooltip("fx_inflate_on",
                "On: when flesh is pressed in, the rest of the region swells outward as if filled with air. "
                + "Off: no swelling. Needs Pressure above 0 and something pressing the flesh. Works together "
                + "with: Intensity (Field \u00b7 Contact): the swell grows with how deep the dent is, and no "
                + "dent means no swell.");

            schema.AddSlider(S, "fx_inflate", "Pressure", 0f, 3f, 1.0f, GetPressure, SetPressure);
            schema.Tooltip("fx_inflate",
                "How much the rest of the region swells when part of it is pressed in. Higher: a bigger "
                + "balloon-like swell away from the dent. Lower: a smaller one. 0 = no swell. Too high: the "
                + "region puffs up like a balloon. The swell is stronger the deeper the dent is.");
        }

        static float GetOn(SoftBodySuite.FieldRegion r) { return r.inflateEnable; }
        static void SetOn(SoftBodySuite.FieldRegion r, float v) { r.inflateEnable = v; }
        static float GetPressure(SoftBodySuite.FieldRegion r) { return r.inflatePressure; }
        static void SetPressure(SoftBodySuite.FieldRegion r, float v) { r.inflatePressure = v; }
    }
}
