using UnityEngine;

namespace SoftBodySuite.Field
{
    // Two extra sources, added because the field had no way to
    // make pressed-in flesh go anywhere, and no way to move the whole mass from one push.
    // Both read the contact pass (seed = how far each node was pushed, dir = which way) and
    // the shared contact geodesic, so they cost one sweep each over the cage. Both write the
    // wave bucket on purpose: the contact bucket is hard-capped at Max Dent, and a lift or a
    // bulge capped at the dent limit would cut off exactly the motion these exist to add.

    // The self-check's comparison, shared by the sources in this file: what the new path added
    // to the wave layer (now minus the copy taken before) against the old path's output.
    internal static class CarryCheck
    {
        internal static System.Action<string> Log = null;   // a test harness has no Unity log

        public static void Report(string name, Vector3[] now, Vector3[] before, Vector3[] old, int n)
        {
            int bad = 0;
            float largest = 0f;
            for (int i = 0; i < n; i++)
            {
                float dx = now[i].x - before[i].x - old[i].x;
                float dy = now[i].y - before[i].y - old[i].y;
                float dz = now[i].z - before[i].z - old[i].z;
                if (dx < 0f) dx = -dx;
                if (dy < 0f) dy = -dy;
                if (dz < 0f) dz = -dz;
                float d = dx > dy ? dx : dy;
                if (dz > d) d = dz;
                if (d > largest || float.IsNaN(d)) largest = d;
                if (d > 1e-6f || float.IsNaN(d)) bad++;
            }
            string msg = "[SoftBody] pass2 check '" + name + "': " + bad + " of " + n + " differ (largest "
                + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
            if (Log != null) Log(msg); else FieldDiag.Check(msg);
        }
    }

    // ------------------------------------------------------------------------------------
    // Push-out ring. The volume a collider presses in comes back up as a soft ring around
    // the dent, the way a finger pressed into a thigh raises a rim around it.
    // Volume is conserved on the uniform cage: every node has the same area, so the sum of
    // the ring heights equals (amount x) the sum of the dent depths.
    // ------------------------------------------------------------------------------------
    public class RingSource : FieldSource
    {
        public override string Id { get { return "ring"; } }
        public override int Order { get { return 150; } }   // after Contact (100) fills seed/dir

        // nodes that carry a ring weight this frame (ascending) and their weights
        int[] sup;
        float[] gv;

        // self-check state
        int workFrames, checksDone;
        Vector3[] chkSnap, chkRef;

        public override bool IsActive(FieldContext ctx)
        {
            return ctx != null && ctx.p != null && ctx.p.ringEnable > 0.5f && ctx.p.ringAmount > 0f;
        }

        public override void Prepare(FieldContext ctx) { }

