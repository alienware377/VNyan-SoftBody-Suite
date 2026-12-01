using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    // this stage keeps its own tuned numbers; the paint is shared
    using SquishRegion = SoftBodySuite.JelloRegion;

    // A whole skinned mesh used as a collider, auto-reduced ONCE to a small set of BONE
    // CAPSULES: verts are grouped by dominant skin bone, each group fitted with a capsule in
    // that bone's local space, so the capsules follow animation for free (no per-frame
    // baking or clustering at all). Capsules that already intersect the painted region at
    // generation time (the chest wall under the breasts etc.) are skipped. Smooth solid
    // primitives give a natural squish direction at any penetration depth.
    public class MeshColliderCloud
    {
        public float radius = 0.015f;            // extra skin gap on top of each capsule

        class Cap { public Transform bone; public Vector3 la, lb; public float rad; public bool hand; }
        List<Cap> caps; int exCount = -1;

        // active capsules this frame (proxy-local) + broadphase (midpoint, reach^2)
        public Vector3[] ca, cb; public float[] cr; int nc;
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
            cm = new Vector3[caps.Count]; re2 = new float[caps.Count];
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
                Cap cap = new Cap { bone = bones[b], la = pa, lb = pb, rad = rad, hand = isHand || Handoff.IsHandBone(bones[b]) };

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
                ca[nc] = a; cb[nc] = b; cr[nc] = r;
                cm[nc] = (a + b) * 0.5f;
                float reach = (b - a).magnitude * 0.5f + r + radius + 0.02f;
                re2[nc] = reach * reach;
                nc++;
            }
            // global bounding sphere: one cheap test rejects far nodes before the capsule loop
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

        // capsule barrier: radial push out of the engaged capsules, penetration-weighted.
        // Radial directions are stable at any depth, with nothing to slide over or get behind.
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

    // XPBD soft-body solver on the painted (welded) vertices.
    // Per substep: verlet integrate, then N iterations of
    //   1. attach (soft spring + hard leash to the CURRENT skinned position),
    //   2. edge distance constraints (rest length = the current skinned bake, so any pose
    //      on any rig, however messy, is the natural rest state),
    //   3. capsule collision projection (hard, LAST, every iteration).
    // Non-penetration is structural: neighbours are dragged coherently by the distance
    // constraints instead of tearing, and a pressure term re-inflates displaced volume.
    public class SquishSim
    {
        public SquishRegion cfg;
        public int[] idx;            // representative mesh vertex per node
        public float[] w;            // paint weight per node
        int[][] members;             // duplicate verts per node
        int n;
        int[][] nbr;
        int[] eA, eB;                // unique surface edges between nodes
        int[] bA, bB;                // 2-ring "bending" edges (fold resistance)

        Vector3[] pos, prev;
        float[] restE, restB;        // per-frame rest lengths (computed once, not per iteration)
        int[] contact; int nContact;
        float[] localScale; float medianScale;
        public float measMinEdge, measMaxEdge;   // region's actual edge-length range (for auto grid sync)
        public int[] repPiece;       // optional, per weld group: separate pieces never share a node
        // cage mode, several regions: each node takes the numbers of the region it came from
        public SquishRegion[] regCfg;   // [0] is cfg, the rest synced copies; null = one region
        public int[] repRegion;         // per cage vert: index into regCfg (set before Build)
        int[] nodeReg;                  // per node, from its representative
        // tethers: every free node to its nearest held (low paint) node along the surface.
        // A node may get at most (1 + xTether) times its rest distance from that node's bake
        // position, so the middle of a big region is held in one step, however many links
        // away from the held edge it is (the edge links alone carry the pull back one link
        // per iteration, and a fast swing outran them).
        int[] tAnc; float jTetK; float[] jTK; int tetherAnchors;
        // The leash is Max stretch at full paint (it used to be 8.25x that, so the middle of
        // a region was held by nothing), times how much bigger than the original model the
        // painted surface is shown, so blendshape sizes keep the same hold.
        public float leashScale = 1f;
        public Vector3[] origShape;     // cage verts on the original model (set before Build), or null
        float origEdgeSum;
        static float TetherK(float t) { return t < 0.999f ? 1f + Mathf.Max(0f, t) : 0f; }
        float[] rk; float rkDecay; bool rkOk, rkDiffer; int rkVer; const int RK = 13;
        float[] rKV, rGV, rAt, rMA, rALo, rMS, rTn, rCR, rPR, rKS, rKC, rKB, rKBC, rCC; int[] rTP;   // per region
        float[] nKV, nGV, nCR, nPR, eKS, eKC, eCC, bKB, bKBC, bCC; int[] nTP;                      // per node / edge / bend
        float[] rTK, nTK;
        bool rEAny, rBAny, rTAny, rPAny, perLive; int tpMax; int perLogged = -1;
        // smooth write-back: every ORIGINAL vertex blends offsets of nearby sim nodes:
        // writing one coarse node's offset verbatim to all its members made the
        // displacement piecewise-constant (checkerboard cliffs at every 2 mm cell border)
        int[] wbVert; int[] wbOff; int[] wbNode; float[] wbW; // nodes in collider range this substep (others skip narrowphase)
        bool primed;
        float[] rawPen;
        Vector3[] outOffs;
        float[] wS;                  // neighbour-smoothed weights (raw paint is vertex-noisy)
        Vector3[] nS;                // neighbour-smoothed normals (for the pressure lift)

        public Transform[] colTr;
        public SquishCollider[] colCfg;
        public MeshColliderCloud[] clouds;
        public bool skipCollision;   // set when chained onto Squish Studio's output:
                                     // collision was already resolved there; two solvers
                                     // projecting to different targets shred the contact
        public Transform refBone;
        public Quaternion refRest;
        public bool refCaptured;
        // Set while the solve runs on a worker that was started before the main thread
        // updated the colliders: the first collision scan waits for it (and clears it). Null
        // everywhere else. Nothing before that scan reads collider data.
        public System.Threading.ManualResetEventSlim collideGate;

        // ---- update order of the in-place loops ----
        // The tension, normal and output smoothing loops update their arrays in place, each node
        // reading what the nodes before it just wrote, and neighbours sit next to each other in
        // the node list, so every node waited for the one before it. Only neighbours depend on
        // each other: two nodes that do not touch can swap places without changing a single
        // bit. So the nodes are sorted by depth (how many chained lower-numbered neighbours lie
        // above them), and the loops walk them in that order. Every pair of neighbours is still
        // visited in the same order as before, so the numbers are the same bit for bit.
        int[] nbS, nbI;        // the neighbour lists flat: node i's are nbI[nbS[i] .. nbS[i + 1]), same order as nbr[i]
        int[] nodeOrd;         // nodes by depth

        void BuildSchedule()
        {
            int nn = n;
            nbS = new int[nn + 1];
            int tot = 0;
            for (int i = 0; i < nn; i++) { nbS[i] = tot; tot += nbr[i].Length; }
            nbS[nn] = tot;
            nbI = new int[tot];
            for (int i = 0; i < nn; i++) System.Array.Copy(nbr[i], 0, nbI, nbS[i], nbr[i].Length);
            int[] lv = new int[nn];
            int top = 0;
            for (int i = 0; i < nn; i++)
            {
                int l = 0;
                for (int j = nbS[i]; j < nbS[i + 1]; j++) { int q = nbI[j]; if (q < i && lv[q] >= l) l = lv[q] + 1; }
                lv[i] = l;
                if (l > top) top = l;
            }
            int[] at = new int[top + 2];
            for (int i = 0; i < nn; i++) at[lv[i] + 1]++;
            for (int l = 0; l <= top; l++) at[l + 1] += at[l];
            nodeOrd = new int[nn];
            for (int i = 0; i < nn; i++) nodeOrd[at[lv[i]]++] = i;
            OrderCheck();
        }

        // Once per build: every pair of neighbours must still come in the old order (0 expected).
        void OrderCheck()
        {
            int bad = 0, all = 0;
            int[] at = new int[n];
            for (int k = 0; k < n; k++) at[nodeOrd[k]] = k;
            for (int i = 0; i < n; i++)
                for (int j = nbS[i]; j < nbS[i + 1]; j++)
                {
                    int q = nbI[j];
                    if (q <= i) continue;
                    all++;
                    if (at[i] >= at[q]) bad++;
                }
            CkPost("[SoftBody] pass2 check 'jello update order': " + bad + " of " + all + " differ (largest 0 m)");
            // a pair out of order would change the numbers: walk the nodes in their plain order then
            if (bad > 0) for (int k = 0; k < n; k++) nodeOrd[k] = k;
        }

        public void Build(SquishRegion region, Mesh mesh, int[] weldOf, List<int>[] weldMembers)
        {
            Build(region, mesh.vertices, mesh.triangles, weldOf, weldMembers);
        }

        // the same from plain arrays (what the mesh holds), so it can run without a Mesh object
        public void Build(SquishRegion region, Vector3[] mvp, int[] meshTris, int[] weldOf, List<int>[] weldMembers)
        {
            cfg = region;
            int mv = mvp.Length;
            float[] wAll = new float[mv];
            for (int i = 0; i < region.vertIndex.Count; i++)
            {
                int vi = region.vertIndex[i];
                if (vi >= 0 && vi < mv) wAll[vi] = Mathf.Max(wAll[vi], region.weight[i]);
            }
            // COARSEN: micro-detail geometry (0.4 mm areola edges) is pathological for
            // PBD: mm-scale errors become cm-scale corrections and the patch oscillates
            // into a standing crumple. Merge welded nodes within ~2 mm into ONE sim node
            // (all duplicates still get written, so the rendered detail is untouched).
            // ADAPTIVE COARSEN: the cell size follows the LOCAL edge length, so dense
            // sub-mm geometry and sparse 8 mm geometry each get an appropriate node
            // spacing. A single uniform grid is always wrong somewhere on this mesh.
            // 1) collect the region's welded representatives
            List<int> regReps = new List<int>();
            Dictionary<int, int> regIdx = new Dictionary<int, int>();
            for (int v = 0; v < mv; v++)
            {
                if (wAll[v] <= 0f) continue;
                int rp = weldOf[v];
                if (regIdx.ContainsKey(rp)) continue;
                regIdx[rp] = regReps.Count;
                regReps.Add(rp);
            }
            int nr = regReps.Count;
            // 2) per-rep mean edge length + measured min/max over the region
            float[] edgeLen = new float[nr];
            int[] edgeCnt = new int[nr];
            List<int>[] radj = new List<int>[nr];
            for (int i = 0; i < nr; i++) radj[i] = new List<int>();
            int[] tris0 = meshTris;
            measMinEdge = float.MaxValue; measMaxEdge = 0f;
            for (int t = 0; t < tris0.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = weldOf[tris0[t + e]], b = weldOf[tris0[t + (e + 1) % 3]];
                    int ra, rb;
                    if (a == b || !regIdx.TryGetValue(a, out ra) || !regIdx.TryGetValue(b, out rb)) continue;
                    float len = (mvp[a] - mvp[b]).magnitude;
                    if (len < 1e-6f) continue;
                    edgeLen[ra] += len; edgeCnt[ra]++;
                    radj[ra].Add(rb);
                    if (len < measMinEdge) measMinEdge = len;
                    if (len > measMaxEdge) measMaxEdge = len;
                }
            if (measMaxEdge <= 0f) { measMinEdge = 0.004f; measMaxEdge = 0.008f; }
            if (measMinEdge >= measMaxEdge) measMaxEdge = measMinEdge * 1.001f;
            for (int i = 0; i < nr; i++)
                edgeLen[i] = edgeCnt[i] > 0 ? edgeLen[i] / edgeCnt[i] : measMaxEdge;
            // smooth the field: cell-size discontinuities between neighbours create
            // node-density seams that print into the surface (the shard law applies to
            // EVERY field that shapes displacement, including this one)
            float[] tmpEL = new float[nr];
            for (int pass0 = 0; pass0 < 3; pass0++)
            {
                for (int i = 0; i < nr; i++)
                {
                    float acc = edgeLen[i]; int c2 = 1;
                    List<int> na2 = radj[i];
                    for (int j = 0; j < na2.Count; j++) { acc += edgeLen[na2[j]]; c2++; }
                    tmpEL[i] = acc / c2;
                }
                float[] sw = edgeLen; edgeLen = tmpEL; tmpEL = sw;
            }
            // 3) grid bounds always follow the measured edge range. The cage is
            // uniform by construction, so this lands on one sensible cell size;
            // the old manual min/max sliders only ever let it be set WRONG (a
            // coarse grid clusters the sim into blocks and reads as jaggedness).
            float gMin = Mathf.Clamp(measMinEdge, 0.0002f, 1f);
            float gMax = Mathf.Clamp(measMaxEdge, gMin, 1f);
            // 4) per-rep target cell (log-space remap of the edge range onto the grid
            // range) hashed on a power-of-two level pyramid so variable cell sizes
            // still cluster in O(n)
            int levels = Mathf.Clamp(Mathf.CeilToInt(Mathf.Log(Mathf.Max(gMax / gMin, 1f), 2f)) + 1, 1, 15);
            float lnLo = Mathf.Log(measMinEdge);
            float lnSpan = Mathf.Max(Mathf.Log(measMaxEdge) - lnLo, 1e-6f);
            Dictionary<long, int> cell = new Dictionary<long, int>();
            Dictionary<int, Dictionary<long, int>> pieceCell = null;
            List<int> reps = new List<int>();
            Dictionary<int, int> repIndex = new Dictionary<int, int>();
            List<List<int>> merged = new List<List<int>>();
            for (int q = 0; q < nr; q++)
            {
                int rep = regReps[q];
                float tt = Mathf.Clamp01((Mathf.Log(edgeLen[q]) - lnLo) / lnSpan);
                float target = gMin * Mathf.Pow(gMax / gMin, tt);
                int lvl = Mathf.Clamp(Mathf.RoundToInt(Mathf.Log(target / gMin, 2f)), 0, levels - 1);
                float cs = gMin * (1 << lvl);
                Vector3 pv = mvp[rep];
                long key = ((long)lvl << 60)
                         | ((long)(Mathf.FloorToInt(pv.x / cs) & 0xFFFFF) << 40)
                         | ((long)(Mathf.FloorToInt(pv.y / cs) & 0xFFFFF) << 20)
                         | (long)(Mathf.FloorToInt(pv.z / cs) & 0xFFFFF);
                int node;
                Dictionary<long, int> pcell = cell;
                int pc = repPiece != null && rep < repPiece.Length ? repPiece[rep] : 0;
                if (pc > 0)
                {
                    if (pieceCell == null) pieceCell = new Dictionary<int, Dictionary<long, int>>();
                    if (!pieceCell.TryGetValue(pc, out pcell)) { pcell = new Dictionary<long, int>(); pieceCell[pc] = pcell; }
                }
                if (!pcell.TryGetValue(key, out node))
                {
                    node = reps.Count;
                    pcell[key] = node;
                    reps.Add(rep);
                    merged.Add(new List<int>());
                }
                repIndex[rep] = node;
                merged[node].Add(rep);
            }
            n = reps.Count;
            // each node's representative = the member closest to the CELL CENTROID
            // (medoid). The first member can sit at the cell border, which gives
            // adjacent coarse nodes sub-millimeter rest separations: the same sub-mm
            // instability the coarsening was supposed to remove, reborn at node level.
            for (int i = 0; i < n; i++)
            {
                List<int> mreps = merged[i];
                if (mreps.Count <= 1) continue;
                Vector3 cen = Vector3.zero;
                for (int r = 0; r < mreps.Count; r++) cen += mvp[mreps[r]];
                cen /= mreps.Count;
                int best = mreps[0]; float bd = float.MaxValue;
                for (int r = 0; r < mreps.Count; r++)
                {
                    float dd = (mvp[mreps[r]] - cen).sqrMagnitude;
                    if (dd < bd) { bd = dd; best = mreps[r]; }
                }
                reps[i] = best;
            }
            idx = reps.ToArray();
            nodeReg = null;
            if (regCfg != null && regCfg.Length > 1 && repRegion != null)
            {
                int[] nrg = new int[n]; bool other = false;
                for (int i = 0; i < n; i++)
                {
                    int rr = idx[i] < repRegion.Length ? repRegion[idx[i]] : 0;
                    nrg[i] = rr > 0 && rr < regCfg.Length ? rr : 0;
                    if (nrg[i] != 0) other = true;
                }
                if (other) nodeReg = nrg;
            }
            w = new float[n];
            members = new int[n][];
            for (int i = 0; i < n; i++)
            {
                List<int> mem = new List<int>();
                for (int r = 0; r < merged[i].Count; r++)
                    mem.AddRange(weldMembers[merged[i][r]]);
                members[i] = mem.ToArray();
                float mw = 0f;
                for (int j = 0; j < members[i].Length; j++) mw = Mathf.Max(mw, wAll[members[i][j]]);
                w[i] = mw;
            }
            int[] tris = meshTris;
            HashSet<long> eSet = new HashSet<long>();
            List<int> ea = new List<int>(), eb = new List<int>();
            List<int>[] adj = new List<int>[n];
            for (int i = 0; i < n; i++) adj[i] = new List<int>();
            for (int t = 0; t < tris.Length; t += 3)
            {
                for (int e = 0; e < 3; e++)
                {
                    int a = weldOf[tris[t + e]], b = weldOf[tris[t + (e + 1) % 3]];
                    int na, nb2;
                    if (!repIndex.TryGetValue(a, out na) || !repIndex.TryGetValue(b, out nb2) || na == nb2) continue;
                    long k = na < nb2 ? ((long)na << 32) | (uint)nb2 : ((long)nb2 << 32) | (uint)na;
                    if (eSet.Contains(k)) continue;
                    eSet.Add(k);
                    if ((mvp[idx[na]] - mvp[idx[nb2]]).sqrMagnitude < 0.0008f * 0.0008f) continue;   // degenerate
                    ea.Add(na); eb.Add(nb2);
                    adj[na].Add(nb2); adj[nb2].Add(na);
                }
            }
            eA = ea.ToArray(); eB = eb.ToArray();
            origEdgeSum = 0f; leashScale = 1f;
            if (origShape != null)
                for (int e = 0; e < eA.Length; e++)
                {
                    int a = idx[eA[e]], b = idx[eB[e]];
                    if (a < origShape.Length && b < origShape.Length) origEdgeSum += (origShape[a] - origShape[b]).magnitude;
                }
            nbr = new int[n][];
            for (int i = 0; i < n; i++) nbr[i] = adj[i].ToArray();
            // per-node LOCAL SCALE: mean rest distance to graph neighbours. This mesh mixes
            // 0.4 mm and 8 mm edges: anything scale-blind misbehaves somewhere, so tension
            // and correction limits adapt to it.
            localScale = new float[n];
            List<float> scaleSamples = new List<float>();
            for (int i = 0; i < n; i++)
            {
                float acc = 0f; int cnt2 = 0;
                for (int j = 0; j < nbr[i].Length; j++) { acc += (mvp[idx[i]] - mvp[idx[nbr[i][j]]]).magnitude; cnt2++; }
                localScale[i] = cnt2 > 0 ? acc / cnt2 : 0.005f;
                if (cnt2 > 0 && (i % 7) == 0) scaleSamples.Add(localScale[i]);
            }
            scaleSamples.Sort();
            medianScale = scaleSamples.Count > 0 ? scaleSamples[scaleSamples.Count / 2] : 0.005f;
            // 2-ring bending edges: pure distance constraints crumple like cloth (no fold
            // resistance): an edge to each neighbour-of-neighbour keeps the surface flat
            HashSet<long> bSet = new HashSet<long>();
            List<int> ba = new List<int>(), bb = new List<int>();
            for (int i = 0; i < n; i++)
                for (int j = 0; j < nbr[i].Length; j++)
                {
                    int mid = nbr[i][j];
                    for (int k = 0; k < nbr[mid].Length; k++)
                    {
                        int q = nbr[mid][k];
                        if (q == i) continue;
                        long key = i < q ? ((long)i << 32) | (uint)q : ((long)q << 32) | (uint)i;
                        if (bSet.Contains(key) || eSet.Contains(key)) continue;
                        bSet.Add(key);
                        ba.Add(i); bb.Add(q);
                    }
                }
            bA = ba.ToArray(); bB = bb.ToArray();
            // shard law: every field that scales displacement must be smooth. Raw
            // hand-painted weights are vertex-noisy and print into the surface
            wS = new float[n];
            for (int i = 0; i < n; i++) wS[i] = w[i];
            for (int pass = 0; pass < 4; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i]; if (nb.Length == 0) continue;
                    float acc = wS[i];
                    for (int j = 0; j < nb.Length; j++) acc += wS[nb[j]];
                    wS[i] = acc / (nb.Length + 1);
                }
            BuildTethers(mvp);
            // write-back interpolation tables (vertex -> up to 4 nearby nodes, gaussian)
            List<int> tVert = new List<int>(), tOff = new List<int>(), tNode = new List<int>();
            List<float> tW = new List<float>();
            float sigma = Mathf.Clamp(cfg.xSigma, 0.001f, 0.2f);
            float inv2s2 = 1f / (2f * sigma * sigma);
            int[] candBuf = new int[64]; float[] candW = new float[64];
            for (int i = 0; i < n; i++)
            {
                Vector3 npos = mvp[idx[i]];
                for (int mIdx = 0; mIdx < members[i].Length; mIdx++)
                {
                    int v = members[i][mIdx];
                    Vector3 vpos = mvp[v];
                    int nc2 = 0;
                    candBuf[nc2] = i;
                    candW[nc2++] = Mathf.Exp(-(vpos - npos).sqrMagnitude * inv2s2) + 1e-4f;
                    for (int j = 0; j < nbr[i].Length && nc2 < 64; j++)
                    {
                        int q = nbr[i][j];
                        candBuf[nc2] = q;
                        candW[nc2++] = Mathf.Exp(-(vpos - mvp[idx[q]]).sqrMagnitude * inv2s2);
                    }
                    tVert.Add(v);
                    tOff.Add(tNode.Count);
                    for (int keep = 0; keep < 4 && keep < nc2; keep++)
                    {
                        int best = -1; float bw = -1f;
                        for (int c = 0; c < nc2; c++) if (candW[c] > bw) { bw = candW[c]; best = c; }
                        if (bw <= 0f) break;
                        tNode.Add(candBuf[best]); tW.Add(bw);
                        candW[best] = -2f;
                    }
                }
            }
            tOff.Add(tNode.Count);
            wbVert = tVert.ToArray(); wbOff = tOff.ToArray(); wbNode = tNode.ToArray(); wbW = tW.ToArray();
            for (int v = 0; v < wbVert.Length; v++)
            {
                float sum = 0f;
                for (int k = wbOff[v]; k < wbOff[v + 1]; k++) sum += wbW[k];
                if (sum > 1e-9f) for (int k = wbOff[v]; k < wbOff[v + 1]; k++) wbW[k] /= sum;
            }

            BuildSchedule();
            nS = new Vector3[n];
            pos = new Vector3[n]; prev = new Vector3[n];
            rawPen = new float[n];
            primed = false;
            tkOk = false;   // the kept attach / tension tables read wS and the scales above
            rkOk = false; perLive = false;
        }

        // Deepest remaining penetration at point p (proxy-local) against every enabled
        // collider; dir = outward push direction. Same primitive math and mesh-cloud
        // occlusion bias as the solver's own collision pass. Used by the cage's
        // contact-boost stage (main thread, once per cage vert per frame).
        public float PenetrationAt(Vector3 p, Transform proxy, out Vector3 dir)
        {
            dir = Vector3.zero;
            float best = 0f;
            int ncol = colCfg != null ? colCfg.Length : 0;
            for (int c = 0; c < ncol; c++)
            {
                if (!colCfg[c].enabled) continue;
                if (!string.IsNullOrEmpty(colCfg[c].mesh))
                {
                    MeshColliderCloud cl = clouds != null && c < clouds.Length ? clouds[c] : null;
                    if (cl == null) continue;
                    Vector3 push;
                    if (cl.TryPushPlanar(p, -0.003f, out push))
                    {
                        float pm = push.magnitude;
                        if (pm > best) { best = pm; dir = push / pm; }
                    }
                }
                else
                {
                    Transform ct = colTr != null ? colTr[c] : null;
                    if (ct == null || (Handoff.HandsOut && Handoff.IsHandBone(ct))) continue;
                    Vector3 cp0 = proxy.InverseTransformPoint(ct.position);
                    float rad = colCfg[c].radius / Mathf.Max(0.0001f, proxy.lossyScale.x);
                    Vector3 cp = cp0;
                    if (colCfg[c].length > 0f)
                    {
                        Vector3 b3 = proxy.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length);
                        cp = ClosestOnSegment(cp0, b3, p);
                    }
                    Vector3 dd = p - cp; float dist = dd.magnitude;
                    if (dist < rad && dist > 1e-6f && rad - dist > best) { best = rad - dist; dir = dd / dist; }
                }
            }
            return best;
        }

        // sub-pass timers for the perf probe (main thread only: the cage sim runs there)
        readonly System.Diagnostics.Stopwatch dynSw = new System.Diagnostics.Stopwatch();
        float tNrm, tInteg, tRest, tAttach, tEdge, tBend, tTens, tCol, tPress;
        // (the clock is only read while the timers are on; most sessions never turn them on)
        float DynLap() { if (!SoftBodySuite.Field.FieldDiag.verbose) return 0f; float ms = (float)dynSw.Elapsed.TotalMilliseconds; dynSw.Reset(); dynSw.Start(); return ms; }

        public void StepDynamics(Vector3[] baked, Vector3[] normals, float sdt, Vector3 localDown, Transform proxy)
        {
            if (n == 0) return;
            if (SoftBodySuite.Field.FieldDiag.verbose) { dynSw.Reset(); dynSw.Start(); }
            // self-check: the first 8 check frames of a session only (each re-runs the originals)
            int ckTick = System.Threading.Interlocked.Increment(ref ckCounter) % 600;
            bool ck = ckTick == 41 && ckRuns < 24;
            // checks of the per-component loops below (integrate, attach, rest, tables,
            // normals, pressure), also the first 8 check frames only
            bool ck2 = ckTick == 41 && System.Threading.Interlocked.Increment(ref p2Runs) <= 8;
            if (ck2) P2Begin(0, P2StepEnd);
            // checks of the kept tables, the tension offsets and the collision dispatch, also
            // the first 8 check calls only (on a call of their own)
            bool ck3 = ckTick == 47 && System.Threading.Interlocked.Increment(ref p3Runs) <= 8;
            if (ck3) P2Begin(P3Tables, P3Count);
            tNrm = tInteg = tRest = tAttach = tEdge = tBend = tTens = tCol = tPress = 0f;
            if (!primed)
            {
                for (int i = 0; i < n; i++) { pos[i] = baked[idx[i]]; prev[i] = pos[i]; }
                primed = true;
            }
            // (the smoothed normal field is built in the pressure block, its only reader)

            float damp = Mathf.Clamp01(cfg.damping);
            // overall settle time: the velocity kept per step, raised to decayMul (so the
            // ringing dies decayMul times faster); exactly (1 - damp) at the default
            float dmulJ = SoftBodySuite.JiggleGlobal.decayMul;
            float keepV = dmulJ == 1f ? (1f - damp) : Mathf.Pow(1f - damp, dmulJ);
            float grav = Mathf.Clamp(cfg.gravity, 0f, 1f) * 0.35f;
            int iters = Mathf.Clamp(Mathf.RoundToInt(cfg.xIter), 1, 30);
            float kStretch = Mathf.Clamp01(cfg.xStretch);
            float attach = Mathf.Clamp01(cfg.xAttach);
            float maxS = Mathf.Max(0.005f, cfg.xMaxStretch);
            int ncol = colCfg != null ? colCfg.Length : 0;
            float corrCap = Mathf.Clamp(cfg.xCorr, 0.0005f, 0.1f);
            float colRelax = Mathf.Clamp(cfg.xColRelax, 0.05f, 1f);
            float compressK = Mathf.Clamp01(cfg.xCompress);
            float tension = Mathf.Clamp01(cfg.xTension) * 0.6f;
            // regions with numbers of their own: per-node and per-edge tables (RegionTables)
            bool per = nodeReg != null && RegionTables(dmulJ);
            perLive = per;
            if (nodeReg != null && (per ? 1 : 0) != perLogged)
            {
                perLogged = per ? 1 : 0;
                CkPost("[JelloSim] cage regions: " + (per ? "per-node sliders ON (" + RegionSummary() + ")"
                    : "all match '" + cfg.name + "', one set of sliders"));
            }
            // rest lengths from the current bake, ONCE per substep (was sqrt x edges x iters)
            if (restE == null || restE.Length != eA.Length) restE = new float[eA.Length];
            if (restB == null || restB.Length != bA.Length) restB = new float[bA.Length];
            bool tkNew = false;
            if (atT == null || atT.Length != n) { atT = new float[n]; atR = new float[n]; tkNew = true; }
            bool capOn = per ? rEAny : kStretch > 0.0001f, tensOn = per ? rTAny : tension > 0.001f;
            if (capOn && (edgeCap == null || edgeCap.Length != eA.Length)) edgeCap = new float[eA.Length];
            if (tensOn && (tensT == null || tensT.Length != n)) { tensT = new float[n]; tkNew = true; }
            if (tensOn && (tnOff == null || tnOff.Length != n)) { tnOff = new Vector3[n]; tnBase = new Vector3[n]; }
            if (contact == null || contact.Length != n) contact = new int[n];
            // ONE pooled job: verlet integration and then iteration 0's attach per node (both
            // touch only that node), the edge and bend rest lengths, and the per-step tables
            // the iterations read (edge cap, each node's bake position for the tension)
            jBaked = baked; jDown = localDown; jKeepV = keepV; jGrav = grav; jSdt = sdt;
            jAttM = Mathf.Max(attach, 0.3f); jAttLo = attach * 0.01f; jMaxS = maxS;
            jCorrCap = corrCap; jTension = tension; jCap = capOn; jTens = tensOn;
            jKV = per ? nKV : null; jGV = per ? nGV : null; jECC = per ? eCC : null;
            jTetK = TetherK(cfg.xTether); jTK = per ? nTK : null;
            // attach weight + leash and tension weight per node: the paint and the rest scales
            // are fixed at Build, so these only change with the sliders. Refilled only when one
            // of their inputs moved (or the arrays are new).
            // the leash follows how big the region is shown now against the original model,
            // from last step's rest lengths, in 2% steps so the tables are not refilled every frame
            if (origEdgeSum > 0f && restE != null && restE.Length == eA.Length)
            {
                float es = 0f;
                for (int e = 0; e < restE.Length; e++) es += restE[e];
                if (es > 0f) leashScale = Mathf.Max(0.02f, Mathf.Round(es / origEdgeSum * 50f) / 50f);
            }
            if (tkNew || !tkOk || tkTens != tensOn || tkPer != per || (per && tkRkVer != rkVer)
                || !SameKey(tkAttM, jAttM) || !SameKey(tkAttLo, jAttLo)
                || !SameKey(tkMaxS, jMaxS) || !SameKey(tkTension, jTension) || !SameKey(tkLeash, leashScale))
            {
                FillTables(atT, atR, tensOn ? tensT : null, jAttM, jAttLo, jMaxS, jTension, per ? nodeReg : null);
                tkAttM = jAttM; tkAttLo = jAttLo; tkMaxS = jMaxS; tkTension = jTension; tkTens = tensOn; tkOk = true; tkLeash = leashScale;
                tkPer = per; tkRkVer = rkVer;
            }
            if (preBody == null) preBody = PreStepRange;
            if (ck2) { P2Arrays(); System.Array.Copy(pos, ckPos2, n); System.Array.Copy(prev, ckPrev2, n); }
            int nE = eA.Length, nB = bA.Length;
            float ms = SoftBodySuite.Field.ParallelLoop.MinScale;
            // goes wide whenever one of the three old loops (512 / 2048 / 2048) would have
            bool wide = n >= 512 * ms || nE >= 2048 * ms || nB >= 2048 * ms;
            SoftBodySuite.Field.ParallelLoop.For(n + nE + nB, wide ? 1 : int.MaxValue, preBody);
            if (ck2)
            {
                IntegrateRef(ckPos2, ckPrev2, keepV, grav, sdt, localDown, per ? nKV : null, per ? nGV : null);
                AttachRef(ckPos2, baked, attach, maxS, per ? nodeReg : null, per);
                RestRef(baked, ckRE, ckRB);
                P2Acc(P2Integrate, pos, ckPos2, n); P2Acc(P2Integrate, prev, ckPrev2, n);
                P2AccF(P2Rest, restE, ckRE, nE); P2AccF(P2Rest, restB, ckRB, nB);
            }
            if (ck3)
            {
                P3Arrays();
                TablesRef(attach, maxS, tension, tensOn, ckAT3, ckAR3, ckTT3, per ? nodeReg : null);
                P2AccF(P3Tables, atT, ckAT3, n); P2AccF(P3Tables, atR, ckAR3, n);
                if (tensOn) P2AccF(P3Tables, tensT, ckTT3, n);
                if (capOn) { EdgeCapRef(corrCap, ckEC3, per ? eCC : null); P2AccF(P3Tables, edgeCap, ckEC3, nE); }
            }
            tInteg += DynLap();   // (dyn.integrate now also holds the rest lengths and the first attach)
            // proxy == null: the caller already ran PrepareStep on the main thread (the
            // solve is on a worker and must not touch a Transform)
            if (!skipCollision && proxy != null) PrepareColliders(ncol, proxy);
            tRest += DynLap();

            for (int it = 0; it < iters; it++)
            {
                tCol += DynLap();   // the previous iteration's collision
                // 1. DETACHED mode: the interior answers ONLY to physics (springs,
                // gravity, inertia, collision, pressure). Attachment exists only as GLUE
                // near the paint boundary, ramping in smoothly so the join to the rest of
                // the body stays seamless. Iteration 0's attach ran in the job above.
                if (it > 0)
                {
                    if (ck2) { System.Array.Copy(pos, ckPos2, n); AttachRef(ckPos2, baked, attach, maxS, per ? nodeReg : null, per); }
                    if (attachBody == null) attachBody = AttachRange;
                    SoftBodySuite.Field.ParallelLoop.For(n, 512, attachBody);
                    if (ck2) P2Acc(P2Attach, pos, ckPos2, n);
                }
                tAttach += DynLap();
                // 2. distance constraints (rest = current skinned bake).
                // Skipped wholesale when the stiffness is 0 (the validated setup):
                // iterating every edge to multiply by zero is pure waste.
                bool edgeOn = per ? rEAny : kStretch > 0.0001f;
                if ((ck || ck2) && edgeOn) { CkBegin(); EdgesRef(ckPos, kStretch, compressK, corrCap, per ? eKS : null, eKC, per ? eCC : null); }
                if (edgeOn)
                {
                // Written out per component: the SAME operations in the SAME order with the
                // same float32 roundings as the Vector3 operators (every Vector3 temporary is
                // a float local here), minus Mono's per-operator calls. Same numbers, faster.
                    Vector3[] P = pos; float[] RE = restE, EC = edgeCap; int[] EA = eA, EB = eB;
                    float kComp = kStretch * compressK;
                    float[] KS = per ? eKS : null, KC = eKC;
                    for (int e = 0; e < EA.Length; e++)
                    {
                        if (KS != null && KS[e] == 0f) continue;   // this edge's region has stretch off
                        int a = EA[e], b2 = EB[e];
                        float dx = P[a].x - P[b2].x, dy = P[a].y - P[b2].y, dz = P[a].z - P[b2].z;
                        float L = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (L < 1e-7f) continue;
                        float diff = L - RE[e];
                        // FLESH, not cloth: resist stretch hard, allow compression almost
                        // freely; symmetric constraints force the surface to BUCKLE (fold)
                        // under a press, which is exactly the rainbow crinkle in the overlay
                        float k1 = KS != null ? (diff > 0f ? KS[e] : KC[e]) : (diff > 0f ? kStretch : kComp);
                        float sc = diff / L * 0.5f * k1;
                        float cx = dx * sc, cy = dy * sc, cz = dz * sc;
                        float cl = (float)System.Math.Sqrt(cx * cx + cy * cy + cz * cz);
                        float capE = EC[e];   // scale-adaptive, from the rest length (once per substep)
                        if (cl > capE) { float r = capE / cl; cx = cx * r; cy = cy * r; cz = cz * r; }
                        P[a].x = P[a].x - cx; P[a].y = P[a].y - cy; P[a].z = P[a].z - cz;
                        P[b2].x = P[b2].x + cx; P[b2].y = P[b2].y + cy; P[b2].z = P[b2].z + cz;
                    }
                }
                if (ck && edgeOn) CkEnd("edges");
                if (ck2 && edgeOn) P2Acc(P2Edges, pos, ckPos, n);
                tEdge += DynLap();
                // 2b. bending (2-ring) constraints: fold resistance so the surface stays
                // a smooth sheet instead of crumpling
                float kBend = kStretch * Mathf.Clamp01(cfg.xBend);
                bool bendOn = per ? rBAny : kBend > 0.0001f;
                if (ck && bendOn) { CkBegin(); BendRef(ckPos, kBend, compressK, corrCap, per ? bKB : null, bKBC, bCC); }
                if (bendOn)
                {
                // Written out per component: the SAME operations in the SAME order with the
                // same float32 roundings as the Vector3 operators (every Vector3 temporary is
                // a float local here), minus Mono's per-operator calls. Same numbers, faster.
                    Vector3[] P = pos; float[] RB = restB; int[] BA = bA, BB = bB;
                    float kbComp = kBend * Mathf.Min(1f, compressK * 2f);
                    float[] KB = per ? bKB : null, KBC = bKBC, BCC = bCC;
                    for (int e = 0; e < BA.Length; e++)
                    {
                        if (KB != null && KB[e] == 0f) continue;   // this edge's region has bending off
                        int a = BA[e], b2 = BB[e];
                        float dx = P[a].x - P[b2].x, dy = P[a].y - P[b2].y, dz = P[a].z - P[b2].z;
                        float L = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (L < 1e-7f) continue;
                        float diffB = L - RB[e];
                        float kb1 = KB != null ? (diffB > 0f ? KB[e] : KBC[e]) : (diffB > 0f ? kBend : kbComp);
                        float sc = diffB / L * 0.5f * kb1;
                        float cx = dx * sc, cy = dy * sc, cz = dz * sc;
                        float cl = (float)System.Math.Sqrt(cx * cx + cy * cy + cz * cz);
                        float bc = KB != null ? BCC[e] : corrCap;
                        if (cl > bc) { float r = bc / cl; cx = cx * r; cy = cy * r; cz = cz * r; }
                        P[a].x = P[a].x - cx; P[a].y = P[a].y - cy; P[a].z = P[a].z - cz;
                        P[b2].x = P[b2].x + cx; P[b2].y = P[b2].y + cy; P[b2].z = P[b2].z + cz;
                    }
                }
                if (ck && bendOn) CkEnd("bend");
                tBend += DynLap();
                // SKIN TENSION: with compression nearly free, slack surface has no defined
                // resting shape and wanders into crinkle. Pull each node toward its
                // neighbours' AVERAGE OFFSET (Laplacian on the deformation field): smooths
                // deformation without shrinking the rest shape (offset 0 stays 0).
                if ((ck || ck2) && tensOn) { CkBegin(); TensionRef(ckPos, baked, tension, per ? nodeReg : null); }
                if (ck3 && tensOn) { P3Arrays(); System.Array.Copy(pos, ckPos3, n); TensionRef(ckPos3, baked, tension, per ? nodeReg : null); }
                if (tensOn)
                {
                // Written out per component: the SAME operations in the SAME order with the
                // same float32 roundings as the Vector3 operators (every Vector3 temporary is
                // a float local here), minus Mono's per-operator calls. Same numbers, faster.
                // TO holds each node's stored offset from its bake (P - baked): set for every
                // node here, then rewritten from a node's new position right after it moves, so
                // the neighbour sums add exactly the differences they used to compute.
                    Vector3[] P = pos, TO = tnOff, TB = tnBase; float[] TT = tensT;
                    for (int i = 0; i < n; i++) TO[i] = new Vector3(P[i].x - TB[i].x, P[i].y - TB[i].y, P[i].z - TB[i].z);
                    int[] NS0 = nbS, NI0 = nbI, OD0 = nodeOrd;   // flat lists, nodes in depth order (see BuildSchedule)
                    for (int k = 0; k < n; k++)
                    {
                        int i = OD0[k];
                        int j0 = NS0[i], j1 = NS0[i + 1];
                        if (j1 - j0 < 2) continue;
                        float ax = 0f, ay = 0f, az = 0f;
                        for (int j = j0; j < j1; j++)
                        {
                            int q = NI0[j];
                            ax = ax + TO[q].x; ay = ay + TO[q].y; az = az + TO[q].z;
                        }
                        float dn = j1 - j0;
                        ax = ax / dn; ay = ay / dn; az = az / dn;
                        // density-adaptive: denser-than-median areas get proportionally MORE
                        // tension (their absolute wander is larger relative to edge length).
                        // Fixed for the whole step, so it comes from the table (FillTables).
                        float t = TT[i];
                        float bx = TB[i].x, by = TB[i].y, bz = TB[i].z;
                        float gx = bx + ax, gy = by + ay, gz = bz + az;
                        float px = P[i].x, py = P[i].y, pz = P[i].z;
                        float nx = px + (gx - px) * t, ny = py + (gy - py) * t, nz = pz + (gz - pz) * t;
                        P[i] = new Vector3(nx, ny, nz);
                        TO[i] = new Vector3(nx - bx, ny - by, nz - bz);
                    }
                }
                if (ck && tensOn) CkEnd("tension");
                if (ck2 && tensOn) P2Acc(P2Tension, pos, ckPos, n);
                if (ck3 && tensOn) P2Acc(P3Tension, pos, ckPos3, n);
                tTens += DynLap();
                // 3. collision (hard, last). Iteration 0 scans ALL nodes and records the
                // contact set (+ neighbours); later iterations only re-test that set.
                if (skipCollision) continue;
                // the colliders may still be on their way (see collideGate)
                System.Threading.ManualResetEventSlim gate = collideGate;
                if (gate != null) { collideGate = null; WaitGate(gate); }
                if (it == 0) nContact = 0;
                int scanCount = it == 0 ? n : nContact;
                bool firstIt = it == 0;
                float relaxIt = it == iters - 1 ? 1f : colRelax;   // no one-step flings
                if (ck3) { P3Arrays(); System.Array.Copy(pos, ckPos3, n); System.Array.Copy(rawPen, ckPen3, n); }
                // one cached body for every iteration (it reads these fields). On the solve
                // worker a small cage stays on this thread: waking the pool costs more than the scan.
                jColFirst = firstIt; jColNcol = ncol; jColRelax = relaxIt;
                jColCR = per && it != iters - 1 ? nCR : null;
                if (collideBody == null) collideBody = CollideRange;
                // nothing that can push this step (no collider set up, or none engaged): the scan
                // would only zero rawPen, which one clear does without waking the pool
                if (AnyPusher(ncol)) SoftBodySuite.Field.ParallelLoop.For(scanCount, proxy == null ? workerCollideMin : 256, collideBody);
                else if (firstIt) System.Array.Clear(rawPen, 0, n);
                if (ck3)
                {
                    CollideRef(ckPos3, ckPen3, scanCount, firstIt, contact, ncol, relaxIt, jColCR);
                    P2Acc(P3Collide, pos, ckPos3, n); P2AccF(P3Collide, rawPen, ckPen3, n);
                }
                if (firstIt)
                    for (int i = 0; i < n && nContact < n; i++)
                        if (rawPen[i] > 0f) contact[nContact++] = i;
                if (it == 0 && nContact > 0)
                {
                    // widen the set by one ring so dragged neighbours stay covered
                    int baseCount = nContact;
                    for (int ci = 0; ci < baseCount && nContact < n; ci++)
                    {
                        int[] nb = nbr[contact[ci]];
                        for (int j = 0; j < nb.Length && nContact < n; j++)
                        {
                            int q = nb[j];
                            if (rawPen[q] > 0f) continue;
                            bool dup = false;
                            for (int k = baseCount; k < nContact; k++) if (contact[k] == q) { dup = true; break; }
                            if (!dup) contact[nContact++] = q;
                        }
                    }
                }
            }

            tCol += DynLap();
            // pressure: contact-displaced volume re-inflates the untouched surface
            // (per component, same operations and roundings as PressureRef)
            if ((per ? rPAny : cfg.xPressure > 0.001f) && !skipCollision)
            {
                if (ck2)
                {
                    P2Arrays(); System.Array.Copy(pos, ckPos2, n);
                    NormalsRef(normals, ckNs); PressureRef(ckPos2, baked, normals, ckNs, per ? nPR : null);
                }
                Vector3[] P = pos; int[] IX = idx;
                float sunk = 0f; int cnt = 0;
                for (int i = 0; i < n; i++)
                {
                    int bi = IX[i];
                    float dx = P[i].x - baked[bi].x, dy = P[i].y - baked[bi].y, dz = P[i].z - baked[bi].z;
                    float dv = dx * normals[bi].x + dy * normals[bi].y + dz * normals[bi].z;
                    if (dv < 0f) { sunk -= dv; cnt++; }
                }
                bool lifted = cnt > 0 && n > cnt;
                if (lifted)
                {
                    tPress += DynLap();
                    // smoothed normal field for this frame (pressure lift direction). In place:
                    // each node reads its already-updated neighbours, so it stays serial.
                    Vector3[] NS = nS;
                    for (int i = 0; i < n; i++) NS[i] = normals[IX[i]];
                    int[] NS1 = nbS, NI1 = nbI, OD1 = nodeOrd;
                    for (int pass = 0; pass < 2; pass++)
                        for (int k = 0; k < n; k++)
                        {
                            int i = OD1[k];
                            int j0 = NS1[i], j1 = NS1[i + 1]; if (j1 == j0) continue;
                            float ax = NS[i].x, ay = NS[i].y, az = NS[i].z;
                            for (int j = j0; j < j1; j++) { int q = NI1[j]; ax = ax + NS[q].x; ay = ay + NS[q].y; az = az + NS[q].z; }
                            float am = (float)System.Math.Sqrt(ax * ax + ay * ay + az * az);
                            if (am > 1e-6f) NS[i] = new Vector3(ax / am, ay / am, az / am);
                        }
                    tNrm += DynLap();
                    float lift = per ? 0f : Mathf.Min(sunk / (n - cnt) * Mathf.Clamp(cfg.xPressure, 0f, 2f), 0.02f);
                    float[] W = wS, RP = rawPen, PRn = per ? nPR : null;
                    for (int i = 0; i < n; i++)
                        if (RP[i] <= 0f)
                        {
                            float s = (PRn != null ? Mathf.Min(sunk / (n - cnt) * PRn[i], 0.02f) : lift) * W[i];
                            float mx = NS[i].x * s, my = NS[i].y * s, mz = NS[i].z * s;
                            P[i] = new Vector3(P[i].x + mx, P[i].y + my, P[i].z + mz);
                        }
                }
                if (ck2)
                {
                    P2Acc(P2Pressure, pos, ckPos2, n);
                    if (lifted) P2Acc(P2Normals, nS, ckNs, n);
                }
            }
            if (ck2) P2End(0, P2StepEnd, proxy != null);
            if (ck3) P3End(proxy != null);
            MarkDyn();
        }

        // ---- the per-step pooled jobs (fields set by StepDynamics right before each runs) ----
        Vector3[] jBaked; Vector3 jDown;
        float jKeepV, jGrav, jSdt, jAttM, jAttLo, jMaxS, jCorrCap, jTension; bool jCap, jTens;
        // tables: attach weight and leash per node, edge correction cap, tension weight. The
        // attach and tension ones are kept across steps (keys below); the edge cap is per step.
        float[] atT, atR, edgeCap, tensT;
        System.Action<int, int> preBody, attachBody;
        // the slider values atT / atR / tensT were last filled for
        float tkAttM, tkAttLo, tkMaxS, tkTension, tkLeash; bool tkTens, tkOk;
        bool tkPer; int tkRkVer;
        // per-node kept velocity and gravity, per-edge correction cap (null = the scalars)
        float[] jKV, jGV, jECC;
        // tension: each node's bake position this step and its current offset from it
        Vector3[] tnOff, tnBase;
        // collision body inputs for the current iteration (read by CollideRange)
        bool jColFirst; int jColNcol; float jColRelax; float[] jColCR;
        System.Action<int, int> collideBody;
        // the solve worker's collision goes wide only from this many nodes
        public static int workerCollideMin = 512;

        // A short spin first: the main thread's collider update usually ends while the worker
        // is still in iteration 0. IsSet is a volatile read, Set / Wait a full fence.
        static void WaitGate(System.Threading.ManualResetEventSlim g)
        {
            if (g.IsSet) return;
            long until = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 20000;   // 50 us
            while (!g.IsSet && System.Diagnostics.Stopwatch.GetTimestamp() < until) System.Threading.Thread.SpinWait(20);
            if (!g.IsSet) g.Wait();
        }

        // equal and the same sign of zero; NaN never matches (so it always refills)
        static bool SameKey(float a, float b) { return a == b && (a != 0f || 1f / a == 1f / b); }

        bool PutK(int i, float v) { if (SameKey(rk[i], v)) return false; rk[i] = v; return true; }

        // False: every region matches the master, the step reads cfg as before. True: the
        // per-node and per-edge tables hold each node's own region's values.
        bool RegionTables(float dmulJ)
        {
            int nr = regCfg.Length;
            bool moved = !rkOk || !SameKey(rkDecay, dmulJ);
            if (rk == null || rk.Length != nr * RK)
            {
                rk = new float[nr * RK];
                rKV = new float[nr]; rGV = new float[nr]; rAt = new float[nr]; rMA = new float[nr]; rALo = new float[nr];
                rMS = new float[nr]; rTn = new float[nr]; rCR = new float[nr]; rPR = new float[nr];
                rKS = new float[nr]; rKC = new float[nr]; rKB = new float[nr]; rKBC = new float[nr]; rCC = new float[nr];
                rTP = new int[nr]; rTK = new float[nr];
                moved = true;
            }
            for (int r = 0; r < nr; r++)
            {
                SquishRegion g = regCfg[r]; int o = r * RK;
                if (PutK(o, g.damping) | PutK(o + 1, g.gravity) | PutK(o + 2, g.xAttach) | PutK(o + 3, g.xMaxStretch)
                    | PutK(o + 4, g.xTension) | PutK(o + 5, g.xColRelax) | PutK(o + 6, g.xPressure) | PutK(o + 7, g.xStretch)
                    | PutK(o + 8, g.xCompress) | PutK(o + 9, g.xBend) | PutK(o + 10, g.xCorr) | PutK(o + 11, g.xSmoothPasses)
                    | PutK(o + 12, g.xTether))
                    moved = true;
            }
            if (!moved) return rkDiffer;
            rkOk = true; rkDecay = dmulJ; rkDiffer = false;
            for (int j = RK; j < nr * RK && !rkDiffer; j++) if (!SameKey(rk[j], rk[j % RK])) rkDiffer = true;
            if (!rkDiffer) return false;
            // the same expressions StepDynamics and FieldAndWrite use for the master
            for (int r = 0; r < nr; r++)
            {
                SquishRegion g = regCfg[r];
                float d = Mathf.Clamp01(g.damping);
                rKV[r] = dmulJ == 1f ? (1f - d) : Mathf.Pow(1f - d, dmulJ);
                rGV[r] = Mathf.Clamp(g.gravity, 0f, 1f) * 0.35f;
                float at = Mathf.Clamp01(g.xAttach);
                rAt[r] = at; rMA[r] = Mathf.Max(at, 0.3f); rALo[r] = at * 0.01f;
                rMS[r] = Mathf.Max(0.005f, g.xMaxStretch);
                rTn[r] = Mathf.Clamp01(g.xTension) * 0.6f;
                rCR[r] = Mathf.Clamp(g.xColRelax, 0.05f, 1f);
                rPR[r] = g.xPressure > 0.001f ? Mathf.Clamp(g.xPressure, 0f, 2f) : 0f;
                float ks = Mathf.Clamp01(g.xStretch), ck = Mathf.Clamp01(g.xCompress);
                bool sOn = ks > 0.0001f;
                rKS[r] = sOn ? ks : 0f; rKC[r] = sOn ? ks * ck : 0f;
                float kb = ks * Mathf.Clamp01(g.xBend);
                bool bOn = kb > 0.0001f;
                rKB[r] = bOn ? kb : 0f; rKBC[r] = bOn ? kb * Mathf.Min(1f, ck * 2f) : 0f;
                rCC[r] = Mathf.Clamp(g.xCorr, 0.0005f, 0.1f);
                rTP[r] = Mathf.Clamp(Mathf.RoundToInt(g.xSmoothPasses), 0, 100);
                rTK[r] = TetherK(g.xTether);
            }
            int nE = eA.Length, nB = bA.Length; int[] NR = nodeReg;
            if (nKV == null || nKV.Length != n) { nKV = new float[n]; nGV = new float[n]; nCR = new float[n]; nPR = new float[n]; nTP = new int[n]; nTK = new float[n]; }
            if (eKS == null || eKS.Length != nE) { eKS = new float[nE]; eKC = new float[nE]; eCC = new float[nE]; }
            if (bKB == null || bKB.Length != nB) { bKB = new float[nB]; bKBC = new float[nB]; bCC = new float[nB]; }
            rTAny = false; rPAny = false; rEAny = false; rBAny = false; tpMax = 0;
            for (int i = 0; i < n; i++)
            {
                int r = NR[i];
                nKV[i] = rKV[r]; nGV[i] = rGV[r]; nCR[i] = rCR[r]; nPR[i] = rPR[r]; nTP[i] = rTP[r]; nTK[i] = rTK[r];
                if (rTn[r] > 0.001f) rTAny = true;
                if (rPR[r] > 0f) rPAny = true;
                if (rTP[r] > tpMax) tpMax = rTP[r];
            }
            // an edge between two regions takes the softer of the two
            for (int e = 0; e < nE; e++)
            {
                int a = NR[eA[e]], b = NR[eB[e]];
                eKS[e] = Mathf.Min(rKS[a], rKS[b]); eKC[e] = Mathf.Min(rKC[a], rKC[b]); eCC[e] = Mathf.Min(rCC[a], rCC[b]);
                if (eKS[e] > 0f) rEAny = true;
            }
            for (int e = 0; e < nB; e++)
            {
                int a = NR[bA[e]], b = NR[bB[e]];
                bKB[e] = Mathf.Min(rKB[a], rKB[b]); bKBC[e] = Mathf.Min(rKBC[a], rKBC[b]); bCC[e] = Mathf.Min(rCC[a], rCC[b]);
                if (bKB[e] > 0f) rBAny = true;
            }
            rkVer++;
            return true;
        }

        public string RegionSummary()
        {
            if (nodeReg == null || regCfg == null) return "one region";
            int[] cnt = new int[regCfg.Length];
            for (int i = 0; i < n; i++) cnt[nodeReg[i]]++;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int r = 0; r < cnt.Length; r++)
            {
                if (r > 0) sb.Append(", ");
                sb.Append('\'').Append(regCfg[r].name).Append("' ").Append(cnt[r]);
            }
            return sb.Append(" nodes").ToString();
        }

        // attach weight + leash per node, and the tension weight when TT != null. The same
        // expressions PreStepRange used to evaluate every step (see TablesRef).
        // NR != null: each node's numbers from its region (RegionTables)
        void FillTables(float[] T, float[] R, float[] TT, float mA, float aLo, float maxS, float tension, int[] NR)
        {
            float[] W = wS, LS = localScale; float med = medianScale;
            for (int i = 0; i < n; i++)
            {
                float a1 = mA, a2 = aLo, a3 = maxS, a4 = tension;
                if (NR != null) { int r = NR[i]; a1 = rMA[r]; a2 = rALo[r]; a3 = rMS[r]; a4 = rTn[r]; }
                float glue = 1f - W[i];          // boundary (low paint) = glued
                glue *= glue;
                T[i] = Mathf.Clamp01(Mathf.Max(glue * a1, a2));   // what Vector3.Lerp does first
                R[i] = a3 * leashScale * (0.25f + W[i] * W[i] * 0.75f);
                if (TT != null) TT[i] = (NR == null || a4 > 0.001f) ? Mathf.Clamp01(Mathf.Min(0.95f, a4 * Mathf.Clamp(med / Mathf.Max(LS[i], 1e-5f), 1f, 3f))) : 0f;
            }
        }

        // true when some collider can move a node this step (the tests CollideNode starts with)
        bool AnyPusher(int ncol)
        {
            for (int c = 0; c < ncol; c++)
            {
                if (!colCfg[c].enabled) continue;
                if (!string.IsNullOrEmpty(colCfg[c].mesh))
                {
                    MeshColliderCloud cl = clouds != null && c < clouds.Length ? clouds[c] : null;
                    if (cl != null && cl.nd > 0) return true;
                }
                else if (pcOk != null && c < pcOk.Length && pcOk[c]) return true;
            }
            return false;
        }

        // one collision range: node indices straight (first iteration) or from the contact set
        void CollideRange(int lo, int hi)
        {
            int[] cs = contact; bool first = jColFirst; int nc = jColNcol; float rl = jColRelax; float[] CR = jColCR;
            for (int si = lo; si < hi; si++) { int k = first ? si : cs[si]; CollideNode(k, nc, CR != null ? CR[k] : rl); }
        }

        // [0, n): integrate node i, then iteration 0's attach on it. [n, n + edges): edge rest
        // lengths (+ caps). The rest: bend rest lengths. Every index writes only its own slots,
        // so where the pool cuts the range changes nothing. Per component, the same operations
        // and roundings as IntegrateRef / AttachRef / RestRef.
        void PreStepRange(int lo, int hi)
        {
            int nn = n, nE = eA.Length;
            Vector3[] P = pos, PV = prev, B = jBaked; int[] IX = idx;
            int i1 = hi < nn ? hi : nn;
            if (lo < i1)
            {
                float[] W = wS, AT = atT, AR = atR; Vector3[] TB = tnBase;
                float[] KV = jKV, GV = jGV;
                int[] TA = tAnc; float[] TK = jTK; float tetK = jTetK;
                float keepV = jKeepV, grav = jGrav, sdt = jSdt;
                float downX = jDown.x, downY = jDown.y, downZ = jDown.z;
                bool tens = jTens;
                for (int i = lo; i < i1; i++)
                {
                    // verlet integration
                    float xx = P[i].x, xy = P[i].y, xz = P[i].z;
                    float vx = xx - PV[i].x, vy = xy - PV[i].y, vz = xz - PV[i].z;
                    float kv = KV != null ? KV[i] : keepV;
                    vx = vx * kv; vy = vy * kv; vz = vz * kv;
                    float vm = (float)System.Math.Sqrt(vx * vx + vy * vy + vz * vz);
                    if (vm > 0.05f) { float vs = 0.05f / vm; vx = vx * vs; vy = vy * vs; vz = vz * vs; }   // oscillation guard
                    PV[i] = P[i];
                    float gs = (GV != null ? GV[i] : grav) * sdt * sdt * W[i];
                    float lx = downX * gs, ly = downY * gs, lz = downZ * gs;
                    float sx = xx + vx, sy = xy + vy, sz = xz + vz;
                    float px = sx + lx, py = sy + ly, pz = sz + lz;
                    // iteration 0's attach (glue near the paint boundary + leash), weight and
                    // leash from the tables
                    int bi = IX[i];
                    float bx = B[bi].x, by = B[bi].y, bz = B[bi].z;
                    float t = AT[i], R = AR[i];
                    px = px + (bx - px) * t; py = py + (by - py) * t; pz = pz + (bz - pz) * t;
                    float ex = px - bx, ey = py - by, ez = pz - bz;
                    float dm = (float)System.Math.Sqrt(ex * ex + ey * ey + ez * ez);
                    if (dm > R) { float rs = R / dm; float mx = ex * rs, my = ey * rs, mz = ez * rs; px = bx + mx; py = by + my; pz = bz + mz; }
                    int ta = TA != null ? TA[i] : -1;
                    float tk = ta < 0 ? 0f : (TK != null ? TK[i] : tetK);
                    if (tk > 0f)
                    {
                        int ai = IX[ta];
                        float ax = B[ai].x, ay = B[ai].y, az = B[ai].z;
                        float rx = bx - ax, ry = by - ay, rz = bz - az;
                        float rl = (float)System.Math.Sqrt(rx * rx + ry * ry + rz * rz) * tk;
                        float ux = px - ax, uy = py - ay, uz = pz - az;
                        float ul = (float)System.Math.Sqrt(ux * ux + uy * uy + uz * uz);
                        if (ul > rl) { float us = rl / ul; float mx = ux * us, my = uy * us, mz = uz * us; px = ax + mx; py = ay + my; pz = az + mz; }
                    }
                    P[i] = new Vector3(px, py, pz);
                    if (tens) TB[i] = B[bi];
                }
            }
            int e0 = (lo > nn ? lo : nn) - nn, e1 = (hi < nn + nE ? hi : nn + nE) - nn;
            if (e0 < e1)
            {
                float[] RE = restE, EC = edgeCap; int[] EA = eA, EB = eB;
                bool cap = jCap; float corrCap = jCorrCap; float[] ECC = jECC;
                for (int e = e0; e < e1; e++)
                {
                    int va = IX[EA[e]], vb = IX[EB[e]];
                    float dx = B[va].x - B[vb].x, dy = B[va].y - B[vb].y, dz = B[va].z - B[vb].z;
                    float L = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    RE[e] = L;
                    // Mathf.Min(corrCap, Mathf.Max(L * 0.75f, 0.001f)) written out (EdgeCapRef)
                    if (cap) { float cc = ECC != null ? ECC[e] : corrCap; float m = L * 0.75f; float mx = m > 0.001f ? m : 0.001f; EC[e] = cc < mx ? cc : mx; }
                }
            }
            int b0 = (lo > nn + nE ? lo : nn + nE) - nn - nE, b1 = hi - nn - nE;
            if (b0 < b1)
            {
                float[] RB = restB; int[] BA = bA, BB = bB;
                for (int e = b0; e < b1; e++)
                {
                    int va = IX[BA[e]], vb = IX[BB[e]];
                    float dx = B[va].x - B[vb].x, dy = B[va].y - B[vb].y, dz = B[va].z - B[vb].z;
                    RB[e] = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                }
            }
        }

        // iterations after the first: the same attach, weight and leash from the tables
        // FillTables filled (they only depend on the paint and the sliders)
        void AttachRange(int lo, int hi)
        {
            Vector3[] P = pos, B = jBaked; int[] IX = idx; float[] AT = atT, AR = atR;
            int[] TA = tAnc; float[] TK = jTK; float tetK = jTetK;
            for (int i = lo; i < hi; i++)
            {
                int bi = IX[i];
                float bx = B[bi].x, by = B[bi].y, bz = B[bi].z;
                float t = AT[i], R = AR[i];
                float qx = P[i].x, qy = P[i].y, qz = P[i].z;
                float px = qx + (bx - qx) * t, py = qy + (by - qy) * t, pz = qz + (bz - qz) * t;
                float ex = px - bx, ey = py - by, ez = pz - bz;
                float dm = (float)System.Math.Sqrt(ex * ex + ey * ey + ez * ez);
                if (dm > R) { float rs = R / dm; float mx = ex * rs, my = ey * rs, mz = ez * rs; px = bx + mx; py = by + my; pz = bz + mz; }
                int ta = TA != null ? TA[i] : -1;
                float tk = ta < 0 ? 0f : (TK != null ? TK[i] : tetK);
                if (tk > 0f)
                {
                    int ai = IX[ta];
                    float ax = B[ai].x, ay = B[ai].y, az = B[ai].z;
                    float rx = bx - ax, ry = by - ay, rz = bz - az;
                    float rl = (float)System.Math.Sqrt(rx * rx + ry * ry + rz * rz) * tk;
                    float ux = px - ax, uy = py - ay, uz = pz - az;
                    float ul = (float)System.Math.Sqrt(ux * ux + uy * uy + uz * uz);
                    if (ul > rl) { float us = rl / ul; float mx = ux * us, my = uy * us, mz = uz * us; px = ax + mx; py = ay + my; pz = az + mz; }
                }
                P[i] = new Vector3(px, py, pz);
            }
        }

        // Nearest held node for every free node, by distance along the surface (Dijkstra
        // over the node graph from every held node at once). Held = smoothed paint under
        // 0.5; a region painted strong all over holds its weakest-painted nodes instead.
        void BuildTethers(Vector3[] mvp)
        {
            tAnc = new int[n];
            float lo = float.MaxValue;
            for (int i = 0; i < n; i++) if (wS[i] < lo) lo = wS[i];
            float cut = lo < 0.5f ? 0.5f : lo + 0.05f;
            float[] dist = new float[n];
            bool[] done = new bool[n];
            SortedSet<KeyValuePair<float, int>> open = new SortedSet<KeyValuePair<float, int>>(new DistOrder());
            tetherAnchors = 0;
            for (int i = 0; i < n; i++)
            {
                if (wS[i] < cut) { tAnc[i] = i; dist[i] = 0f; open.Add(new KeyValuePair<float, int>(0f, i)); tetherAnchors++; }
                else { tAnc[i] = -1; dist[i] = float.MaxValue; }
            }
            while (open.Count > 0)
            {
                KeyValuePair<float, int> top = open.Min; open.Remove(top);
                int x = top.Value;
                if (done[x]) continue;
                done[x] = true;
                int[] nb = nbr[x];
                for (int j = 0; j < nb.Length; j++)
                {
                    int y = nb[j];
                    if (done[y]) continue;
                    float dy = dist[x] + (mvp[idx[x]] - mvp[idx[y]]).magnitude;
                    if (dy < dist[y]) { dist[y] = dy; tAnc[y] = tAnc[x]; open.Add(new KeyValuePair<float, int>(dy, y)); }
                }
            }
            // held nodes and nodes no held node reaches get no tether
            for (int i = 0; i < n; i++) if (tAnc[i] == i) tAnc[i] = -1;
        }

        sealed class DistOrder : IComparer<KeyValuePair<float, int>>
        {
            public int Compare(KeyValuePair<float, int> a, KeyValuePair<float, int> b)
            {
                int c = a.Key.CompareTo(b.Key);
                return c != 0 ? c : a.Value.CompareTo(b.Value);
            }
        }

        // ---- exact self-check of the hand-written loops against the Vector3 originals ----
        static int ckCounter;
        Vector3[] ckPos; static int ckRuns, ckBad; static bool ckLogged;
        void CkBegin()
        {
            if (ckPos == null || ckPos.Length != n) ckPos = new Vector3[n];
            System.Array.Copy(pos, ckPos, n);
        }
        void CkEnd(string what)
        {
            int bad = 0, first = -1;
            for (int i = 0; i < n; i++)
                if (!(pos[i].x == ckPos[i].x && pos[i].y == ckPos[i].y && pos[i].z == ckPos[i].z)) { bad++; if (first < 0) first = i; }
            ckRuns++; ckBad += bad;
            if (bad > 0 || !ckLogged)
            {
                ckLogged = true;
                // logged later by the main thread: this may run on the solve worker
                CkPost("[JelloSim] self-check " + what + ": " + n + " nodes, " + bad + " differ from the Vector3 original"
                    + (first >= 0 ? " (first " + first + ": fast " + pos[first].ToString("F7") + " ref " + ckPos[first].ToString("F7") + ")" : "")
                    + "  [checks " + ckRuns + ", differing so far " + ckBad + "]");
            }
        }
        static volatile string ckPending;
        public static string TakeLog() { string m = ckPending; ckPending = null; return m; }
        static void CkPost(string m) { string prev = ckPending; ckPending = prev != null ? prev + "\n" + m : m; }

        static int ckFwCounter;
        Vector3[] ckOff;

        void CkCompare(Vector3[] fast, Vector3[] refArr, string what)
        {
            int bad = 0, first = -1;
            for (int i = 0; i < n; i++)
                if (!(fast[i].x == refArr[i].x && fast[i].y == refArr[i].y && fast[i].z == refArr[i].z)) { bad++; if (first < 0) first = i; }
            ckRuns++; ckBad += bad;
            if (bad > 0 || !ckFwLogged)
            {
                ckFwLogged = true;
                CkPost("[JelloSim] self-check " + what + ": " + n + " nodes, " + bad + " differ from the Vector3 original"
                    + (first >= 0 ? " (first " + first + ": fast " + fast[first].ToString("F7") + " ref " + refArr[first].ToString("F7") + ")" : "")
                    + "  [checks " + ckRuns + ", differing so far " + ckBad + "]");
            }
        }
        static bool ckFwLogged;

        // FieldAndWrite's polish + Taubin passes exactly as originally written
        void SmoothRef(Vector3[] A, int tp, int[] TPN)
        {
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i]; if (nb.Length == 0) continue;
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += A[nb[j]];
                    A[i] = Vector3.Lerp(A[i], avg / nb.Length, 0.35f);
                }
            for (int pass2 = 0; pass2 < tp; pass2++)
            {
                float lam = (pass2 & 1) == 0 ? 0.5f : -0.53f;
                for (int i = 0; i < n; i++)
                {
                    if (TPN != null && pass2 >= TPN[i]) continue;
                    int[] nb = nbr[i];
                    if (nb.Length < 2) continue;
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += A[nb[j]];
                    avg /= nb.Length;
                    A[i] += (avg - A[i]) * lam;
                }
            }
        }

        // the original loops, verbatim, on an array of their own
        void EdgesRef(Vector3[] P, float kStretch, float compressK, float corrCap, float[] KS, float[] KC, float[] CC)
        {
            for (int e = 0; e < eA.Length; e++)
            {
                if (KS != null && KS[e] == 0f) continue;
                int a = eA[e], b2 = eB[e];
                Vector3 d = P[a] - P[b2];
                float L = d.magnitude;
                if (L < 1e-7f) continue;
                float diff = L - restE[e];
                float k1 = KS != null ? (diff > 0f ? KS[e] : KC[e]) : (diff > 0f ? kStretch : kStretch * compressK);
                Vector3 c = d * (diff / L * 0.5f * k1);
                float cl = c.magnitude;
                float capE = Mathf.Min(CC != null ? CC[e] : corrCap, Mathf.Max(restE[e] * 0.75f, 0.001f));
                if (cl > capE) c *= capE / cl;
                P[a] -= c; P[b2] += c;
            }
        }

        void BendRef(Vector3[] P, float kBend, float compressK, float corrCap, float[] KB, float[] KBC, float[] BCC)
        {
            for (int e = 0; e < bA.Length; e++)
            {
                if (KB != null && KB[e] == 0f) continue;
                int a = bA[e], b2 = bB[e];
                Vector3 d = P[a] - P[b2];
                float L = d.magnitude;
                if (L < 1e-7f) continue;
                float diffB = L - restB[e];
                float kb1 = KB != null ? (diffB > 0f ? KB[e] : KBC[e]) : (diffB > 0f ? kBend : kBend * Mathf.Min(1f, compressK * 2f));
                Vector3 c = d * (diffB / L * 0.5f * kb1);
                float cl = c.magnitude;
                float bc = KB != null ? BCC[e] : corrCap;
                if (cl > bc) c *= bc / cl;
                P[a] -= c; P[b2] += c;
            }
        }

        void TensionRef(Vector3[] P, Vector3[] baked, float tension, int[] NR)
        {
            for (int i = 0; i < n; i++)
            {
                int[] nb = nbr[i];
                if (nb.Length < 2) continue;
                Vector3 avgOff = Vector3.zero;
                for (int j = 0; j < nb.Length; j++) avgOff += P[nb[j]] - baked[idx[nb[j]]];
                avgOff /= nb.Length;
                float tn = NR != null ? rTn[NR[i]] : tension;
                float tAdapt = (NR == null || tn > 0.001f) ? Mathf.Min(0.95f, tn * Mathf.Clamp(medianScale / Mathf.Max(localScale[i], 1e-5f), 1f, 3f)) : 0f;
                P[i] = Vector3.Lerp(P[i], baked[idx[i]] + avgOff, tAdapt);
            }
        }

        void IntegrateRef(Vector3[] P, Vector3[] PV, float keepV, float grav, float sdt, Vector3 localDown, float[] KV, float[] GV)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 x = P[i];
                Vector3 v = (x - PV[i]) * (KV != null ? KV[i] : keepV);
                float vm = v.magnitude;
                if (vm > 0.05f) v *= 0.05f / vm;   // oscillation guard
                PV[i] = x;
                P[i] = x + v + localDown * ((GV != null ? GV[i] : grav) * sdt * sdt * wS[i]);
            }
        }

        void AttachRef(Vector3[] P, Vector3[] baked, float attach, float maxS, int[] NR, bool per)
        {
            float tetK = TetherK(cfg.xTether);
            for (int i = 0; i < n; i++)
            {
                float at = NR != null ? rAt[NR[i]] : attach, ms = NR != null ? rMS[NR[i]] : maxS;
                Vector3 b = baked[idx[i]];
                float glue = 1f - wS[i];          // boundary (low paint) = glued
                glue *= glue;
                P[i] = Vector3.Lerp(P[i], b, Mathf.Max(glue * Mathf.Max(at, 0.3f), at * 0.01f));
                Vector3 d = P[i] - b;
                // leash: tight at the boundary, effectively infinite in the interior
                float R = ms * leashScale * (0.25f + wS[i] * wS[i] * 0.75f);   // Max stretch at full paint, a quarter of it at the held edge
                float dm = d.magnitude;
                if (dm > R) P[i] = b + d * (R / dm);
                int ta = tAnc != null ? tAnc[i] : -1;
                float tk = ta < 0 ? 0f : (per ? rTK[NR[i]] : tetK);
                if (tk > 0f)
                {
                    Vector3 a = baked[idx[ta]];
                    float rl = (b - a).magnitude * tk;
                    Vector3 q = P[i] - a;
                    float ql = q.magnitude;
                    if (ql > rl) P[i] = a + q * (rl / ql);
                }
            }
        }

        void RestRef(Vector3[] baked, float[] rE, float[] rB)
        {
            for (int e = 0; e < eA.Length; e++) rE[e] = (baked[idx[eA[e]]] - baked[idx[eB[e]]]).magnitude;
            for (int e = 0; e < bA.Length; e++) rB[e] = (baked[idx[bA[e]]] - baked[idx[bB[e]]]).magnitude;
        }

        // the attach weight + leash and tension weight as PreStepRange computed them every
        // step, from that step's slider values
        void TablesRef(float attach, float maxS, float tension, bool tens, float[] T, float[] R, float[] TT, int[] NR)
        {
            for (int i = 0; i < n; i++)
            {
                float at = attach, ms = maxS, tn = tension;
                if (NR != null) { int r = NR[i]; at = rAt[r]; ms = rMS[r]; tn = rTn[r]; }
                float mA = Mathf.Max(at, 0.3f), aLo = at * 0.01f;
                float glue = 1f - wS[i];
                glue *= glue;
                T[i] = Mathf.Clamp01(Mathf.Max(glue * mA, aLo));
                R[i] = ms * leashScale * (0.25f + wS[i] * wS[i] * 0.75f);
                if (tens) TT[i] = (NR == null || tn > 0.001f) ? Mathf.Clamp01(Mathf.Min(0.95f, tn * Mathf.Clamp(medianScale / Mathf.Max(localScale[i], 1e-5f), 1f, 3f))) : 0f;
            }
        }

        // the edge correction cap as PreStepRange computed it
        void EdgeCapRef(float corrCap, float[] EC, float[] CC)
        {
            for (int e = 0; e < eA.Length; e++) EC[e] = Mathf.Min(CC != null ? CC[e] : corrCap, Mathf.Max(restE[e] * 0.75f, 0.001f));
        }

        // the collision pass as it was dispatched (a new closure every iteration, pooled from
        // 256 nodes), on copies of pos and rawPen
        void CollideRef(Vector3[] P, float[] RP, int scanCount, bool firstIt, int[] cset, int ncol, float relaxIt, float[] CR)
        {
            SoftBodySuite.Field.ParallelLoop.For(scanCount, 256, delegate (int lo, int hi)
            {
                for (int si = lo; si < hi; si++) { int k = firstIt ? si : cset[si]; CollideNodeRef(P, RP, k, ncol, CR != null ? CR[k] : relaxIt); }
            });
        }

        // CollideNode on given arrays
        void CollideNodeRef(Vector3[] P, float[] RP, int i, int ncol, float relax)
        {
            RP[i] = 0f;
            for (int c = 0; c < ncol; c++)
            {
                if (!colCfg[c].enabled) continue;
                if (!string.IsNullOrEmpty(colCfg[c].mesh))
                {
                    MeshColliderCloud cl = clouds != null && c < clouds.Length ? clouds[c] : null;
                    if (cl == null) continue;
                    Vector3 push;
                    if (cl.TryPushPlanar(P[i], -0.003f, out push))
                    {
                        P[i] += push * relax;
                        if (push.magnitude > RP[i]) RP[i] = push.magnitude;
                    }
                }
                else
                {
                    if (pcOk == null || c >= pcOk.Length || !pcOk[c]) continue;
                    float rad = pcR[c];
                    Vector3 cp = pcSeg[c] ? ClosestOnSegment(pcA[c], pcB[c], P[i]) : pcA[c];
                    Vector3 dd = P[i] - cp; float dist = dd.magnitude;
                    if (dist < rad && dist > 1e-6f)
                    { P[i] += dd / dist * (rad - dist); if (rad - dist > RP[i]) RP[i] = rad - dist; }
                }
            }
        }

        void NormalsRef(Vector3[] normals, Vector3[] NS)
        {
            for (int i = 0; i < n; i++) NS[i] = normals[idx[i]];
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i]; if (nb.Length == 0) continue;
                    Vector3 acc = NS[i];
                    for (int j = 0; j < nb.Length; j++) acc += NS[nb[j]];
                    float am = acc.magnitude;
                    if (am > 1e-6f) NS[i] = acc / am;
                }
        }

        void PressureRef(Vector3[] P, Vector3[] baked, Vector3[] normals, Vector3[] NS, float[] PR)
        {
            float sunk = 0f; int cnt = 0;
            for (int i = 0; i < n; i++)
            {
                float dv = Vector3.Dot(P[i] - baked[idx[i]], normals[idx[i]]);
                if (dv < 0f) { sunk -= dv; cnt++; }
            }
            if (cnt > 0 && n > cnt)
            {
                float lift = PR != null ? 0f : Mathf.Min(sunk / (n - cnt) * Mathf.Clamp(cfg.xPressure, 0f, 2f), 0.02f);
                for (int i = 0; i < n; i++)
                    if (rawPen[i] <= 0f) P[i] += NS[i] * ((PR != null ? Mathf.Min(sunk / (n - cnt) * PR[i], 0.02f) : lift) * wS[i]);
            }
        }

        // FieldAndWrite's offsets and write-back exactly as originally written
        bool OffsetsRef(Vector3[] baked, Vector3[] O)
        {
            bool blewUp = false;
            for (int i = 0; i < n; i++)
            {
                Vector3 off = pos[i] - baked[idx[i]];
                float om = off.sqrMagnitude;
                if (float.IsNaN(om) || om > 1f) { off = Vector3.zero; blewUp = true; }
                O[i] = off;
            }
            return blewUp;
        }

        void WriteBackRef(Vector3[] O, Vector3[] disp)
        {
            for (int v = 0; v < wbVert.Length; v++)
            {
                Vector3 off = Vector3.zero;
                for (int k = wbOff[v]; k < wbOff[v + 1]; k++)
                    off += O[wbNode[k]] * wbW[k];
                int vi2 = wbVert[v];
                if (vi2 < disp.Length) disp[vi2] += off;
            }
        }

        // ---- self-check of the per-component loops: totals per check over one call ----
        const int P2Integrate = 0, P2Rest = 1, P2Attach = 2, P2Edges = 3, P2Tension = 4,
            P2Normals = 5, P2Pressure = 6, P2StepEnd = 7, P2Offsets = 7, P2WriteBack = 8, P2Count = 9;
        static readonly string[] p2Names = { "jello integrate+attach", "jello rest", "jello attach", "jello edges",
            "jello tension", "jello normals", "jello pressure", "jello offsets", "jello write-back" };
        static int p2Runs, p2FwRuns;
        int[] p2Bad, p2Tot; float[] p2Max; bool[] p2Seen;
        Vector3[] ckPos2, ckPrev2, ckNs, ckOffs2, ckDisp; float[] ckRE, ckRB;

        // the pass3 checks keep their totals in the same arrays, after the pass2 slots
        const int P3Tables = P2Count, P3Tension = P2Count + 1, P3Collide = P2Count + 2, P3Count = P2Count + 3;
        static readonly string[] p3Names = { "jello tables", "jello tension", "jello collide" };
        static int p3Runs;
        Vector3[] ckPos3; float[] ckPen3, ckAT3, ckAR3, ckTT3, ckEC3;

        void P3Arrays()
        {
            if (ckPos3 == null || ckPos3.Length != n)
            { ckPos3 = new Vector3[n]; ckPen3 = new float[n]; ckAT3 = new float[n]; ckAR3 = new float[n]; ckTT3 = new float[n]; }
            if (ckEC3 == null || ckEC3.Length != eA.Length) ckEC3 = new float[eA.Length];
        }

        void P3End(bool onMain)
        {
            for (int id = P3Tables; id < P3Count; id++)
            {
                if (!p2Seen[id]) continue;
                string m = "[SoftBody] pass3 check '" + p3Names[id - P3Tables] + "': " + p2Bad[id] + " of " + p2Tot[id]
                    + " differ (largest " + p2Max[id].ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
                // on the solve worker: the main thread logs it later (TakeLog)
                if (onMain) SoftBodySuite.Field.FieldDiag.Check(m); else CkPost(m);
            }
        }

        void P2Begin(int from, int to)
        {
            if (p2Bad == null) { p2Bad = new int[P3Count]; p2Tot = new int[P3Count]; p2Max = new float[P3Count]; p2Seen = new bool[P3Count]; }
            for (int id = from; id < to; id++) { p2Bad[id] = 0; p2Tot[id] = 0; p2Max[id] = 0f; p2Seen[id] = false; }
        }

        void P2Arrays()
        {
            if (ckPos2 == null || ckPos2.Length != n)
            { ckPos2 = new Vector3[n]; ckPrev2 = new Vector3[n]; ckNs = new Vector3[n]; ckOffs2 = new Vector3[n]; }
            if (ckRE == null || ckRE.Length != eA.Length) ckRE = new float[eA.Length];
            if (ckRB == null || ckRB.Length != bA.Length) ckRB = new float[bA.Length];
        }

        // 0 when equal by float == (so -0 equals +0) or both NaN, else how far apart
        static float P2Diff(float a, float b)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return 0f;
            float d = System.Math.Abs(a - b);
            if (float.IsNaN(d)) return float.PositiveInfinity;
            return d > 0f ? d : float.Epsilon;
        }

        void P2Acc(int id, Vector3[] fast, Vector3[] refArr, int count)
        {
            int bad = 0; float big = p2Max[id];
            for (int i = 0; i < count; i++)
            {
                float d = P2Diff(fast[i].x, refArr[i].x);
                float dy = P2Diff(fast[i].y, refArr[i].y); if (dy > d) d = dy;
                float dz = P2Diff(fast[i].z, refArr[i].z); if (dz > d) d = dz;
                if (d > 0f) { bad++; if (d > big) big = d; }
            }
            p2Bad[id] += bad; p2Tot[id] += count; p2Max[id] = big; p2Seen[id] = true;
        }

        void P2AccF(int id, float[] fast, float[] refArr, int count)
        {
            int bad = 0; float big = p2Max[id];
            for (int i = 0; i < count; i++)
            {
                float d = P2Diff(fast[i], refArr[i]);
                if (d > 0f) { bad++; if (d > big) big = d; }
            }
            p2Bad[id] += bad; p2Tot[id] += count; p2Max[id] = big; p2Seen[id] = true;
        }

        void P2End(int from, int to, bool onMain)
        {
            for (int id = from; id < to; id++)
            {
                if (!p2Seen[id]) continue;
                string m = "[SoftBody] pass2 check '" + p2Names[id] + "': " + p2Bad[id] + " of " + p2Tot[id]
                    + " differ (largest " + p2Max[id].ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
                // on the solve worker: the main thread logs it later (TakeLog)
                if (onMain) SoftBodySuite.Field.FieldDiag.Check(m); else CkPost(m);
            }
        }

        void MarkDyn()
        {
            tPress += DynLap();
            SoftBodySuite.Field.FieldDiag.Mark("dyn.normals", tNrm);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.integrate", tInteg);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.rest", tRest);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.attach", tAttach);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.edges", tEdge);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.bend", tBend);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.tension", tTens);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.collide", tCol);
            SoftBodySuite.Field.FieldDiag.Mark("dyn.pressure", tPress);
        }

        // main-thread half of a step that will run on a worker: resolve the bone colliders
        public void PrepareStep(Transform proxy)
        {
            int ncol = colCfg != null ? colCfg.Length : 0;
            if (!skipCollision) PrepareColliders(ncol, proxy);
        }

        // Bone colliders, resolved to proxy space once per step on the main thread (the
        // serial scan re-read the same transforms for every node). Plain arrays after this,
        // so the per-node collision below can run on worker threads.
        Vector3[] pcA, pcB; float[] pcR; bool[] pcSeg, pcOk;
        void PrepareColliders(int ncol, Transform proxy)
        {
            if (pcA == null || pcA.Length < ncol)
            { pcA = new Vector3[ncol]; pcB = new Vector3[ncol]; pcR = new float[ncol]; pcSeg = new bool[ncol]; pcOk = new bool[ncol]; }
            bool handsOut = Handoff.HandsOut;
            for (int c = 0; c < ncol; c++)
            {
                pcOk[c] = false;
                if (!colCfg[c].enabled || !string.IsNullOrEmpty(colCfg[c].mesh)) continue;
                Transform ct = colTr != null ? colTr[c] : null;
                if (ct == null || proxy == null || (handsOut && Handoff.IsHandBone(ct))) continue;
                pcA[c] = proxy.InverseTransformPoint(ct.position);
                pcR[c] = colCfg[c].radius / Mathf.Max(0.0001f, proxy.lossyScale.x);
                pcSeg[c] = colCfg[c].length > 0f;
                if (pcSeg[c]) pcB[c] = proxy.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length);
                pcOk[c] = true;
            }
        }

        // one node against every collider; touches only pos[i] and rawPen[i]
        void CollideNode(int i, int ncol, float relax)
        {
            rawPen[i] = 0f;
            for (int c = 0; c < ncol; c++)
            {
                if (!colCfg[c].enabled) continue;
                if (!string.IsNullOrEmpty(colCfg[c].mesh))
                {
                    MeshColliderCloud cl = clouds != null && c < clouds.Length ? clouds[c] : null;
                    if (cl == null) continue;
                    Vector3 push;
                    if (cl.TryPushPlanar(pos[i], -0.003f, out push))   // tuck UNDER the glove surface: skin AT the surface renders grazing slivers
                    {
                        pos[i] += push * relax;
                        if (push.magnitude > rawPen[i]) rawPen[i] = push.magnitude;
                    }
                }
                else
                {
                    if (pcOk == null || c >= pcOk.Length || !pcOk[c]) continue;
                    float rad = pcR[c];
                    Vector3 cp = pcSeg[c] ? ClosestOnSegment(pcA[c], pcB[c], pos[i]) : pcA[c];
                    Vector3 dd = pos[i] - cp; float dist = dd.magnitude;
                    if (dist < rad && dist > 1e-6f)
                    { pos[i] += dd / dist * (rad - dist); if (rad - dist > rawPen[i]) rawPen[i] = rad - dist; }
                }
            }
        }

        public void FieldAndWrite(Vector3[] baked, Vector3[] normals, Vector3[] disp, float dt, List<SquishSim> others, Transform proxy)
        {
            if (n == 0 || !primed) return;
            bool blewUp = false;
            if (outOffs == null || outOffs.Length != n) outOffs = new Vector3[n];
            int fwTick = System.Threading.Interlocked.Increment(ref ckFwCounter) % 600;
            // checks of the offsets and write-back loops, first 8 check frames only
            bool ckf2 = fwTick == 43 && System.Threading.Interlocked.Increment(ref p2FwRuns) <= 8;
            if (ckf2) P2Begin(P2Offsets, P2Count);
            // (per component, same operations and roundings as OffsetsRef)
            Vector3[] O = outOffs, P = pos; int[] IX = idx;
            for (int i = 0; i < n; i++)
            {
                int bi = IX[i];
                float ox = P[i].x - baked[bi].x, oy = P[i].y - baked[bi].y, oz = P[i].z - baked[bi].z;
                float om = ox * ox + oy * oy + oz * oz;
                if (float.IsNaN(om) || om > 1f) { ox = 0f; oy = 0f; oz = 0f; blewUp = true; }
                O[i] = new Vector3(ox, oy, oz);
            }
            if (ckf2)
            {
                P2Arrays();
                bool refBlew = OffsetsRef(baked, ckOffs2);
                P2Acc(P2Offsets, O, ckOffs2, n);
                p2Tot[P2Offsets]++;   // the reset flag counts as one more value
                if (refBlew != blewUp) { p2Bad[P2Offsets]++; p2Max[P2Offsets] = float.PositiveInfinity; }
            }
            // cosmetic vertex-scale polish (shard law: the written field must be smooth)
            // (written out per component, same operations and roundings as the Vector3
            // version - see StepDynamics)
            int[] TPN = perLive ? nTP : null;   // per-node pass counts (RegionTables)
            int tpCk = TPN != null ? tpMax : Mathf.Clamp(Mathf.RoundToInt(cfg.xSmoothPasses), 0, 100);
            bool ckf = fwTick == 43 && ckRuns < 24;
            if (ckf)
            {
                if (ckOff == null || ckOff.Length != n) ckOff = new Vector3[n];
                System.Array.Copy(O, ckOff, n);
                SmoothRef(ckOff, tpCk, TPN);
            }
            int[] NS2 = nbS, NI2 = nbI, OD2 = nodeOrd;   // flat lists, nodes in depth order (see BuildSchedule)
            for (int pass = 0; pass < 2; pass++)
                for (int k = 0; k < n; k++)
                {
                    int i = OD2[k];
                    int j0 = NS2[i], j1 = NS2[i + 1]; if (j1 == j0) continue;
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = j0; j < j1; j++) { int q = NI2[j]; ax = ax + O[q].x; ay = ay + O[q].y; az = az + O[q].z; }
                    float dn = j1 - j0;
                    float bx = ax / dn, by = ay / dn, bz = az / dn;
                    float ox = O[i].x, oy = O[i].y, oz = O[i].z;
                    O[i] = new Vector3(ox + (bx - ox) * 0.35f, oy + (by - oy) * 0.35f, oz + (bz - oz) * 0.35f);
                }
            // Taubin smoothing (alternating +0.5 / -0.53 passes): removes PEAKS from the
            // deformation field while preserving the overall shape (shrink-free): the
            // heavy-duty output filter for troubleshooting
            int tp = TPN != null ? tpMax : Mathf.Clamp(Mathf.RoundToInt(cfg.xSmoothPasses), 0, 100);
            for (int pass2 = 0; pass2 < tp; pass2++)
            {
                float lam = (pass2 & 1) == 0 ? 0.5f : -0.53f;
                for (int k = 0; k < n; k++)
                {
                    int i = OD2[k];
                    if (TPN != null && pass2 >= TPN[i]) continue;
                    int j0 = NS2[i], j1 = NS2[i + 1];
                    if (j1 - j0 < 2) continue;
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = j0; j < j1; j++) { int q = NI2[j]; ax = ax + O[q].x; ay = ay + O[q].y; az = az + O[q].z; }
                    float dn = j1 - j0;
                    ax = ax / dn; ay = ay / dn; az = az / dn;
                    float ox = O[i].x, oy = O[i].y, oz = O[i].z;
                    float dx = ax - ox, dy = ay - oy, dz = az - oz;
                    float sx = dx * lam, sy = dy * lam, sz = dz * lam;
                    O[i] = new Vector3(ox + sx, oy + sy, oz + sz);
                }
            }
            if (ckf) CkCompare(O, ckOff, "output smoothing");
            if (ckf2)
            {
                if (ckDisp == null || ckDisp.Length != disp.Length) ckDisp = new Vector3[disp.Length];
                System.Array.Copy(disp, ckDisp, disp.Length);
                WriteBackRef(O, ckDisp);
            }
            // (per component, same operations and roundings as WriteBackRef)
            int[] WV = wbVert, WO = wbOff, WN = wbNode; float[] WW = wbW;
            for (int v = 0; v < WV.Length; v++)
            {
                int vi2 = WV[v];
                if (vi2 >= disp.Length) continue;
                float ox = 0f, oy = 0f, oz = 0f;
                for (int k = WO[v]; k < WO[v + 1]; k++)
                {
                    int q = WN[k]; float wk = WW[k];
                    float mx = O[q].x * wk, my = O[q].y * wk, mz = O[q].z * wk;
                    ox = ox + mx; oy = oy + my; oz = oz + mz;
                }
                disp[vi2] = new Vector3(disp[vi2].x + ox, disp[vi2].y + oy, disp[vi2].z + oz);
            }
            if (ckf2) { P2Acc(P2WriteBack, disp, ckDisp, disp.Length); P2End(P2Offsets, P2Count, proxy != null); }
            if (blewUp)
            {
                // may run on the solve worker: the main thread logs it (TakeLog)
                CkPost("[Jello] region '" + cfg.name + "' destabilised (NaN/huge offset), state reset");
                ResetState();
            }
        }

        public void DumpCsv(System.Text.StringBuilder sb)
        {
            for (int i = 0; i < n; i++)
                sb.Append(idx[i]).Append(',').Append(w[i].ToString("0.000")).Append(',')
                  .Append((primed ? (pos[i] - prev[i]).magnitude : 0f).ToString("0.0000")).Append(',')
                  .Append((rawPen != null ? rawPen[i] : 0f).ToString("0.0000")).Append(",0,0\n");
        }

        static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = Vector3.Dot(p - a, ab) / Mathf.Max(1e-8f, ab.sqrMagnitude);
            return a + ab * Mathf.Clamp01(t);
        }

        public void ResetState() { primed = false; }
    }
}
