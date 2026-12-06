using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Squish
{
    // A whole skinned mesh used as a collider, auto-reduced ONCE to a small set of BONE
    // CAPSULES: verts are grouped by dominant skin bone, each group fitted with a capsule in
    // that bone's local space, so the capsules follow animation for free (no per-frame
    // baking or clustering at all). Capsules that already intersect the painted region at
    // generation time (the chest wall under the breasts etc.) are skipped. Smooth solid
    // primitives give a natural squish direction at any penetration depth.
    public class MeshColliderCloud
    {
        public float radius = 0.015f;            // extra skin gap on top of each capsule

        class Cap { public Transform bone; public string name; public Vector3 la, lb; public float rad; public bool hand; }
        List<Cap> caps; int exCount = -1;

        // active capsules this frame (proxy-local) + broadphase (midpoint, reach^2)
        public Vector3[] ca, cb; public float[] cr; int nc;
        // bone name of each LIVE capsule (same index as ca/cb/cr). The field's Lift uses it
        // to tell a hand or arm pressing in from the torso the breast is attached to.
        public string[] cbone;
        Vector3[] cm; float[] re2;
        Vector3 gC; float gR2;   // bounding sphere over ALL active capsules (global reject)
        public int nd { get { return nc; } }
        public string buildInfo = "";

        public bool HasBuild(int excluded) { return caps != null && exCount == excluded; }

        System.Text.StringBuilder bsb;
        HashSet<Transform> usedBones;

        public void BuildFromSkin(SkinnedMeshRenderer smr, HashSet<int> exclude, List<Vector3> regionWorld)
        {
            BeginBuild(exclude);
            AppendFromSkin(smr, exclude, regionWorld);
            EndBuild();
        }

        // one cloud built from SEVERAL meshes ("(all meshes)" collider): bones already
        // covered by an earlier mesh are skipped so body+clothing don't double up
        public void BuildFromSkinMulti(List<SkinnedMeshRenderer> smrs, SkinnedMeshRenderer self, HashSet<int> exclude, List<Vector3> regionWorld)
        {
            BeginBuild(exclude);
            if (smrs != null)
                for (int i = 0; i < smrs.Count; i++)
                    if (smrs[i] != null)
                        AppendFromSkin(smrs[i], ReferenceEquals(smrs[i], self) ? exclude : null, regionWorld);
            EndBuild();
        }

        void BeginBuild(HashSet<int> exclude)
        {
            exCount = exclude != null ? exclude.Count : 0;
            caps = new List<Cap>();
            ca = cb = null; cr = null; nc = 0;
            bsb = new System.Text.StringBuilder();
            usedBones = new HashSet<Transform>();
        }

        void EndBuild()
        {
            ca = new Vector3[caps.Count]; cb = new Vector3[caps.Count]; cr = new float[caps.Count];
            cbone = new string[caps.Count];
            cm = new Vector3[caps.Count]; re2 = new float[caps.Count];
            ab = new Vector3[caps.Count]; abSq = new float[caps.Count];
            amin = new Vector3[caps.Count]; amax = new Vector3[caps.Count];
            buildInfo = caps.Count + " capsules: " + bsb;
            bsb = null; usedBones = null;
        }

        void AppendFromSkin(SkinnedMeshRenderer smr, HashSet<int> exclude, List<Vector3> regionWorld)
        {
            Mesh mesh = smr != null ? smr.sharedMesh : null;
            if (mesh == null) return;
            BoneWeight[] bw = mesh.boneWeights;
            Transform[] bones = smr.bones;
            if (bw == null || bw.Length == 0 || bones == null || bones.Length == 0) return;

            Mesh tmp = new Mesh();
            smr.BakeMesh(tmp);
            Vector3[] mv = tmp.vertices;
            Transform ctr = smr.transform;
            // the bake already carries a scaled renderer's scale when Unity skins it: position
            // and rotation only. Weights and bones alone are not enough (see ProxyScale.Skins).
            bool cScaled = ProxyScale.Scaled(ProxyScale.BakeScale(smr, ctr.lossyScale));
            Matrix4x4 cM = cScaled ? ProxyScale.BakeToWorld(ctr) : Matrix4x4.identity;
            int nv = Mathf.Min(mv.Length, bw.Length);

            // the whole hand (wrist + palm + fingers + thumb + wrist-twist) merges into ONE
            // fat capsule per side, anchored on the wrist. Dozens of thin finger capsules
            // left slip gaps and their conflicting pushes sharded the skin
            int hwL = -1, hwR = -1;
            for (int b2 = 0; b2 < bones.Length; b2++)
            {
                if (bones[b2] == null) continue;
                string nm2 = bones[b2].name.ToLowerInvariant();
                if (nm2.Contains("wrist") && !nm2.Contains("twist"))
                { if (SideL(nm2)) hwL = b2; else if (SideR(nm2)) hwR = b2; }
            }
            for (int b2 = 0; b2 < bones.Length && (hwL < 0 || hwR < 0); b2++)
            {
                if (bones[b2] == null) continue;
                string nm2 = bones[b2].name.ToLowerInvariant();
                if (nm2.Contains("hand"))
                { if (hwL < 0 && SideL(nm2)) hwL = b2; else if (hwR < 0 && SideR(nm2)) hwR = b2; }
            }
            int[] remap = new int[bones.Length];
            for (int b2 = 0; b2 < bones.Length; b2++)
            {
                remap[b2] = b2;
                if (bones[b2] == null) continue;
                string nm2 = bones[b2].name.ToLowerInvariant();
                bool handish = nm2.Contains("wrist") || nm2.Contains("hand") || nm2.Contains("finger") || nm2.Contains("thumb");
                if (!handish) continue;
                if (SideL(nm2) && hwL >= 0) remap[b2] = hwL;
                else if (SideR(nm2) && hwR >= 0) remap[b2] = hwR;
            }

            List<Vector3>[] grp = new List<Vector3>[bones.Length];
            for (int i = 0; i < nv; i++)
            {
                if (exclude != null && exclude.Contains(i)) continue;
                BoneWeight w4 = bw[i];
                int b = w4.boneIndex0; float wt = w4.weight0;
                if (w4.weight1 > wt) { b = w4.boneIndex1; wt = w4.weight1; }
                if (w4.weight2 > wt) { b = w4.boneIndex2; wt = w4.weight2; }
                if (w4.weight3 > wt) { b = w4.boneIndex3; wt = w4.weight3; }
                if (wt < 0.35f || b < 0 || b >= bones.Length || bones[b] == null) continue;
                b = remap[b];
                if (grp[b] == null) grp[b] = new List<Vector3>();
                grp[b].Add(bones[b].InverseTransformPoint(cScaled ? cM.MultiplyPoint3x4(mv[i]) : ctr.TransformPoint(mv[i])));
            }
            Object.Destroy(tmp);

            System.Text.StringBuilder sb = bsb;
            for (int b = 0; b < bones.Length; b++)
            {
                List<Vector3> g = grp[b];
                if (g == null || g.Count < 15) continue;
                if (usedBones.Contains(bones[b])) continue;   // covered by an earlier mesh
                // endpoints: OWN joint pivot -> CHILD joint pivot whenever a child bone has
                // geometry. Chained capsules then SHARE the joint point and stay overlapped
                // however the joint bends; bbox fits left a wedge gap at bent elbows that
                // skin slipped into (ring artifact).
                bool isHand = (b == hwL || b == hwR);
                Vector3 pa = Vector3.zero, pb;
                int child = -1, childCnt = 0;
                for (int c2 = 0; c2 < bones.Length; c2++)
                    if (c2 != b && bones[c2] != null && bones[c2].parent == bones[b]
                        && grp[c2] != null && grp[c2].Count > childCnt)
                    { child = c2; childCnt = grp[c2].Count; }
                if (!isHand && child >= 0 && childCnt >= 15)
                    pb = bones[b].InverseTransformPoint(bones[child].position);
                else
                {
                    // leaf bone: fall back to a bbox fit along the longest local axis
                    Vector3 mn = g[0], mx = g[0];
                    for (int i = 1; i < g.Count; i++) { mn = Vector3.Min(mn, g[i]); mx = Vector3.Max(mx, g[i]); }
                    Vector3 ext = mx - mn, cen = (mn + mx) * 0.5f;
                    int ax = 0; if (ext.y > ext.x) ax = 1; if (ext.z > ext[ax]) ax = 2;
                    Vector3 dir = Vector3.zero; dir[ax] = 1f;
                    float half = ext[ax] * 0.5f;
                    pa = cen - dir * half; pb = cen + dir * half;
                }
                if (isHand)
                {
                    // trim the mitt to palm length: fitting the merged fingers' full
                    // extent produced an absurdly long capsule
                    Vector3 mid = (pa + pb) * 0.5f, ax2 = pb - pa;
                    float hl = ax2.magnitude * 0.5f;
                    if (hl > 0.065f) { ax2 /= hl * 2f; pa = mid - ax2 * 0.065f; pb = mid + ax2 * 0.065f; }
                }
                // radius: mean perpendicular distance of the verts from the SEGMENT
                float rsum = 0f;
                for (int i = 0; i < g.Count; i++)
                    rsum += (g[i] - Closest(g[i], pa, pb)).magnitude;
                float rad = Mathf.Clamp(rsum / g.Count * 1.45f, 0.008f, 0.12f);
                if (isHand)
                {
                    // one big fat mitt, extended elbow-ward so nothing slips between
                    // the hand capsule and the forearm capsule
                    rad = Mathf.Clamp(rad * 1.3f, 0.035f, 0.14f);
                    Vector3 axis = pb - pa;
                    if (axis.sqrMagnitude > 1e-8f && bones[b].parent != null)
                    {
                        axis.Normalize();
                        Vector3 pl = bones[b].InverseTransformPoint(bones[b].parent.position);
                        if ((pa - pl).sqrMagnitude < (pb - pl).sqrMagnitude) pa -= axis * 0.07f;
                        else pb += axis * 0.07f;
                    }
                }
                Cap cap = new Cap { bone = bones[b], name = bones[b].name, la = pa, lb = pb, rad = rad, hand = isHand || Handoff.IsHandBone(bones[b]) };

                // STRICT WHITELIST: only the arm chain ever gets capsules. Statistical
                // filters (pre-clip overlap tests) let soft-tissue bones slip through
                // depending on paint/pose at build time (breast bones once got r=0.12
                // capsules): the decided collider set must be identical for EVERY mesh.
                string bn = bones[b].name.ToLowerInvariant();
                bool limb = bn.Contains("arm") || bn.Contains("elbow") || bn.Contains("wrist")
                    || bn.Contains("hand") || bn.Contains("finger") || bn.Contains("thumb") || bn.Contains("shoulder");
                if (!limb) { sb.Append("SKIP(non-limb) ").Append(bones[b].name).Append("; "); continue; }
                sb.Append(bones[b].name).Append(" r=").Append(rad.ToString("0.000"))
                  .Append(" len=").Append((cap.lb - cap.la).magnitude.ToString("0.00")).Append("; ");
                usedBones.Add(bones[b]);
                caps.Add(cap);
            }
        }

        // per-frame: move capsules with their bones, keep only those near the painted regions
        public void UpdateFrame(Transform proxyTr, List<Vector4> bounds)
        {
            nc = 0;
            if (caps == null || ca == null) return;
            bool handsOut = Handoff.HandsOut;   // another plugin (SoftDent) presses the hands in itself
            float ps = Mathf.Max(1e-4f, proxyTr.lossyScale.x);
            for (int k = 0; k < caps.Count; k++)
            {
                Cap c = caps[k];
                if (c.bone == null) continue;
                if (handsOut && c.hand) continue;
                Vector3 a = proxyTr.InverseTransformPoint(c.bone.TransformPoint(c.la));
                Vector3 b = proxyTr.InverseTransformPoint(c.bone.TransformPoint(c.lb));
                float r = c.rad * Mathf.Max(1e-4f, c.bone.lossyScale.x) / ps;
                bool near = false;
                for (int q = 0; q < bounds.Count; q++)
                {
                    Vector3 bc = new Vector3(bounds[q].x, bounds[q].y, bounds[q].z);
                    if (DistToSeg(bc, a, b) < bounds[q].w + r + radius) { near = true; break; }
                }
                if (!near) continue;
                Push(a, b, r);
                if (cbone != null && nc - 1 < cbone.Length) cbone[nc - 1] = c.name;
            }
            FinishFrame();
        }

        // one live capsule (proxy-local): its midpoint, reach and axis are worked out here once,
        // so the per-node tests below only read them
        void Push(Vector3 a, Vector3 b, float r)
        {
            int k = nc;
            ca[k] = a; cb[k] = b; cr[k] = r;
            cm[k] = (a + b) * 0.5f;
            float reach = (b - a).magnitude * 0.5f + r + radius + 0.02f;
            re2[k] = reach * reach;
            float abx = b.x - a.x, aby = b.y - a.y, abz = b.z - a.z;
            ab[k] = new Vector3(abx, aby, abz);
            abSq[k] = abx * abx + aby * aby + abz * abz;
            // the box a node must be in to feel this capsule (its skin gap included)
            float rb = r + radius + 1e-3f;
            amin[k] = new Vector3((a.x < b.x ? a.x : b.x) - rb, (a.y < b.y ? a.y : b.y) - rb, (a.z < b.z ? a.z : b.z) - rb);
            amax[k] = new Vector3((a.x > b.x ? a.x : b.x) + rb, (a.y > b.y ? a.y : b.y) + rb, (a.z > b.z ? a.z : b.z) + rb);
            nc++;
        }

        // global bounding sphere: one cheap test rejects far nodes before the capsule loop
        void FinishFrame()
        {
            gC = Vector3.zero;
            for (int k = 0; k < nc; k++) gC += cm[k];
            if (nc > 0) gC /= nc;
            gR2 = 0f;
            for (int k = 0; k < nc; k++)
            {
                float rr = (cm[k] - gC).magnitude + Mathf.Sqrt(re2[k]);
                if (rr * rr > gR2) gR2 = rr * rr;
            }
        }

        // Fills the live capsules directly (proxy-local), as UpdateFrame would after the bone
        // maths. For the offline bench, which has no transforms to read.
        public void SetLive(Vector3[] a, Vector3[] b, float[] r, int count)
        {
            if (ca == null || ca.Length < count)
            {
                ca = new Vector3[count]; cb = new Vector3[count]; cr = new float[count];
                cbone = new string[count]; cm = new Vector3[count]; re2 = new float[count];
                ab = new Vector3[count]; abSq = new float[count];
                amin = new Vector3[count]; amax = new Vector3[count];
            }
            nc = 0;
            for (int k = 0; k < count; k++) { Push(a[k], b[k], r[k]); cbone[k] = "bone" + k; }
            FinishFrame();
        }

        Vector3[] ab; float[] abSq;   // capsule axes and their squared lengths
        Vector3[] amin, amax;         // box round each capsule, skin gap included

        public int Capacity { get { return ca != null ? ca.Length : 0; } }

        // the capsules whose box meets the given box, in index order
        public int Near(float x0, float y0, float z0, float x1, float y1, float z1, int[] outIdx)
        {
            int c = 0;
            for (int k = 0; k < nc; k++)
            {
                Vector3 lo = amin[k], hi = amax[k];
                if (hi.x < x0 || lo.x > x1 || hi.y < y0 || lo.y > y1 || hi.z < z0 || lo.z > z1) continue;
                outIdx[c++] = k;
            }
            return c;
        }

        // capsule barrier: radial push out of the engaged capsules, penetration-weighted.
        // Radial directions are stable at any depth, with nothing to slide over or get behind.
        // broadphase accessor for the region sleep gate: is a sphere anywhere near
        // this cloud's bounding sphere?
        public bool SphereNear(Vector3 c, float extra)
        {
            if (nc == 0) return false;
            float r = Mathf.Sqrt(gR2) + extra;
            return (c - gC).sqrMagnitude <= r * r;
        }

        public bool TryPushPlanar(Vector3 p, float gap, out Vector3 push)
        {
            push = Vector3.zero;
            if (nc == 0) return false;
            float gx = p.x - gC.x, gy = p.y - gC.y, gz = p.z - gC.z;
            if (gx * gx + gy * gy + gz * gz > gR2) return false;   // far from every capsule
            Vector3 sum = Vector3.zero; float sumW = 0f, best = 0f;
            for (int k = 0; k < nc; k++)
            {
                // broadphase: cheap squared-distance reject (this loop runs ~a million
                // times a frame across all nodes, so the sqrt-heavy math below must be rare)
                float bx = p.x - cm[k].x, by = p.y - cm[k].y, bz = p.z - cm[k].z;
                if (bx * bx + by * by + bz * bz > re2[k]) continue;
                Vector3 cp = Closest(p, ca[k], cb[k]);
                Vector3 d = p - cp; float dist = d.magnitude;
                float R = cr[k] + gap;
                if (dist >= R || dist < 1e-6f) continue;
                float pen = R - dist;
                float wgt = pen * pen;
                sum += d / dist * (pen * wgt); sumW += wgt;
                if (pen > best) best = pen;
            }
            if (sumW <= 1e-9f) return false;
            Vector3 dirv = sum / sumW;
            float dm = dirv.magnitude;
            if (dm < 1e-7f) return false;
            push = dirv / dm * best;
            return true;
        }

        // normalized penetration field for the soft dent (~3 cm of pen == full strength)
        public bool TryPushNorm(Vector3 p, out Vector3 pushNorm)
        {
            pushNorm = Vector3.zero;
            Vector3 push;
            if (!TryPushPlanar(p, radius, out push)) return false;
            pushNorm = push / 0.03f;
            return true;
        }

        // The push above, per component, for the per-node loops: the same numbers in the same
        // order, without a Vector3 temporary per step. The capsule axes were worked out when the
        // frame was captured.
        public bool PushPlanarC(float px, float py, float pz, float gap, out float ox, out float oy, out float oz)
        {
            ox = 0f; oy = 0f; oz = 0f;
            if (nc == 0) return false;
            float gx = px - gC.x, gy = py - gC.y, gz = pz - gC.z;
            if (gx * gx + gy * gy + gz * gz > gR2) return false;   // far from every capsule
            float sx = 0f, sy = 0f, sz = 0f, sumW = 0f, best = 0f;
            for (int k = 0; k < nc; k++)
            {
                Vector3 m = cm[k];
                float bx = px - m.x, by = py - m.y, bz = pz - m.z;
                if (bx * bx + by * by + bz * bz > re2[k]) continue;
                Vector3 a = ca[k];
                float cx, cy, cz;
                float sq = abSq[k];
                if (sq < 1e-10f) { cx = a.x; cy = a.y; cz = a.z; }
                else
                {
                    Vector3 v = ab[k];
                    // every Vector3 result of the original is a stored float here too
                    float ux = px - a.x, uy = py - a.y, uz = pz - a.z;
                    float dot = ux * v.x + uy * v.y + uz * v.z;
                    float t = dot / sq;
                    t = t < 0f ? 0f : (t > 1f ? 1f : t);
                    float mx = v.x * t, my = v.y * t, mz = v.z * t;
                    cx = a.x + mx; cy = a.y + my; cz = a.z + mz;
                }
                float dx = px - cx, dy = py - cy, dz = pz - cz;
                float dist = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                float R = cr[k] + gap;
                if (dist >= R || dist < 1e-6f) continue;
                float pen = R - dist;
                float wgt = pen * pen;
                float pw = pen * wgt;
                float qx = dx / dist, qy = dy / dist, qz = dz / dist;
                float tx = qx * pw, ty = qy * pw, tz = qz * pw;
                sx = sx + tx; sy = sy + ty; sz = sz + tz;
                sumW += wgt;
                if (pen > best) best = pen;
            }
            if (sumW <= 1e-9f) return false;
            float vx = sx / sumW, vy = sy / sumW, vz = sz / sumW;
            float dm = (float)System.Math.Sqrt(vx * vx + vy * vy + vz * vz);
            if (dm < 1e-7f) return false;
            float nx = vx / dm, ny = vy / dm, nz = vz / dm;
            ox = nx * best; oy = ny * best; oz = nz * best;
            return true;
        }

        // the box round all the capsules in `sub`
        public void Union(int[] sub, int ns, out Vector3 lo, out Vector3 hi)
        {
            float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
            for (int q = 0; q < ns; q++)
            {
                Vector3 a = amin[sub[q]], b = amax[sub[q]];
                if (a.x < x0) x0 = a.x; if (a.y < y0) y0 = a.y; if (a.z < z0) z0 = a.z;
                if (b.x > x1) x1 = b.x; if (b.y > y1) y1 = b.y; if (b.z > z1) z1 = b.z;
            }
            lo = new Vector3(x0, y0, z0); hi = new Vector3(x1, y1, z1);
        }

        // PushPlanarC over just the capsules in `sub` (from Near, so every other one has no node
        // inside its reach). The gap is the cloud's own radius, the one the boxes were made with.
        // Same numbers in the same order, as a capsule outside its box has dist >= R anyway.
        public bool PushPlanarSub(float px, float py, float pz, int[] sub, int ns, out float ox, out float oy, out float oz)
        {
            ox = 0f; oy = 0f; oz = 0f;
            float gap = radius;
            float sx = 0f, sy = 0f, sz = 0f, sumW = 0f, best = 0f;
            for (int q = 0; q < ns; q++)
            {
                int k = sub[q];
                Vector3 lo = amin[k], hi = amax[k];
                if (px < lo.x || px > hi.x || py < lo.y || py > hi.y || pz < lo.z || pz > hi.z) continue;
                Vector3 a = ca[k];
                float cx, cy, cz;
                float sq = abSq[k];
                if (sq < 1e-10f) { cx = a.x; cy = a.y; cz = a.z; }
                else
                {
                    Vector3 v = ab[k];
                    float ux = px - a.x, uy = py - a.y, uz = pz - a.z;
                    float dot = ux * v.x + uy * v.y + uz * v.z;
                    float t = dot / sq;
                    t = t < 0f ? 0f : (t > 1f ? 1f : t);
                    float mx = v.x * t, my = v.y * t, mz = v.z * t;
                    cx = a.x + mx; cy = a.y + my; cz = a.z + mz;
                }
                float dx = px - cx, dy = py - cy, dz = pz - cz;
                float dist = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                float R = cr[k] + gap;
                if (dist >= R || dist < 1e-6f) continue;
                float pen = R - dist;
                float wgt = pen * pen;
                float pw = pen * wgt;
                float qx = dx / dist, qy = dy / dist, qz = dz / dist;
                float tx = qx * pw, ty = qy * pw, tz = qz * pw;
                sx = sx + tx; sy = sy + ty; sz = sz + tz;
                sumW += wgt;
                if (pen > best) best = pen;
            }
            if (sumW <= 1e-9f) return false;
            float vx = sx / sumW, vy = sy / sumW, vz = sz / sumW;
            float dm = (float)System.Math.Sqrt(vx * vx + vy * vy + vz * vz);
            if (dm < 1e-7f) return false;
            float nx = vx / dm, ny = vy / dm, nz = vz / dm;
            ox = nx * best; oy = ny * best; oz = nz * best;
            return true;
        }

        public bool PushNormSub(float px, float py, float pz, int[] sub, int ns, out float ox, out float oy, out float oz)
        {
            if (!PushPlanarSub(px, py, pz, sub, ns, out ox, out oy, out oz)) return false;
            ox = ox / 0.03f; oy = oy / 0.03f; oz = oz / 0.03f;
            return true;
        }

        public bool PushNormC(float px, float py, float pz, out float ox, out float oy, out float oz)
        {
            if (!PushPlanarC(px, py, pz, radius, out ox, out oy, out oz)) return false;
            ox = ox / 0.03f; oy = oy / 0.03f; oz = oz / 0.03f;
            return true;
        }

        static bool SideL(string nm)
        {
            return nm.Contains("left") || nm.EndsWith("_l") || nm.EndsWith(".l") || nm.Contains("_l_");
        }
        static bool SideR(string nm)
        {
            return nm.Contains("right") || nm.EndsWith("_r") || nm.EndsWith(".r") || nm.Contains("_r_");
        }

        static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float sq = ab.sqrMagnitude;
            if (sq < 1e-10f) return a;
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / sq);
            return a + ab * t;
        }

        static float DistToSeg(Vector3 p, Vector3 a, Vector3 b)
        {
            return (p - Closest(p, a, b)).magnitude;
        }
    }

    // Per-region soft-body solver on WELDED position nodes (duplicate vertices along UV
    // seams move as one; simulating them independently tears the surface).
    //
    // Two-part update each frame:
    //   StepDynamics (substepped): springs, inertia, gravity, waves, oscillators.
    //   FieldAndWrite (once):      smooth collision field + cohesion + final output.
    public class SquishSim
    {
        public SquishRegion cfg;

        public int[] idx;            // representative mesh vertex per node
        public float[] w;            // node paint weight
        int[][] members;             // all duplicates per node
        int n;

        Vector3[] offset, vel, prevTarget;
        bool primed;
        bool jiggleWasIdle;
        int[][] nbr;
        float simT;

        // collision: separate smooth non-accumulating layer (UNITLESS field 0..~1,
        // scaled to metres only at output, so dent depth is independent of collider
        // radius AND of the jiggle maxOffset clamp)
        Vector3[] colCur, colTarget;
        Vector3[] colBase;           // per-node adaptive baseline (pose/breathing absorbed)
        float[] rawPen;              // per-node raw penetration this frame (pre-baseline)
        Vector3[] nSm;               // neighbour-smoothed normals (coherent dent direction)
        float[] needF;               // depth-field barrier: required clearance per node
        Vector3[] dirF;              // depth-field barrier: displacement direction per node
        Vector3[] hardOff;           // barrier layer (absolute target, separate from soft)
        Vector3[] totF;              // final combined offset (post cosmetic smoothing)
        float[] excF;                // per-node penetration EXCESS beyond the maxDent limiter

        // evacuation: excess penetration moves driver bones / the whole blob out of the way
        public Transform[] evacBones;                 // topmost driver bones (set by MeshProxy)
        public Vector3[] evacClusterPos;              // proxy-local root positions (fed per frame)
        public Vector3[] evacClusterDir; public float[] evacClusterExc;   // outputs per cluster
        // second, independent set: NESTED/child driver bones ("evacuate all bones" mode).
        // Kept separate so root binning (the validated behaviour) is untouched.
        public Transform[] evacBones2;
        public Vector3[] evacCluster2Pos;
        public Vector3[] evacCluster2Dir; public float[] evacCluster2Exc;
        public Vector3[] evacCur2W; public Vector3[] evacApplied2W;
        public int evacCluster2Count;
        public Vector3[] evacCurW, evacAppliedW;      // proxy-side spring/applied state (world)
        public int evacClusterCount;
        public Vector3 evacDir;                       // region-mean excess direction (proxy-local)
        public float evacExcess;                      // strongest excess this frame (m)
        Vector3 evacCur;                              // blob-shift spring state (proxy-local)
        float[] wSm;                 // neighbour-smoothed paint weights (noise-free ramp)
        float[] cSc;                 // cluster scalar scratch (depth-field smoothing)
        float prevPushMag;

        float[] clothH, clothV;
        Vector3 jelloPos, jelloVel;
        float[] jelloF;
        Vector3 swayPos, swayVel;
        float twist, twistVel;
        struct Wave { public Vector3 pos; public float t; public float amp; }
        readonly List<Wave> waves = new List<Wave>();
        float waveCooldown;

        // carried from dynamics to output
        Vector3 lastLocalDown, lastCentroid, lastCentroidVel;

        // coarse RBF clusters for collision smoothing: the contact field is projected onto
        // ~dozens of control points spread over the region and interpolated back, giving
        // big smooth blobby dents REGARDLESS of mesh density (graph diffusion smoothed only
        // a few millimetres on dense meshes, which read as facet-level "jello destruction").
        int K;
        Vector3[] clusterC;
        int[][] ncIdx; float[][] ncW;         // per-node: up to 4 clusters + weights
        int[][] cNbr; float[][] cNbrW;        // cluster-to-cluster smoothing weights
        Vector3[] cAcc, cVec; float[] cWsum;

        public Transform refBone;
        public Quaternion refRest;
        public bool refCaptured;

        public Vector3 boundCenter;
        public float boundRadius;

        // ---------- contact sleep gate ----------
        // The full field pipeline (~20 region passes + 2x narrowphase) only runs while a
        // collider is NEAR or residual energy exists. Everything else is a cheap
        // proximity check + decay. Wakes ~12cm BEFORE contact, so no first-touch lag.
        public float sleepT; public float lastFieldEnergy; bool asleepZeroed;
        public bool pendingBlewUp;
        // MAIN-THREAD CAPTURE for the async worker: bone-capsule primitives (proxy-local)
        // and the pose factor: the worker must never touch Transforms
        public Vector3[] capCp0, capCp1; public float[] capRad; public bool[] capValid;
        public float capturedPoseFactor = 1f;
        public void CaptureFrameInputs(Transform proxy)
        {
            int ncol = colCfg != null ? colCfg.Length : 0;
            if (capCp0 == null || capCp0.Length != ncol)
            { capCp0 = new Vector3[ncol]; capCp1 = new Vector3[ncol]; capRad = new float[ncol]; capValid = new bool[ncol]; }
            bool handsOut = Handoff.HandsOut;
            float ps = ncol > 0 ? Mathf.Max(0.0001f, proxy.lossyScale.x) : 1f;
            for (int c = 0; c < ncol; c++)
            {
                capValid[c] = false;
                if (!colCfg[c].enabled || !string.IsNullOrEmpty(colCfg[c].mesh)) continue;
                Transform ct = colTr != null ? colTr[c] : null;
                if (ct == null || (handsOut && Handoff.IsHandBone(ct))) continue;
                capCp0[c] = proxy.InverseTransformPoint(ct.position);
                capRad[c] = colCfg[c].radius / ps;
                capCp1[c] = colCfg[c].length > 0f
                    ? proxy.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length) : capCp0[c];
                capValid[c] = true;
            }
            capturedPoseFactor = 1f;
            if (cfg.gravityPoseOnly)
            {
                capturedPoseFactor = 0f;
                if (refBone != null && refCaptured)
                    capturedPoseFactor = Mathf.Clamp01(Quaternion.Angle(refRest, refBone.localRotation) / 45f);
            }
        }
        public bool CheckAwake(Vector3[] baked, Transform proxy, List<SquishSim> others, float dt)
        {
            if (!primed || n == 0) return true;              // prime on the normal path first
            // asleep StepDynamics doesn't run, so refresh the bound centre sparsely, as
            // the region rides the animation
            Vector3 cAcc = Vector3.zero; int cnt = 0;
            int stride = Mathf.Max(1, n / 128);
            for (int i = 0; i < n; i += stride) { if (idx[i] < baked.Length) { cAcc += baked[idx[i]]; cnt++; } }
            if (cnt > 0) boundCenter = cAcc / cnt;
            // radius refresh (conservative: grows with the sample, never shrinks): a
            // frozen radius under blendshape growth would erode the wake margin
            float rMaxS = 0f;
            for (int i = 0; i < n; i += stride)
                if (idx[i] < baked.Length)
                { float rd2 = (baked[idx[i]] - boundCenter).sqrMagnitude; if (rd2 > rMaxS) rMaxS = rd2; }
            boundRadius = Mathf.Max(boundRadius, Mathf.Sqrt(rMaxS) * 1.15f);
            float reach = boundRadius + 0.12f;
            bool near = false;
            int ncol = colCfg != null ? colCfg.Length : 0;
            for (int c = 0; c < ncol && !near; c++)
            {
                if (!colCfg[c].enabled) continue;
                if (!string.IsNullOrEmpty(colCfg[c].mesh))
                {
                    MeshColliderCloud cl = clouds != null && c < clouds.Length ? clouds[c] : null;
                    if (cl != null && cl.SphereNear(boundCenter, reach)) near = true;
                }
                else
                {
                    // the capture of this frame (proxy-local), taken just before this call
                    if (capValid == null || c >= capValid.Length || !capValid[c]) continue;
                    Vector3 cp0 = capCp0[c];
                    float rad = capRad[c];
                    Vector3 cp = cp0;
                    if (colCfg[c].length > 0f) cp = ClosestOnSegment(cp0, capCp1[c], boundCenter);
                    if ((boundCenter - cp).magnitude < rad + reach) near = true;
                }
            }
            if (!near && cfg.selfSquish > 0.001f && others != null)
                for (int o = 0; o < others.Count && !near; o++)
                {
                    SquishSim os = others[o];
                    if (os == this || os.boundRadius <= 0f || boundRadius <= 0f) continue;
                    if ((boundCenter - os.boundCenter).magnitude < (boundRadius + os.boundRadius) * 0.8f + 0.05f) near = true;
                }
            if (near || lastFieldEnergy > 1e-7f) { sleepT = 0f; asleepZeroed = false; return true; }
            sleepT += dt;
            return sleepT < 0.35f;                          // grace: let fields settle first
        }

        // asleep frame: ease evac home, decay residual dent once, then near-zero cost
        public void SleepFrame(Vector3[] disp, float dt)
        {
            if (UseRef) { SleepFrameRef(disp, dt); return; }
            evacExcess = 0f;
            if (evacClusterCount > 0) for (int k = 0; k < evacClusterCount; k++) evacClusterExc[k] = 0f;
            if (evacCluster2Count > 0) for (int k = 0; k < evacCluster2Count; k++) evacCluster2Exc[k] = 0f;
            evacCur = Vector3.Lerp(evacCur, Vector3.zero, 1f - Mathf.Exp(-8f * dt));
            if (asleepZeroed || colCur == null || !primed) { asleepZeroed = true; return; }
            float k2 = Mathf.Exp(-10f * dt);
            float maxSq = 0f;
            bool hoOk = hardOff != null && hardOff.Length >= n, cbOk = colBase != null && colBase.Length >= n, tfOk = totF != null && totF.Length >= n;
            bool memOk = memMax < disp.Length;
            for (int i = 0; i < n; i++)
            {
                Vector3 c = colCur[i];
                float cx = c.x * k2, cy = c.y * k2, cz = c.z * k2;
                colCur[i] = new Vector3(cx, cy, cz);
                float hx = 0f, hy = 0f, hz = 0f;
                if (hoOk)
                {
                    Vector3 h = hardOff[i];
                    hx = h.x * k2; hy = h.y * k2; hz = h.z * k2;
                    hardOff[i] = new Vector3(hx, hy, hz);
                }
                // the adaptive baseline must decay too: frozen through sleep it suppresses
                // (shallows) the first press after waking
                if (cbOk)
                {
                    Vector3 b = colBase[i];
                    float bx = b.x * k2, by = b.y * k2, bz = b.z * k2;
                    colBase[i] = new Vector3(bx, by, bz);
                    float bs = bx * bx + by * by + bz * bz;
                    if (bs > maxSq) maxSq = bs;
                }
                float tx = cx + hx, ty = cy + hy, tz = cz + hz;
                Vector3 t2 = new Vector3(tx, ty, tz);
                if (tfOk) totF[i] = t2;
                float m2 = tx * tx + ty * ty + tz * tz; if (m2 > maxSq) maxSq = m2;
                int a = memS[i], e = memS[i + 1];
                if (memOk) for (int j = a; j < e; j++) { Vector3 d = disp[memL[j]]; disp[memL[j]] = new Vector3(d.x + tx, d.y + ty, d.z + tz); }
                else for (int j = a; j < e; j++) if (memL[j] < disp.Length) { Vector3 d = disp[memL[j]]; disp[memL[j]] = new Vector3(d.x + tx, d.y + ty, d.z + tz); }
            }
            if (maxSq < 1e-10f) asleepZeroed = true;
        }

        // the original, for the bench
        void SleepFrameRef(Vector3[] disp, float dt)
        {
            evacExcess = 0f;
            if (evacClusterCount > 0) for (int k = 0; k < evacClusterCount; k++) evacClusterExc[k] = 0f;
            if (evacCluster2Count > 0) for (int k = 0; k < evacCluster2Count; k++) evacCluster2Exc[k] = 0f;
            evacCur = Vector3.Lerp(evacCur, Vector3.zero, 1f - Mathf.Exp(-8f * dt));
            if (asleepZeroed || colCur == null || !primed) { asleepZeroed = true; return; }
            float k2 = Mathf.Exp(-10f * dt);
            float maxSq = 0f;
            for (int i = 0; i < n; i++)
            {
                colCur[i] *= k2;
                if (hardOff != null && i < hardOff.Length) hardOff[i] *= k2;
                // the adaptive baseline must decay too: frozen through sleep it suppresses
                // (shallows) the first press after waking
                if (colBase != null && i < colBase.Length)
                { colBase[i] *= k2; if (colBase[i].sqrMagnitude > maxSq) maxSq = colBase[i].sqrMagnitude; }
                Vector3 t2 = colCur[i] + (hardOff != null && i < hardOff.Length ? hardOff[i] : Vector3.zero);
                if (totF != null && i < totF.Length) totF[i] = t2;
                float m2 = t2.sqrMagnitude; if (m2 > maxSq) maxSq = m2;
                int[] mem = members[i];
                for (int mIdx = 0; mIdx < mem.Length; mIdx++)
                    if (mem[mIdx] < disp.Length) disp[mem[mIdx]] += t2;
            }
            if (maxSq < 1e-10f) asleepZeroed = true;
        }

        public Transform[] colTr;
        public SquishCollider[] colCfg;
        public MeshColliderCloud[] clouds;

        public void Build(SquishRegion region, Mesh restMesh, int[] weldOf, List<int>[] weldMembers)
        {
            Build(region, restMesh.triangles, weldOf, weldMembers);
        }

        public void Build(SquishRegion region, int[] tris, int[] weldOf, List<int>[] weldMembers)
        {
            cfg = region;
            simT = 0f;

            Dictionary<int, int> nodeOfWeld = new Dictionary<int, int>();
            List<int> repList = new List<int>();
            List<float> wList = new List<float>();
            for (int i = 0; i < region.vertIndex.Count; i++)
            {
                int vi = region.vertIndex[i];
                if (vi >= weldOf.Length) continue;
                int wg = weldOf[vi];
                int node;
                if (!nodeOfWeld.TryGetValue(wg, out node))
                {
                    node = repList.Count;
                    nodeOfWeld[wg] = node;
                    repList.Add(weldMembers[wg][0]);
                    wList.Add(region.weight[i]);
                }
                else if (region.weight[i] > wList[node]) wList[node] = region.weight[i];
            }
            n = repList.Count;
            idx = repList.ToArray(); w = wList.ToArray();
            members = new int[n][];
            foreach (KeyValuePair<int, int> kv in nodeOfWeld)
                members[kv.Value] = weldMembers[kv.Key].ToArray();

            offset = new Vector3[n]; vel = new Vector3[n]; prevTarget = new Vector3[n];
            colCur = new Vector3[n]; colTarget = new Vector3[n]; colBase = new Vector3[n];
            prevPushMag = 0f; evacCur = Vector3.zero;
            clothH = new float[n]; clothV = new float[n]; jelloF = new float[n];
            jelloPos = Vector3.zero; jelloVel = Vector3.zero;
            swayPos = Vector3.zero; swayVel = Vector3.zero; twist = 0f; twistVel = 0f;
            primed = false; waves.Clear();

            List<int>[] adj = new List<int>[n];
            for (int i = 0; i < n; i++) adj[i] = new List<int>(6);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int na, nb, nc;
                bool ha = nodeOfWeld.TryGetValue(weldOf[tris[t]], out na);
                bool hb = nodeOfWeld.TryGetValue(weldOf[tris[t + 1]], out nb);
                bool hc = nodeOfWeld.TryGetValue(weldOf[tris[t + 2]], out nc);
                if (ha && hb && na != nb) AddEdge(adj, na, nb);
                if (hb && hc && nb != nc) AddEdge(adj, nb, nc);
                if (ha && hc && na != nc) AddEdge(adj, na, nc);
            }
            nbr = new int[n][];
            for (int i = 0; i < n; i++) nbr[i] = adj[i].ToArray();
            BuildFlat();
        }

        static void AddEdge(List<int>[] adj, int a, int b)
        {
            if (!adj[a].Contains(b)) adj[a].Add(b);
            if (!adj[b].Contains(a)) adj[b].Add(a);
        }

        float diagTimer;

        void BuildClusters(Vector3[] baked, float rMax)
        {
            float cell = Mathf.Max(0.01f, rMax / 3.2f);
            Dictionary<long, int> grid = new Dictionary<long, int>();
            List<Vector3> sums = new List<Vector3>();
            List<int> counts = new List<int>();
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[idx[i]];
                long k = ((long)(Mathf.FloorToInt(p.x / cell) & 0xFFFFF) << 40)
                       | ((long)(Mathf.FloorToInt(p.y / cell) & 0xFFFFF) << 20)
                       | (long)(Mathf.FloorToInt(p.z / cell) & 0xFFFFF);
                int c;
                if (!grid.TryGetValue(k, out c)) { c = sums.Count; grid[k] = c; sums.Add(Vector3.zero); counts.Add(0); }
                sums[c] += p; counts[c]++;
            }
            K = sums.Count;
            clusterC = new Vector3[K];
            for (int c = 0; c < K; c++) clusterC[c] = sums[c] / Mathf.Max(1, counts[c]);
            cAcc = new Vector3[K]; cVec = new Vector3[K]; cWsum = new float[K];

            float sig = cell; float inv2s2 = 1f / (2f * sig * sig);

            // cluster-to-cluster smoothing weights (gaussian by centre distance, incl. self)
            cNbr = new int[K][]; cNbrW = new float[K][];
            for (int a = 0; a < K; a++)
            {
                List<int> ids = new List<int>(); List<float> ws = new List<float>();
                for (int b = 0; b < K; b++)
                {
                    float d2 = (clusterC[a] - clusterC[b]).sqrMagnitude;
                    if (d2 > (2.2f * cell) * (2.2f * cell)) continue;
                    ids.Add(b); ws.Add(Mathf.Exp(-d2 * inv2s2));
                }
                float tot = 0f; for (int j = 0; j < ws.Count; j++) tot += ws[j];
                for (int j = 0; j < ws.Count; j++) ws[j] /= Mathf.Max(1e-6f, tot);
                cNbr[a] = ids.ToArray(); cNbrW[a] = ws.ToArray();
            }

            // per-node: top-4 nearest clusters with gaussian weights (normalised)
            ncIdx = new int[n][]; ncW = new float[n][];
            int[] bi = new int[4]; float[] bw = new float[4];
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[idx[i]];
                bi[0] = bi[1] = bi[2] = bi[3] = -1; bw[0] = bw[1] = bw[2] = bw[3] = 0f;
                // once all four slots are taken a cluster has to beat the fourth: the ones whose
                // exponent is clearly below it are skipped without the Exp (they cannot enter)
                float floorLog = float.NegativeInfinity;
                for (int c = 0; c < K; c++)
                {
                    float arg = -(p - clusterC[c]).sqrMagnitude * inv2s2;
                    if (arg < floorLog) continue;
                    float g = Mathf.Exp(arg);
                    for (int s = 0; s < 4; s++)
                        if (g > bw[s])
                        {
                            for (int t = 3; t > s; t--) { bw[t] = bw[t - 1]; bi[t] = bi[t - 1]; }
                            bw[s] = g; bi[s] = c; break;
                        }
                    if (bw[3] > 0f) floorLog = (float)System.Math.Log(bw[3]) - 0.01f;
                }
                float sum = bw[0] + bw[1] + bw[2] + bw[3];
                int cnt = 0; for (int s = 0; s < 4; s++) if (bi[s] >= 0 && bw[s] > 1e-5f) cnt++;
                ncIdx[i] = new int[cnt]; ncW[i] = new float[cnt];
                int at = 0;
                for (int s = 0; s < 4; s++)
                    if (bi[s] >= 0 && bw[s] > 1e-5f) { ncIdx[i][at] = bi[s]; ncW[i][at] = bw[s] / Mathf.Max(1e-6f, sum); at++; }
            }
            FlattenClusters();

            // the first few builds are compared with the plain search over every cluster
            if (System.Threading.Interlocked.Increment(ref clusterChecks) <= 8)
            {
                int bad = 0, tot = 0; float big = 0f;
                for (int i = 0; i < n; i++)
                {
                    int[] ri; float[] rw;
                    ClustersRef(baked[idx[i]], inv2s2, out ri, out rw);
                    tot += 1 + ri.Length;
                    if (ri.Length != ncIdx[i].Length) { bad++; continue; }
                    for (int j = 0; j < ri.Length; j++)
                    {
                        if (ri[j] != ncIdx[i][j]) bad++;
                        CmpS(rw[j], ncW[i][j], ref bad, ref tot, ref big);
                    }
                }
                p2Log = (p2Log != null ? p2Log + "\n" : "") + SquishLine("squish clusters", bad, tot, big);
            }
        }
        static int clusterChecks;

        // the original search, for the check above
        void ClustersRef(Vector3 p, float inv2s2, out int[] oi, out float[] ow)
        {
            int[] bi = { -1, -1, -1, -1 }; float[] bw = { 0f, 0f, 0f, 0f };
            for (int c = 0; c < K; c++)
            {
                float g = Mathf.Exp(-(p - clusterC[c]).sqrMagnitude * inv2s2);
                for (int s = 0; s < 4; s++)
                    if (g > bw[s])
                    {
                        for (int t = 3; t > s; t--) { bw[t] = bw[t - 1]; bi[t] = bi[t - 1]; }
                        bw[s] = g; bi[s] = c; break;
                    }
            }
            float sum = bw[0] + bw[1] + bw[2] + bw[3];
            int cnt = 0; for (int s = 0; s < 4; s++) if (bi[s] >= 0 && bw[s] > 1e-5f) cnt++;
            oi = new int[cnt]; ow = new float[cnt];
            int at = 0;
            for (int s = 0; s < 4; s++)
                if (bi[s] >= 0 && bw[s] > 1e-5f) { oi[at] = bi[s]; ow[at] = bw[s] / Mathf.Max(1e-6f, sum); at++; }
        }

        // ==================== dynamics (substepped) ====================
        // the original dynamics, one substep per call (the bench and the self-check run it)
        void StepDynamicsRef(Vector3[] baked, Vector3[] normals, float dt, Vector3 localDown, Transform proxy)
        {
            if (n == 0) return;
            simT += dt;
            lastLocalDown = localDown;

            if (!primed)
            {
                for (int i = 0; i < n; i++) prevTarget[i] = baked[idx[i]];
                Vector3 c0 = Vector3.zero;
                for (int i = 0; i < n; i++) c0 += baked[idx[i]];
                c0 /= n;
                float rMax = 0.0001f;
                for (int i = 0; i < n; i++)
                { float r = (baked[idx[i]] - c0).magnitude; if (r > rMax) rMax = r; }
                for (int i = 0; i < n; i++)
                    jelloF[i] = Mathf.Cos(Mathf.PI * (baked[idx[i]] - c0).magnitude / rMax);
                BuildClusters(baked, rMax);
                primed = true;
            }

            float poseFactor = capturedPoseFactor;   // captured main-side (refBone is a Transform)
            Vector3 grav = localDown * (cfg.gravity * 0.6f * poseFactor);

            float stiff = Mathf.Max(0.5f, cfg.stiffness);
            float damp = Mathf.Clamp01(cfg.damping);
            float clothC2 = Mathf.Lerp(40f, 400f, Mathf.Clamp01(cfg.clothSize)) * Mathf.Max(0.05f, cfg.waveSpeed);
            // overall settle time: every decay below runs decayMul times faster (1 = as tuned)
            float dmul = SoftBodySuite.JiggleGlobal.decayMul;
            float clothDampMul = Mathf.Exp(-2.5f * dt * dmul);
            float jelloOmega = 2f * Mathf.PI * Mathf.Lerp(6f, 1.5f, Mathf.Clamp01(cfg.jelloSize)) * Mathf.Max(0.05f, cfg.waveSpeed);

            Vector3 centroid = Vector3.zero, prevCentroid = Vector3.zero;
            for (int i = 0; i < n; i++) { centroid += baked[idx[i]]; prevCentroid += prevTarget[i]; }
            centroid /= n; prevCentroid /= n;
            Vector3 dc = centroid - prevCentroid;
            bool teleport = dc.sqrMagnitude > 0.04f;
            Vector3 centroidVel = teleport ? Vector3.zero : dc / Mathf.Max(dt, 1e-5f);
            lastCentroid = centroid; lastCentroidVel = centroidVel;

            waveCooldown -= dt;
            if (cfg.liquid > 0.001f && waveCooldown <= 0f && centroidVel.magnitude > 0.25f)
            {
                Wave wv; wv.pos = centroid; wv.t = 0f;
                wv.amp = Mathf.Min(0.03f, centroidVel.magnitude * 0.01f) * cfg.liquid;
                waves.Add(wv); if (waves.Count > 6) waves.RemoveAt(0);
                waveCooldown = 0.15f;
            }
            for (int k = waves.Count - 1; k >= 0; k--)
            {
                Wave wv = waves[k]; wv.t += dt * Mathf.Max(0.05f, cfg.waveSpeed); waves[k] = wv;
                if (wv.t > 2.5f) waves.RemoveAt(k);
            }

            if (cfg.jello > 0.001f)
            {
                if (!teleport) jelloVel -= dc * 14f;
                jelloVel += -jelloOmega * jelloOmega * jelloPos * dt;
                jelloVel *= Mathf.Exp(-2.0f * dt * dmul);
                jelloPos += jelloVel * dt;
                float jm = jelloPos.magnitude; if (jm > 0.1f) jelloPos *= 0.1f / jm;
            }
            else { jelloPos = Vector3.zero; jelloVel = Vector3.zero; }

            if (cfg.sway > 0.001f)
            {
                Vector3 lat = dc - localDown * Vector3.Dot(dc, localDown);
                if (!teleport) swayVel -= lat * 10f;
                float swOmega = 2f * Mathf.PI * 1.3f * Mathf.Max(0.05f, cfg.waveSpeed);
                swayVel += -swOmega * swOmega * swayPos * dt;
                swayVel *= Mathf.Exp(-1.6f * dt * dmul);
                swayPos += swayVel * dt;
                float sm = swayPos.magnitude; if (sm > 0.08f) swayPos *= 0.08f / sm;
            }
            else { swayPos = Vector3.zero; swayVel = Vector3.zero; }

            if (cfg.twistJiggle > 0.001f)
            {
                Vector3 lat = dc - localDown * Vector3.Dot(dc, localDown);
                Vector3 fwd = Vector3.Cross(localDown, Vector3.right);
                if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.Cross(localDown, Vector3.forward);
                if (!teleport) twistVel -= Vector3.Dot(Vector3.Cross(localDown, lat), fwd.normalized) * 40f;
                float twOmega = 2f * Mathf.PI * 2.0f * Mathf.Max(0.05f, cfg.waveSpeed);
                twistVel += -twOmega * twOmega * twist * dt;
                twistVel *= Mathf.Exp(-1.8f * dt * dmul);
                twist += twistVel * dt;
                twist = Mathf.Clamp(twist, -0.6f, 0.6f);
            }
            else { twist = 0f; twistVel = 0f; }

            float maxOff = Mathf.Max(0.001f, cfg.maxOffset);
            float dampMul = Mathf.Pow(1f - damp, dt * 30f * dmul);
            float r2max = 0f;

            // JIGGLE AT ZERO = NO DYNAMICS. The spring/inertia integration below feeds
            // offset[], which the output stage multiplies by cfg.jiggle, so with the
            // amplitude at 0 (contact-only setups) every bit of it is discarded. Track
            // the skinned pose so nothing snaps when it is turned back up, and skip.
            bool jiggleIdle = cfg.jiggle <= 0.0001f;
            if (jiggleIdle)
            {
                for (int i = 0; i < n; i++)
                {
                    int vi0 = idx[i];
                    if (vi0 < baked.Length) prevTarget[i] = baked[vi0];
                    if (!jiggleWasIdle) { offset[i] = Vector3.zero; vel[i] = Vector3.zero; }
                }
                jiggleWasIdle = true;
            }
            else jiggleWasIdle = false;

            if (!jiggleIdle)
            for (int i = 0; i < n; i++)
            {
                int vi = idx[i];
                if (vi >= baked.Length) continue;
                Vector3 target = baked[vi];
                Vector3 db = target - prevTarget[i];
                prevTarget[i] = target;
                if (db.sqrMagnitude > 0.04f) db = Vector3.zero;

                vel[i] -= db * (cfg.bounce * 18f * w[i]);

                Vector3 F = offset[i] * (-stiff) + grav * w[i];
                vel[i] += F * dt;
                vel[i] *= dampMul;
                offset[i] += vel[i] * dt;

                float m = offset[i].magnitude;
                if (m > maxOff) { offset[i] *= maxOff / m; vel[i] *= 0.5f; }

                if (cfg.clothRipple > 0.001f && nbr[i].Length > 0)
                {
                    clothV[i] -= Vector3.Dot(db, normals[vi]) * 6f * w[i];
                    float lapH = 0f;
                    int[] nb = nbr[i];
                    for (int j = 0; j < nb.Length; j++) lapH += clothH[nb[j]];
                    lapH = lapH / nb.Length - clothH[i];
                    clothV[i] += (clothC2 * lapH - 30f * clothH[i]) * dt;
                    clothV[i] *= clothDampMul;
                    clothH[i] += clothV[i] * dt;
                    clothH[i] = Mathf.Clamp(clothH[i], -maxOff, maxOff);
                }
                else clothH[i] = 0f;

                float rr = (target + offset[i] - lastCentroid).sqrMagnitude;
                if (rr > r2max) r2max = rr;
            }
            boundCenter = lastCentroid;
            boundRadius = Mathf.Sqrt(r2max);
        }

        // ==================== collision field + output (once per frame) ====================
        // the original collision field and output (the bench and the self-check run it)
        void FieldAndWriteRef(Vector3[] baked, Vector3[] normals, Vector3[] disp,
                              float dt, List<SquishSim> others, Transform proxy)
        {
            if (n == 0 || !primed) return;
            Vector3 localDown = lastLocalDown;
            float maxOff = Mathf.Max(0.001f, cfg.maxOffset);

            // cohesion on the jiggle offsets (keeps the blob connected)
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i];
                    if (nb.Length == 0) continue;
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += offset[nb[j]];
                    avg /= nb.Length;
                    offset[i] = Vector3.Lerp(offset[i], avg, 0.22f);
                }

            // ---- raw UNITLESS penetration field (0..1 per collider, dir * pen/radius) ----
            System.Array.Clear(colTarget, 0, colTarget.Length);
            int ncol = colCfg != null ? colCfg.Length : 0;
            for (int c = 0; c < ncol; c++)
            {
                if (!colCfg[c].enabled) continue;
                bool isMesh = !string.IsNullOrEmpty(colCfg[c].mesh);
                MeshColliderCloud cl = (isMesh && clouds != null && c < clouds.Length) ? clouds[c] : null;
                if (isMesh && cl == null) continue;
                if (!isMesh && (capValid == null || c >= capValid.Length || !capValid[c])) continue;

                Vector3 cp0 = Vector3.zero, cp1 = Vector3.zero; float rad = 0f;
                if (!isMesh)
                {
                    // captured on the main thread (worker-safe)
                    cp0 = capCp0[c]; cp1 = capCp1[c]; rad = capRad[c];
                }

                for (int i = 0; i < n; i++)
                {
                    Vector3 p = baked[idx[i]];
                    if (isMesh)
                    {
                        Vector3 pn;
                        if (cl.TryPushNorm(p, out pn)) colTarget[i] += pn;
                    }
                    else
                    {
                        Vector3 cp = colCfg[c].length > 0f ? ClosestOnSegment(cp0, cp1, p) : cp0;
                        Vector3 d = p - cp; float dist = d.magnitude;
                        if (dist < rad && dist > 1e-6f) colTarget[i] += d / dist * (1f - dist / rad);
                    }
                }
            }

            // region-vs-region (breasts pressing together), unitless
            if (cfg.selfSquish > 0.001f && others != null)
            {
                float lvl = Mathf.Clamp(cfg.selfSquish, 0f, 2f) * 0.5f;
                for (int o = 0; o < others.Count; o++)
                {
                    SquishSim os = others[o];
                    if (os == this || os.boundRadius <= 0f || boundRadius <= 0f) continue;
                    Vector3 dC = boundCenter - os.boundCenter;
                    float dist = dC.magnitude;
                    float span = (boundRadius + os.boundRadius) * 0.8f;
                    float overlap = span - dist;
                    if (overlap <= 0f || dist < 1e-5f) continue;
                    Vector3 dir = dC / dist;
                    float inv2s2 = 1f / (2f * os.boundRadius * os.boundRadius + 1e-6f);
                    float ovNorm = Mathf.Clamp01(overlap / Mathf.Max(0.02f, span * 0.5f));
                    for (int i = 0; i < n; i++)
                    {
                        float d2 = (baked[idx[i]] - os.boundCenter).sqrMagnitude;
                        colTarget[i] += dir * (ovNorm * lvl * Mathf.Exp(-d2 * inv2s2));
                    }
                }
            }

            float dbgRaw = 0f;
            if (MeshProxy.debugDraw)
                for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > dbgRaw) dbgRaw = m2; }

            // per-node cap + ADAPTIVE baseline (sustained pose/breathing contact absorbed
            // slowly; new pokes act instantly; released contact recovers fast)
            float upA = 1f - Mathf.Exp(-dt / 6f);
            float dnA = 1f - Mathf.Exp(-dt / 0.5f);
            if (rawPen == null || rawPen.Length != n) rawPen = new float[n];
            for (int i = 0; i < n; i++)
            {
                Vector3 raw = colTarget[i];
                float rm = raw.magnitude;
                if (rm > 1.5f) { raw *= 1.5f / rm; rm = 1.5f; }
                rawPen[i] = rm;
                // absorb only WEAK sustained contact (resting pose / breathing). A real press
                // (strong pen) must never be absorbed or the dent decays during a hold and
                // the skin creeps back over the collider until it's swallowed.
                bool rising = rm * rm > colBase[i].sqrMagnitude;
                float a = rising ? (rm > 0.3f ? 0f : upA) : dnA;
                colBase[i] = Vector3.Lerp(colBase[i], raw, a);
                float bm = colBase[i].magnitude;
                if (bm > 0.3f) colBase[i] *= 0.3f / bm;   // baseline can never hide more than this
                float effM = Mathf.Max(0f, rm - colBase[i].magnitude);
                colTarget[i] = rm > 1e-6f ? raw * (effM / rm) : Vector3.zero;
            }

            float dbgEff = 0f;
            if (MeshProxy.debugDraw)
                for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > dbgEff) dbgEff = m2; }

            // ---- cluster RBF smoothing: project the contact field onto coarse control
            // points and interpolate back for a big soft blobby dent at ANY mesh density,
            // peak-preserved so smoothing widens the dent without flattening it.
            if (K > 0 && ncIdx != null)
            {
                float peakBefore = 0f;
                for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > peakBefore) peakBefore = m2; }

                // MAX-projection: each cluster takes its strongest contact (an averaging
                // projection diluted sparse contact ~15x: raw 0.96 came out as rbf 0.05)
                System.Array.Clear(cVec, 0, K);
                for (int i = 0; i < n; i++)
                {
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    for (int j = 0; j < ci.Length; j++)
                    {
                        Vector3 cand = colTarget[i] * cw[j];
                        if (cand.sqrMagnitude > cVec[ci[j]].sqrMagnitude) cVec[ci[j]] = cand;
                    }
                }
                // one smoothing pass across clusters
                for (int c = 0; c < K; c++)
                {
                    Vector3 s = Vector3.zero;
                    int[] ids = cNbr[c]; float[] ws = cNbrW[c];
                    for (int j = 0; j < ids.Length; j++) s += cVec[ids[j]] * ws[j];
                    cAcc[c] = s;
                }
                for (int i = 0; i < n; i++)
                {
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    Vector3 v = Vector3.zero;
                    for (int j = 0; j < ci.Length; j++) v += cAcc[ci[j]] * cw[j];
                    colTarget[i] = v;
                }

                if (peakBefore > 1e-10f)
                {
                    float peakAfter = 0f;
                    for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > peakAfter) peakAfter = m2; }
                    float boost = Mathf.Min(6f, Mathf.Sqrt(peakBefore) / Mathf.Max(1e-5f, Mathf.Sqrt(peakAfter)));
                    for (int i = 0; i < n; i++) colTarget[i] *= boost;
                }
            }

            float dbgRbf = 0f;
            for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > dbgRbf) dbgRbf = m2; }

            // depth scale: user override, else proportional to the REGION SIZE
            float dentMax = cfg.squishDepth > 0.001f
                ? cfg.squishDepth
                : Mathf.Clamp(boundRadius * 0.4f, 0.02f, 0.08f);
            float squishS = Mathf.Clamp(cfg.squish, 0f, 2f);
            float rigidS = Mathf.Clamp(cfg.bulge, 0f, 2f);

            Vector3 meanPush = Vector3.zero;
            for (int i = 0; i < n; i++) meanPush += colTarget[i];
            meanPush /= n;
            float pushMag = meanPush.magnitude;
            if (pushMag - prevPushMag > 0.005f && pushMag > 1e-5f)
            {
                Vector3 kd = meanPush / pushMag;
                for (int i = 0; i < n; i++) vel[i] += kd * ((pushMag - prevPushMag) * dentMax * 25f * w[i]);
            }
            prevPushMag = pushMag;

            // sideways volume bulge: flesh displaced by the contact flows outward around it
            Vector3 contactC = Vector3.zero; float contactW = 0f;
            for (int i = 0; i < n; i++)
            {
                float m = colTarget[i].magnitude;
                contactC += baked[idx[i]] * m; contactW += m;
            }
            if (contactW > 1e-5f) contactC /= contactW;
            Vector3 meanDir = pushMag > 1e-6f ? meanPush / pushMag : Vector3.zero;
            if (contactW > 1e-5f && pushMag > 0.01f && cfg.bulge > 0.001f)
            {
                float sigma = Mathf.Max(0.03f, boundRadius * 0.8f);
                float inv2s2 = 1f / (2f * sigma * sigma);
                for (int i = 0; i < n; i++)
                {
                    Vector3 radial = baked[idx[i]] - contactC;
                    radial -= meanDir * Vector3.Dot(radial, meanDir);   // sideways only
                    float rl = radial.magnitude;
                    if (rl < 1e-5f) continue;
                    float g = Mathf.Exp(-rl * rl * inv2s2);
                    colTarget[i] += radial / rl * (pushMag * rigidS * 0.9f * g);
                }
            }

            float ease = 1f - Mathf.Exp(-14f * dt);
            float colCap = dentMax * 1.3f;
            for (int i = 0; i < n; i++)
            {
                // soft layer: dimple (squish) + whole-blob shift (bulge shares with sideways flow)
                Vector3 tgtC = colTarget[i] * (dentMax * squishS * 0.5f * w[i]) + meanPush * (dentMax * rigidS * 0.5f * w[i]);
                float cm = tgtC.magnitude;
                if (cm > colCap) tgtC *= colCap / cm;
                // UNIFORM ease only: a per-vert sticky/slow-release switch made adjacent
                // verts hold dents 4cm apart (11x edge stretch, THE shard source; measured
                // via the F11 dump). Hold-persistence is the barrier layer's job now.
                colCur[i] = Vector3.Lerp(colCur[i], tgtC, ease);
            }

            // ---- DEPTH-FIELD barrier: instead of per-vert positional projection (which
            // always ends up fighting whatever smoothing follows it: the shard machine),
            // measure a SCALAR "how deep must this vert dent to clear the collider",
            // smooth that scalar over the RBF clusters (a scalar can't fight anything),
            // and displace along a smoothed direction field by the smoothed depth.
            // Contact verts clear exactly; neighbours get an interpolated smooth skirt.
            if (nSm == null || nSm.Length != n) nSm = new Vector3[n];
            for (int i = 0; i < n; i++) nSm[i] = normals[idx[i]];
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i]; if (nb.Length == 0) continue;
                    Vector3 s = nSm[i];
                    for (int j = 0; j < nb.Length; j++) s += nSm[nb[j]];
                    float sm = s.magnitude;
                    if (sm > 1e-6f) nSm[i] = s / sm;
                }

            if (needF == null || needF.Length != n) { needF = new float[n]; dirF = new Vector3[n]; hardOff = new Vector3[n]; excF = new float[n]; }
            for (int i = 0; i < n; i++)
            {
                needF[i] = 0f; dirF[i] = -nSm[i]; excF[i] = 0f;
                Vector3 p = baked[idx[i]] + colCur[i];
                for (int c = 0; c < ncol; c++)
                {
                    if (!colCfg[c].enabled) continue;
                    bool isMesh = !string.IsNullOrEmpty(colCfg[c].mesh);
                    if (isMesh)
                    {
                        MeshColliderCloud cl = (clouds != null && c < clouds.Length) ? clouds[c] : null;
                        if (cl == null) continue;
                        Vector3 push;
                        if (cl.TryPushPlanar(p, cl.radius, out push))
                        {
                            // (no per-vert outward-drift strip: binary per-vert edits of the
                            // soft layer create neighbour divergence, same class as the
                            // sticky-ease shard bug)
                            float pm = push.magnitude;
                            if (pm < 1e-6f) continue;
                            // OCCLUSION BIAS: target the skin slightly BELOW the collider
                            // surface. Skin exactly AT the surface renders grazing slivers
                            // (the torn edge); skin just under it is cleanly occluded by the
                            // glove: the contact boundary becomes invisible by construction.
                            float depth = pm - cl.radius - 0.003f;
                            // PENETRATION LIMITER: past maxDent the flesh "gives way" and the
                            // excess feeds the evacuation layers instead of deepening the dent
                            float dentCap = cfg.maxDent > 0.005f ? cfg.maxDent : 0.07f;
                            if (depth > dentCap)
                            {
                                float exc = depth - dentCap;
                                if (exc > 0.2f) exc = 0.2f;
                                if (exc > excF[i]) excF[i] = exc;
                                depth = dentCap;
                            }
                            if (depth <= needF[i]) continue;
                            needF[i] = depth;
                            // direction by ALIGNMENT: radial when it wouldn't wrap the skin
                            // over the collider (cleavage/sides), inward dive otherwise
                            dirF[i] = Vector3.Dot(push, nSm[i]) < pm * 0.25f ? push / pm : -nSm[i];
                        }
                    }
                    else
                    {
                        if (capValid == null || c >= capValid.Length || !capValid[c]) continue;
                        Vector3 cp0 = capCp0[c];   // captured main-side (worker-safe)
                        float rad = capRad[c];
                        Vector3 cp = cp0;
                        if (colCfg[c].length > 0f)
                            cp = ClosestOnSegment(cp0, capCp1[c], p);
                        Vector3 d = p - cp; float dist = d.magnitude;
                        if (dist < rad && dist > 1e-6f && rad - dist > needF[i])
                        { needF[i] = rad - dist; dirF[i] = d / dist; }
                    }
                }
            }

            // evacuation aggregation: bin the excess by nearest driver-bone cluster and
            // as a whole-region mean (for the boneless blob-shift fallback)
            evacExcess = 0f; Vector3 evacDirAcc = Vector3.zero;
            if (evacClusterCount > 0)
                for (int k = 0; k < evacClusterCount; k++) { evacClusterExc[k] = 0f; evacClusterDir[k] = Vector3.zero; }
            if (evacCluster2Count > 0)
                for (int k = 0; k < evacCluster2Count; k++) { evacCluster2Exc[k] = 0f; evacCluster2Dir[k] = Vector3.zero; }
            for (int i = 0; i < n; i++)
            {
                if (excF[i] <= 0f) continue;
                Vector3 d = dirF[i];
                if (excF[i] > evacExcess) evacExcess = excF[i];
                evacDirAcc += d * excF[i];
                if (evacClusterCount > 0)
                {
                    int best = 0; float bd = float.MaxValue;
                    Vector3 bp = baked[idx[i]];
                    for (int k = 0; k < evacClusterCount; k++)
                    {
                        float dd = (bp - evacClusterPos[k]).sqrMagnitude;
                        if (dd < bd) { bd = dd; best = k; }
                    }
                    if (excF[i] > evacClusterExc[best]) evacClusterExc[best] = excF[i];
                    evacClusterDir[best] += d * excF[i];
                }
                if (evacCluster2Count > 0)
                {
                    // child set binned independently (nearest child bone): the residual
                    // excess a child sees already includes the parent's applied shift
                    int b2 = 0; float bd2 = float.MaxValue;
                    Vector3 bp2 = baked[idx[i]];
                    for (int k = 0; k < evacCluster2Count; k++)
                    {
                        float dd = (bp2 - evacCluster2Pos[k]).sqrMagnitude;
                        if (dd < bd2) { bd2 = dd; b2 = k; }
                    }
                    if (excF[i] > evacCluster2Exc[b2]) evacCluster2Exc[b2] = excF[i];
                    evacCluster2Dir[b2] += d * excF[i];
                }
            }
            float edm = evacDirAcc.magnitude;
            evacDir = edm > 1e-6f ? evacDirAcc / edm : Vector3.zero;
            if (evacClusterCount > 0)
                for (int k = 0; k < evacClusterCount; k++)
                {
                    float m2 = evacClusterDir[k].magnitude;
                    if (m2 > 1e-6f) evacClusterDir[k] /= m2;
                }
            if (evacCluster2Count > 0)
                for (int k = 0; k < evacCluster2Count; k++)
                {
                    float m3 = evacCluster2Dir[k].magnitude;
                    if (m3 > 1e-6f) evacCluster2Dir[k] /= m3;
                }

            // scalar depth: cluster MAX-projection + one smoothing pass + interpolation:
            // smooth skirt around the contact with peaks preserved
            if (K > 0 && ncIdx != null)
            {
                if (cSc == null || cSc.Length != K) cSc = new float[K];
                if (cWsum == null || cWsum.Length != K) cWsum = new float[K];
                System.Array.Clear(cSc, 0, K);
                for (int i = 0; i < n; i++)
                {
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    for (int j = 0; j < ci.Length; j++)
                    { float cand = needF[i] * cw[j]; if (cand > cSc[ci[j]]) cSc[ci[j]] = cand; }
                }
                for (int c = 0; c < K; c++)
                {
                    float s = 0f;
                    int[] ids = cNbr[c]; float[] ws = cNbrW[c];
                    for (int j = 0; j < ids.Length; j++) s += cSc[ids[j]] * ws[j];
                    cWsum[c] = s;
                }
                for (int i = 0; i < n; i++)
                {
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    float sk = 0f;
                    for (int j = 0; j < ci.Length; j++) sk += cWsum[ci[j]] * cw[j];
                    if (sk > needF[i]) needF[i] = sk;
                }

                // marshmallow rounding as a MAX-ENVELOPE: take the larger of own depth and
                // the cluster-average. This rounds the outer slope smoothly but NEVER shaves
                // clearance below the collider surface (averaging down left the skin exactly
                // AT the arm surface, and grazing surface intersections render as the ragged
                // torn edge no amount of smoothing could fix)
                for (int round = 0; round < 2; round++)
                {
                    System.Array.Clear(cSc, 0, K);
                    System.Array.Clear(cWsum, 0, K);
                    for (int i = 0; i < n; i++)
                    {
                        int[] ci = ncIdx[i]; float[] cw = ncW[i];
                        for (int j = 0; j < ci.Length; j++) { cSc[ci[j]] += needF[i] * cw[j]; cWsum[ci[j]] += cw[j]; }
                    }
                    for (int c = 0; c < K; c++) if (cWsum[c] > 1e-6f) cSc[c] /= cWsum[c];
                    for (int i = 0; i < n; i++)
                    {
                        int[] ci = ncIdx[i]; float[] cw = ncW[i];
                        float sm = 0f;
                        for (int j = 0; j < ci.Length; j++) sm += cSc[ci[j]] * cw[j];
                        if (sm > needF[i]) needF[i] = sm;
                    }
                }
            }

            // vertex-scale polish, also max-envelope (fills silhouette steps upward)
            for (int pass = 0; pass < 3; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i]; if (nb.Length == 0) continue;
                    float s = needF[i];
                    for (int j = 0; j < nb.Length; j++) s += needF[nb[j]];
                    s /= nb.Length + 1;
                    if (s > needF[i]) needF[i] = s;
                }

            // cluster-coherent direction field (need-weighted so contact dirs dominate):
            // the per-vert radial-vs-inward flip at the arm silhouette was the sawtooth
            if (K > 0 && ncIdx != null)
            {
                System.Array.Clear(cVec, 0, K);
                System.Array.Clear(cWsum, 0, K);
                for (int i = 0; i < n; i++)
                {
                    float wgt = needF[i] + 1e-4f;
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    for (int j = 0; j < ci.Length; j++) { cVec[ci[j]] += dirF[i] * (cw[j] * wgt); cWsum[ci[j]] += cw[j] * wgt; }
                }
                for (int c = 0; c < K; c++) if (cWsum[c] > 1e-6f) cVec[c] /= cWsum[c];
                for (int i = 0; i < n; i++)
                {
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    Vector3 sm = Vector3.zero;
                    for (int j = 0; j < ci.Length; j++) sm += cVec[ci[j]] * cw[j];
                    Vector3 bl = dirF[i] + sm * 2.5f;
                    float bm = bl.magnitude;
                    if (bm > 1e-6f) dirF[i] = bl / bm;
                }
            }

            // smooth the direction field so the skirt bends coherently with the contact
            for (int pass = 0; pass < 3; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i]; if (nb.Length == 0) continue;
                    Vector3 s = dirF[i];
                    for (int j = 0; j < nb.Length; j++) s += dirF[nb[j]];
                    float sm = s.magnitude;
                    if (sm > 1e-6f) dirF[i] = s / sm;
                }

            // the barrier is an ABSOLUTE per-frame target kept in its own layer: never an
            // increment onto persistent state. Skirt verts have no contact feedback, so an
            // increment integrates without bound (runaway sheets); a target cannot.
            // Paint-weight ramp: an unweighted barrier steps to zero at the ragged painted
            // boundary: taper it so displacement fades smoothly into unpainted skin.
            // (Full protection needs full paint over the contact area.)
            // smoothed paint weights for the barrier ramp: raw hand-painted weights are
            // vertex-noisy, and ramping by them re-injected that noise into the barrier
            // (measured: residual stretched verts sat at w~0.85 on the paint gradient)
            if (wSm == null || wSm.Length != n)
            {
                wSm = new float[n];
                for (int i = 0; i < n; i++) wSm[i] = w[i];
                for (int pass = 0; pass < 4; pass++)
                    for (int i = 0; i < n; i++)
                    {
                        int[] nb = nbr[i]; if (nb.Length == 0) continue;
                        float s = wSm[i];
                        for (int j = 0; j < nb.Length; j++) s += wSm[nb[j]];
                        wSm[i] = s / (nb.Length + 1);
                    }
            }

            // blob evacuation (works with or without driver bones): the whole painted
            // region shifts away from the press and squashes, water-balloon style
            Vector3 evacTgt = evacDir * (evacExcess * Mathf.Clamp(cfg.evacBlob, 0f, 2f) * 3f);
            float etm = evacTgt.magnitude;
            if (etm > 0.25f) evacTgt *= 0.25f / etm;
            evacCur = Vector3.Lerp(evacCur, evacTgt, 1f - Mathf.Exp(-8f * dt));
            float evM = evacCur.magnitude;
            Vector3 evD = evM > 1e-5f ? evacCur / evM : Vector3.zero;
            float evSq = Mathf.Clamp01(evM / Mathf.Max(0.05f, boundRadius));

            float dbgCur = 0f;
            if (totF == null || totF.Length != n) totF = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                needF[i] *= Mathf.Clamp01(wSm[i] * 2f);
                Vector3 tgtH = needF[i] > 0f ? dirF[i] * needF[i] : Vector3.zero;
                hardOff[i] = Vector3.Lerp(hardOff[i], tgtH, 0.6f);
                totF[i] = colCur[i] + hardOff[i];
                // blob evac ADDS ON TOP. (It used to be added BEFORE the assignment above
                // and was silently overwritten: the evacBlob slider did nothing.)
                // Smoothed weights per the shard law: raw paint is vertex-noisy.
                if (evM > 1e-5f)
                {
                    Vector3 rr2 = baked[idx[i]] - boundCenter;
                    float along = Vector3.Dot(rr2, evD);
                    // shift + flatten along the press + widen sideways (volume look)
                    totF[i] += (evacCur - evD * (along * 0.35f * evSq) + (rr2 - evD * along) * (0.18f * evSq)) * wSm[i];
                }
                float c2 = totF[i].sqrMagnitude; if (c2 > dbgCur) dbgCur = c2;
            }
            // final cosmetic polish: light one-ring smoothing of the TOTAL offset, which erases
            // the last vertex-scale residue (0.1% of edges measured) without fighting the
            // barrier (its occlusion bias tolerates a few mm)
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i]; if (nb.Length == 0) continue;
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += totF[nb[j]];
                    totF[i] = Vector3.Lerp(totF[i], avg / nb.Length, 0.35f);
                }

            // field energy drives the sleep gate: dent + blob evac + bone evac demand
            lastFieldEnergy = dbgCur + evacCur.sqrMagnitude + evacExcess * evacExcess;

            // pipeline diagnostics every ~2 s: raw contact -> after baseline -> after RBF -> final metres
            diagTimer += dt;
            if (MeshProxy.debugDraw && diagTimer > 2f)
            {
                diagTimer = 0f;
                int cloudPts = 0;
                if (clouds != null)
                    for (int c = 0; c < clouds.Length; c++) if (clouds[c] != null) cloudPts += clouds[c].nd;
                Debug.Log("[Squish] dbg '" + cfg.name + "' raw=" + Mathf.Sqrt(dbgRaw).ToString("0.000")
                    + " eff=" + Mathf.Sqrt(dbgEff).ToString("0.000")
                    + " rbf=" + Mathf.Sqrt(dbgRbf).ToString("0.000")
                    + " curM=" + Mathf.Sqrt(dbgCur).ToString("0.000")
                    + " K=" + K + " cloud=" + cloudPts + " dentMax=" + dentMax.ToString("0.00"));
            }

            // ---- output: jiggle + collision + all the styled modes, written to every duplicate ----
            float amp = Mathf.Max(0f, cfg.jiggle);
            float liqLambda = Mathf.Lerp(0.02f, 0.25f, Mathf.Clamp01(cfg.liquidSize));
            float pulseHz = Mathf.Lerp(0.15f, 2.2f, Mathf.Clamp01(cfg.pulseRate));
            float pulseS = Mathf.Sin(simT * 2f * Mathf.PI * pulseHz);
            Vector3 stretchDir = Vector3.zero; float stretchAmt = 0f;
            if (cfg.stretch > 0.001f)
            {
                float spd = lastCentroidVel.magnitude;
                if (spd > 0.05f) { stretchDir = lastCentroidVel / spd; stretchAmt = Mathf.Min(spd * cfg.stretch * 0.12f, 0.5f); }
            }
            float turbF = Mathf.Lerp(60f, 8f, Mathf.Clamp01(cfg.turbSize));

            bool blewUp = false;
            for (int i = 0; i < n; i++)
            {
                int vi = idx[i];
                if (vi >= baked.Length) continue;
                Vector3 target = baked[vi];
                Vector3 nrm = normals[vi];

                Vector3 outOff = totF != null ? totF[i] : colCur[i];   // smoothed soft dent + barrier
                float om = outOff.sqrMagnitude;
                if (float.IsNaN(om) || om > 1f) { outOff = Vector3.zero; blewUp = true; }

                int[] mem = members[i];
                for (int mIdx = 0; mIdx < mem.Length; mIdx++)
                    if (mem[mIdx] < disp.Length) disp[mem[mIdx]] += outOff;
            }
            if (blewUp)
            {
                pendingBlewUp = true;   // logged by the MAIN thread (a worker must never Debug.Log)
                ResetState();
            }
        }

        // ==================== fast path ====================
        // true: run the original per-node code instead (the bench and the self-checks use it)
        internal static bool UseRef;

        // flat copies of the per-node tables, built once; the jagged ones above stay for the
        // reference path
        int[] nbS, nbL;            // neighbours of node i: nbL[nbS[i] .. nbS[i + 1])
        int[] memS, memL;          // mesh vertices that move with node i
        int[] ncI; float[] ncWt; byte[] ncN;   // up to 4 cluster weights per node (slot 4 * i + j)
        int[] cnS, cnL; float[] cnW;           // cluster to cluster smoothing weights
        int idxMax, memMax;

        // per-frame scratch, allocated once
        Vector3[] bp;                          // this frame's node positions
        int[] hitList; Vector3[] hitPush; float[] hitPm; byte[] hitMode;
        float[] cSq;
        int[] colKind, liveA, liveB; MeshColliderCloud[] colCl;
        Vector3[] capAb; float[] capAbSq; Vector3[] capLo, capHi, uLoA, uHiA, uLoB, uHiB;
        int[][] subA, subB; int[] subAN, subBN;
        Vector3[] ovDir, ovCen; float[] ovNorm, ovInv; float ovLvl; int ovCount;
        // The latest frames' state is all exactly zero (dents, baseline, barrier, evacuation):
        // with no contact either, a frame has nothing to compute.
        bool stateZero = true;
        bool rawPenDirty, needDirty, excDirty;

        // below this squared size a decaying dent can no longer change any rendered float
        const float TinySq = 1e-24f;

        public string p2Log;                   // self-check result, logged by the main thread
        internal int OverlapCount { get { return ovCount; } }   // other regions this one pressed against last frame
        int ckTick, ckDone; bool ckDue, ckStep;
        SquishSim twin;
        Vector3[] ckDispA, ckDispB;

        // ---------- the dynamics, all substeps of a frame in one pass over the nodes ----------
        // Each node's spring depends only on itself, so the substeps can run back to back per
        // node. What the old code did on every substep besides this (waves, jell-o, sway and
        // twist oscillators, the cloth ripple heights, the centroid speed) fed nothing that is
        // ever drawn or read, and is gone.
        public void StepDynamicsMulti(Vector3[] baked, Vector3[] normals, float sdt, int substeps, Vector3 localDown)
        {
            if (n == 0) return;
            if (substeps < 1) substeps = 1;
            if (UseRef || idxMax >= baked.Length)
            {
                for (int s = 0; s < substeps; s++) StepDynamicsRef(baked, normals, sdt, localDown, null);
                stateZero = false; rawPenDirty = needDirty = excDirty = true;
                return;
            }
            long lt = SoftBodySuite.Field.FieldDiag.Stamp();

            ckStep = false;
            if (++ckTick >= 600) { ckTick = 0; if (ckDone < 8) ckDue = true; }
            if (ckDue && primed && !MeshProxy.debugDraw)
            {
                ckDue = false; ckStep = true;
                SquishSim tw = Twin();
                CopyStateTo(tw);
                for (int s = 0; s < substeps; s++) tw.StepDynamicsRef(baked, normals, sdt, localDown, null);
            }

            lastLocalDown = localDown;
            if (!primed)
            {
                for (int i = 0; i < n; i++) prevTarget[i] = baked[idx[i]];
                Vector3 c0 = Vector3.zero;
                for (int i = 0; i < n; i++) c0 += baked[idx[i]];
                c0 /= n;
                float rMax = 0.0001f;
                for (int i = 0; i < n; i++)
                { float r = (baked[idx[i]] - c0).magnitude; if (r > rMax) rMax = r; }
                BuildClusters(baked, rMax);
                primed = true;
            }

            float poseFactor = capturedPoseFactor;   // captured main-side (refBone is a Transform)
            Vector3 grav = localDown * (cfg.gravity * 0.6f * poseFactor);
            float stiff = Mathf.Max(0.5f, cfg.stiffness);
            float damp = Mathf.Clamp01(cfg.damping);
            float dmul = SoftBodySuite.JiggleGlobal.decayMul;

            float cx = 0f, cy = 0f, cz = 0f;
            for (int i = 0; i < n; i++) { Vector3 p = baked[idx[i]]; cx += p.x; cy += p.y; cz += p.z; }
            cx = cx / n; cy = cy / n; cz = cz / n;
            lastCentroid = new Vector3(cx, cy, cz);

            float maxOff = Mathf.Max(0.001f, cfg.maxOffset);
            float dampMul = Mathf.Pow(1f - damp, sdt * 30f * dmul);
            float r2max = 0f;

            // JIGGLE AT ZERO = NO DYNAMICS. The spring/inertia integration below feeds
            // offset[], which only the bound sphere reads, so with the amplitude at 0
            // (contact-only setups) every bit of it is discarded. Track the skinned pose
            // so nothing snaps when it is turned back up, and skip.
            bool jiggleIdle = cfg.jiggle <= 0.0001f;
            if (jiggleIdle)
            {
                bool wasIdle = jiggleWasIdle;
                for (int i = 0; i < n; i++)
                {
                    prevTarget[i] = baked[idx[i]];
                    if (!wasIdle) { offset[i] = Vector3.zero; vel[i] = Vector3.zero; }
                }
                jiggleWasIdle = true;
            }
            else
            {
                jiggleWasIdle = false;
                float gx = grav.x, gy = grav.y, gz = grav.z;
                float bnc = cfg.bounce * 18f, ns = -stiff;
                for (int i = 0; i < n; i++)
                {
                    Vector3 target = baked[idx[i]];
                    Vector3 pt = prevTarget[i];
                    float dbx = target.x - pt.x, dby = target.y - pt.y, dbz = target.z - pt.z;
                    prevTarget[i] = target;
                    float dbs = dbx * dbx + dby * dby + dbz * dbz;
                    if (dbs > 0.04f) { dbx = 0f; dby = 0f; dbz = 0f; }

                    Vector3 v0 = vel[i], o0 = offset[i];
                    float wi = w[i];
                    float kb = bnc * wi;
                    float px = dbx * kb, py = dby * kb, pz = dbz * kb;
                    float vx = v0.x - px, vy = v0.y - py, vz = v0.z - pz;
                    float ox = o0.x, oy = o0.y, oz = o0.z;
                    float g1x = gx * wi, g1y = gy * wi, g1z = gz * wi;
                    for (int s = 0; s < substeps; s++)
                    {
                        // from the second substep on the target has not moved, so the kick above is zero
                        float f1x = ox * ns, f1y = oy * ns, f1z = oz * ns;
                        float fx = f1x + g1x, fy = f1y + g1y, fz = f1z + g1z;
                        float ix = fx * sdt, iy = fy * sdt, iz = fz * sdt;
                        vx = vx + ix; vy = vy + iy; vz = vz + iz;
                        vx = vx * dampMul; vy = vy * dampMul; vz = vz * dampMul;
                        float sx = vx * sdt, sy = vy * sdt, sz = vz * sdt;
                        ox = ox + sx; oy = oy + sy; oz = oz + sz;
                        float m = (float)System.Math.Sqrt(ox * ox + oy * oy + oz * oz);
                        if (m > maxOff)
                        {
                            float sc = maxOff / m;
                            ox = ox * sc; oy = oy * sc; oz = oz * sc;
                            vx = vx * 0.5f; vy = vy * 0.5f; vz = vz * 0.5f;
                        }
                    }
                    offset[i] = new Vector3(ox, oy, oz);
                    vel[i] = new Vector3(vx, vy, vz);

                    float ax = target.x + ox, ay = target.y + oy, az = target.z + oz;
                    float bx = ax - cx, by = ay - cy, bz = az - cz;
                    float rr = bx * bx + by * by + bz * bz;
                    if (rr > r2max) r2max = rr;
                }
            }
            boundCenter = lastCentroid;
            boundRadius = Mathf.Sqrt(r2max);
            SoftBodySuite.Field.FieldDiag.MarkSince("sq.dynamics", lt);

            if (ckStep)
            {
                int bad = 0, tot = 0; float big = 0f;
                CmpV(offset, twin.offset, n, ref bad, ref tot, ref big);
                CmpV(vel, twin.vel, n, ref bad, ref tot, ref big);
                CmpV(prevTarget, twin.prevTarget, n, ref bad, ref tot, ref big);
                CmpS(boundCenter, twin.boundCenter, ref bad, ref tot, ref big);
                CmpS(boundRadius, twin.boundRadius, ref bad, ref tot, ref big);
                p2Log = SquishLine("squish dynamics", bad, tot, big);
            }
        }

        // ---------- collision field + output ----------
        public void FieldAndWrite(Vector3[] baked, Vector3[] normals, Vector3[] disp,
                                  float dt, List<SquishSim> others, Transform proxy)
        {
            if (n == 0 || !primed) return;
            if (UseRef || MeshProxy.debugDraw || idxMax >= baked.Length || idxMax >= normals.Length)
            {
                FieldAndWriteRef(baked, normals, disp, dt, others, proxy);
                stateZero = false; rawPenDirty = needDirty = excDirty = true;
                return;
            }
            bool chk = ckStep;
            ckStep = false;
            if (!chk) { FieldNew(baked, normals, disp, dt, others); return; }

            // self-check: the old code on a copy of the state, the new code on the real one, both
            // writing into their own zeroed displacement arrays
            SquishSim tw = Twin();
            CopyStateTo(tw);
            if (ckDispA == null || ckDispA.Length != disp.Length) { ckDispA = new Vector3[disp.Length]; ckDispB = new Vector3[disp.Length]; }
            tw.FieldAndWriteRef(baked, normals, ckDispB, dt, others, null);
            FieldNew(baked, normals, ckDispA, dt, others);
            int bad = 0, tot = 0; float big = 0f;
            for (int i = 0; i < n; i++)
            {
                int a = memS[i], e = memS[i + 1];
                for (int j = a; j < e; j++)
                {
                    int m = memL[j];
                    if (m >= disp.Length) continue;
                    CmpS(ckDispA[m], ckDispB[m], ref bad, ref tot, ref big);
                    Vector3 d = disp[m]; Vector3 q = ckDispA[m];
                    disp[m] = new Vector3(d.x + q.x, d.y + q.y, d.z + q.z);
                    ckDispA[m] = Vector3.zero; ckDispB[m] = Vector3.zero;
                }
            }
            int bd0 = bad;
            string which = "";
            CmpV(colCur, tw.colCur, n, ref bad, ref tot, ref big); if (bad > bd0) { which += " colCur"; bd0 = bad; }
            CmpV(colBase, tw.colBase, n, ref bad, ref tot, ref big); if (bad > bd0) { which += " colBase"; bd0 = bad; }
            CmpV(hardOff, tw.hardOff, n, ref bad, ref tot, ref big); if (bad > bd0) { which += " hardOff"; bd0 = bad; }
            CmpV(totF, tw.totF, n, ref bad, ref tot, ref big); if (bad > bd0) { which += " totF"; bd0 = bad; }
            CmpV(offset, tw.offset, n, ref bad, ref tot, ref big); if (bad > bd0) { which += " offset"; bd0 = bad; }
            CmpV(vel, tw.vel, n, ref bad, ref tot, ref big); if (bad > bd0) { which += " vel"; bd0 = bad; }
            for (int i = 0; i < n; i++)
            {
                CmpS(needF[i], tw.needF[i], ref bad, ref tot, ref big);
                CmpS(excF[i], tw.excF[i], ref bad, ref tot, ref big);
                CmpS(rawPen[i], tw.rawPen[i], ref bad, ref tot, ref big);
            }
            if (bad > bd0) { which += " needF/excF/rawPen"; bd0 = bad; }
            CmpS(evacCur, tw.evacCur, ref bad, ref tot, ref big);
            CmpS(evacDir, tw.evacDir, ref bad, ref tot, ref big);
            CmpS(evacExcess, tw.evacExcess, ref bad, ref tot, ref big);
            CmpS(lastFieldEnergy, tw.lastFieldEnergy, ref bad, ref tot, ref big);
            CmpS(prevPushMag, tw.prevPushMag, ref bad, ref tot, ref big);
            for (int k = 0; k < evacClusterCount; k++)
            {
                CmpS(evacClusterExc[k], tw.evacClusterExc[k], ref bad, ref tot, ref big);
                CmpS(evacClusterDir[k], tw.evacClusterDir[k], ref bad, ref tot, ref big);
            }
            for (int k = 0; k < evacCluster2Count; k++)
            {
                CmpS(evacCluster2Exc[k], tw.evacCluster2Exc[k], ref bad, ref tot, ref big);
                CmpS(evacCluster2Dir[k], tw.evacCluster2Dir[k], ref bad, ref tot, ref big);
            }
            ckDone++;
            if (ckDone >= 8) { twin = null; ckDispA = null; ckDispB = null; }   // the checks are done: give the copies back
            p2Log = (p2Log != null ? p2Log + "\n" : "") + SquishLine("squish field '" + cfg.name + "'", bad, tot, big) + (bad > 0 ? " in:" + which : "");
        }

        void FieldNew(Vector3[] baked, Vector3[] normals, Vector3[] disp, float dt, List<SquishSim> others)
        {
            long lt = SoftBodySuite.Field.FieldDiag.Stamp();
            EnsureScratch();

            // cohesion on the jiggle offsets (keeps the blob connected). With the jiggle off the
            // offsets are all zero and stay zero.
            if (!jiggleWasIdle) Cohesion();
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.cohesion");

            // node positions, and a box round them
            float mnx = float.MaxValue, mny = float.MaxValue, mnz = float.MaxValue;
            float mxx = float.MinValue, mxy = float.MinValue, mxz = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[idx[i]];
                bp[i] = p;
                if (p.x < mnx) mnx = p.x; if (p.x > mxx) mxx = p.x;
                if (p.y < mny) mny = p.y; if (p.y > mxy) mxy = p.y;
                if (p.z < mnz) mnz = p.z; if (p.z > mxz) mxz = p.z;
            }
            Vector3 nodeC = new Vector3((mnx + mxx) * 0.5f, (mny + mxy) * 0.5f, (mnz + mxz) * 0.5f);
            float hxx = (mxx - mnx) * 0.5f, hyy = (mxy - mny) * 0.5f, hzz = (mxz - mnz) * 0.5f;
            float nodeR = (float)System.Math.Sqrt(hxx * hxx + hyy * hyy + hzz * hzz) + 1e-3f;

            // which colliders can reach any node at all; the others contribute exactly nothing
            int ncol = colCfg != null ? colCfg.Length : 0;
            if (colKind == null || colKind.Length != ncol)
            {
                colKind = new int[ncol]; liveA = new int[ncol]; liveB = new int[ncol];
                colCl = new MeshColliderCloud[ncol]; capAb = new Vector3[ncol]; capAbSq = new float[ncol];
                capLo = new Vector3[ncol]; capHi = new Vector3[ncol];
                uLoA = new Vector3[ncol]; uHiA = new Vector3[ncol]; uLoB = new Vector3[ncol]; uHiB = new Vector3[ncol];
                subA = new int[ncol][]; subB = new int[ncol][]; subAN = new int[ncol]; subBN = new int[ncol];
                for (int c = 0; c < ncol; c++) { subA[c] = new int[0]; subB[c] = new int[0]; }
            }
            int liveNA = 0;
            for (int c = 0; c < ncol; c++)
            {
                colKind[c] = 0; colCl[c] = null;
                if (!colCfg[c].enabled) continue;
                if (!string.IsNullOrEmpty(colCfg[c].mesh))
                {
                    MeshColliderCloud cl = (clouds != null && c < clouds.Length) ? clouds[c] : null;
                    if (cl == null) continue;
                    colCl[c] = cl; colKind[c] = 1;
                    if (subA[c].Length < cl.Capacity) { subA[c] = new int[cl.Capacity]; subB[c] = new int[cl.Capacity]; }
                    subAN[c] = cl.Near(mnx, mny, mnz, mxx, mxy, mxz, subA[c]);
                    if (subAN[c] > 0) { cl.Union(subA[c], subAN[c], out uLoA[c], out uHiA[c]); liveA[liveNA++] = c; }
                }
                else
                {
                    if (capValid == null || c >= capValid.Length || !capValid[c]) continue;
                    colKind[c] = 2;
                    Vector3 a0 = capCp0[c], a1 = capCp1[c];
                    float abx = a1.x - a0.x, aby = a1.y - a0.y, abz = a1.z - a0.z;
                    capAb[c] = new Vector3(abx, aby, abz);
                    capAbSq[c] = abx * abx + aby * aby + abz * abz;
                    float rr = capRad[c] + 1e-3f;
                    capLo[c] = new Vector3((a0.x < a1.x ? a0.x : a1.x) - rr, (a0.y < a1.y ? a0.y : a1.y) - rr, (a0.z < a1.z ? a0.z : a1.z) - rr);
                    capHi[c] = new Vector3((a0.x > a1.x ? a0.x : a1.x) + rr, (a0.y > a1.y ? a0.y : a1.y) + rr, (a0.z > a1.z ? a0.z : a1.z) + rr);
                    if (!(capHi[c].x < mnx || capLo[c].x > mxx || capHi[c].y < mny || capLo[c].y > mxy || capHi[c].z < mnz || capLo[c].z > mxz))
                    { uLoA[c] = capLo[c]; uHiA[c] = capHi[c]; liveA[liveNA++] = c; }
                }
            }

            // region against region
            ovCount = 0;
            if (cfg.selfSquish > 0.001f && others != null)
            {
                float lvl = Mathf.Clamp(cfg.selfSquish, 0f, 2f) * 0.5f;
                ovLvl = lvl;
                if (ovDir == null || ovDir.Length < others.Count)
                { ovDir = new Vector3[others.Count]; ovCen = new Vector3[others.Count]; ovNorm = new float[others.Count]; ovInv = new float[others.Count]; }
                for (int o = 0; o < others.Count; o++)
                {
                    SquishSim os = others[o];
                    if (os == this || os.boundRadius <= 0f || boundRadius <= 0f) continue;
                    Vector3 dC = boundCenter - os.boundCenter;
                    float dist = dC.magnitude;
                    float span = (boundRadius + os.boundRadius) * 0.8f;
                    float overlap = span - dist;
                    if (overlap <= 0f || dist < 1e-5f) continue;
                    ovDir[ovCount] = dC / dist;
                    ovInv[ovCount] = 1f / (2f * os.boundRadius * os.boundRadius + 1e-6f);
                    float ovn = Mathf.Clamp01(overlap / Mathf.Max(0.02f, span * 0.5f));
                    ovNorm[ovCount] = ovn;
                    ovCen[ovCount] = os.boundCenter;
                    ovCount++;
                }
            }
            bool hit1 = liveNA > 0 || ovCount > 0;

            // nothing touching and nothing left to decay: every pass below would write zeros
            if (!hit1 && stateZero)
            {
                QuietFrame(dt);
                SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.quiet");
                return;
            }


            // ---- raw UNITLESS penetration field (0..1 per collider, dir * pen/radius) ----
            System.Array.Clear(colTarget, 0, n);
            if (hit1)
            {
                for (int i = 0; i < n; i++)
                {
                    Vector3 p = bp[i];
                    float px = p.x, py = p.y, pz = p.z;
                    float tx = 0f, ty = 0f, tz = 0f;
                    for (int q = 0; q < liveNA; q++)
                    {
                        int c = liveA[q];
                        Vector3 ulo = uLoA[c], uhi = uHiA[c];
                        if (px < ulo.x || px > uhi.x || py < ulo.y || py > uhi.y || pz < ulo.z || pz > uhi.z) continue;
                        if (colKind[c] == 1)
                        {
                            float ux, uy, uz;
                            if (colCl[c].PushNormSub(px, py, pz, subA[c], subAN[c], out ux, out uy, out uz)) { tx = tx + ux; ty = ty + uy; tz = tz + uz; }
                        }
                        else
                        {
                            Vector3 a0 = capCp0[c];
                            float rad = capRad[c];
                            float cpx = a0.x, cpy = a0.y, cpz = a0.z;
                            if (colCfg[c].length > 0f)
                            {
                                // the Vector3 results of the old code are stored floats here too
                                Vector3 v = capAb[c];
                                float sq = capAbSq[c];
                                float ux = px - a0.x, uy = py - a0.y, uz = pz - a0.z;
                                float dot = ux * v.x + uy * v.y + uz * v.z;
                                float den = 1e-8f > sq ? 1e-8f : sq;
                                float t = dot / den;
                                t = t < 0f ? 0f : (t > 1f ? 1f : t);
                                float mx = v.x * t, my = v.y * t, mz = v.z * t;
                                cpx = a0.x + mx; cpy = a0.y + my; cpz = a0.z + mz;
                            }
                            float dx = px - cpx, dy = py - cpy, dz = pz - cpz;
                            float dist = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                            if (dist < rad && dist > 1e-6f)
                            {
                                float k = 1f - dist / rad;
                                float qx = dx / dist, qy = dy / dist, qz = dz / dist;
                                float rx2 = qx * k, ry2 = qy * k, rz2 = qz * k;
                                tx = tx + rx2; ty = ty + ry2; tz = tz + rz2;
                            }
                        }
                    }
                    for (int o = 0; o < ovCount; o++)
                    {
                        Vector3 oc = ovCen[o];
                        float ex = px - oc.x, ey = py - oc.y, ez = pz - oc.z;
                        float d2 = ex * ex + ey * ey + ez * ez;
                        float arg = -d2 * ovInv[o];
                        if (arg < -104.5f) continue;   // the weight is exactly 0 in float
                        float sc = ovNorm[o] * ovLvl * (float)System.Math.Exp(arg);
                        Vector3 dd = ovDir[o];
                        float qx = dd.x * sc, qy = dd.y * sc, qz = dd.z * sc;
                        tx = tx + qx; ty = ty + qy; tz = tz + qz;
                    }
                    colTarget[i] = new Vector3(tx, ty, tz);
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.collide");

            // per-node cap + ADAPTIVE baseline (sustained pose/breathing contact absorbed
            // slowly; new pokes act instantly; released contact recovers fast)
            float upA = 1f - Mathf.Exp(-dt / 6f);
            float dnA = 1f - Mathf.Exp(-dt / 0.5f);
            float mxBase = 0f;
            if (hit1)
            {
                rawPenDirty = true;
                for (int i = 0; i < n; i++)
                {
                    Vector3 raw = colTarget[i];
                    float rx = raw.x, ry = raw.y, rz = raw.z;
                    float rm = (float)System.Math.Sqrt(rx * rx + ry * ry + rz * rz);
                    if (rm > 1.5f) { float sc = 1.5f / rm; rx = rx * sc; ry = ry * sc; rz = rz * sc; rm = 1.5f; }
                    rawPen[i] = rm;
                    // absorb only WEAK sustained contact (resting pose / breathing). A real press
                    // (strong pen) must never be absorbed or the dent decays during a hold and
                    // the skin creeps back over the collider until it's swallowed.
                    Vector3 cb = colBase[i];
                    float cbs = cb.x * cb.x + cb.y * cb.y + cb.z * cb.z;
                    bool rising = rm * rm > cbs;
                    float a = rising ? (rm > 0.3f ? 0f : upA) : dnA;
                    float bx = cb.x + (rx - cb.x) * a, by = cb.y + (ry - cb.y) * a, bz = cb.z + (rz - cb.z) * a;
                    float bm = (float)System.Math.Sqrt(bx * bx + by * by + bz * bz);
                    float bm2 = bm;
                    if (bm > 0.3f)   // baseline can never hide more than this
                    {
                        float s2 = 0.3f / bm;
                        bx = bx * s2; by = by * s2; bz = bz * s2;
                        bm2 = (float)System.Math.Sqrt(bx * bx + by * by + bz * bz);
                    }
                    colBase[i] = new Vector3(bx, by, bz);
                    float bs = bx * bx + by * by + bz * bz; if (bs > mxBase) mxBase = bs;
                    float eff = rm - bm2;
                    float effM = 0f > eff ? 0f : eff;
                    if (rm > 1e-6f) { float sc2 = effM / rm; colTarget[i] = new Vector3(rx * sc2, ry * sc2, rz * sc2); }
                    else colTarget[i] = Vector3.zero;
                }
            }
            else
            {
                // no contact: the baseline only relaxes, and nothing is left of the field
                if (rawPenDirty) { System.Array.Clear(rawPen, 0, n); rawPenDirty = false; }
                for (int i = 0; i < n; i++)
                {
                    Vector3 cb = colBase[i];
                    float bx = cb.x + (0f - cb.x) * dnA, by = cb.y + (0f - cb.y) * dnA, bz = cb.z + (0f - cb.z) * dnA;
                    float bm = (float)System.Math.Sqrt(bx * bx + by * by + bz * bz);
                    if (bm > 0.3f)
                    {
                        float s2 = 0.3f / bm;
                        bx = bx * s2; by = by * s2; bz = bz * s2;
                    }
                    colBase[i] = new Vector3(bx, by, bz);
                    float bs = bx * bx + by * by + bz * bz; if (bs > mxBase) mxBase = bs;
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.baseline");

            // ---- cluster RBF smoothing: project the contact field onto coarse control
            // points and interpolate back for a big soft blobby dent at ANY mesh density,
            // peak-preserved so smoothing widens the dent without flattening it.
            float boost = 1f;
            bool haveK = K > 0 && ncI != null;
            if (hit1 && haveK)
            {
                float peakBefore = 0f;
                for (int i = 0; i < n; i++)
                {
                    Vector3 t = colTarget[i];
                    float m2 = t.x * t.x + t.y * t.y + t.z * t.z; if (m2 > peakBefore) peakBefore = m2;
                }
                // MAX-projection: each cluster takes its strongest contact (an averaging
                // projection diluted sparse contact ~15x: raw 0.96 came out as rbf 0.05)
                System.Array.Clear(cVec, 0, K); System.Array.Clear(cSq, 0, K);
                for (int i = 0; i < n; i++)
                {
                    Vector3 t = colTarget[i];
                    if (t.x == 0f && t.y == 0f && t.z == 0f) continue;   // every candidate is 0, none beats a size
                    int cnt = ncN[i], b4 = 4 * i;
                    for (int j = 0; j < cnt; j++)
                    {
                        float cw = ncWt[b4 + j];
                        float qx = t.x * cw, qy = t.y * cw, qz = t.z * cw;
                        float qs = qx * qx + qy * qy + qz * qz;
                        int c = ncI[b4 + j];
                        if (qs > cSq[c]) { cVec[c] = new Vector3(qx, qy, qz); cSq[c] = qs; }
                    }
                }
                // one smoothing pass across clusters
                for (int c = 0; c < K; c++)
                {
                    float sx = 0f, sy = 0f, sz = 0f;
                    for (int j = cnS[c]; j < cnS[c + 1]; j++)
                    {
                        Vector3 v = cVec[cnL[j]]; float ww = cnW[j];
                        float mx = v.x * ww, my = v.y * ww, mz = v.z * ww;
                        sx = sx + mx; sy = sy + my; sz = sz + mz;
                    }
                    cAcc[c] = new Vector3(sx, sy, sz);
                }
                float peakAfter = 0f;
                for (int i = 0; i < n; i++)
                {
                    int cnt = ncN[i], b4 = 4 * i;
                    float vx = 0f, vy = 0f, vz = 0f;
                    for (int j = 0; j < cnt; j++)
                    {
                        Vector3 a = cAcc[ncI[b4 + j]]; float cw = ncWt[b4 + j];
                        float mx = a.x * cw, my = a.y * cw, mz = a.z * cw;
                        vx = vx + mx; vy = vy + my; vz = vz + mz;
                    }
                    colTarget[i] = new Vector3(vx, vy, vz);
                    float m2 = vx * vx + vy * vy + vz * vz; if (m2 > peakAfter) peakAfter = m2;
                }
                if (peakBefore > 1e-10f)
                {
                    float qa = Mathf.Sqrt(peakAfter);
                    float den = 1e-5f > qa ? 1e-5f : qa;
                    float bq = Mathf.Sqrt(peakBefore) / den;
                    boost = 6f < bq ? 6f : bq;
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.rbf");

            // depth scale: user override, else proportional to the REGION SIZE
            float dentMax = cfg.squishDepth > 0.001f
                ? cfg.squishDepth
                : Mathf.Clamp(boundRadius * 0.4f, 0.02f, 0.08f);
            float squishS = Mathf.Clamp(cfg.squish, 0f, 2f);
            float rigidS = Mathf.Clamp(cfg.bulge, 0f, 2f);

            // the peak boost, the mean push of the whole field and its centre of contact in one pass
            float mpx = 0f, mpy = 0f, mpz = 0f;
            float ccx = 0f, ccy = 0f, ccz = 0f, contactW = 0f;
            if (hit1)
            {
                for (int i = 0; i < n; i++)
                {
                    Vector3 t = colTarget[i];
                    float tx = t.x, ty = t.y, tz = t.z;
                    if (boost != 1f) { tx = tx * boost; ty = ty * boost; tz = tz * boost; colTarget[i] = new Vector3(tx, ty, tz); }
                    mpx = mpx + tx; mpy = mpy + ty; mpz = mpz + tz;
                    float m = (float)System.Math.Sqrt(tx * tx + ty * ty + tz * tz);
                    Vector3 p = bp[i];
                    float qx = p.x * m, qy = p.y * m, qz = p.z * m;
                    ccx = ccx + qx; ccy = ccy + qy; ccz = ccz + qz;
                    contactW = contactW + m;
                }
                mpx = mpx / n; mpy = mpy / n; mpz = mpz / n;
            }
            float pushMag = (float)System.Math.Sqrt(mpx * mpx + mpy * mpy + mpz * mpz);
            if (pushMag - prevPushMag > 0.005f && pushMag > 1e-5f)
            {
                float kdx = mpx / pushMag, kdy = mpy / pushMag, kdz = mpz / pushMag;
                for (int i = 0; i < n; i++)
                {
                    float sk = (pushMag - prevPushMag) * dentMax * 25f * w[i];
                    Vector3 v = vel[i];
                    float qx = kdx * sk, qy = kdy * sk, qz = kdz * sk;
                    vel[i] = new Vector3(v.x + qx, v.y + qy, v.z + qz);
                }
            }
            prevPushMag = pushMag;

            // sideways volume bulge: flesh displaced by the contact flows outward around it
            if (hit1 && contactW > 1e-5f)
            {
                ccx = ccx / contactW; ccy = ccy / contactW; ccz = ccz / contactW;
                if (pushMag > 0.01f && cfg.bulge > 0.001f)
                {
                    float mdx = mpx / pushMag, mdy = mpy / pushMag, mdz = mpz / pushMag;
                    float sigma = Mathf.Max(0.03f, boundRadius * 0.8f);
                    float inv2s2 = 1f / (2f * sigma * sigma);
                    for (int i = 0; i < n; i++)
                    {
                        Vector3 p = bp[i];
                        float rx = p.x - ccx, ry = p.y - ccy, rz = p.z - ccz;
                        float dotv = rx * mdx + ry * mdy + rz * mdz;
                        float mvx = mdx * dotv, mvy = mdy * dotv, mvz = mdz * dotv;
                        rx = rx - mvx; ry = ry - mvy; rz = rz - mvz;   // sideways only
                        float rl = (float)System.Math.Sqrt(rx * rx + ry * ry + rz * rz);
                        if (rl < 1e-5f) continue;
                        float arg = -rl * rl * inv2s2;
                        if (arg < -104.5f) continue;   // the weight is exactly 0 in float
                        float g = (float)System.Math.Exp(arg);
                        float sc = pushMag * rigidS * 0.9f * g;
                        Vector3 t = colTarget[i];
                        float qx = rx / rl, qy = ry / rl, qz = rz / rl;
                        float ax = qx * sc, ay = qy * sc, az = qz * sc;
                        colTarget[i] = new Vector3(t.x + ax, t.y + ay, t.z + az);
                    }
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.push");

            float ease = 1f - Mathf.Exp(-14f * dt);
            float colCap = dentMax * 1.3f;
            float mxCur = 0f;
            if (hit1)
            {
                for (int i = 0; i < n; i++)
                {
                    // soft layer: dimple (squish) + whole-blob shift (bulge shares with sideways flow)
                    float wi = w[i];
                    float sA = dentMax * squishS * 0.5f * wi, sB = dentMax * rigidS * 0.5f * wi;
                    Vector3 t = colTarget[i];
                    float ax = t.x * sA, ay = t.y * sA, az = t.z * sA;
                    float bx = mpx * sB, by = mpy * sB, bz = mpz * sB;
                    float tx = ax + bx, ty = ay + by, tz = az + bz;
                    float cm = (float)System.Math.Sqrt(tx * tx + ty * ty + tz * tz);
                    if (cm > colCap) { float sc = colCap / cm; tx = tx * sc; ty = ty * sc; tz = tz * sc; }
                    // UNIFORM ease only: a per-vert sticky/slow-release switch made adjacent
                    // verts hold dents 4cm apart (11x edge stretch, THE shard source; measured
                    // via the F11 dump). Hold-persistence is the barrier layer's job now.
                    Vector3 c = colCur[i];
                    float nx = c.x + (tx - c.x) * ease, ny = c.y + (ty - c.y) * ease, nz = c.z + (tz - c.z) * ease;
                    colCur[i] = new Vector3(nx, ny, nz);
                    float cs = nx * nx + ny * ny + nz * nz; if (cs > mxCur) mxCur = cs;
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    Vector3 c = colCur[i];
                    float nx = c.x + (0f - c.x) * ease, ny = c.y + (0f - c.y) * ease, nz = c.z + (0f - c.z) * ease;
                    colCur[i] = new Vector3(nx, ny, nz);
                    float cs = nx * nx + ny * ny + nz * nz; if (cs > mxCur) mxCur = cs;
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.dent");

            // ---- DEPTH-FIELD barrier: instead of per-vert positional projection (which
            // always ends up fighting whatever smoothing follows it: the shard machine),
            // measure a SCALAR "how deep must this vert dent to clear the collider",
            // smooth that scalar over the RBF clusters (a scalar can't fight anything),
            // and displace along a smoothed direction field by the smoothed depth.
            // Contact verts clear exactly; neighbours get an interpolated smooth skirt.
            if (needDirty) { System.Array.Clear(needF, 0, n); needDirty = false; }
            if (excDirty) { System.Array.Clear(excF, 0, n); excDirty = false; }
            // the barrier looks at the nodes as the dent has moved them
            float mg = (float)System.Math.Sqrt(mxCur) + 1e-3f;
            float qx0 = mnx - mg, qy0 = mny - mg, qz0 = mnz - mg, qx1 = mxx + mg, qy1 = mxy + mg, qz1 = mxz + mg;
            int liveNB = 0;
            for (int c = 0; c < ncol; c++)
            {
                if (colKind[c] == 1)
                {
                    subBN[c] = colCl[c].Near(qx0, qy0, qz0, qx1, qy1, qz1, subB[c]);
                    if (subBN[c] > 0) { colCl[c].Union(subB[c], subBN[c], out uLoB[c], out uHiB[c]); liveB[liveNB++] = c; }
                }
                else if (colKind[c] == 2)
                {
                    if (!(capHi[c].x < qx0 || capLo[c].x > qx1 || capHi[c].y < qy0 || capLo[c].y > qy1 || capHi[c].z < qz0 || capLo[c].z > qz1))
                    { uLoB[c] = capLo[c]; uHiB[c] = capHi[c]; liveB[liveNB++] = c; }
                }
            }
            int hitCount = 0;
            if (liveNB > 0)
            {
                float dentCap = cfg.maxDent > 0.005f ? cfg.maxDent : 0.07f;
                for (int i = 0; i < n; i++)
                {
                    Vector3 cc = colCur[i], b = bp[i];
                    float px = b.x + cc.x, py = b.y + cc.y, pz = b.z + cc.z;
                    for (int q = 0; q < liveNB; q++)
                    {
                        int c = liveB[q];
                        Vector3 ulo = uLoB[c], uhi = uHiB[c];
                        if (px < ulo.x || px > uhi.x || py < ulo.y || py > uhi.y || pz < ulo.z || pz > uhi.z) continue;
                        if (colKind[c] == 1)
                        {
                            MeshColliderCloud cl = colCl[c];
                            float ux, uy, uz;
                            if (cl.PushPlanarSub(px, py, pz, subB[c], subBN[c], out ux, out uy, out uz))
                            {
                                // (no per-vert outward-drift strip: binary per-vert edits of the
                                // soft layer create neighbour divergence, same class as the
                                // sticky-ease shard bug)
                                float pm = (float)System.Math.Sqrt(ux * ux + uy * uy + uz * uz);
                                if (pm < 1e-6f) continue;
                                // OCCLUSION BIAS: target the skin slightly BELOW the collider
                                // surface. Skin exactly AT the surface renders grazing slivers
                                // (the torn edge); skin just under it is cleanly occluded by the
                                // glove: the contact boundary becomes invisible by construction.
                                float depth = pm - cl.radius - 0.003f;
                                // PENETRATION LIMITER: past maxDent the flesh "gives way" and the
                                // excess feeds the evacuation layers instead of deepening the dent
                                if (depth > dentCap)
                                {
                                    float exc = depth - dentCap;
                                    if (exc > 0.2f) exc = 0.2f;
                                    if (exc > excF[i]) excF[i] = exc;
                                    depth = dentCap;
                                }
                                if (depth <= needF[i]) continue;
                                if (needF[i] == 0f) hitList[hitCount++] = i;
                                needF[i] = depth;
                                hitMode[i] = 1; hitPush[i] = new Vector3(ux, uy, uz); hitPm[i] = pm;
                            }
                        }
                        else
                        {
                            Vector3 a0 = capCp0[c];
                            float rad = capRad[c];
                            float cpx = a0.x, cpy = a0.y, cpz = a0.z;
                            if (colCfg[c].length > 0f)
                            {
                                Vector3 v = capAb[c];
                                float sq = capAbSq[c];
                                float ux = px - a0.x, uy = py - a0.y, uz = pz - a0.z;
                                float dot = ux * v.x + uy * v.y + uz * v.z;
                                float den = 1e-8f > sq ? 1e-8f : sq;
                                float t = dot / den;
                                t = t < 0f ? 0f : (t > 1f ? 1f : t);
                                float mx = v.x * t, my = v.y * t, mz = v.z * t;
                                cpx = a0.x + mx; cpy = a0.y + my; cpz = a0.z + mz;
                            }
                            float dx = px - cpx, dy = py - cpy, dz = pz - cpz;
                            float dist = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                            if (dist < rad && dist > 1e-6f && rad - dist > needF[i])
                            {
                                if (needF[i] == 0f) hitList[hitCount++] = i;
                                needF[i] = rad - dist;
                                hitMode[i] = 2; hitPush[i] = new Vector3(dx / dist, dy / dist, dz / dist);
                            }
                        }
                    }
                }
            }
            bool needAny = hitCount > 0;
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.barrier");

            if (needAny)
            {
                needDirty = true; excDirty = true;
                // neighbour-smoothed normals (coherent dent direction)
                for (int i = 0; i < n; i++) nSm[i] = normals[idx[i]];
                for (int pass = 0; pass < 2; pass++)
                    for (int i = 0; i < n; i++)
                    {
                        int a = nbS[i], e = nbS[i + 1]; if (e == a) continue;
                        Vector3 s0 = nSm[i];
                        float sx = s0.x, sy = s0.y, sz = s0.z;
                        for (int j = a; j < e; j++) { Vector3 t = nSm[nbL[j]]; sx = sx + t.x; sy = sy + t.y; sz = sz + t.z; }
                        float sm = (float)System.Math.Sqrt(sx * sx + sy * sy + sz * sz);
                        if (sm > 1e-6f) nSm[i] = new Vector3(sx / sm, sy / sm, sz / sm);
                    }
                for (int i = 0; i < n; i++) { Vector3 s = nSm[i]; dirF[i] = new Vector3(-s.x, -s.y, -s.z); }
                // direction by ALIGNMENT: radial when it wouldn't wrap the skin over the
                // collider (cleavage/sides), inward dive otherwise
                for (int h = 0; h < hitCount; h++)
                {
                    int i = hitList[h];
                    Vector3 pu = hitPush[i];
                    if (hitMode[i] == 1)
                    {
                        Vector3 s = nSm[i];
                        float pm = hitPm[i];
                        float dotp = pu.x * s.x + pu.y * s.y + pu.z * s.z;
                        if (dotp < pm * 0.25f) dirF[i] = new Vector3(pu.x / pm, pu.y / pm, pu.z / pm);
                    }
                    else dirF[i] = pu;
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.normals");

            // evacuation aggregation: bin the excess by nearest driver-bone cluster and
            // as a whole-region mean (for the boneless blob-shift fallback)
            evacExcess = 0f;
            float adx = 0f, ady = 0f, adz = 0f;
            if (evacClusterCount > 0)
                for (int k = 0; k < evacClusterCount; k++) { evacClusterExc[k] = 0f; evacClusterDir[k] = Vector3.zero; }
            if (evacCluster2Count > 0)
                for (int k = 0; k < evacCluster2Count; k++) { evacCluster2Exc[k] = 0f; evacCluster2Dir[k] = Vector3.zero; }
            for (int h = 0; h < hitCount; h++)
            {
                int i = hitList[h];
                float ex = excF[i];
                if (ex <= 0f) continue;
                Vector3 d = dirF[i];
                if (ex > evacExcess) evacExcess = ex;
                float ddx = d.x * ex, ddy = d.y * ex, ddz = d.z * ex;
                adx = adx + ddx; ady = ady + ddy; adz = adz + ddz;
                if (evacClusterCount > 0)
                {
                    int best = 0; float bd = float.MaxValue;
                    Vector3 bq = bp[i];
                    for (int k = 0; k < evacClusterCount; k++)
                    {
                        Vector3 ep = evacClusterPos[k];
                        float ex2 = bq.x - ep.x, ey2 = bq.y - ep.y, ez2 = bq.z - ep.z;
                        float dd = ex2 * ex2 + ey2 * ey2 + ez2 * ez2;
                        if (dd < bd) { bd = dd; best = k; }
                    }
                    if (ex > evacClusterExc[best]) evacClusterExc[best] = ex;
                    Vector3 ev = evacClusterDir[best];
                    evacClusterDir[best] = new Vector3(ev.x + ddx, ev.y + ddy, ev.z + ddz);
                }
                if (evacCluster2Count > 0)
                {
                    // child set binned independently (nearest child bone): the residual
                    // excess a child sees already includes the parent's applied shift
                    int b2 = 0; float bd2 = float.MaxValue;
                    Vector3 bq = bp[i];
                    for (int k = 0; k < evacCluster2Count; k++)
                    {
                        Vector3 ep = evacCluster2Pos[k];
                        float ex2 = bq.x - ep.x, ey2 = bq.y - ep.y, ez2 = bq.z - ep.z;
                        float dd = ex2 * ex2 + ey2 * ey2 + ez2 * ez2;
                        if (dd < bd2) { bd2 = dd; b2 = k; }
                    }
                    if (ex > evacCluster2Exc[b2]) evacCluster2Exc[b2] = ex;
                    Vector3 ev = evacCluster2Dir[b2];
                    evacCluster2Dir[b2] = new Vector3(ev.x + ddx, ev.y + ddy, ev.z + ddz);
                }
            }
            float edm = (float)System.Math.Sqrt(adx * adx + ady * ady + adz * adz);
            evacDir = edm > 1e-6f ? new Vector3(adx / edm, ady / edm, adz / edm) : Vector3.zero;
            if (evacClusterCount > 0)
                for (int k = 0; k < evacClusterCount; k++)
                {
                    Vector3 dv = evacClusterDir[k];
                    float m2 = (float)System.Math.Sqrt(dv.x * dv.x + dv.y * dv.y + dv.z * dv.z);
                    if (m2 > 1e-6f) evacClusterDir[k] = new Vector3(dv.x / m2, dv.y / m2, dv.z / m2);
                }
            if (evacCluster2Count > 0)
                for (int k = 0; k < evacCluster2Count; k++)
                {
                    Vector3 dv = evacCluster2Dir[k];
                    float m3 = (float)System.Math.Sqrt(dv.x * dv.x + dv.y * dv.y + dv.z * dv.z);
                    if (m3 > 1e-6f) evacCluster2Dir[k] = new Vector3(dv.x / m3, dv.y / m3, dv.z / m3);
                }

            if (needAny)
            {
                // scalar depth: cluster MAX-projection + one smoothing pass + interpolation:
                // smooth skirt around the contact with peaks preserved
                if (haveK)
                {
                    System.Array.Clear(cSc, 0, K);
                    for (int i = 0; i < n; i++)
                    {
                        float nf = needF[i];
                        if (nf == 0f) continue;   // a zero candidate never beats a size
                        int cnt = ncN[i], b4 = 4 * i;
                        for (int j = 0; j < cnt; j++)
                        { float cand = nf * ncWt[b4 + j]; int c = ncI[b4 + j]; if (cand > cSc[c]) cSc[c] = cand; }
                    }
                    for (int c = 0; c < K; c++)
                    {
                        float s = 0f;
                        for (int j = cnS[c]; j < cnS[c + 1]; j++) s = s + cSc[cnL[j]] * cnW[j];
                        cWsum[c] = s;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        int cnt = ncN[i], b4 = 4 * i;
                        float sk = 0f;
                        for (int j = 0; j < cnt; j++) sk = sk + cWsum[ncI[b4 + j]] * ncWt[b4 + j];
                        if (sk > needF[i]) needF[i] = sk;
                    }

                    // marshmallow rounding as a MAX-ENVELOPE: take the larger of own depth and
                    // the cluster-average. This rounds the outer slope smoothly but NEVER shaves
                    // clearance below the collider surface (averaging down left the skin exactly
                    // AT the arm surface, and grazing surface intersections render as the ragged
                    // torn edge no amount of smoothing could fix)
                    for (int round = 0; round < 2; round++)
                    {
                        System.Array.Clear(cSc, 0, K);
                        System.Array.Clear(cWsum, 0, K);
                        for (int i = 0; i < n; i++)
                        {
                            float nf = needF[i];
                            int cnt = ncN[i], b4 = 4 * i;
                            for (int j = 0; j < cnt; j++)
                            {
                                int c = ncI[b4 + j]; float cw = ncWt[b4 + j];
                                cSc[c] = cSc[c] + nf * cw; cWsum[c] = cWsum[c] + cw;
                            }
                        }
                        for (int c = 0; c < K; c++) if (cWsum[c] > 1e-6f) cSc[c] = cSc[c] / cWsum[c];
                        for (int i = 0; i < n; i++)
                        {
                            int cnt = ncN[i], b4 = 4 * i;
                            float sm = 0f;
                            for (int j = 0; j < cnt; j++) sm = sm + cSc[ncI[b4 + j]] * ncWt[b4 + j];
                            if (sm > needF[i]) needF[i] = sm;
                        }
                    }
                }

                // vertex-scale polish, also max-envelope (fills silhouette steps upward)
                for (int pass = 0; pass < 3; pass++)
                    for (int i = 0; i < n; i++)
                    {
                        int a = nbS[i], e = nbS[i + 1]; if (e == a) continue;
                        float s = needF[i];
                        for (int j = a; j < e; j++) s = s + needF[nbL[j]];
                        s = s / (e - a + 1);
                        if (s > needF[i]) needF[i] = s;
                    }

                // cluster-coherent direction field (need-weighted so contact dirs dominate):
                // the per-vert radial-vs-inward flip at the arm silhouette was the sawtooth
                if (haveK)
                {
                    System.Array.Clear(cVec, 0, K);
                    System.Array.Clear(cWsum, 0, K);
                    for (int i = 0; i < n; i++)
                    {
                        float wgt = needF[i] + 1e-4f;
                        Vector3 d = dirF[i];
                        int cnt = ncN[i], b4 = 4 * i;
                        for (int j = 0; j < cnt; j++)
                        {
                            int c = ncI[b4 + j];
                            float q = ncWt[b4 + j] * wgt;
                            Vector3 v = cVec[c];
                            float ax = d.x * q, ay = d.y * q, az = d.z * q;
                            cVec[c] = new Vector3(v.x + ax, v.y + ay, v.z + az);
                            cWsum[c] = cWsum[c] + ncWt[b4 + j] * wgt;
                        }
                    }
                    for (int c = 0; c < K; c++)
                        if (cWsum[c] > 1e-6f) { Vector3 v = cVec[c]; float ws = cWsum[c]; cVec[c] = new Vector3(v.x / ws, v.y / ws, v.z / ws); }
                    for (int i = 0; i < n; i++)
                    {
                        int cnt = ncN[i], b4 = 4 * i;
                        float sx = 0f, sy = 0f, sz = 0f;
                        for (int j = 0; j < cnt; j++)
                        {
                            Vector3 v = cVec[ncI[b4 + j]]; float cw = ncWt[b4 + j];
                            float mx = v.x * cw, my = v.y * cw, mz = v.z * cw;
                            sx = sx + mx; sy = sy + my; sz = sz + mz;
                        }
                        Vector3 d = dirF[i];
                        float ex = sx * 2.5f, ey = sy * 2.5f, ez = sz * 2.5f;
                        float blx = d.x + ex, bly = d.y + ey, blz = d.z + ez;
                        float bm = (float)System.Math.Sqrt(blx * blx + bly * bly + blz * blz);
                        if (bm > 1e-6f) dirF[i] = new Vector3(blx / bm, bly / bm, blz / bm);
                    }
                }

                // smooth the direction field so the skirt bends coherently with the contact
                for (int pass = 0; pass < 3; pass++)
                    for (int i = 0; i < n; i++)
                    {
                        int a = nbS[i], e = nbS[i + 1]; if (e == a) continue;
                        Vector3 s0 = dirF[i];
                        float sx = s0.x, sy = s0.y, sz = s0.z;
                        for (int j = a; j < e; j++) { Vector3 t = dirF[nbL[j]]; sx = sx + t.x; sy = sy + t.y; sz = sz + t.z; }
                        float sm = (float)System.Math.Sqrt(sx * sx + sy * sy + sz * sz);
                        if (sm > 1e-6f) dirF[i] = new Vector3(sx / sm, sy / sm, sz / sm);
                    }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.depth");

            // blob evacuation (works with or without driver bones): the whole painted
            // region shifts away from the press and squashes, water-balloon style
            Vector3 evacTgt = evacDir * (evacExcess * Mathf.Clamp(cfg.evacBlob, 0f, 2f) * 3f);
            float etm = evacTgt.magnitude;
            if (etm > 0.25f) evacTgt *= 0.25f / etm;
            evacCur = Vector3.Lerp(evacCur, evacTgt, 1f - Mathf.Exp(-8f * dt));
            float evM = evacCur.magnitude;
            Vector3 evD = evM > 1e-5f ? evacCur / evM : Vector3.zero;
            float evSq = Mathf.Clamp01(evM / Mathf.Max(0.05f, boundRadius));
            bool evacOn = evM > 1e-5f;
            if ((needAny || evacOn) && (wSm == null || wSm.Length != n)) BuildWSm();

            // the barrier is an ABSOLUTE per-frame target kept in its own layer: never an
            // increment onto persistent state. Skirt verts have no contact feedback, so an
            // increment integrates without bound (runaway sheets); a target cannot.
            // Paint-weight ramp: an unweighted barrier steps to zero at the ragged painted
            // boundary: taper it so displacement fades smoothly into unpainted skin.
            float dbgCur = 0f, mxHard = 0f;
            float ecx = evacCur.x, ecy = evacCur.y, ecz = evacCur.z;
            float edx = evD.x, edy = evD.y, edz = evD.z;
            float bcx = boundCenter.x, bcy = boundCenter.y, bcz = boundCenter.z;
            for (int i = 0; i < n; i++)
            {
                float tgx = 0f, tgy = 0f, tgz = 0f;
                if (needAny)
                {
                    float nf = needF[i] * Mathf.Clamp01(wSm[i] * 2f);
                    needF[i] = nf;
                    if (nf > 0f) { Vector3 dd = dirF[i]; tgx = dd.x * nf; tgy = dd.y * nf; tgz = dd.z * nf; }
                }
                Vector3 h = hardOff[i];
                float hx = h.x + (tgx - h.x) * 0.6f, hy = h.y + (tgy - h.y) * 0.6f, hz = h.z + (tgz - h.z) * 0.6f;
                hardOff[i] = new Vector3(hx, hy, hz);
                float hs = hx * hx + hy * hy + hz * hz; if (hs > mxHard) mxHard = hs;
                Vector3 c = colCur[i];
                float tx = c.x + hx, ty = c.y + hy, tz = c.z + hz;
                // blob evac ADDS ON TOP. (It used to be added BEFORE the assignment above
                // and was silently overwritten: the evacBlob slider did nothing.)
                // Smoothed weights per the shard law: raw paint is vertex-noisy.
                if (evacOn)
                {
                    Vector3 p = bp[i];
                    float rx = p.x - bcx, ry = p.y - bcy, rz = p.z - bcz;
                    float along = rx * edx + ry * edy + rz * edz;
                    float s1 = along * 0.35f * evSq, s2 = 0.18f * evSq;
                    float wv = wSm[i];
                    // shift + flatten along the press + widen sideways (volume look)
                    float t1x = edx * s1, t1y = edy * s1, t1z = edz * s1;
                    float v1x = ecx - t1x, v1y = ecy - t1y, v1z = ecz - t1z;
                    float u0x = edx * along, u0y = edy * along, u0z = edz * along;
                    float u1x = rx - u0x, u1y = ry - u0y, u1z = rz - u0z;
                    float b1x = u1x * s2, b1y = u1y * s2, b1z = u1z * s2;
                    float c1x = v1x + b1x, c1y = v1y + b1y, c1z = v1z + b1z;
                    float qx = c1x * wv, qy = c1y * wv, qz = c1z * wv;
                    tx = tx + qx; ty = ty + qy; tz = tz + qz;
                }
                totF[i] = new Vector3(tx, ty, tz);
                float c2 = tx * tx + ty * ty + tz * tz; if (c2 > dbgCur) dbgCur = c2;
            }
            totDirty = true;
            // final cosmetic polish: light one-ring smoothing of the TOTAL offset, which erases
            // the last vertex-scale residue (0.1% of edges measured) without fighting the
            // barrier (its occlusion bias tolerates a few mm)
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int a = nbS[i], e = nbS[i + 1]; if (e == a) continue;
                    float sx = 0f, sy = 0f, sz = 0f;
                    for (int j = a; j < e; j++) { Vector3 t = totF[nbL[j]]; sx = sx + t.x; sy = sy + t.y; sz = sz + t.z; }
                    float len = e - a;
                    float ax = sx / len, ay = sy / len, az = sz / len;
                    Vector3 t0 = totF[i];
                    totF[i] = new Vector3(t0.x + (ax - t0.x) * 0.35f, t0.y + (ay - t0.y) * 0.35f, t0.z + (az - t0.z) * 0.35f);
                }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.final");

            // field energy drives the sleep gate: dent + blob evac + bone evac demand
            lastFieldEnergy = dbgCur + evacCur.sqrMagnitude + evacExcess * evacExcess;

            // ---- output: collision field, written to every duplicate ----
            bool blewUp = false;
            bool memOk = memMax < disp.Length;
            for (int i = 0; i < n; i++)
            {
                Vector3 o = totF[i];
                float ox = o.x, oy = o.y, oz = o.z;
                float om = ox * ox + oy * oy + oz * oz;
                if (float.IsNaN(om) || om > 1f) { ox = 0f; oy = 0f; oz = 0f; blewUp = true; }
                int a = memS[i], e = memS[i + 1];
                if (memOk)
                    for (int j = a; j < e; j++) { int m = memL[j]; Vector3 d = disp[m]; disp[m] = new Vector3(d.x + ox, d.y + oy, d.z + oz); }
                else
                    for (int j = a; j < e; j++) { int m = memL[j]; if (m < disp.Length) { Vector3 d = disp[m]; disp[m] = new Vector3(d.x + ox, d.y + oy, d.z + oz); } }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref lt, "sq.output");
            if (blewUp)
            {
                pendingBlewUp = true;   // logged by the MAIN thread (a worker must never Debug.Log)
                ResetState();
                return;
            }

            // A dent that has decayed below anything a float vertex can show is dropped, so the
            // next quiet frame can skip the whole pass
            if (!hit1 && !needAny && mxBase < TinySq && mxCur < TinySq && mxHard < TinySq && evacCur.sqrMagnitude < TinySq)
            {
                System.Array.Clear(colCur, 0, n); System.Array.Clear(colBase, 0, n); System.Array.Clear(hardOff, 0, n);
                evacCur = Vector3.zero;
                stateZero = true;
            }
            else stateZero = false;
        }

        // ---------- support code for the fast path ----------
        void EnsureScratch()
        {
            if (bp == null || bp.Length != n)
            {
                bp = new Vector3[n]; hitList = new int[n]; hitPush = new Vector3[n]; hitPm = new float[n]; hitMode = new byte[n];
            }
            if (rawPen == null || rawPen.Length != n) rawPen = new float[n];
            if (nSm == null || nSm.Length != n) nSm = new Vector3[n];
            if (needF == null || needF.Length != n) { needF = new float[n]; dirF = new Vector3[n]; hardOff = new Vector3[n]; excF = new float[n]; }
            if (totF == null || totF.Length != n) totF = new Vector3[n];
            if (K > 0 && (cSc == null || cSc.Length != K)) cSc = new float[K];
            if (K > 0 && (cSq == null || cSq.Length != K)) cSq = new float[K];
            if (K > 0 && (cWsum == null || cWsum.Length != K)) cWsum = new float[K];
        }

        // smoothed paint weights for the barrier ramp: raw hand-painted weights are
        // vertex-noisy, and ramping by them re-injected that noise into the barrier
        // (measured: residual stretched verts sat at w~0.85 on the paint gradient)
        void BuildWSm()
        {
            wSm = new float[n];
            for (int i = 0; i < n; i++) wSm[i] = w[i];
            for (int pass = 0; pass < 4; pass++)
                for (int i = 0; i < n; i++)
                {
                    int a = nbS[i], e = nbS[i + 1]; if (e == a) continue;
                    float s = wSm[i];
                    for (int j = a; j < e; j++) s = s + wSm[nbL[j]];
                    wSm[i] = s / (e - a + 1);
                }
        }

        void Cohesion()
        {
            Vector3[] off = offset; int[] S = nbS, L = nbL;
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int a = S[i], e = S[i + 1]; if (e == a) continue;
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = a; j < e; j++) { Vector3 o = off[L[j]]; ax = ax + o.x; ay = ay + o.y; az = az + o.z; }
                    float len = e - a;
                    ax = ax / len; ay = ay / len; az = az / len;
                    Vector3 o0 = off[i];
                    off[i] = new Vector3(o0.x + (ax - o0.x) * 0.22f, o0.y + (ay - o0.y) * 0.22f, o0.z + (az - o0.z) * 0.22f);
                }
        }

        // nothing touching, nothing left of an earlier dent: the frame's results are all zero
        bool totDirty;
        void QuietFrame(float dt)
        {
            evacExcess = 0f; evacDir = Vector3.zero;
            if (evacClusterCount > 0)
                for (int k = 0; k < evacClusterCount; k++) { evacClusterExc[k] = 0f; evacClusterDir[k] = Vector3.zero; }
            if (evacCluster2Count > 0)
                for (int k = 0; k < evacCluster2Count; k++) { evacCluster2Exc[k] = 0f; evacCluster2Dir[k] = Vector3.zero; }
            prevPushMag = 0f;
            lastFieldEnergy = 0f;
            if (rawPenDirty) { System.Array.Clear(rawPen, 0, n); rawPenDirty = false; }
            if (needDirty) { System.Array.Clear(needF, 0, n); needDirty = false; }
            if (excDirty) { System.Array.Clear(excF, 0, n); excDirty = false; }
            if (totDirty) { System.Array.Clear(totF, 0, n); totDirty = false; }
        }

        // ---------- flat tables ----------
        void BuildFlat()
        {
            nbS = new int[n + 1]; memS = new int[n + 1];
            int nn = 0, mm = 0;
            for (int i = 0; i < n; i++) { nbS[i] = nn; nn += nbr[i].Length; memS[i] = mm; mm += members[i].Length; }
            nbS[n] = nn; memS[n] = mm;
            nbL = new int[nn]; memL = new int[mm];
            for (int i = 0; i < n; i++)
            {
                System.Array.Copy(nbr[i], 0, nbL, nbS[i], nbr[i].Length);
                System.Array.Copy(members[i], 0, memL, memS[i], members[i].Length);
            }
            idxMax = -1; for (int i = 0; i < n; i++) if (idx[i] > idxMax) idxMax = idx[i];
            memMax = -1; for (int j = 0; j < mm; j++) if (memL[j] > memMax) memMax = memL[j];
            stateZero = true; rawPenDirty = needDirty = excDirty = totDirty = false;
        }

        void FlattenClusters()
        {
            ncI = new int[4 * n]; ncWt = new float[4 * n]; ncN = new byte[n];
            for (int i = 0; i < n; i++)
            {
                int cnt = ncIdx[i].Length;
                ncN[i] = (byte)cnt;
                for (int j = 0; j < cnt; j++) { ncI[4 * i + j] = ncIdx[i][j]; ncWt[4 * i + j] = ncW[i][j]; }
            }
            cnS = new int[K + 1];
            int tot = 0;
            for (int c = 0; c < K; c++) { cnS[c] = tot; tot += cNbr[c].Length; }
            cnS[K] = tot;
            cnL = new int[tot]; cnW = new float[tot];
            for (int c = 0; c < K; c++)
            {
                System.Array.Copy(cNbr[c], 0, cnL, cnS[c], cNbr[c].Length);
                System.Array.Copy(cNbrW[c], 0, cnW, cnS[c], cNbrW[c].Length);
            }
            cSc = new float[K]; cSq = new float[K];
        }

        // every mesh vertex this region moves (the proxy keeps the union to clear and apply
        // its displacement without walking the whole mesh)
        public void MarkMembers(bool[] mark)
        {
            for (int j = 0; j < memL.Length; j++) if (memL[j] < mark.Length) mark[memL[j]] = true;
        }

        // ---------- self-check ----------
        // A second sim that shares the fixed tables and gets a copy of the state: the old code
        // runs on it with the same inputs, and the results are compared bit for bit.
        SquishSim Twin()
        {
            if (twin != null && twin.n == n) return twin;
            SquishSim t = new SquishSim();
            t.cfg = cfg; t.n = n; t.idx = idx; t.w = w; t.members = members; t.nbr = nbr;
            t.K = K; t.clusterC = clusterC; t.ncIdx = ncIdx; t.ncW = ncW; t.cNbr = cNbr; t.cNbrW = cNbrW;
            t.cAcc = new Vector3[K]; t.cVec = new Vector3[K]; t.cWsum = new float[K];
            t.clothH = new float[n]; t.clothV = new float[n]; t.jelloF = new float[n];
            t.evacClusterCount = evacClusterCount; t.evacCluster2Count = evacCluster2Count;
            if (evacClusterCount > 0) { t.evacClusterDir = new Vector3[evacClusterCount]; t.evacClusterExc = new float[evacClusterCount]; }
            if (evacCluster2Count > 0) { t.evacCluster2Dir = new Vector3[evacCluster2Count]; t.evacCluster2Exc = new float[evacCluster2Count]; }
            twin = t;
            return t;
        }

        static void CopyV(Vector3[] s, ref Vector3[] d)
        {
            if (s == null) { d = null; return; }
            if (d == null || d.Length != s.Length) d = new Vector3[s.Length];
            System.Array.Copy(s, d, s.Length);
        }
        static void CopyF(float[] s, ref float[] d)
        {
            if (s == null) { d = null; return; }
            if (d == null || d.Length != s.Length) d = new float[s.Length];
            System.Array.Copy(s, d, s.Length);
        }

        void CopyStateTo(SquishSim t)
        {
            t.cfg = cfg;
            CopyV(offset, ref t.offset); CopyV(vel, ref t.vel); CopyV(prevTarget, ref t.prevTarget);
            CopyV(colCur, ref t.colCur); CopyV(colTarget, ref t.colTarget); CopyV(colBase, ref t.colBase);
            CopyF(rawPen, ref t.rawPen); CopyV(nSm, ref t.nSm); CopyF(needF, ref t.needF); CopyV(dirF, ref t.dirF);
            CopyV(hardOff, ref t.hardOff); CopyV(totF, ref t.totF); CopyF(excF, ref t.excF);
            t.wSm = null;
            t.primed = primed; t.jiggleWasIdle = jiggleWasIdle; t.prevPushMag = prevPushMag;
            t.evacCur = evacCur; t.evacExcess = evacExcess; t.evacDir = evacDir;
            t.boundCenter = boundCenter; t.boundRadius = boundRadius; t.lastFieldEnergy = lastFieldEnergy;
            t.lastLocalDown = lastLocalDown; t.lastCentroid = lastCentroid; t.capturedPoseFactor = capturedPoseFactor;
            t.pendingBlewUp = false; t.diagTimer = 0f;
            t.colCfg = colCfg; t.clouds = clouds; t.colTr = colTr;
            t.capCp0 = capCp0; t.capCp1 = capCp1; t.capRad = capRad; t.capValid = capValid;
            t.evacClusterPos = evacClusterPos; t.evacCluster2Pos = evacCluster2Pos;
        }

        static void CmpS(float a, float b, ref int bad, ref int tot, ref float big)
        {
            tot++;
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return;
            bad++;
            float d = Mathf.Abs(a - b);
            if (float.IsNaN(d)) d = float.PositiveInfinity;
            if (d > big) big = d;
        }
        static void CmpS(Vector3 a, Vector3 b, ref int bad, ref int tot, ref float big)
        {
            CmpS(a.x, b.x, ref bad, ref tot, ref big); CmpS(a.y, b.y, ref bad, ref tot, ref big); CmpS(a.z, b.z, ref bad, ref tot, ref big);
        }
        static void CmpV(Vector3[] a, Vector3[] b, int len, ref int bad, ref int tot, ref float big)
        {
            if (a == null || b == null) return;
            for (int i = 0; i < len; i++) CmpS(a[i], b[i], ref bad, ref tot, ref big);
        }
        static string SquishLine(string name, int bad, int tot, float big)
        {
            return "[SoftBody] pass2 check '" + name + "': " + bad + " of " + tot + " differ (largest "
                + big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
        }

        static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = Vector3.Dot(p - a, ab) / Mathf.Max(1e-8f, ab.sqrMagnitude);
            return a + ab * Mathf.Clamp01(t);
        }

        // per-node field dump for offline analysis (F11)
        public void DumpCsv(System.Text.StringBuilder sb)
        {
            for (int i = 0; i < n; i++)
            {
                float nf = needF != null && i < needF.Length ? needF[i] : 0f;
                float ho = hardOff != null && i < hardOff.Length ? hardOff[i].magnitude : 0f;
                float rp = rawPen != null && i < rawPen.Length ? rawPen[i] : 0f;
                sb.Append(idx[i]).Append(',').Append(w[i].ToString("0.000")).Append(',')
                  .Append(nf.ToString("0.0000")).Append(',')
                  .Append(colCur[i].magnitude.ToString("0.0000")).Append(',')
                  .Append(ho.ToString("0.0000")).Append(',')
                  .Append(rp.ToString("0.000")).Append('\n');
            }
        }

        public void ResetState()
        {
            if (offset == null) return;
            for (int i = 0; i < offset.Length; i++)
            {
                offset[i] = Vector3.zero; vel[i] = Vector3.zero;
                if (clothH != null) { clothH[i] = 0f; clothV[i] = 0f; }
                if (colCur != null) { colCur[i] = Vector3.zero; colTarget[i] = Vector3.zero; colBase[i] = Vector3.zero; }
                if (hardOff != null && i < hardOff.Length) hardOff[i] = Vector3.zero;
            }
            jelloPos = Vector3.zero; jelloVel = Vector3.zero;
            swayPos = Vector3.zero; swayVel = Vector3.zero; twist = 0f; twistVel = 0f;
            prevPushMag = 0f;
            primed = false; waves.Clear();
            stateZero = false; rawPenDirty = needDirty = excDirty = totDirty = true;
        }
    }
}