        public override void Write(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            if (n <= 0 || f.seed == null || ctx.geo == null) return;
            long t0 = FieldDiag.Stamp();
            float[] dist = ctx.geo.SolveMulti(f.seed, CageGeodesic.ContactSeedThreshold);
            FieldDiag.MarkSince("ring.solve", t0);
            if (dist == null || !ctx.geo.ContactSeeded) return;

            float[] seed = f.seed;
            float vol = 0f;
            for (int i = 0; i < n; i++) vol += seed[i];
            if (vol <= 1e-6f) return;

            float R = Mathf.Max(ctx.regionRadius, 0.01f);
            float r0 = Mathf.Max(0f, p.ringDistance) * R;                 // ring centre, past the dent edge
            float w = Mathf.Max(p.ringWidth * R, ctx.usedEdge * 1.5f);    // ring half-width
            if (sup == null || sup.Length != n) { sup = new int[n]; gv = new float[n]; }
            int[] sp = sup; float[] gw = gv;
            float[] mask = ctx.mask;
            const float thr = CageGeodesic.ContactSeedThreshold;
            int cnt = 0;
            float sum = 0f;
            for (int i = 0; i < n; i++)
            {
                if (seed[i] > thr) continue;                       // the dent itself
                float d = dist[i];
                if (d >= CageGeodesic.Unreached) continue;
                float mk = mask != null ? mask[i] : 1f;
                if (mk == 0f) continue;                            // an unpainted node adds nothing
                float u = (d - r0) / w;
                // Past u*u = 30 the weight is under 1e-13, which moves neither the sum nor any
                // node. Those nodes are the far side of the cage, and exp of a number that
                // large is slow on its own (a float underflow in the library call).
                float t = u * u;
                if (t > 30f) continue;
                float gi = Mathf.Exp(-t) * mk;
                sp[cnt] = i; gw[cnt] = gi; cnt++;
                sum += gi;
            }
            if (sum <= 1e-6f) return;

            float h = p.ringAmount * vol / sum;
            // a narrow ring around a big dent would otherwise spike; never taller than the dent
            float cap = Mathf.Max(0.005f, p.maxDent > 0f ? p.maxDent : 0.05f);
            Vector3[] nrm = ctx.nrm;
            Vector3[] dw = f.dispWave;

            bool chk = checksDone < 8 && (workFrames++ % 600) == 0;
            if (chk)
            {
                if (chkSnap == null || chkSnap.Length != n) chkSnap = new Vector3[n];
                System.Array.Copy(dw, chkSnap, n);
            }

            for (int k = 0; k < cnt; k++)
            {
                float gi = gw[k];
                if (gi <= 0f) continue;
                float a = h * gi;
                if (a > cap) a = cap;
                int i = sp[k];
                dw[i].x += nrm[i].x * a;
                dw[i].y += nrm[i].y * a;
                dw[i].z += nrm[i].z * a;
            }
            f.Require(FieldPostFlags.WaveSmooth);
            if (chk) CheckRef(ctx, f, dist, vol);
        }

        // The ring as it was written before the support list. Adds into `outDw`
        // instead of the field so the self-check can lay it next to the new result.
        internal void WriteRef(FieldContext ctx, DeformField f, float[] dist, float vol, Vector3[] outDw)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            float R = Mathf.Max(ctx.regionRadius, 0.01f);
            float r0 = Mathf.Max(0f, p.ringDistance) * R;
            float w = Mathf.Max(p.ringWidth * R, ctx.usedEdge * 1.5f);
            float[] g = new float[n];
            float sum = 0f;
            float[] mask = ctx.mask;
            for (int i = 0; i < n; i++)
            {
                g[i] = 0f;
                if (f.seed[i] > CageGeodesic.ContactSeedThreshold) continue;
                float d = dist[i];
                if (d >= CageGeodesic.Unreached) continue;
                float u = (d - r0) / w;
                float gi = Mathf.Exp(-u * u) * (mask != null ? mask[i] : 1f);
                g[i] = gi; sum += gi;
            }
            if (sum <= 1e-6f) return;
            float h = p.ringAmount * vol / sum;
            float cap = Mathf.Max(0.005f, p.maxDent > 0f ? p.maxDent : 0.05f);
            Vector3[] nrm = ctx.nrm;
            for (int i = 0; i < n; i++)
            {
                if (g[i] <= 0f) continue;
                float a = Mathf.Min(h * g[i], cap);
                outDw[i] += nrm[i] * a;
            }
        }

        void CheckRef(FieldContext ctx, DeformField f, float[] dist, float vol)
        {
            checksDone++;
            int n = ctx.n;
            if (chkRef == null || chkRef.Length != n) chkRef = new Vector3[n];
            System.Array.Clear(chkRef, 0, n);
            WriteRef(ctx, f, dist, vol, chkRef);
            CarryCheck.Report("push-out ring", f.dispWave, chkSnap, chkRef, n);
        }

