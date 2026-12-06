using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Field
{
    // Narrowphase for the whole Field stage. Everything in here is proxy-local and pure
    // maths: no Transform, no Mesh, no UnityEngine object of any kind is touched, so the
    // whole class can move to a worker thread unchanged. The main thread captures the
    // collider primitives once per frame (mirroring SquishSim.CaptureFrameInputs:409-431)
    // and hands them over with SetCapsules / SetCloudSpheres.
    //
    // WHY THERE IS NO FOUR-PROBE INSIDE TEST HERE
    // ------------------------------------------
    // A triangle-soup collider decides "this vertex is inside the collider" with four
    // raycast probes multiplied together:
    //   (a) a +Normal ray that must hit a back face,
    //   (b) an axis probe, a dual fixed-direction probe at +-(0.5774,0.5774,0.5774)
    //                 that must hit a back face on either leg,
    //   (c) a surrounded veto, the -Normal ray must also hit (a point truly inside
    //                 a volume is surrounded, a back-face false positive is not),
    //   (d) a self-range check, which throws away hits on the self mesh further than
    //                 SELF_RANGE (0.10 m), the sign of a ray that escaped through the mask hole and
    //                 crossed the body cavity.
    // Every one of those exists because the collider is an arbitrary triangle soup whose
    // normals may be mirrored, whose faces may be open, and which may be the deforming mesh
    // itself. Our colliders are bone capsules (and the mesh-cloud's auto-fitted capsules):
    // closed, convex, analytic. Against a closed convex primitive (a), (b) and (c) are all
    // exactly the predicate distToSegment(p) < radius. A ray from a point inside a convex
    // body exits through a back face in every direction, and a point outside it satisfies
    // none of them. (d) has no meaning at all, because an analytic primitive is never self
    // geometry. So the analytic test is not a shortcut or an approximation: it is the same
    // predicate for roughly one twentieth of the cost (20 flops against four grid-accelerated
    // raycasts). The ray-based form survives only for the self hull (RayCage below), where
    // the collider really is an arbitrary deformed triangle soup and the four probes are
    // earning their keep.
    //
    // HOW THE CAPSULE QUERIES STAY CHEAP
    // ----------------------------------
    // The setters only copy the primitives and note whether anything moved. The first query
    // after a change builds a small acceleration structure under a lock (Build): a flat
    // float table of per-capsule constants and a coarse uniform grid over the union of the
    // capsules, one cell list per cell. A node that is outside the grid, or in a cell no
    // capsule reaches, costs a handful of flops, which is the common case: arms and hands are
    // usually nowhere near the painted region. A node in a busy cell tests only the capsules
    // listed there, in ascending index order, so the result (deepest wins, first index wins a
    // tie) is the same as looping over all of them. Rays cull capsules by their bounding
    // sphere before the real cylinder / cap maths. The old loops are kept as the private
    // *Ref methods; the pass2 check compares them against the fast ones on real data.
    public class FieldCollider
    {
        // The ray length is 1000.0, effectively "infinite"
        // against a character-sized scene. 10 m would be enough; 1000 m is
        // kept because the escape rays must never run out of length inside a large
        // collider. Behaviour is identical for any hit inside 10 m.
        public const float RayLength = 1000f;

        // Self check output. The bench points this at its own log; in the plugin it stays null
        // and the message goes through FieldDiag.Check.
        public static System.Action<string> CheckLog;

        // bone capsules (proxy-local, captured on the main thread)
        Vector3[] ca, cb; float[] cr; bool[] cv; int nc;
        bool[] climb;          // capsule belongs to a hand / finger / arm
        Vector3[] cmid; float[] creach;   // bounding sphere per capsule: a point outside it
                                          // cannot be inside the capsule, so it is skipped
        public bool lastLimb;  // the deepest capsule of the last InsideAnalytic hit was a limb
        // escape distance of the last FleshConform that SELF_RANGE rejected (0 otherwise). A
        // hand buried deeper than 10 cm is thrown out of the conform, but Lift still needs
        // to know it is there and how deep.
        public float lastDeepPen;
        // mesh-cloud primitives: MeshColliderCloud has already reduced the skinned mesh to
        // bone capsules, so each entry is a capsule too; a sphere is just a==b.
        Vector3[] sa, sb; float[] sr; int ns;

        public int CapsuleCount { get { return nc + ns; } }
        public bool Any { get { return nc + ns > 0; } }

        // set by the setters when the primitives changed, cleared by Build
        volatile bool dirty = true;
        readonly object buildLock = new object();

        // ---------------------------------------------------------------- setters
        // Both setters copy. The caller's capture arrays are reused every frame and, once the
        // field runs off the main thread, would be rewritten underneath us mid-sweep.
        public void SetCapsules(Vector3[] a, Vector3[] b, float[] r, bool[] valid, int count)
        { SetCapsules(a, b, r, valid, null, count); }

        public void SetCapsules(Vector3[] a, Vector3[] b, float[] r, bool[] valid, bool[] limb, int count)
        {
            if (count < 0) count = 0;
            // Grow-only. `nc` is the live count, so a shorter frame just uses less of the
            // buffer: reallocating on every count change put four arrays a frame on the heap
            // the moment a collider was toggled or a mesh cloud resized.
            if (ca == null || ca.Length < count)
            { ca = new Vector3[count]; cb = new Vector3[count]; cr = new float[count]; cv = new bool[count]; climb = new bool[count];
              cmid = new Vector3[count]; creach = new float[count]; dirty = true; }
            int prev = nc;
            bool changed = false;
            nc = 0;
            for (int i = 0; i < count; i++)
            {
                if (valid != null && i < valid.Length && !valid[i]) continue;
                if (r == null || i >= r.Length || r[i] <= 0f) continue;
                Vector3 aa = a[i];
                Vector3 bb = b != null && i < b.Length ? b[i] : aa;
                float rr = r[i];
                bool lm = limb != null && i < limb.Length && limb[i];
                if (!changed && (nc >= prev
                    || ca[nc].x != aa.x || ca[nc].y != aa.y || ca[nc].z != aa.z
                    || cb[nc].x != bb.x || cb[nc].y != bb.y || cb[nc].z != bb.z
                    || cr[nc] != rr || climb[nc] != lm)) changed = true;
                ca[nc] = aa; cb[nc] = bb; cr[nc] = rr; cv[nc] = true; climb[nc] = lm;
                nc++;
            }
            if (nc != prev) changed = true;
            // the bounding spheres (cmid, creach) are filled in by Build, on whichever thread
            // asks first, so the main thread does not pay for the square roots
            if (changed) dirty = true;
        }

        public void SetCloudSpheres(Vector3[] c, float[] r, int count)
        {
            if (count < 0) count = 0;
            if (sa == null || sa.Length < count)   // grow-only; `ns` is the live count
            { sa = new Vector3[count]; sb = new Vector3[count]; sr = new float[count]; }
            ns = 0;
            for (int i = 0; i < count; i++)
            {
                if (r == null || i >= r.Length || r[i] <= 0f) continue;
                sa[ns] = c[i]; sb[ns] = c[i]; sr[ns] = r[i];
                ns++;
            }
            dirty = true;
        }

        // Cloud capsules straight from MeshColliderCloud (a,b,r), same store as the spheres,
        // used when the caller has the real segments rather than centres only.
        public void SetCloudCapsules(Vector3[] a, Vector3[] b, float[] r, int count)
        {
            if (count < 0) count = 0;
            if (sa == null || sa.Length < count)   // grow-only; `ns` is the live count
            { sa = new Vector3[count]; sb = new Vector3[count]; sr = new float[count]; }
            ns = 0;
            for (int i = 0; i < count; i++)
            {
                if (r == null || i >= r.Length || r[i] <= 0f) continue;
                sa[ns] = a[i]; sb[ns] = b != null && i < b.Length ? b[i] : a[i]; sr[ns] = r[i];
                ns++;
            }
            dirty = true;
        }

        // index across both stores, so every sweep is one loop over CapsuleCount
        void Cap(int k, out Vector3 a, out Vector3 b, out float r)
        {
            if (k < nc) { a = ca[k]; b = cb[k]; r = cr[k]; }
            else { int j = k - nc; a = sa[j]; b = sb[j]; r = sr[j]; }
        }

        // ---------------------------------------------------------------- acceleration
        // Per capsule constants, CS floats each:
        //  0-2 a, 3-5 b, 6-8 b-a, 9 |b-a|^2, 10 r, 11 max(1e-8, |b-a|^2), 12 r^2,
        //  13-15 bounding sphere centre, 16 (padded reach)^2 for ray culling, 17 reach
        const int CS = 18;
        // sph: the bounding spheres alone, 4 floats each (centre, padded reach), so the cull
        // loops walk a small contiguous table
        float[] cd, sph; bool[] limbAll; int total;

        // coarse grid over the union of the capsules: cellStart / items is a CSR list
        const int GridMax = 32;
        float gx, gy, gz, gInv;
        int gnx, gny, gnz;
        int[] cellStart, gItems, pairCell, pairK;
        int gValid;                 // 0: no usable grid, every query answers "nothing"

        static bool Finite(float v) { return !float.IsNaN(v) && v > -1e18f && v < 1e18f; }

        void Build()
        {
            total = nc + ns;
            gValid = 0;
            if (total == 0) return;
            if (cd == null || cd.Length < total * CS)
            { cd = new float[total * CS + 16 * CS]; limbAll = new bool[total + 16]; sph = new float[total * 4 + 64]; }

            float mnx = float.MaxValue, mny = float.MaxValue, mnz = float.MaxValue;
            float mxx = -float.MaxValue, mxy = -float.MaxValue, mxz = -float.MaxValue;
            int usable = 0;
            for (int k = 0; k < total; k++)
            {
                Vector3 a, b; float r;
                Cap(k, out a, out b, out r);
                Vector3 mid; float reach;
                if (k < nc)
                {
                    mid = (a + b) * 0.5f; reach = (b - a).magnitude * 0.5f + r;
                    cmid[k] = mid; creach[k] = reach;
                }
                else { mid = (a + b) * 0.5f; reach = (b - a).magnitude * 0.5f + r; }
                int o = k * CS;
                float bax = b.x - a.x, bay = b.y - a.y, baz = b.z - a.z;
                float baba = bax * bax + bay * bay + baz * baz;
                cd[o] = a.x; cd[o + 1] = a.y; cd[o + 2] = a.z;
                cd[o + 3] = b.x; cd[o + 4] = b.y; cd[o + 5] = b.z;
                cd[o + 6] = bax; cd[o + 7] = bay; cd[o + 8] = baz;
                cd[o + 9] = baba; cd[o + 10] = r;
                cd[o + 11] = baba > 1e-8f ? baba : 1e-8f;
                cd[o + 12] = r * r;
                cd[o + 13] = mid.x; cd[o + 14] = mid.y; cd[o + 15] = mid.z;
                float pr = reach * 1.00002f + 1e-5f;
                cd[o + 16] = pr * pr; cd[o + 17] = reach;
                sph[k * 4] = mid.x; sph[k * 4 + 1] = mid.y; sph[k * 4 + 2] = mid.z; sph[k * 4 + 3] = pr;
                limbAll[k] = k < nc && climb != null && k < climb.Length && climb[k];
                // a capsule with a NaN or absurd coordinate takes no part in the grid
                bool ok = Finite(a.x) && Finite(a.y) && Finite(a.z) && Finite(b.x) && Finite(b.y) && Finite(b.z) && Finite(r);
                if (!ok)
                {
                    cd[o + 12] = -1f; cd[o + 16] = -1f;
                    sph[k * 4] = 1e18f; sph[k * 4 + 1] = 1e18f; sph[k * 4 + 2] = 1e18f; sph[k * 4 + 3] = 0f;   // never reachable
                    continue;
                }
                usable++;
                float lx = (a.x < b.x ? a.x : b.x) - r, hx = (a.x > b.x ? a.x : b.x) + r;
                float ly = (a.y < b.y ? a.y : b.y) - r, hy = (a.y > b.y ? a.y : b.y) + r;
                float lz = (a.z < b.z ? a.z : b.z) - r, hz = (a.z > b.z ? a.z : b.z) + r;
                if (lx < mnx) mnx = lx; if (hx > mxx) mxx = hx;
                if (ly < mny) mny = ly; if (hy > mxy) mxy = hy;
                if (lz < mnz) mnz = lz; if (hz > mxz) mxz = hz;
            }
            if (usable == 0) return;

            const float pad = 1e-4f;
            mnx -= pad; mny -= pad; mnz -= pad; mxx += pad; mxy += pad; mxz += pad;
            float ex = mxx - mnx, ey = mxy - mny, ez = mxz - mnz;
            float em = ex > ey ? (ex > ez ? ex : ez) : (ey > ez ? ey : ez);
            float cs = em / GridMax * 1.0001f;
            if (!(cs > 1e-6f)) return;
            gx = mnx; gy = mny; gz = mnz; gInv = 1f / cs;
            gnx = Mathf.Clamp((int)(ex / cs) + 1, 1, GridMax);
            gny = Mathf.Clamp((int)(ey / cs) + 1, 1, GridMax);
            gnz = Mathf.Clamp((int)(ez / cs) + 1, 1, GridMax);
            int ncell = gnx * gny * gnz;
            if (cellStart == null || cellStart.Length < ncell + 2) cellStart = new int[GridMax * GridMax * GridMax + 2];
            System.Array.Clear(cellStart, 0, ncell + 2);

            float hd = cs * 0.8660254f + 1e-4f;          // half the cell diagonal, plus slack
            int pairs = 0;
            for (int k = 0; k < total; k++)
            {
                int o = k * CS;
                if (cd[o + 12] < 0f) continue;
                float ax = cd[o], ay = cd[o + 1], az = cd[o + 2];
                float bx = cd[o + 3], by = cd[o + 4], bz = cd[o + 5];
                float bax = cd[o + 6], bay = cd[o + 7], baz = cd[o + 8];
                float den = cd[o + 11], r = cd[o + 10];
                float reachCell = r + hd;
                float rc2 = reachCell * reachCell;
                int x0 = Mathf.Clamp((int)(((ax < bx ? ax : bx) - r - pad - gx) * gInv), 0, gnx - 1);
                int x1 = Mathf.Clamp((int)(((ax > bx ? ax : bx) + r + pad - gx) * gInv), 0, gnx - 1);
                int y0 = Mathf.Clamp((int)(((ay < by ? ay : by) - r - pad - gy) * gInv), 0, gny - 1);
                int y1 = Mathf.Clamp((int)(((ay > by ? ay : by) + r + pad - gy) * gInv), 0, gny - 1);
                int z0 = Mathf.Clamp((int)(((az < bz ? az : bz) - r - pad - gz) * gInv), 0, gnz - 1);
                int z1 = Mathf.Clamp((int)(((az > bz ? az : bz) + r + pad - gz) * gInv), 0, gnz - 1);
                for (int iz = z0; iz <= z1; iz++)
                {
                    float qz = gz + (iz + 0.5f) * cs - az;
                    for (int iy = y0; iy <= y1; iy++)
                    {
                        float qy = gy + (iy + 0.5f) * cs - ay;
                        for (int ix = x0; ix <= x1; ix++)
                        {
                            float qx = gx + (ix + 0.5f) * cs - ax;
                            float t = (qx * bax + qy * bay + qz * baz) / den;
                            t = t < 0f ? 0f : (t > 1f ? 1f : t);
                            float dx = qx - bax * t, dy = qy - bay * t, dz = qz - baz * t;
                            if (dx * dx + dy * dy + dz * dz > rc2) continue;
                            int cell = (iz * gny + iy) * gnx + ix;
                            if (pairCell == null || pairs >= pairCell.Length)
                            {
                                int nl = pairCell == null ? 512 : pairCell.Length * 2;
                                System.Array.Resize(ref pairCell, nl); System.Array.Resize(ref pairK, nl);
                            }
                            pairCell[pairs] = cell; pairK[pairs] = k; pairs++;
                            cellStart[cell + 2]++;
                        }
                    }
                }
            }
            // counting sort by cell; pairs were produced in ascending capsule order, so every
            // cell list is ascending too
            for (int c = 0; c < ncell; c++) cellStart[c + 2] += cellStart[c + 1];
            if (gItems == null || gItems.Length < pairs) gItems = new int[pairs + 256];
            for (int i = 0; i < pairs; i++) gItems[cellStart[pairCell[i] + 1]++] = pairK[i];
            // cellStart[c + 1] is now the end of cell c, cellStart[c] its start
            gValid = 1;
        }

        // index of p's cell, or -1 when p is outside the grid
        int CellOf(float px, float py, float pz)
        {
            float fx = (px - gx) * gInv, fy = (py - gy) * gInv, fz = (pz - gz) * gInv;
            if (!(fx >= 0f && fy >= 0f && fz >= 0f)) return -1;
            int ix = (int)fx, iy = (int)fy, iz = (int)fz;
            if (ix >= gnx || iy >= gny || iz >= gnz) return -1;
            return (iz * gny + iy) * gnx + ix;
        }

        // True when some capsule could reach into the box [mn, mx]. False is a promise: no point
        // inside the box is inside any capsule, so a caller whose nodes all lie in the box can
        // skip every inside / conform query for them. Costs a few cell lookups.
        public bool Overlaps(Vector3 mn, Vector3 mx)
        {
            if (dirty) BuildLocked();
            return OverlapsNew(mn, mx);
        }

        bool OverlapsNew(Vector3 mn, Vector3 mx)
        {
            if (gValid == 0) return false;
            const float eps = 2e-4f;
            float fx0 = (mn.x - eps - gx) * gInv, fx1 = (mx.x + eps - gx) * gInv;
            float fy0 = (mn.y - eps - gy) * gInv, fy1 = (mx.y + eps - gy) * gInv;
            float fz0 = (mn.z - eps - gz) * gInv, fz1 = (mx.z + eps - gz) * gInv;
            if (!(fx1 >= 0f) || !(fy1 >= 0f) || !(fz1 >= 0f)) return false;
            if (!(fx0 < gnx) || !(fy0 < gny) || !(fz0 < gnz)) return false;
            int x0 = fx0 < 0f ? 0 : (int)fx0, x1 = fx1 >= gnx ? gnx - 1 : (int)fx1;
            int y0 = fy0 < 0f ? 0 : (int)fy0, y1 = fy1 >= gny ? gny - 1 : (int)fy1;
            int z0 = fz0 < 0f ? 0 : (int)fz0, z1 = fz1 >= gnz ? gnz - 1 : (int)fz1;
            for (int z = z0; z <= z1; z++)
                for (int y = y0; y <= y1; y++)
                {
                    int row = (z * gny + y) * gnx;
                    for (int x = x0; x <= x1; x++)
                        if (cellStart[row + x + 1] > cellStart[row + x]) return true;
                }
            return false;
        }

        void BuildLocked()
        {
            lock (buildLock)
            {
                if (!dirty) return;
                Build();
                if (CheckDue()) RunCheck();
                dirty = false;
            }
        }

        // ---------------------------------------------------------------- analytic tests
        // Deepest penetration wins: with two capsules overlapping the same flesh the shallow
        // one would otherwise decide the escape direction and leave the vertex inside the
        // other. cn is the outward surface normal, cp the surface point under p.
        // No side effects: this runs from several threads at once (contact prepare,
        // cleanup and anti-clip). Which kind of capsule was hit comes back through `limb`;
        // only FleshConform, which is single-threaded, stores it in lastLimb.
        public bool InsideAnalytic(Vector3 p, out float depth, out Vector3 cp, out Vector3 cn)
        {
            bool limb;
            return InsideAnalytic(p, out depth, out cp, out cn, out limb);
        }

        public bool InsideAnalytic(Vector3 p, out float depth, out Vector3 cp, out Vector3 cn, out bool limb)
        {
            if (dirty) BuildLocked();
            return InsideNew(p, out depth, out cp, out cn, out limb);
        }

        bool InsideNew(Vector3 p, out float depth, out Vector3 cp, out Vector3 cn, out bool limb)
        {
            depth = 0f; cp = p; cn = Vector3.up; limb = false;
            if (gValid == 0) return false;
            float px = p.x, py = p.y, pz = p.z;
            int cell = CellOf(px, py, pz);
            if (cell < 0) return false;
            int j = cellStart[cell], end = cellStart[cell + 1];
            if (j >= end) return false;

            bool hit = false;
            int bestK = -1;
            float bsx = 0f, bsy = 0f, bsz = 0f, bdx = 0f, bdy = 0f, bdz = 0f, bdist = 0f;
            float[] c = cd;
            for (; j < end; j++)
            {
                int k = gItems[j];
                int o = k * CS;
                float ax = c[o], ay = c[o + 1], az = c[o + 2];
                float bax = c[o + 6], bay = c[o + 7], baz = c[o + 8];
                float qx = px - ax, qy = py - ay, qz = pz - az;
                float t = (qx * bax + qy * bay + qz * baz) / c[o + 11];
                t = t < 0f ? 0f : (t > 1f ? 1f : t);
                float sx = ax + bax * t, sy = ay + bay * t, sz = az + baz * t;
                float dx = px - sx, dy = py - sy, dz = pz - sz;
                float d2 = dx * dx + dy * dy + dz * dz;
                float r = c[o + 10];
                // cheap reject first; only a point that is close to the surface pays for the root
                if (d2 > c[o + 12] * 1.000004f) continue;
                float dist = (float)System.Math.Sqrt(d2);
                if (dist >= r) continue;
                float dep = r - dist;
                if (hit && dep <= depth) continue;
                depth = dep; hit = true; bestK = k;
                bsx = sx; bsy = sy; bsz = sz; bdx = dx; bdy = dy; bdz = dz; bdist = dist;
            }
            if (!hit) return false;
            limb = limbAll[bestK];
            float rr = c[bestK * CS + 10];
            if (bdist > 1e-7f) cn = new Vector3(bdx / bdist, bdy / bdist, bdz / bdist);
            else cn = Vector3.up;   // dead centre: any direction is legal
            cp = new Vector3(bsx + cn.x * rr, bsy + cn.y * rr, bsz + cn.z * rr);
            return true;
        }

        // Same decision as InsideNew without the depth bookkeeping: some capsule contains p.
        bool InsideAny(Vector3 p)
        {
            if (gValid == 0) return false;
            float px = p.x, py = p.y, pz = p.z;
            int cell = CellOf(px, py, pz);
            if (cell < 0) return false;
            int j = cellStart[cell], end = cellStart[cell + 1];
            float[] c = cd;
            for (; j < end; j++)
            {
                int o = gItems[j] * CS;
                float ax = c[o], ay = c[o + 1], az = c[o + 2];
                float bax = c[o + 6], bay = c[o + 7], baz = c[o + 8];
                float qx = px - ax, qy = py - ay, qz = pz - az;
                float t = (qx * bax + qy * bay + qz * baz) / c[o + 11];
                t = t < 0f ? 0f : (t > 1f ? 1f : t);
                float dx = px - (ax + bax * t), dy = py - (ay + bay * t), dz = pz - (az + baz * t);
                float d2 = dx * dx + dy * dy + dz * dz;
                if (d2 > c[o + 12] * 1.000004f) continue;
                if ((float)System.Math.Sqrt(d2) < c[o + 10]) return true;
            }
            return false;
        }

        // Nearest point on the union's surface: the analytic stand-in for Blender's
        // Geometry Proximity. Ties are broken on |dist - radius| so a point inside one
        // capsule and outside another still escapes through the capsule it is inside.
        public bool ClosestAnalytic(Vector3 p, out Vector3 cp, out Vector3 cn, out float dist)
        {
            if (dirty) BuildLocked();
            return ClosestNew(p, out cp, out cn, out dist);
        }

        // |distance to the surface| of capsule at table offset o
        float SurfAbs(int o, float px, float py, float pz)
        {
            float[] c = cd;
            float ax = c[o], ay = c[o + 1], az = c[o + 2];
            float bax = c[o + 6], bay = c[o + 7], baz = c[o + 8];
            float qx = px - ax, qy = py - ay, qz = pz - az;
            float t = (qx * bax + qy * bay + qz * baz) / c[o + 11];
            t = t < 0f ? 0f : (t > 1f ? 1f : t);
            float dx = px - (ax + bax * t), dy = py - (ay + bay * t), dz = pz - (az + baz * t);
            float surf = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz) - c[o + 10];
            return surf < 0f ? -surf : surf;
        }

        bool ClosestNew(Vector3 p, out Vector3 cp, out Vector3 cn, out float dist)
        {
            cp = p; cn = Vector3.up; dist = 0f;
            if (total == 0) return false;
            float px = p.x, py = p.y, pz = p.z;
            bool hit = false; float best = float.MaxValue; int bestK = -1;
            float[] c = cd;

            // Seed with the capsules around p. They are the likely winners, and a small `best`
            // makes the bounding sphere test below throw almost everything else away.
            if (gValid != 0)
            {
                int cell = CellOf(px, py, pz);
                if (cell >= 0)
                {
                    int end = cellStart[cell + 1];
                    for (int j = cellStart[cell]; j < end; j++)
                    {
                        int k = gItems[j];
                        float ad = SurfAbs(k * CS, px, py, pz);
                        if (hit && ad >= best) continue;      // ascending, so an equal one keeps the lower index
                        best = ad; bestK = k; hit = true;
                    }
                }
            }
            for (int k = 0; k < total; k++)
            {
                int o = k * CS;
                if (c[o + 12] < 0f) continue;                // unusable capsule
                if (hit)
                {
                    // |p - surface| >= |p - mid| - reach for every point of this capsule
                    int s4 = k * 4;
                    float mx = px - sph[s4], my = py - sph[s4 + 1], mz = pz - sph[s4 + 2];
                    float lim = best + sph[s4 + 3];
                    if (mx * mx + my * my + mz * mz > lim * lim) continue;
                }
                float ad2 = SurfAbs(o, px, py, pz);
                if (hit && (ad2 > best || (ad2 == best && k >= bestK))) continue;
                best = ad2; bestK = k; hit = true;
            }
            if (!hit) return false;
            // the winner's details, with the formulas of the old loop
            {
                int o = bestK * CS;
                float ax = c[o], ay = c[o + 1], az = c[o + 2];
                float bax = c[o + 6], bay = c[o + 7], baz = c[o + 8];
                float qx = px - ax, qy = py - ay, qz = pz - az;
                float t = (qx * bax + qy * bay + qz * baz) / c[o + 11];
                t = t < 0f ? 0f : (t > 1f ? 1f : t);
                float sx = ax + bax * t, sy = ay + bay * t, sz = az + baz * t;
                float dx = px - sx, dy = py - sy, dz = pz - sz;
                float dd = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                float r = c[o + 10];
                if (dd > 1e-7f) cn = new Vector3(dx / dd, dy / dd, dz / dd);
                else cn = Vector3.up;
                cp = new Vector3(sx + cn.x * r, sy + cn.y * r, sz + cn.z * r);
                float surf = dd - r;
                dist = surf < 0f ? -surf : surf;
            }
            return true;
        }

        // Classic contact conform (the pass-2 "hard cleanup" form).
        // The skin ramp is the load-bearing part: eff = offset * min(pen / (2*offset + 1e-5), 1).
        // A grazing contact (pen near zero) gets no skin at all and therefore does not adhere
        // to the collider; firm pressure gets the full anti-clip thickness. Dropping the ramp
        // and using a flat offset makes flesh stick to anything it brushes past. The 1e-5 is
        // the guard for offset == 0 and must stay.
        public bool Conform(Vector3 p, Vector3 n, float offset, out Vector3 conform, out float pen)
        {
            if (dirty) BuildLocked();
            return ConformImpl(false, p, n, offset, out conform, out pen);
        }

        bool ConformImpl(bool rf, Vector3 p, Vector3 n, float offset, out Vector3 conform, out float pen)
        {
            conform = Vector3.zero; pen = 0f;
            if (rf)
            {
                float depth; Vector3 icp, icn;
                if (!InsideRef(p, out depth, out icp, out icn)) return false;
            }
            else if (!InsideAny(p)) return false;
            // the escape direction of a dead-centre point was icn; it is only used when the
            // closest surface point is the point itself, so it is fetched on that branch only
            Vector3 closest; Vector3 cn2; float cd2;
            if (!(rf ? ClosestRef(p, out closest, out cn2, out cd2) : ClosestNew(p, out closest, out cn2, out cd2))) return false;

            Vector3 escRaw = closest - p;
            pen = escRaw.magnitude;
            Vector3 escape;
            if (pen > 1e-7f) escape = escRaw / pen;
            else
            {
                float depth; Vector3 icp, icn; bool lmx;
                if (rf) InsideRef(p, out depth, out icp, out icn); else InsideNew(p, out depth, out icp, out icn, out lmx);
                escape = icn;
            }
            float ramp = Mathf.Min(pen / (offset * 2f + 1e-5f), 1f);
            float eff = offset * ramp;
            Vector3 target = closest + escape * eff;
            conform = target - p;                     // inside == 1 on this branch
            return true;
        }

        // Flesh conform. Lives here rather than in
        // ContactSource because PenetrationSource needs the identical maths against the same
        // primitives and duplicating sixty lines of escape blending is how the two drift apart.
        //   escape 1 (flatten): ray along the contact push axis, the face that is pressing;
        //   escape 2 (spill):   radial ray perpendicular to that axis, away from the contact
        //                       centroid, the overflow around the object's flank.
        // Note, and it is not a bug: against a capsule the spill half is largely inert. A
        // capsule has no edge and no flat face, so every radial ray exits through the same
        // smoothly curved surface and the axial escape almost always wins the blend. Splay is
        // implemented faithfully because it is nearly free, not because it is a live slider.
        // SELF_RANGE: the 0.10 m self-hit cutoff. Off restores the pre-guard behaviour for an A/B.
        public const float SELF_RANGE = 0.10f;
        public static bool selfRangeGuard = true;
        public static int selfRangeRejects;

        public bool FleshConform(Vector3 p, Vector3 nrm, Vector3 push, Vector3 cContact,
                                 float axisQ, float splay, float offset,
                                 out Vector3 conform, out float pen, out Vector3 escapeDir)
        {
            if (dirty) BuildLocked();
            bool hitLimb; float deep;
            bool ok = FleshConformImpl(false, p, nrm, push, cContact, axisQ, splay, offset,
                                       out conform, out pen, out escapeDir, out hitLimb, out deep);
            lastLimb = hitLimb;
            lastDeepPen = deep;
            return ok;
        }

        // Same as FleshConform, but nothing is stored on the collider: the limb flag and the
        // rejected-escape depth come back as out arguments (hitLimb is what lastLimb would be,
        // deepPen what lastDeepPen would be). Safe to call from several threads at once.
        public bool FleshConformPure(Vector3 p, Vector3 nrm, Vector3 push, Vector3 cContact,
                                     float axisQ, float splay, float offset,
                                     out Vector3 conform, out float pen, out Vector3 escapeDir,
                                     out bool hitLimb, out float deepPen)
        {
            if (dirty) BuildLocked();
            return FleshConformImpl(false, p, nrm, push, cContact, axisQ, splay, offset,
                                    out conform, out pen, out escapeDir, out hitLimb, out deepPen);
        }

        bool FleshConformImpl(bool rf, Vector3 p, Vector3 nrm, Vector3 push, Vector3 cContact,
                              float axisQ, float splay, float offset,
                              out Vector3 conform, out float pen, out Vector3 escapeDir,
                              out bool hitLimb, out float deepPen)
        {
            conform = Vector3.zero; pen = 0f; escapeDir = nrm;
            deepPen = 0f; hitLimb = false;
            float depth; Vector3 icp, icn;
            if (!(rf ? InsideRef(p, out depth, out icp, out icn, out hitLimb)
                     : InsideNew(p, out depth, out icp, out icn, out hitLimb))) { hitLimb = false; return false; }

            // escape 1: flattening along the push axis
            float tA = 0f; Vector3 posA = p, nrmA = nrm;
            bool hitA = push.sqrMagnitude > 1e-12f && (rf ? RayRef(p, push, RayLength, out tA, out posA, out nrmA)
                                                          : RayNew(p, push, RayLength, out tA, out posA, out nrmA));
            if (!hitA) { tA = 0f; posA = p; }
            float validA = hitA ? 1f : 0f;

            // escape 2: radial spill, perpendicular to the axis, away from the centroid
            Vector3 rel = p - cContact;
            Vector3 tang = rel - push * Vector3.Dot(rel, push);
            float tl = tang.magnitude;
            Vector3 rdir = tl > 1e-7f ? tang / tl : Vector3.zero;
            float tR = 0f; Vector3 posR = p, nrmR = nrm;
            bool hitR = rdir.sqrMagnitude > 1e-12f && (rf ? RayRef(p, rdir, RayLength, out tR, out posR, out nrmR)
                                                          : RayNew(p, rdir, RayLength, out tR, out posR, out nrmR));
            if (!hitR) { tR = 0f; posR = p; }
            float validR = hitR ? 1f : 0f;

            // ---- ROUND-COLLIDER SPILL ------------------------------------------------
            // The standard sideways escape is a ray fired perpendicular to the push axis, and
            // it was tuned for colliders with flat faces and edges: flesh near an edge has a
            // short way out sideways. A capsule has neither. Fired from inside an arm, that
            // ray runs along the arm's length and exits far away, the 5 cm spill cap then
            // kills it, and Splay did nothing at any setting.
            // A round collider's real sideways way out is around its curve: the nearest point
            // on its surface (icp). Under the middle of the arm that is straight back out,
            // the same as flattening; near its sides it is sideways round the cylinder,
            // which is exactly "spilling past the edge" for a round thing. So when Splay is
            // up and the curve is the shorter way out, it becomes the sideways escape.
            // Splay 0 skips this entirely: identical to before.
            if (splay > 0f)
            {
                float tS = (icp - p).magnitude;
                if (!hitR || tS < tR)
                {
                    tR = tS; posR = icp; nrmR = icn; validR = 1f; hitR = true;
                }
            }

            // splay-biased smooth-min: the short escape wins, continuously.
            float dA2 = tA * tA;
            float dR2 = tR * tR;
            // Spill cap. Flesh is cohesive: only flesh already near an edge spills
            // over it. fall = 1/(1+(dR/5cm)^2) = 1/(1+400*dR^2). Without it a large collider
            // let mid-breast flesh "melt" 10-15 cm sideways to the far face.
            float fall = 1f / (1f + dR2 * 400f);
            float num = dA2 * splay * fall;
            float den = num + dR2 * (1f - splay) + 1e-8f;
            float wR = num / den;
            // The three ordered fallbacks, in a fixed order. Order matters: the
            // axis-quality one must be able to override the valid-ray one, not the reverse.
            wR *= validR;
            float f1 = (1f - validA) * validR; if (f1 > wR) wR = f1;
            float f2 = (1f - axisQ) * validR; if (f2 > wR) wR = f2;
            float anyHit = validA > validR ? validA : validR;

            Vector3 target = posA * (1f - wR) + posR * wR;

            Vector3 esc = target - p;
            pen = esc.magnitude;
            // ---- SELF_RANGE ---------------------------------------------------------
            // A real penetration leaves through the near wall. An escape that has to travel
            // further than 10 cm is the inside test having gone wrong: the node was never
            // really in contact, it is sitting inside a large capsule (a torso, an upper
            // arm) and the exit ray is crossing the whole body cavity to the far side.
            //
            // Without this guard a handful of nodes jump a distance comparable to the whole
            // region while their neighbours barely move, which renders as shards. `pen` is
            // the ray's hit distance, the quantity compared against SELF_RANGE.
            //
            // Rejecting is the right answer, not clamping: a clamp would still displace the
            // node by 100 mm in a direction chosen by a bogus hit. Not-inside is what the
            // node actually is.
            if (selfRangeGuard && pen > SELF_RANGE)
            {
                if (!rf) System.Threading.Interlocked.Increment(ref selfRangeRejects);
                deepPen = pen;
                conform = Vector3.zero; pen = 0f; escapeDir = nrm;
                return false;
            }

            Vector3 escN = pen > 1e-7f ? esc / pen : icn;
            escapeDir = escN;
            float ramp = Mathf.Min(pen / (offset * 2f + 1e-5f), 1f);
            Vector3 target2 = target + escN * (offset * ramp);
            conform = (target2 - p) * anyHit;
            return true;
        }

        // ---------------------------------------------------------------- rays
        // Nearest hit across every primitive. The escape rays start inside the collider, so
        // the near root is behind the origin and must be rejected; taking the first root
        // unconditionally teleports the vertex to the entry face.
        public bool Ray(Vector3 o, Vector3 d, float maxLen,
                        out float t, out Vector3 hitPos, out Vector3 hitNrm)
        {
            if (dirty) BuildLocked();
            return RayNew(o, d, maxLen, out t, out hitPos, out hitNrm);
        }

        bool RayNew(Vector3 o, Vector3 d, float maxLen,
                    out float t, out Vector3 hitPos, out Vector3 hitNrm)
        {
            t = 0f; hitPos = o; hitNrm = Vector3.up;
            float dl = d.magnitude;
            if (dl < 1e-7f) return false;
            float dx = d.x / dl, dy = d.y / dl, dz = d.z / dl;
            if (maxLen <= 0f) maxLen = RayLength;
            float ox = o.x, oy = o.y, oz = o.z;

            float best = maxLen; bool hit = false;
            int bestK = -1, bestKind = 0;
            float[] c = cd, sp = sph;

            // Seed with the capsules whose cell holds the origin: the ray starts inside one of them
            // in the common case, and its exit is usually the nearest hit, so `best` drops to a few
            // centimetres at once and the sphere cull below rejects nearly everything else.
            // The seeded ones are not tested a second time (the first 64 are tracked in a mask,
            // the rest are simply tested again, which is harmless).
            ulong seeded = 0UL;
            if (gValid != 0)
            {
                int cell = CellOf(ox, oy, oz);
                if (cell >= 0)
                {
                    int end = cellStart[cell + 1];
                    for (int j = cellStart[cell]; j < end; j++)
                    {
                        int k = gItems[j];
                        float th;
                        int kind0 = RayCapsuleHit(k * CS, ox, oy, oz, dx, dy, dz, best, out th);
                        if (k < 64) seeded |= 1UL << k;
                        if (kind0 != 0) { best = th; bestK = k; bestKind = kind0; hit = true; }
                    }
                }
            }
            for (int k = 0; k < total; k++)
            {
                if (k < 64 && (seeded & (1UL << k)) != 0UL) continue;
                int s4 = k * 4;
                float cx = ox - sp[s4], cy = oy - sp[s4 + 1], cz = oz - sp[s4 + 2];
                float pr = sp[s4 + 3];
                float cc2 = cx * cx + cy * cy + cz * cz;
                // too far to be reached before the best hit so far
                float lim = best + pr;
                if (cc2 > lim * lim) continue;
                // bounding sphere: the capsule cannot be hit if the ray misses the sphere, points
                // away from it, or only enters it beyond the best hit so far
                float cc = cc2 - pr * pr;
                if (cc > 0f)
                {
                    float b = cx * dx + cy * dy + cz * dz;
                    if (b > 0f) continue;
                    float h0 = b * b - cc;
                    if (h0 < 0f) continue;
                    float e0 = -b - best;
                    if (e0 >= 0f && e0 * e0 >= h0) continue;
                }
                float th;
                int kind = RayCapsuleHit(k * CS, ox, oy, oz, dx, dy, dz, best, out th);
                if (kind != 0) { best = th; bestK = k; bestKind = kind; hit = true; }
            }
            if (!hit) return false;

            t = best;
            float hpx = ox + dx * best, hpy = oy + dy * best, hpz = oz + dz * best;
            hitPos = new Vector3(hpx, hpy, hpz);
            int w = bestK * CS;
            float rw = c[w + 10];
            if (bestKind == 1)
            {
                float bax = c[w + 6], bay = c[w + 7], baz = c[w + 8];
                float baoa = bax * (ox - c[w]) + bay * (oy - c[w + 1]) + baz * (oz - c[w + 2]);
                float bard = bax * dx + bay * dy + baz * dz;
                float y = baoa + best * bard;
                float f = y / c[w + 9];
                float apx = c[w] + bax * f, apy = c[w + 1] + bay * f, apz = c[w + 2] + baz * f;
                hitNrm = new Vector3((hpx - apx) / rw, (hpy - apy) / rw, (hpz - apz) / rw);
            }
            else
            {
                int e = bestKind - 2;
                hitNrm = new Vector3((hpx - c[w + 3 * e]) / rw, (hpy - c[w + 3 * e + 1]) / rw, (hpz - c[w + 3 * e + 2]) / rw);
            }
            return true;
        }

        // The exact ray test against the capsule whose constants start at o0: the infinite
        // cylinder body first, then the two end caps. Returns 0 for no hit closer than `best`,
        // 1 for the cylinder, 2 / 3 for the first / second cap, and the distance in tHit.
        int RayCapsuleHit(int o0, float ox, float oy, float oz, float dx, float dy, float dz,
                          float best, out float tHit)
        {
            float[] c = cd;
            tHit = best;
            float ax = c[o0], ay = c[o0 + 1], az = c[o0 + 2];
            float bax = c[o0 + 6], bay = c[o0 + 7], baz = c[o0 + 8];
            float baba = c[o0 + 9];
            float r = c[o0 + 10];
            if (c[o0 + 12] < 0f) return 0;                       // unusable capsule
            float oax = ox - ax, oay = oy - ay, oaz = oz - az;
            float lbest = best; int kind = 0;

            if (baba > 1e-12f)
            {
                float bard = bax * dx + bay * dy + baz * dz;
                float baoa = bax * oax + bay * oay + baz * oaz;
                float rdoa = dx * oax + dy * oay + dz * oaz;
                float oaoa = oax * oax + oay * oay + oaz * oaz;
                float aq = baba - bard * bard;                       // 0 when the ray is axial
                float bq = baba * rdoa - baoa * bard;
                float cq = baba * oaoa - baoa * baoa - r * r * baba;
                float h = bq * bq - aq * cq;
                if (aq > 1e-12f && h >= 0f)
                {
                    float sh = (float)System.Math.Sqrt(h);
                    for (int s = 0; s < 2; s++)
                    {
                        float tt = (s == 0 ? (-bq - sh) : (-bq + sh)) / aq;
                        if (tt <= 1e-6f || tt >= lbest) continue;
                        float y = baoa + tt * bard;
                        if (y <= 0f || y >= baba) continue;           // past an end: the cap handles it
                        lbest = tt; kind = 1;
                        break;                                        // roots ascend: first valid is nearest
                    }
                }
            }

            // caps (also the whole primitive when A == B)
            for (int e = 0; e < 2; e++)
            {
                if (e == 1 && baba <= 1e-12f) break;
                float qx = c[o0 + 3 * e], qy = c[o0 + 3 * e + 1], qz = c[o0 + 3 * e + 2];
                float ocx = ox - qx, ocy = oy - qy, ocz = oz - qz;
                float bb = dx * ocx + dy * ocy + dz * ocz;
                float c2 = ocx * ocx + ocy * ocy + ocz * ocz - r * r;
                float hh = bb * bb - c2;
                if (hh < 0f) continue;
                float sh2 = (float)System.Math.Sqrt(hh);
                for (int s = 0; s < 2; s++)
                {
                    float tt = s == 0 ? (-bb - sh2) : (-bb + sh2);
                    if (tt <= 1e-6f || tt >= lbest) continue;
                    if (baba > 1e-12f)
                    {
                        // only the hemisphere beyond the segment end is real surface; the rest
                        // of the sphere is buried in the cylinder
                        float hx = ox + dx * tt - ax, hy = oy + dy * tt - ay, hz = oz + dz * tt - az;
                        float y = bax * hx + bay * hy + baz * hz;
                        if (e == 0 ? y > 0f : y < baba) continue;
                    }
                    lbest = tt; kind = 2 + e;
                    break;
                }
            }
            if (kind != 0) tHit = lbest;
            return kind;
        }

        // ---------------------------------------------------------------- reference paths
        // The loops as they were before the grid. Not called in normal running: the pass2
        // check runs them next to the fast versions and reports any difference.
        bool InsideRef(Vector3 p, out float depth, out Vector3 cp, out Vector3 cn)
        {
            bool limb;
            return InsideRef(p, out depth, out cp, out cn, out limb);
        }

        bool InsideRef(Vector3 p, out float depth, out Vector3 cp, out Vector3 cn, out bool limb)
        {
            depth = 0f; cp = p; cn = Vector3.up;
            bool hit = false;
            limb = false;
            int tot = nc + ns;
            for (int k = 0; k < tot; k++)
            {
                if (k < nc && cmid != null)
                {
                    float rr = creach[k];
                    if ((p - cmid[k]).sqrMagnitude > rr * rr) continue;   // outside its bounding sphere
                }
                Vector3 a, b; float r;
                Cap(k, out a, out b, out r);
                Vector3 s = ClosestOnSegment(a, b, p);
                Vector3 d = p - s;
                float dist = d.magnitude;
                if (dist >= r) continue;
                float dep = r - dist;
                if (hit && dep <= depth) continue;
                depth = dep; hit = true;
                limb = k < nc && climb != null && k < climb.Length && climb[k];
                cn = dist > 1e-7f ? d / dist : Vector3.up;   // dead centre: any direction is legal
                cp = s + cn * r;
            }
            return hit;
        }

        bool ClosestRef(Vector3 p, out Vector3 cp, out Vector3 cn, out float dist)
        {
            cp = p; cn = Vector3.up; dist = 0f;
            bool hit = false; float best = float.MaxValue;
            int tot = nc + ns;
            for (int k = 0; k < tot; k++)
            {
                if (hit && k < nc && cmid != null)
                {
                    // |p - surface| >= |p - mid| - reach for every point of this capsule
                    float lb = (p - cmid[k]).magnitude - creach[k];
                    if (lb > best) continue;
                }
                Vector3 a, b; float r;
                Cap(k, out a, out b, out r);
                Vector3 s = ClosestOnSegment(a, b, p);
                Vector3 d = p - s;
                float dd = d.magnitude;
                float surf = dd - r;
                float ad = surf < 0f ? -surf : surf;
                if (hit && ad >= best) continue;
                best = ad; hit = true;
                cn = dd > 1e-7f ? d / dd : Vector3.up;
                cp = s + cn * r;
                dist = ad;
            }
            return hit;
        }

        bool RayRef(Vector3 o, Vector3 d, float maxLen,
                    out float t, out Vector3 hitPos, out Vector3 hitNrm)
        {
            t = 0f; hitPos = o; hitNrm = Vector3.up;
            float dl = d.magnitude;
            if (dl < 1e-7f) return false;
            Vector3 dir = d / dl;
            if (maxLen <= 0f) maxLen = RayLength;

            float best = maxLen; bool hit = false;
            int tot = nc + ns;
            for (int k = 0; k < tot; k++)
            {
                Vector3 a, b; float r;
                Cap(k, out a, out b, out r);
                float tt; Vector3 hp, hn;
                if (!RayCapsule(o, dir, a, b, r, best, out tt, out hp, out hn)) continue;
                best = tt; hitPos = hp; hitNrm = hn; hit = true;
            }
            t = hit ? best : 0f;
            return hit;
        }

        // Analytic ray vs capsule: infinite-cylinder body plus the two sphere caps. Returns
        // the nearest hit strictly in front of the origin and closer than maxT.
        static bool RayCapsule(Vector3 o, Vector3 dir, Vector3 A, Vector3 B, float r, float maxT,
                               out float t, out Vector3 hitPos, out Vector3 hitNrm)
        {
            t = 0f; hitPos = o; hitNrm = Vector3.up;
            bool hit = false; float best = maxT;

            Vector3 ba = B - A;
            float baba = Vector3.Dot(ba, ba);
            Vector3 oa = o - A;

            if (baba > 1e-12f)
            {
                float bard = Vector3.Dot(ba, dir);
                float baoa = Vector3.Dot(ba, oa);
                float rdoa = Vector3.Dot(dir, oa);
                float oaoa = Vector3.Dot(oa, oa);
                float aq = baba - bard * bard;                       // 0 when the ray is axial
                float bq = baba * rdoa - baoa * bard;
                float cq = baba * oaoa - baoa * baoa - r * r * baba;
                float h = bq * bq - aq * cq;
                if (aq > 1e-12f && h >= 0f)
                {
                    float sh = Mathf.Sqrt(h);
                    for (int s = 0; s < 2; s++)
                    {
                        float tt = (s == 0 ? (-bq - sh) : (-bq + sh)) / aq;
                        if (tt <= 1e-6f || tt >= best) continue;
                        float y = baoa + tt * bard;
                        if (y <= 0f || y >= baba) continue;           // past an end: the cap handles it
                        Vector3 hp = o + dir * tt;
                        Vector3 axisPt = A + ba * (y / baba);
                        best = tt; hitPos = hp; hitNrm = (hp - axisPt) / r; hit = true;
                        break;                                        // roots ascend: first valid is nearest
                    }
                }
            }

            // caps (also the whole primitive when A == B)
            for (int e = 0; e < 2; e++)
            {
                Vector3 c = e == 0 ? A : B;
                if (e == 1 && baba <= 1e-12f) break;
                Vector3 oc = o - c;
                float bb = Vector3.Dot(dir, oc);
                float cc = Vector3.Dot(oc, oc) - r * r;
                float hh = bb * bb - cc;
                if (hh < 0f) continue;
                float sh2 = Mathf.Sqrt(hh);
                for (int s = 0; s < 2; s++)
                {
                    float tt = s == 0 ? (-bb - sh2) : (-bb + sh2);
                    if (tt <= 1e-6f || tt >= best) continue;
                    Vector3 hp = o + dir * tt;
                    if (baba > 1e-12f)
                    {
                        // only the hemisphere beyond the segment end is real surface; the rest
                        // of the sphere is buried in the cylinder
                        float y = Vector3.Dot(ba, hp - A);
                        if (e == 0 ? y > 0f : y < baba) continue;
                    }
                    best = tt; hitPos = hp; hitNrm = (hp - c) / r; hit = true;
                    break;
                }
            }

            t = best;
            return hit;
        }

        // ---------------------------------------------------------------- self check
        // Every 600th rebuild, the first 8 times: the fast queries against the old loops on
        // points scattered around the real capsules, through the whole chain (inside, closest,
        // conform, flesh conform, ray). Runs inside the build lock, so no other thread is
        // querying while it does.
        int ckTick, ckDone;
        uint ckSeed = 2463534242u;

        static bool CheckWanted() { return CheckLog != null || FieldDiag.verbose; }

        bool CheckDue()
        {
            if (total == 0) return false;
            bool due = (ckTick % 600) == 0 && ckDone < 8;
            ckTick++;
            if (due && !CheckWanted()) due = false;      // nobody is listening: do not use up one of the eight
            if (due) ckDone++;
            return due;
        }

        float CkRand()
        {
            ckSeed = ckSeed * 1664525u + 1013904223u;
            return (ckSeed >> 8) / 16777216f;
        }

        Vector3 CkDir()
        {
            for (int i = 0; i < 16; i++)
            {
                Vector3 v = new Vector3(CkRand() * 2f - 1f, CkRand() * 2f - 1f, CkRand() * 2f - 1f);
                float m = v.sqrMagnitude;
                if (m > 0.01f && m <= 1f) return v / Mathf.Sqrt(m);
            }
            return Vector3.up;
        }

        static float Diff(Vector3 a, Vector3 b)
        {
            float dx = Mathf.Abs(a.x - b.x), dy = Mathf.Abs(a.y - b.y), dz = Mathf.Abs(a.z - b.z);
            float m = dx > dy ? dx : dy; if (dz > m) m = dz;
            return m;
        }

        void RunCheck()
        {
            bool saveLimb = lastLimb; float saveDeep = lastDeepPen;
            int bad = 0, cnt = 0; float largest = 0f;
            for (int i = 0; i < 300; i++)
            {
                Vector3 p;
                if (gValid != 0 && CkRand() < 0.25f)
                    p = new Vector3(gx + CkRand() * gnx / gInv, gy + CkRand() * gny / gInv, gz + CkRand() * gnz / gInv);
                else
                {
                    int k = (int)(CkRand() * total); if (k >= total) k = total - 1;
                    Vector3 a, b; float r;
                    Cap(k, out a, out b, out r);
                    p = a + (b - a) * CkRand() + CkDir() * (r * (0.1f + 1.8f * CkRand()));
                }
                float worst = 0f; bool mism = false;

                float d1, d2; Vector3 cp1, cn1, cp2, cn2; bool l1, l2;
                bool h1 = InsideNew(p, out d1, out cp1, out cn1, out l1);
                bool h2 = InsideRef(p, out d2, out cp2, out cn2, out l2);
                if (h1 != h2 || (h1 && l1 != l2)) mism = true;
                else if (h1) worst = Mathf.Max(Mathf.Abs(d1 - d2), Diff(cp1, cp2));
                cnt++;
                if (InsideAny(p) != h2) mism = true;

                float q1, q2; bool c1 = ClosestNew(p, out cp1, out cn1, out q1);
                bool c2 = ClosestRef(p, out cp2, out cn2, out q2);
                if (c1 != c2) mism = true;
                else if (c1) worst = Mathf.Max(worst, Mathf.Max(Mathf.Abs(q1 - q2), Diff(cp1, cp2)));
                cnt++;

                Vector3 nrm = CkDir();
                Vector3 f1, f2; float pe1, pe2;
                bool k1 = ConformImpl(false, p, nrm, 0.004f, out f1, out pe1);
                bool k2 = ConformImpl(true, p, nrm, 0.004f, out f2, out pe2);
                if (k1 != k2) mism = true;
                else if (k1) worst = Mathf.Max(worst, Mathf.Max(Diff(f1, f2), Mathf.Abs(pe1 - pe2)));
                cnt++;

                if (h2)
                {
                    Vector3 push = CkDir(), cC = p + CkDir() * 0.03f;
                    float axq = CkRand(), spl = CkRand() < 0.5f ? 0f : CkRand();
                    Vector3 e1, e2; bool lm1, lm2; float dp1, dp2;
                    bool g1 = FleshConformImpl(false, p, nrm, push, cC, axq, spl, 0.004f, out f1, out pe1, out e1, out lm1, out dp1);
                    bool g2 = FleshConformImpl(true, p, nrm, push, cC, axq, spl, 0.004f, out f2, out pe2, out e2, out lm2, out dp2);
                    if (g1 != g2 || lm1 != lm2) mism = true;
                    else worst = Mathf.Max(worst, Mathf.Max(Diff(f1, f2), Mathf.Max(Diff(e1, e2) * Mathf.Min(pe1, 0.01f), Mathf.Max(Mathf.Abs(pe1 - pe2), Mathf.Abs(dp1 - dp2)))));
                    cnt++;
                }

                Vector3 rd = CkDir();
                float rl = CkRand() < 0.3f ? 0.05f : RayLength;
                float rt1, rt2; Vector3 rp1, rn1, rp2, rn2;
                bool r1 = RayNew(p, rd, rl, out rt1, out rp1, out rn1);
                bool r2 = RayRef(p, rd, rl, out rt2, out rp2, out rn2);
                if (r1 != r2) mism = true;
                else if (r1) worst = Mathf.Max(worst, Mathf.Max(Mathf.Abs(rt1 - rt2), Mathf.Max(Diff(rp1, rp2), Diff(rn1, rn2))));
                cnt++;

                if (i % 4 == 0)
                {
                    // a box that Overlaps rules out must hold no point that is inside a capsule
                    Vector3 half = new Vector3(0.01f + 0.05f * CkRand(), 0.01f + 0.05f * CkRand(), 0.01f + 0.05f * CkRand());
                    if (!OverlapsNew(p - half, p + half))
                    {
                        for (int q = 0; q < 6 && !mism; q++)
                        {
                            Vector3 pq = p + new Vector3((CkRand() * 2f - 1f) * half.x, (CkRand() * 2f - 1f) * half.y, (CkRand() * 2f - 1f) * half.z);
                            float dq; Vector3 cq, nq;
                            if (InsideRef(pq, out dq, out cq, out nq)) mism = true;
                        }
                    }
                    cnt++;
                }

                if (mism) { bad++; worst = float.PositiveInfinity; }
                else if (worst > 1e-5f) bad++;
                if (worst > largest || float.IsNaN(worst)) largest = worst;
            }
            lastLimb = saveLimb; lastDeepPen = saveDeep;
            string msg = "[SoftBody] pass2 check 'field collider': " + bad + " of " + cnt
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
            if (CheckLog != null) CheckLog(msg); else FieldDiag.Check(msg);
        }

        // ---------------------------------------------------------------- self hull
        // Ray against the deformed cage triangles, for self-contact. This is the one place the
        // arbitrary-triangle-soup case survives, and it needs an accelerator: brute force over
        // ~9000 cage triangles per ray is not a budget, it is a slideshow.
        //
        // RemeshCage.TriGrid is public but exposes only Nearest/NearestGated. Its cell
        // dictionary, P and T are private, so it cannot serve a ray query from outside the
        // class and there is no way to add one without editing RemeshCage.cs, which is not
        // ours. So this is our own grid with the same cell hashing and a 3D-DDA walk.
        // The cells live in an open-addressing table with a generation stamp, and their
        // triangle lists in one flat array (counting sort), so a rebuild reuses its buffers
        // and allocates nothing after the first few.
        // Staleness, and why the throttle is not enough on its own: the arrays are aliased,
        // so RayTri always reads the caller's current vertex positions while the cell buckets
        // date from whenever the grid was last built. Those two disagreeing is not "one or two
        // frames stale", it is a grid that lists a triangle in a cell the triangle has left:
        // the DDA then walks past it and the ray misses. So the caller that is about to shoot
        // rays forces a rebuild (SetCageForSelf's `force`), and SelfRebuild only throttles
        // repeat calls inside the same solve.
        const float SelfRebuild = 0.2f;

        Vector3[] selfP; int[] selfT;
        float selfCell = 0.02f;
        int[] selfStamp; int selfStampId;
        float selfBuiltAt = -999f;
        int selfBuiltTris = -1;

        // cell table: slot -> key, generation, dense cell id
        long[] hKey; int[] hGen, hCell; int hMask, hGenId;
        int selfCellCount;
        int[] sStart, sCursor, sItems, sPairCell, sPairTri;   // CSR lists, scratch for the build

        public bool HasSelfHull { get { return selfT != null && selfCellCount > 0; } }

        // Pass the deformed cage positions, its triangle list, and the frame's clock. The
        // arrays are aliased, not copied: the grid indexes into whatever the caller keeps
        // writing, which is exactly what makes the staleness cheap.
        // `now` is a parameter and not Time.realtimeSinceStartup precisely because FieldPost
        // calls this from the solve half, and the solve half is the half that is meant to move
        // to a worker thread one day. Reading a UnityEngine static in here would have made this
        // the one line that blocked it, and it would have thrown rather than degraded.
        public void SetCageForSelf(Vector3[] deformedPos, int[] tris, float now)
        {
            SetCageForSelf(deformedPos, tris, now, false);
        }

        // force: rebuild the buckets from these positions now, whatever the throttle says.
        // FieldPost passes true on the first iteration of its self-contact pass, because that
        // is the moment the positions it is about to raycast against become final.
        public void SetCageForSelf(Vector3[] deformedPos, int[] tris, float now, bool force)
        {
            selfP = deformedPos; selfT = tris;
            if (deformedPos == null || tris == null || tris.Length < 3) { selfCellCount = 0; selfBuiltTris = -1; return; }
            if (!force && selfBuiltTris == tris.Length && now - selfBuiltAt < SelfRebuild) return;
            selfBuiltAt = now; selfBuiltTris = tris.Length;
            RebuildSelfGrid();
            if (SelfCheckDue()) RunSelfCheck();
        }

        static int HSlot(long key, int mask)
        {
            ulong h = unchecked((ulong)key * 0x9E3779B97F4A7C15UL);
            return (int)(h >> 32) & mask;
        }

        // dense id of the cell, creating it on first sight
        int CellId(long key)
        {
            int s = HSlot(key, hMask);
            while (true)
            {
                if (hGen[s] != hGenId)
                {
                    hGen[s] = hGenId; hKey[s] = key; hCell[s] = selfCellCount;
                    return selfCellCount++;
                }
                if (hKey[s] == key) return hCell[s];
                s = (s + 1) & hMask;
            }
        }

        int FindCell(long key)
        {
            int s = HSlot(key, hMask);
            while (true)
            {
                if (hGen[s] != hGenId) return -1;
                if (hKey[s] == key) return hCell[s];
                s = (s + 1) & hMask;
            }
        }

        void GrowTable()
        {
            long[] ok = hKey; int[] og = hGen, oc = hCell; int oldSize = hKey.Length;
            int ns2 = oldSize * 2;
            hKey = new long[ns2]; hGen = new int[ns2]; hCell = new int[ns2]; hMask = ns2 - 1;
            for (int i = 0; i < oldSize; i++)
            {
                if (og[i] != hGenId) continue;
                int s = HSlot(ok[i], hMask);
                while (hGen[s] == hGenId) s = (s + 1) & hMask;
                hGen[s] = hGenId; hKey[s] = ok[i]; hCell[s] = oc[i];
            }
        }

        void RebuildSelfGrid()
        {
            int ntri = selfT.Length / 3;
            if (selfStamp == null || selfStamp.Length != ntri) { selfStamp = new int[ntri]; selfStampId = 0; }

            // cell = ~2 mean triangle edges, the same rule RemeshCage uses for its own grids
            float acc = 0f; int cnt = 0;
            int stride = Mathf.Max(3, (selfT.Length / 3 / 256) * 3);
            for (int i = 0; i < selfT.Length - 2; i += stride)
            { acc += (selfP[selfT[i + 1]] - selfP[selfT[i]]).magnitude; cnt++; }
            selfCell = cnt > 0 ? Mathf.Clamp(acc / cnt * 2f, 0.004f, 0.08f) : 0.02f;

            if (hKey == null)
            {
                int sz = 1024; while (sz < ntri * 4) sz <<= 1;
                hKey = new long[sz]; hGen = new int[sz]; hCell = new int[sz]; hMask = sz - 1; hGenId = 0;
            }
            hGenId++;
            if (hGenId == int.MaxValue) { System.Array.Clear(hGen, 0, hGen.Length); hGenId = 1; }
            selfCellCount = 0;
            int pairs = 0;
            float cell = selfCell;
            Vector3[] P = selfP; int[] T = selfT;
            int bx0 = int.MaxValue, by0 = int.MaxValue, bz0 = int.MaxValue;
            int bx1 = int.MinValue, by1 = int.MinValue, bz1 = int.MinValue;

            for (int i = 0; i + 2 < T.Length; i += 3)
            {
                Vector3 a = P[T[i]], b = P[T[i + 1]], c = P[T[i + 2]];
                float mnx = a.x < b.x ? a.x : b.x; if (c.x < mnx) mnx = c.x;
                float mxx = a.x > b.x ? a.x : b.x; if (c.x > mxx) mxx = c.x;
                float mny = a.y < b.y ? a.y : b.y; if (c.y < mny) mny = c.y;
                float mxy = a.y > b.y ? a.y : b.y; if (c.y > mxy) mxy = c.y;
                float mnz = a.z < b.z ? a.z : b.z; if (c.z < mnz) mnz = c.z;
                float mxz = a.z > b.z ? a.z : b.z; if (c.z > mxz) mxz = c.z;
                int x0 = FFloor(mnx / cell), x1 = FFloor(mxx / cell);
                int y0 = FFloor(mny / cell), y1 = FFloor(mxy / cell);
                int z0 = FFloor(mnz / cell), z1 = FFloor(mxz / cell);
                if ((long)x1 - x0 > 96 || (long)y1 - y0 > 96 || (long)z1 - z0 > 96) continue;   // degenerate/NaN
                if (x0 < bx0) bx0 = x0; if (x1 > bx1) bx1 = x1;
                if (y0 < by0) by0 = y0; if (y1 > by1) by1 = y1;
                if (z0 < bz0) bz0 = z0; if (z1 > bz1) bz1 = z1;
                int tn = i / 3;
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            if ((selfCellCount + 1) * 2 > hKey.Length) GrowTable();
                            int id = CellId(CKey(x, y, z));
                            if (sPairCell == null || pairs >= sPairCell.Length)
                            {
                                int nl = sPairCell == null ? 4096 : sPairCell.Length * 2;
                                System.Array.Resize(ref sPairCell, nl); System.Array.Resize(ref sPairTri, nl);
                            }
                            sPairCell[pairs] = id; sPairTri[pairs] = tn; pairs++;
                        }
            }
            // the cells that hold anything lie inside this box; a ray that has left it for good
            // can stop (see RayCage)
            selfBox0x = bx0; selfBox0y = by0; selfBox0z = bz0; selfBox1x = bx1; selfBox1y = by1; selfBox1z = bz1;

            // counting sort by cell; triangles went in ascending, so each list is ascending
            if (sStart == null || sStart.Length < selfCellCount + 2)
            { int nl = Mathf.Max(selfCellCount + 2, sStart == null ? 1024 : sStart.Length * 2); sStart = new int[nl]; sCursor = new int[nl]; }
            System.Array.Clear(sStart, 0, selfCellCount + 2);
            for (int i = 0; i < pairs; i++) sStart[sPairCell[i] + 1]++;
            for (int c = 0; c < selfCellCount; c++) sStart[c + 1] += sStart[c];
            System.Array.Copy(sStart, sCursor, selfCellCount);
            if (sItems == null || sItems.Length < pairs) sItems = new int[pairs + pairs / 4 + 256];
            for (int i = 0; i < pairs; i++) sItems[sCursor[sPairCell[i]]++] = sPairTri[i];
        }

        // floor of an in-range float; Mathf.FloorToInt goes through Math.Floor, which is slow here
        static int FFloor(float v)
        {
            int i = (int)v;
            return v < i ? i - 1 : i;
        }

        int selfBox0x, selfBox0y, selfBox0z, selfBox1x, selfBox1y, selfBox1z;

        static long CKey(int x, int y, int z)
        {
            // the (uint) is only there to keep the compiler quiet about sign extension;
            // the operand is already masked to 21 bits so the value is unchanged
            return ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(uint)(z & 0x1FFFFF);
        }

        // 3D DDA (Amanatides & Woo) along the ray, testing each cell's triangles once. Hits are
        // double-sided: Blender's Raycast hits back faces too, and the self hull is exactly the
        // case where the back face is the one that matters.
        public bool RayCage(Vector3 o, Vector3 d, float maxLen,
                            out float t, out Vector3 hitPos, out Vector3 hitNrm)
        {
            t = 0f; hitPos = o; hitNrm = Vector3.up;
            if (selfT == null || selfCellCount == 0) return false;
            float dl = d.magnitude;
            if (dl < 1e-7f) return false;
            Vector3 dir = d / dl;
            if (maxLen <= 0f) maxLen = RayLength;

            selfStampId++;
            if (selfStampId == int.MaxValue) { for (int i = 0; i < selfStamp.Length; i++) selfStamp[i] = 0; selfStampId = 1; }

            int cx = FFloor(o.x / selfCell), cy = FFloor(o.y / selfCell), cz = FFloor(o.z / selfCell);
            int sx = dir.x > 0f ? 1 : (dir.x < 0f ? -1 : 0);
            int sy = dir.y > 0f ? 1 : (dir.y < 0f ? -1 : 0);
            int sz = dir.z > 0f ? 1 : (dir.z < 0f ? -1 : 0);
            float tmx = AxisTMax(o.x, dir.x, cx, sx), tdx = AxisTDelta(dir.x);
            float tmy = AxisTMax(o.y, dir.y, cy, sy), tdy = AxisTDelta(dir.y);
            float tmz = AxisTMax(o.z, dir.z, cz, sz), tdz = AxisTDelta(dir.z);

            float best = maxLen; bool hit = false; int bestTri = 0;
            Vector3[] P = selfP; int[] T = selfT;
            float ox = o.x, oy = o.y, oz = o.z, dx = dir.x, dy = dir.y, dz = dir.z;
            int ax0 = selfBox0x, ay0 = selfBox0y, az0 = selfBox0z, ax1 = selfBox1x, ay1 = selfBox1y, az1 = selfBox1z;
            for (int step = 0; step < 512; step++)
            {
                // Outside the box of occupied cells there is nothing to find. Once the walk is
                // outside on an axis it is heading away from (or along) it can never come back,
                // so it is over; otherwise it is still on its way in and only skips the lookup.
                bool inside = true;
                if (cx < ax0) { if (sx <= 0) break; inside = false; }
                else if (cx > ax1) { if (sx >= 0) break; inside = false; }
                if (cy < ay0) { if (sy <= 0) break; inside = false; }
                else if (cy > ay1) { if (sy >= 0) break; inside = false; }
                if (cz < az0) { if (sz <= 0) break; inside = false; }
                else if (cz > az1) { if (sz >= 0) break; inside = false; }
                int cid = inside ? FindCell(CKey(cx, cy, cz)) : -1;
                if (cid >= 0)
                {
                    int end = sStart[cid + 1];
                    for (int j = sStart[cid]; j < end; j++)
                    {
                        int tn = sItems[j];
                        if (selfStamp[tn] == selfStampId) continue;
                        selfStamp[tn] = selfStampId;
                        int ti = tn * 3;
                        float tt;
                        if (!RayTriT(ox, oy, oz, dx, dy, dz, P[T[ti]], P[T[ti + 1]], P[T[ti + 2]], out tt)) continue;
                        if (tt <= 1e-6f || tt >= best) continue;
                        best = tt; bestTri = ti; hit = true;
                    }
                }
                float tNext = tmx < tmy ? (tmx < tmz ? tmx : tmz) : (tmy < tmz ? tmy : tmz);
                if (hit && best <= tNext) break;          // provably nearest: nothing further can win
                if (tNext > maxLen) break;
                if (tmx <= tmy && tmx <= tmz) { cx += sx; tmx += tdx; }
                else if (tmy <= tmz) { cy += sy; tmy += tdy; }
                else { cz += sz; tmz += tdz; }
                if (sx == 0 && sy == 0 && sz == 0) break;
            }
            if (!hit) return false;
            t = best; hitPos = o + dir * best;
            hitNrm = Vector3.Cross(P[T[bestTri + 1]] - P[T[bestTri]], P[T[bestTri + 2]] - P[T[bestTri]]).normalized;
            return true;
        }

        float AxisTMax(float p, float dv, int c, int s)
        {
            if (s == 0) return float.MaxValue;
            float border = (s > 0 ? (c + 1) : c) * selfCell;
            return (border - p) / dv;
        }

        float AxisTDelta(float dv)
        {
            float a = dv < 0f ? -dv : dv;
            return a < 1e-9f ? float.MaxValue : selfCell / a;
        }

        // Moeller-Trumbore, double sided, t only. The geometric normal is worked out once,
        // for the winning triangle, by the caller; it is the raw one (not flipped to face the
        // ray) so a caller can still read back-face-ness from dot(dir, hitNrm) > 0, which is
        // how ray-based inside probes decide.
        static bool RayTriT(float ox, float oy, float oz, float dx, float dy, float dz,
                            Vector3 v0, Vector3 v1, Vector3 v2, out float t)
        {
            t = 0f;
            float e1x = v1.x - v0.x, e1y = v1.y - v0.y, e1z = v1.z - v0.z;
            float e2x = v2.x - v0.x, e2y = v2.y - v0.y, e2z = v2.z - v0.z;
            float pvx = dy * e2z - dz * e2y, pvy = dz * e2x - dx * e2z, pvz = dx * e2y - dy * e2x;
            float det = e1x * pvx + e1y * pvy + e1z * pvz;
            if (det > -1e-12f && det < 1e-12f) return false;
            float inv = 1f / det;
            float tvx = ox - v0.x, tvy = oy - v0.y, tvz = oz - v0.z;
            float u = (tvx * pvx + tvy * pvy + tvz * pvz) * inv;
            if (u < 0f || u > 1f) return false;
            float qvx = tvy * e1z - tvz * e1y, qvy = tvz * e1x - tvx * e1z, qvz = tvx * e1y - tvy * e1x;
            float v = (dx * qvx + dy * qvy + dz * qvz) * inv;
            if (v < 0f || u + v > 1f) return false;
            t = (e2x * qvx + e2y * qvy + e2z * qvz) * inv;
            if (t <= 0f) return false;
            return true;
        }

        // ---------------------------------------------------------------- self hull check
        // The old bucket structure and ray walk, kept for the check: a Dictionary of lists
        // built from the same triangles, walked with the same DDA and the old per-triangle test.
        Dictionary<long, List<int>> refCells;
        int skTick, skDone;

        bool SelfCheckDue()
        {
            bool due = (skTick % 600) == 0 && skDone < 8;
            skTick++;
            if (due && !CheckWanted()) due = false;
            if (due) skDone++;
            return due;
        }

        void RunSelfCheck()
        {
            if (refCells == null) refCells = new Dictionary<long, List<int>>();
            refCells.Clear();
            int ntri = selfT.Length / 3;
            for (int i = 0; i + 2 < selfT.Length; i += 3)
            {
                Vector3 a = selfP[selfT[i]], b = selfP[selfT[i + 1]], c = selfP[selfT[i + 2]];
                Vector3 mn = Vector3.Min(a, Vector3.Min(b, c)), mx = Vector3.Max(a, Vector3.Max(b, c));
                int x0 = Mathf.FloorToInt(mn.x / selfCell), x1 = Mathf.FloorToInt(mx.x / selfCell);
                int y0 = Mathf.FloorToInt(mn.y / selfCell), y1 = Mathf.FloorToInt(mx.y / selfCell);
                int z0 = Mathf.FloorToInt(mn.z / selfCell), z1 = Mathf.FloorToInt(mx.z / selfCell);
                if ((long)x1 - x0 > 96 || (long)y1 - y0 > 96 || (long)z1 - z0 > 96) continue;
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            long k = CKey(x, y, z);
                            List<int> l;
                            if (!refCells.TryGetValue(k, out l)) { l = new List<int>(4); refCells[k] = l; }
                            l.Add(i);
                        }
            }
            int bad = 0, cnt = 0; float largest = 0f;
            uint seed = 1234567u;
            int want = 96;
            for (int s = 0; s < want; s++)
            {
                seed = seed * 1664525u + 1013904223u;
                int tn = (int)((seed >> 8) % (uint)ntri);
                int i = tn * 3;
                Vector3 a = selfP[selfT[i]], b = selfP[selfT[i + 1]], c = selfP[selfT[i + 2]];
                Vector3 nn = Vector3.Cross(b - a, c - a).normalized;
                Vector3 ctr = (a + b + c) * (1f / 3f);
                for (int side = 0; side < 2; side++)
                {
                    Vector3 dd = side == 0 ? nn : -nn;
                    Vector3 org = ctr + dd * 0.002f;
                    float ml = side == 0 ? 0.2f : 0.05f;
                    float t1, t2; Vector3 p1, n1, p2, n2;
                    bool h1 = RayCage(org, dd, ml, out t1, out p1, out n1);
                    bool h2 = RayCageRef(org, dd, ml, out t2, out p2, out n2);
                    cnt++;
                    float worst = 0f;
                    if (h1 != h2) worst = float.PositiveInfinity;
                    else if (h1) worst = Mathf.Max(Mathf.Abs(t1 - t2), Mathf.Max(Diff(p1, p2), Diff(n1, n2)));
                    if (worst > 1e-5f || float.IsNaN(worst)) bad++;
                    if (worst > largest || float.IsNaN(worst)) largest = worst;
                }
            }
            string msg = "[SoftBody] pass2 check 'field self hull': " + bad + " of " + cnt
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
            if (CheckLog != null) CheckLog(msg); else FieldDiag.Check(msg);
        }

        bool RayCageRef(Vector3 o, Vector3 d, float maxLen,
                        out float t, out Vector3 hitPos, out Vector3 hitNrm)
        {
            t = 0f; hitPos = o; hitNrm = Vector3.up;
            if (selfT == null || refCells.Count == 0) return false;
            float dl = d.magnitude;
            if (dl < 1e-7f) return false;
            Vector3 dir = d / dl;
            if (maxLen <= 0f) maxLen = RayLength;

            selfStampId++;
            if (selfStampId == int.MaxValue) { for (int i = 0; i < selfStamp.Length; i++) selfStamp[i] = 0; selfStampId = 1; }

            int cx = Mathf.FloorToInt(o.x / selfCell), cy = Mathf.FloorToInt(o.y / selfCell), cz = Mathf.FloorToInt(o.z / selfCell);
            int sx = dir.x > 0f ? 1 : (dir.x < 0f ? -1 : 0);
            int sy = dir.y > 0f ? 1 : (dir.y < 0f ? -1 : 0);
            int sz = dir.z > 0f ? 1 : (dir.z < 0f ? -1 : 0);
            float tmx = AxisTMax(o.x, dir.x, cx, sx), tdx = AxisTDelta(dir.x);
            float tmy = AxisTMax(o.y, dir.y, cy, sy), tdy = AxisTDelta(dir.y);
            float tmz = AxisTMax(o.z, dir.z, cz, sz), tdz = AxisTDelta(dir.z);

            float best = maxLen; bool hit = false;
            for (int step = 0; step < 512; step++)
            {
                List<int> l;
                if (refCells.TryGetValue(CKey(cx, cy, cz), out l))
                {
                    for (int j = 0; j < l.Count; j++)
                    {
                        int tri = l[j];
                        if (selfStamp[tri / 3] == selfStampId) continue;
                        selfStamp[tri / 3] = selfStampId;
                        float tt; Vector3 hn;
                        if (!RayTriRef(o, dir, selfP[selfT[tri]], selfP[selfT[tri + 1]], selfP[selfT[tri + 2]], out tt, out hn)) continue;
                        if (tt <= 1e-6f || tt >= best) continue;
                        best = tt; hitNrm = hn; hit = true;
                    }
                }
                float tNext = tmx < tmy ? (tmx < tmz ? tmx : tmz) : (tmy < tmz ? tmy : tmz);
                if (hit && best <= tNext) break;
                if (tNext > maxLen) break;
                if (tmx <= tmy && tmx <= tmz) { cx += sx; tmx += tdx; }
                else if (tmy <= tmz) { cy += sy; tmy += tdy; }
                else { cz += sz; tmz += tdz; }
                if (sx == 0 && sy == 0 && sz == 0) break;
            }
            if (!hit) return false;
            t = best; hitPos = o + dir * best;
            return true;
        }

        static bool RayTriRef(Vector3 o, Vector3 dir, Vector3 v0, Vector3 v1, Vector3 v2,
                              out float t, out Vector3 nrm)
        {
            t = 0f; nrm = Vector3.up;
            Vector3 e1 = v1 - v0, e2 = v2 - v0;
            Vector3 pv = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, pv);
            if (det > -1e-12f && det < 1e-12f) return false;
            float inv = 1f / det;
            Vector3 tv = o - v0;
            float u = Vector3.Dot(tv, pv) * inv;
            if (u < 0f || u > 1f) return false;
            Vector3 qv = Vector3.Cross(tv, e1);
            float v = Vector3.Dot(dir, qv) * inv;
            if (v < 0f || u + v > 1f) return false;
            t = Vector3.Dot(e2, qv) * inv;
            if (t <= 0f) return false;
            nrm = Vector3.Cross(e1, e2).normalized;
            return true;
        }

        public static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = Vector3.Dot(p - a, ab) / Mathf.Max(1e-8f, ab.sqrMagnitude);
            return a + ab * Mathf.Clamp01(t);
        }
    }
}