        public override void Describe(UiSchema schema)
        {
            const string sec = "Field - Push-out Ring";
            schema.AddSection(sec);
            schema.AddToggle(sec, "fx_ring_on", "Push-out Ring", false, GetOn, SetOn);
            schema.Tooltip("fx_ring_on",
                "On: flesh pressed in by a collider rises again as a soft ring around the dent, like the rim "
                + "round a finger pressed into a thigh. Off: no ring. Needs Amount above 0 and a dent "
                + "(Intensity above 0 in Field \u00b7 Contact). The ring is only smoothed while Ripple or Fat "
                + "Jiggle is on, using their Smoothing.");
            schema.AddSlider(sec, "fx_ringamt", "Amount", 0f, 2f, 0.6f, GetAmt, SetAmt);
            schema.Tooltip("fx_ringamt",
                "How much of the pressed-in volume comes back up in the ring. 1 = all of it. Higher: a taller "
                + "rim. Lower: a lower rim. 0 = no ring. A rim is never taller than 5 cm. Too high: a sharp "
                + "wall around the dent.");
            schema.AddSlider(sec, "fx_ringdist", "Distance", 0f, 1f, 0.12f, GetDist, SetDist);
            schema.Tooltip("fx_ringdist",
                "How far from the dent's edge the ring peaks, as a fraction of the painted region's radius. "
                + "Higher: the ring sits further out. 0 = right at the edge of the dent.");
            schema.AddSlider(sec, "fx_ringwidth", "Width", 0.02f, 1f, 0.12f, GetWidth, SetWidth);
            schema.Tooltip("fx_ringwidth",
                "How wide the ring is, as a fraction of the painted region's radius. Small: a narrow, tight "
                + "rim. Large: a broad, gentle swell. The same volume is spread over the width, so a wider ring "
                + "is also lower.");
        }

        static float GetOn(SoftBodySuite.FieldRegion r) { return r.ringEnable; }
        static void SetOn(SoftBodySuite.FieldRegion r, float v) { r.ringEnable = v; }
        static float GetAmt(SoftBodySuite.FieldRegion r) { return r.ringAmount; }
        static void SetAmt(SoftBodySuite.FieldRegion r, float v) { r.ringAmount = v; }
        static float GetDist(SoftBodySuite.FieldRegion r) { return r.ringDistance; }
        static void SetDist(SoftBodySuite.FieldRegion r, float v) { r.ringDistance = v; }
        static float GetWidth(SoftBodySuite.FieldRegion r) { return r.ringWidth; }
        static void SetWidth(SoftBodySuite.FieldRegion r, float v) { r.ringWidth = v; }
    }

    // ------------------------------------------------------------------------------------
    // Lift. Whatever push the contact gives (a hand under a heavy breast) is carried to
    // the whole painted mass, not just the flesh it touches. Softness sets how far the
    // carry reaches: low lifts the whole ball as one piece, high lets the sides lag and
    // droop around the lifted centre.
    // ------------------------------------------------------------------------------------
    public class LiftSource : FieldSource
    {
        public override string Id { get { return "lift"; } }
        public override int Order { get { return 160; } }

        public override bool IsActive(FieldContext ctx)
        {
            return ctx != null && ctx.p != null && ctx.p.liftEnable > 0.5f && ctx.p.liftAmount > 0f;
        }

        public override void Prepare(FieldContext ctx) { }

        public override void Write(FieldContext ctx, DeformField f)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            if (n <= 0 || f.seed == null || f.dir == null || ctx.geo == null) return;
            // Which way to lift. The first version averaged the flesh's escape directions,
            // and with a hand buried in the middle of a breast the flesh above it escapes up
            // and the flesh below escapes down: measured, the net push flipped between
            // (0.28, 0.40, 0.87) and (0.03, -0.99, -0.15) frame to frame, so Lift often
            // pushed the breast down. Now the direction is the press axis (minus the mean
            // surface normal of the flesh the limb is touching), which is the way the hand
            // pushes into the flesh, and does not flip. Only hand / finger / arm contacts
            // count; the torso capsules press all the time from every side.
            float nx = 0f, ny = 0f, nz = 0f, cx = 0f, cy = 0f, cz = 0f;
            float ws = 0f, s2 = 0f; int limbN = 0, otherN = 0;
            Vector3[] pos = ctx.pos, nrm = ctx.nrm;
            // How far to lift: the hand's raw depth (limbDepth), not the contact seed. The seed
            // is clamped at Max Dent (50 mm) before anything downstream sees it, and hits deeper
            // than 10 cm are rejected outright by SELF_RANGE, so a hand pushed well into a big
            // breast reported at most 50 mm of press, and Lift could never carry more.
            // The sums are kept in plain floats: Mono does not inline the Vector3 operators, and
            // the same adds in the same order give the same bits.
            float[] ld = f.limbDepth, sd = f.seed;
            const float thr = CageGeodesic.ContactSeedThreshold;
            for (int i = 0; i < n; i++)
            {
                float s = ld != null ? ld[i] : 0f;
                if (s <= thr)
                {
                    if (sd[i] > thr) otherN++;
                    continue;
                }
                limbN++;
                nx += nrm[i].x * s; ny += nrm[i].y * s; nz += nrm[i].z * s;
                cx += pos[i].x * s; cy += pos[i].y * s; cz += pos[i].z * s;
                ws += s; s2 += s * s;
            }
            Vector3 nSum = new Vector3(nx, ny, nz), cSum = new Vector3(cx, cy, cz);
            DiagLimb = Mathf.Max(DiagLimb, limbN); DiagOther = Mathf.Max(DiagOther, otherN);
            if (ws <= 1e-6f || nSum.sqrMagnitude < 1e-12f) { DiagNoContact++; return; }
            Vector3 axis = -nSum.normalized;
            Vector3 center = cSum / ws;
            Vector3 P = axis * (s2 / ws);   // depth-weighted mean press depth along the axis
            // Axis weights. Arms pressing the base of a big breast press forward, and carrying
            // the whole mass along that stretched it out in front like a sausage. Up is world
            // up; forward is the avatar's forward with the up part removed.
            {
                Vector3 up = ctx.upLocal;
                Vector3 fw = ctx.fwdLocal - up * Vector3.Dot(ctx.fwdLocal, up);
                if (fw.sqrMagnitude < 1e-6f) fw = Vector3.forward;
                fw.Normalize();
                Vector3 pu = up * Vector3.Dot(P, up);
                Vector3 pf = fw * Vector3.Dot(P, fw);
                Vector3 ps = P - pu - pf;
                P = pu * p.liftUp + pf * p.liftForward + ps * p.liftSide;
                // report in body terms: the cage's own axes are the mesh's import axes,
                // which need not be up/forward at all
                float cu = Vector3.Dot(P, up), cf = Vector3.Dot(P, fw), cs = (P - up * cu - fw * cf).magnitude;
                if (P.magnitude > DiagPeak)   // keep the components of the strongest frame
                { DiagPeak = P.magnitude; DiagUp = cu; DiagFwd = cf; DiagSide = cs; }
            }

            // diagnostics: how coherent the contact's push is. coherence = |net push| over
            // the mean size of the individual pushes. 1 = everything pushed the same way;
            // near 0 = pushes in different directions cancelled (a hand pressing the middle
            // of a breast pushes flesh out in every direction round it).
            float meanMag = s2 / ws; int cn = limbN;
            // coherence now = how flat the touched patch is (1 = all normals agree)
            float coh = nSum.magnitude / ws;
            DiagFrames++;
            DiagContact = Mathf.Max(DiagContact, cn);
            DiagPushMean = Mathf.Max(DiagPushMean, meanMag);
            DiagNet = Mathf.Max(DiagNet, P.magnitude);
            DiagCohSum += coh;
            DiagDir = P.sqrMagnitude > 1e-12f ? P.normalized : DiagDir;
            if (P.sqrMagnitude < 1e-10f) return;

            float R = Mathf.Max(ctx.regionRadius, 0.01f);
            float soft = Mathf.Clamp01(p.liftSoftness);
            float L = Mathf.Lerp(2.5f, 0.15f, soft) * R;   // reach of the carry, along the surface
            float dent = Mathf.Max(0.005f, p.maxDent > 0f ? p.maxDent : 0.05f);
            float[] mask = ctx.mask;
            Vector3[] dw = f.dispWave;
            bool[] sl = f.seedLimb;

            bool chk = checksDone < 8 && (workFrames++ % 600) == 0;
            if (chk)
            {
                if (chkSnap == null || chkSnap.Length != n) chkSnap = new Vector3[n];
                System.Array.Copy(dw, chkSnap, n);
            }

            // Every painted node gets a weight, so this stays one sweep over the cage, but a
            // node costs less: the squared distance goes straight into the Gaussian (no square
            // root) and the lift vector is built per component. Past 3.05 L the Gaussian is
            // under 1e-4, which the weight cut below throws away anyway, so those nodes stop
            // here (unless a mask above 1 could lift the weight back over the cut).
            float amount = p.liftAmount;
            float pm = P.magnitude;
            float pmA = pm * amount;
            float invL2 = 1f / (L * L);
            float cullD2 = 9.3f * L * L;
            float px = P.x, py = P.y, pz = P.z;
            float ox = center.x, oy = center.y, oz = center.z;
            float maxLift = DiagMaxLift;
            int moved = 0;
            for (int i = 0; i < n; i++)
            {
                float dx = pos[i].x - ox, dy = pos[i].y - oy, dz = pos[i].z - oz;
                float d2 = dx * dx + dy * dy + dz * dz;
                float mk = mask != null ? mask[i] : 1f;
                if (d2 > cullD2 && mk <= 1f) continue;
                if (mk == 0f) continue;
                float e = Mathf.Exp(-(d2 * invL2));
                // nodes a limb is touching are already placed by the conform; blend them out
                // so the carry does not push them off the hand
                float held = 0f;
                if (sl != null && sl[i])
                {
                    held = sd[i] / dent;
                    if (held < 0f) held = 0f; else if (held > 1f) held = 1f;
                }
                float w = e * (1f - held) * mk;
                if (w <= 1e-4f) continue;
                float kk = amount * w;
                float lx = px * kk, ly = py * kk, lz = pz * kk;
                float lm = pmA * w;
                // never carry flesh further than the painted region is big
                if (lm * 1.001f > R)
                {
                    float lvm = Mathf.Sqrt(lx * lx + ly * ly + lz * lz);
                    if (lvm > R) { float sc = R / lvm; lx *= sc; ly *= sc; lz *= sc; }
                }
                dw[i].x += lx; dw[i].y += ly; dw[i].z += lz;
                if (lm > maxLift) maxLift = lm;
                if (lm > 0.002f) moved++;
            }
            DiagMaxLift = maxLift; DiagMovedAcc += moved;
            f.Require(FieldPostFlags.WaveSmooth);
            if (chk) CheckRef(ctx, f);
        }

        int workFrames, checksDone;
        Vector3[] chkSnap, chkRef;

        // The whole of Write as it was before the per-component loop, adding into
        // `outDw` and leaving the diagnostics alone, for the self-check.
        internal void WriteRef(FieldContext ctx, DeformField f, Vector3[] outDw)
        {
            SoftBodySuite.FieldRegion p = ctx.p;
            int n = ctx.n;
            Vector3 nSum = Vector3.zero, cSum = Vector3.zero; float ws = 0f, s2 = 0f;
            Vector3[] pos = ctx.pos, nrm = ctx.nrm;
            for (int i = 0; i < n; i++)
            {
                float s = f.limbDepth != null ? f.limbDepth[i] : 0f;
                if (s <= CageGeodesic.ContactSeedThreshold) continue;
                nSum += nrm[i] * s; cSum += pos[i] * s;
                ws += s; s2 += s * s;
            }
            if (ws <= 1e-6f || nSum.sqrMagnitude < 1e-12f) return;
            Vector3 axis = -nSum.normalized;
            Vector3 center = cSum / ws;
            Vector3 P = axis * (s2 / ws);
            {
                Vector3 up = ctx.upLocal;
                Vector3 fw = ctx.fwdLocal - up * Vector3.Dot(ctx.fwdLocal, up);
                if (fw.sqrMagnitude < 1e-6f) fw = Vector3.forward;
                fw.Normalize();
                Vector3 pu = up * Vector3.Dot(P, up);
                Vector3 pf = fw * Vector3.Dot(P, fw);
                Vector3 ps = P - pu - pf;
                P = pu * p.liftUp + pf * p.liftForward + ps * p.liftSide;
            }
            if (P.sqrMagnitude < 1e-10f) return;
            float R = Mathf.Max(ctx.regionRadius, 0.01f);
            float soft = Mathf.Clamp01(p.liftSoftness);
            float L = Mathf.Lerp(2.5f, 0.15f, soft) * R;
            float dent = Mathf.Max(0.005f, p.maxDent > 0f ? p.maxDent : 0.05f);
            float[] mask = ctx.mask;
            for (int i = 0; i < n; i++)
            {
                float d = (pos[i] - center).magnitude;
                float held = (f.seedLimb != null && f.seedLimb[i]) ? Mathf.Clamp01(f.seed[i] / dent) : 0f;
                float u = d / L;
                float w = Mathf.Exp(-u * u) * (1f - held) * (mask != null ? mask[i] : 1f);
                if (w <= 1e-4f) continue;
                Vector3 lv = P * (p.liftAmount * w);
                float lvm = lv.magnitude;
                if (lvm > R) lv *= R / lvm;
                outDw[i] += lv;
            }
        }

        void CheckRef(FieldContext ctx, DeformField f)
        {
            checksDone++;
            int n = ctx.n;
            if (chkRef == null || chkRef.Length != n) chkRef = new Vector3[n];
            System.Array.Clear(chkRef, 0, n);
            WriteRef(ctx, f, chkRef);
            CarryCheck.Report("lift", f.dispWave, chkSnap, chkRef, n);
        }

        public static int DiagFrames, DiagContact, DiagNoContact, DiagMovedAcc, DiagLimb, DiagOther;
        public static float DiagPushMean, DiagNet, DiagCohSum, DiagMaxLift;
        public static Vector3 DiagDir;
        public static float DiagUp, DiagFwd, DiagSide, DiagPeak;
        public static string DiagLine()
        {
            if (DiagFrames == 0 && DiagNoContact == 0) return "";
            string r = "  | lift: limbNodes=" + DiagLimb + " torsoNodes=" + DiagOther
                + " push=" + (DiagPushMean * 1000f).ToString("0.0") + "mm"
                + " net=" + (DiagNet * 1000f).ToString("0.0") + "mm"
                + " coherence=" + (DiagFrames > 0 ? (DiagCohSum / DiagFrames).ToString("0.00") : "-")
                + " up=" + (DiagUp * 1000f).ToString("0") + "mm fwd=" + (DiagFwd * 1000f).ToString("0")
                + "mm side=" + (DiagSide * 1000f).ToString("0") + "mm"
                + " maxLift=" + (DiagMaxLift * 1000f).ToString("0.0") + "mm"
                + " lifted>2mm/frame=" + (DiagFrames > 0 ? DiagMovedAcc / DiagFrames : 0)
                + (DiagNoContact > 0 ? " noContactFrames=" + DiagNoContact : "");
            DiagFrames = 0; DiagContact = 0; DiagNoContact = 0; DiagMovedAcc = 0; DiagLimb = 0; DiagOther = 0;
            DiagPushMean = 0f; DiagNet = 0f; DiagCohSum = 0f; DiagMaxLift = 0f; DiagPeak = 0f; DiagUp = 0f; DiagFwd = 0f; DiagSide = 0f;
            return r;
        }

        public override void Describe(UiSchema schema)
        {
            const string sec = "Field - Lift";
            schema.AddSection(sec);
            schema.AddToggle(sec, "fx_lift_on", "Lift", false, GetOn, SetOn);
            schema.Tooltip("fx_lift_on",
                "On: when a hand or arm pushes part of the flesh, the whole mass moves with it, like lifting "
                + "a breast from underneath. Off: only the touched spot moves. Needs Amount above 0. Only hand, "
                + "finger and arm colliders count. It is only smoothed while Ripple or Fat Jiggle is on.");
            schema.AddSlider(sec, "fx_liftamt", "Amount", 0f, 4f, 1f, GetAmt, SetAmt);
            schema.Tooltip("fx_liftamt",
                "How far the rest of the flesh follows the push. 1 = about as far as the hand pushes in. "
                + "Higher: it travels further. 0 = nothing follows. It never moves further than the painted "
                + "region is big.");
            schema.AddSlider(sec, "fx_liftsoft", "Softness", 0f, 1f, 0.4f, GetSoft, SetSoft);
            schema.AddSlider(sec, "fx_liftup", "Follow up/down", 0f, 1f, 1f, GetUp, SetUp);
            schema.Tooltip("fx_liftup",
                "How much of the push is followed up and down (up is straight up in the world). 1 = all of "
                + "it. 0 = the flesh ignores pushes that go up or down.");
            schema.AddSlider(sec, "fx_liftfwd", "Follow forward/back", 0f, 1f, 0.2f, GetFwd, SetFwd);
            schema.Tooltip("fx_liftfwd",
                "How much of the push is followed forward and back, the way the avatar faces. Low values stop "
                + "arms from shoving the whole breast out in front. 0 = ignored.");
            schema.AddSlider(sec, "fx_liftside", "Follow sideways", 0f, 1f, 0.5f, GetSide, SetSide);
            schema.Tooltip("fx_liftside",
                "How much of the push is followed left and right. 1 = all of it. 0 = the flesh ignores "
                + "sideways pushes.");
            schema.Tooltip("fx_liftsoft",
                "0 = the whole ball lifts as one firm piece. Higher: the sides lag and droop around the "
                + "lifted centre. 1 = only the flesh near the touch follows.");
        }

        static float GetOn(SoftBodySuite.FieldRegion r) { return r.liftEnable; }
        static void SetOn(SoftBodySuite.FieldRegion r, float v) { r.liftEnable = v; }
        static float GetAmt(SoftBodySuite.FieldRegion r) { return r.liftAmount; }
        static void SetAmt(SoftBodySuite.FieldRegion r, float v) { r.liftAmount = v; }
        static float GetUp(SoftBodySuite.FieldRegion r) { return r.liftUp; }
        static void SetUp(SoftBodySuite.FieldRegion r, float v) { r.liftUp = v; }
        static float GetFwd(SoftBodySuite.FieldRegion r) { return r.liftForward; }
        static void SetFwd(SoftBodySuite.FieldRegion r, float v) { r.liftForward = v; }
        static float GetSide(SoftBodySuite.FieldRegion r) { return r.liftSide; }
        static void SetSide(SoftBodySuite.FieldRegion r, float v) { r.liftSide = v; }
        static float GetSoft(SoftBodySuite.FieldRegion r) { return r.liftSoftness; }
        static void SetSoft(SoftBodySuite.FieldRegion r, float v) { r.liftSoftness = v; }
    }
}
