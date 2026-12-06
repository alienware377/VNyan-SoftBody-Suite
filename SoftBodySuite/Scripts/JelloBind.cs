using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    using SquishRegion = SoftBodySuite.JelloRegion;

    // =====================================================================
    // FOLLOWER BIND
    // Binding a garment to the body used to run in one go on the main thread: bake, weld,
    // search every vert against the body, fill gaps, build the wrap, islands, skin guard, seam
    // field. A big garment took seconds and nothing drew meanwhile. The work now splits in
    // three:
    //   1. on the main thread, the parts that need Unity (bake, bone lists, snapshot of the
    //      body arrays the bind reads), a few milliseconds
    //   2. BindCompute over that snapshot, on a background thread (no Unity calls in it)
    //   3. on the main thread again, the parts that make objects (display mesh, the follower's
    //      game object, the logs)
    // One garment is in flight at a time. The numbers it makes are the ones the old code
    // made: BindComputeRef (BindRef.cs) is that code, and the first binds of a session run both
    // and report any difference.
    // =====================================================================
    public partial class MeshProxy
    {
        // false = bind inline on the main thread, as before (tests and benches)
        public static bool BindAsync = true;
        // the full self-check against BindComputeRef: how many binds of a session run it
        public static int BindFullChecks = 2;
        static int bindFullDone;

        // the skin guard's grid over the body as it stood when it was made
        sealed class GuardState
        {
            public BindGrid grid; public Vector3[] pts; public int[] tris; public float t;
            public RemeshCage.TriGrid refGrid;     // the plain grid over the same points (checks only)
        }

        sealed class BindJob
        {
            public int gen; public int epoch;
            public SkinnedMeshRenderer r; public string name; public Mesh bk; public SkinCheck rSkin;
            public Transform rt;
            public volatile bool done; public volatile bool cancelled; public System.Exception error;
            public bool whole, haveN, diagThis, haveSettings, followDiag;
            public bool fullCheck;                 // also run BindComputeRef and compare (only with the timers on)
            // the baked garment
            public Vector3[] pts, nrm; public int[] tris0;
            public Matrix4x4 toSrc; public Vector3 offSrc; public float range;
            // welded groups and the bone filter (made on the main thread, see BindNextFollower)
            public int nGlobal; public int[] gOfGlobal, gFirst; public Vector3[] gNormSum;
            public bool[] okVert; public bool[] boneOkG;
            // snapshot of the body side
            public Vector3[] bindPts, refN, bNormals, body; public int[] bindTris;
            public BindGrid grid; public bool gridNew;
            public RemeshCage.TriGrid refGrid;     // checks only: the plain grid over the first snapshot
            public GuardState gstate; public bool guardRebuild; public int[] guardTrisIn; public bool guardOk;
            public Vector3[] guardPtsFor; public int[] guardTrisFor;
            // flesh fallback inputs
            public bool fleshOn; public BoneWeight[] gw; public string[] gbNames; public bool[] gbOk;
            public float[] paintW; public BoneWeight[] bodyBW; public string[] bodyBoneNames;
            public Dictionary<long, List<int>> paintGrid; public Vector3[] paintPts;
            // knobs
            public int fillMax, anchorMin; public float floatDist, guardReach, guardSunk, tightReach, tightGap; public bool tightFit;
            // result
            public BindOut O;
            public long stamp;
        }

        BindJob bindJob;               // the bind in flight, or null
        int bindGen;                   // follower generation (see DetachFollowers)
        int bindEpoch;                 // bumped whenever the search grid is dropped

        void ResetBindGrid()
        {
            bindGrid = null; bindPts = null; bindTris = null; bindEpoch++;
        }

        // ---- 1. main thread: what the bind needs from Unity and from the live body ----

        // The cheap precondition of the bind (the old EnsureBindGrid minus the grid itself, which
        // the background pass makes): false = not ready, try again next frame.
        bool BindPrepare(bool whole)
        {
            if (bindGrid != null)
            {
                if (whole && bindPts != null && bakedVerts != null && bindPts.Length == bakedVerts.Length)
                    for (int i = 0; i < bindPts.Length; i++) bindPts[i] = bakedVerts[i] - disp[i] - UpDispAt(i);
                return true;
            }
            if (whole)
            {
                if (display == null || bakedVerts == null || bakedNormals == null) return false;
                int n = bakedVerts.Length;
                bindPts = new Vector3[n];
                for (int i = 0; i < n; i++) bindPts[i] = bakedVerts[i] - disp[i] - UpDispAt(i);
                bindTris = display.triangles;
            }
            else
            {
                if (cage == null || cage.simBaked == null || cage.SimVertCount < 1 ||
                    (cage.simBaked[0] == Vector3.zero && cage.simBaked[cage.SimVertCount - 1] == Vector3.zero))
                    return false;   // freshly built cage hasn't interpolated yet: wait one tick
                bindPts = (cageClean != null && cageClean.Length == cage.SimVertCount &&
                           cageClean[0] != Vector3.zero) ? cageClean : cage.simBaked;
                bindTris = cage.simTris;
            }
            // what the search compares against has to exist as well (it is read when the bind starts)
            if (whole ? bakedNormals == null : (cage == null || cage.simNormals == null)) return false;
            return true;
        }

        // the body as the clean current pose: what the guard grid, the off-skin test and the
        // flesh grid are made from
        Vector3[] CleanBodySnapshot()
        {
            if (bakedVerts == null) return null;
            int n = bakedVerts.Length;
            Vector3[] b = new Vector3[n];
            for (int i = 0; i < n; i++)
                b[i] = bakedVerts[i] - (disp != null && i < disp.Length ? disp[i] : Vector3.zero) - UpDispAt(i);
            return b;
        }

        // Make the weld groups: render verts at the same spot (to 0.05 mm) share one group, the
        // first of them is its representative, and the normals add up. Same numbering as
        // WeldRef, with a flat hash instead of a Dictionary.
        static void WeldGroups(Vector3[] pts, Vector3[] nrm, bool haveN, out int[] gOfGlobal, out int[] gFirst, out Vector3[] gNormSum, out int nGlobal)
        {
            int n = pts.Length;
            int size = 64; while (size < n * 2) size <<= 1;
            int mask = size - 1;
            long[] keys = new long[size]; int[] slot = new int[size];
            gOfGlobal = new int[n];
            int[] first = new int[n]; Vector3[] ns = new Vector3[n];
            int cnt = 0;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = pts[i];
                long key = (((long)Mathf.RoundToInt(p.x * 20000f) & 0x1FFFFF) << 42)
                         | (((long)Mathf.RoundToInt(p.y * 20000f) & 0x1FFFFF) << 21)
                         | ((long)Mathf.RoundToInt(p.z * 20000f) & 0x1FFFFF);
                int s = (int)((ulong)key * 11400714819323198485UL >> 32) & mask;
                int gg;
                for (; ; )
                {
                    int v = slot[s];
                    if (v == 0) { gg = cnt++; slot[s] = gg + 1; keys[s] = key; first[gg] = i; break; }
                    if (keys[s] == key) { gg = v - 1; break; }
                    s = (s + 1) & mask;
                }
                gOfGlobal[i] = gg;
                if (haveN) ns[gg] += nrm[i];
            }
            nGlobal = cnt;
            gFirst = new int[cnt]; System.Array.Copy(first, gFirst, cnt);
            gNormSum = new Vector3[cnt]; System.Array.Copy(ns, gNormSum, cnt);
        }

        void BindNextFollower(float range, bool whole)
        {
            SkinnedMeshRenderer r = folQueue[folQueue.Count - 1];
            folQueue.RemoveAt(folQueue.Count - 1);
            if (r == null || r.sharedMesh == null || go == null) return;
            // re-check at bind time: another proxy may have claimed/hidden it since queueing
            if (FollowClaimAlive(r)) return;   // another clothes pass took it
            if (OtherStudioProxyAlive(r)) { Park(r); return; }
            if (!r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff) { Park(r); return; }
            if (!FollowWanted(r.name)) { Park(r); return; }   // switched off in the garment list while it waited
            long tAll = SoftBodySuite.Field.FieldDiag.Stamp();
            long tLap = tAll;
            if (!BindPrepare(whole)) { folQueue.Add(r); return; }
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.grid");

            BindJob J = new BindJob();
            J.gen = bindGen; J.epoch = bindEpoch;
            J.r = r; J.name = r.name; J.whole = whole; J.range = range; J.followDiag = followDiag;
            // the old bind costs about what the whole new one does, and its verdict is only printed with the
            // timers on: so it runs only then, for the first binds of a session
            J.fullCheck = SoftBodySuite.Field.FieldDiag.verbose && bindFullDone < BindFullChecks;
            J.rt = r.transform;
            J.bindTris = bindTris;
            J.bindPts = (Vector3[])bindPts.Clone();
            J.grid = bindGrid;
            Vector3[] refNsrc = whole ? bakedNormals : cage.simNormals;
            J.refN = (Vector3[])refNsrc.Clone();
            J.bNormals = whole ? J.refN : (bakedNormals != null ? (Vector3[])bakedNormals.Clone() : null);
            J.body = CleanBodySnapshot();

            Mesh bk = new Mesh();
            r.BakeMesh(bk);
            Vector3[] pts = bk.vertices;
            Vector3[] nrm = bk.normals;
            J.bk = bk; J.pts = pts; J.nrm = nrm; J.tris0 = bk.triangles;
            // a scaled garment's bake is already world sized when Unity skins it: position and
            // rotation only
            Transform rt = J.rt;
            SkinCheck rSkin = new SkinCheck();
            J.rSkin = rSkin;
            J.toSrc = go.transform.worldToLocalMatrix
                * (ProxyScale.Scaled(ProxyScale.BakeScale(r, rt.lossyScale, rSkin)) ? ProxyScale.BakeToWorld(rt) : rt.localToWorldMatrix);
            bool haveN = nrm != null && nrm.Length == pts.Length;
            J.haveN = haveN;
            // capture-zone offset, avatar axes -> this proxy's local space
            Vector3 offSrc = Vector3.zero;
            if (settingsRef != null && avatarRef != null)
            {
                ClothFollow cf = settingsRef.cloth.follow;
                Transform at = avatarRef.transform;
                Vector3 w = at.right * cf.offsetX + at.up * cf.offsetY + at.forward * cf.offsetZ;
                offSrc = go.transform.InverseTransformVector(w);
            }
            J.offSrc = offSrc;
            if (settingsRef != null)
            {
                ClothFollow cf = settingsRef.cloth.follow;
                J.haveSettings = true;
                J.fillMax = Mathf.RoundToInt(cf.fillMax); J.anchorMin = Mathf.RoundToInt(cf.anchorMin);
                J.floatDist = cf.floatDist; J.guardReach = cf.guardReach; J.guardSunk = cf.guardSunk;
                J.tightFit = cf.tightFit; J.tightReach = cf.tightReach; J.tightGap = cf.tightGap;
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.bake");

            // ---- weld duplicate render verts (UV/normal seams) into groups ----
            WeldGroups(pts, nrm, haveN, out J.gOfGlobal, out J.gFirst, out J.gNormSum, out J.nGlobal);
            int nGlobal = J.nGlobal; int[] gOfGlobal = J.gOfGlobal;

            // ---- bone filter: only garment verts weighted to the region's bones may bind ----
            // The bones come straight from Squish Studio's vertex-group picker (mirrored per
            // region as srcBones), so selecting the region's bones there selects them here.
            bool[] okVert = null;
            BoneWeight[] gwAll = null;
            if (settingsRef != null && settingsRef.cloth.follow.boneFilter && cfg != null && cfg.regions != null)
            {
                HashSet<string> names = new HashSet<string>();
                for (int ri = 0; ri < cfg.regions.Count; ri++)
                {
                    SquishRegion rg = cfg.regions[ri].jello;
                    if (rg == null || !rg.enabled || rg.srcBones == null) continue;
                    for (int bi = 0; bi < rg.srcBones.Count; bi++)
                        if (!string.IsNullOrEmpty(rg.srcBones[bi])) names.Add(rg.srcBones[bi]);
                }
                if (names.Count > 0 && r.sharedMesh != null && r.bones != null)
                {
                    Transform[] gb = r.bones;
                    bool[] pick = new bool[gb.Length];
                    // ...and by position. A garment that ships its own skeleton names its bones
                    // its own way: one leg harness is skinned to "Right Leg" / "Left
                    // Leg" while the thighs region is "Thigh_R" / "Thigh_L", so every one of its
                    // 1875 groups failed the filter and it never followed. A garment bone that
                    // sits on a region bone (within 2 cm) is that bone; its children count too.
                    List<Vector3> regPos = RegionBonePositions(names);
                    int byPos = 0;
                    for (int b0 = 0; b0 < gb.Length; b0++)
                    {
                        Transform t0 = gb[b0];
                        if (t0 == null) continue;
                        if (names.Contains(t0.name)) { pick[b0] = true; continue; }
                        bool hit = false;
                        for (Transform pp = t0.parent; pp != null && !hit; pp = pp.parent)   // children of picked bones count too
                            if (names.Contains(pp.name)) hit = true;
                        for (Transform pp = t0; pp != null && !hit && regPos.Count > 0; pp = pp.parent)
                            if (OnRegionBone(pp.position, regPos)) { hit = true; byPos++; }
                        pick[b0] = hit;
                    }
                    if (followDiag)
                    {
                        // which garment bones matched, and for the most-used bone where the
                        // nearest region bone is, so a miss can be read straight off the log
                        System.Text.StringBuilder sbm = new System.Text.StringBuilder();
                        for (int b0 = 0; b0 < gb.Length; b0++)
                            if (pick[b0] && gb[b0] != null && !names.Contains(gb[b0].name)) sbm.Append(gb[b0].name).Append(", ");
                        BoneWeight[] gw0 = r.sharedMesh.boneWeights;
                        int[] use = new int[gb.Length];
                        if (gw0 != null) for (int i = 0; i < gw0.Length; i++) if (gw0[i].boneIndex0 < use.Length) use[gw0[i].boneIndex0]++;
                        int top = -1; for (int b0 = 0; b0 < use.Length; b0++) if (top < 0 || use[b0] > use[top]) top = b0;
                        string near = "-";
                        if (top >= 0 && gb[top] != null)
                        {
                            float bd = float.MaxValue; string bn = "?";
                            Transform[] bb = smr != null ? smr.bones : null;
                            if (bb != null) for (int i = 0; i < bb.Length; i++)
                                if (bb[i] != null && names.Contains(bb[i].name))
                                { float d = (bb[i].position - gb[top].position).magnitude; if (d < bd) { bd = d; bn = bb[i].name; } }
                            string chain = ""; int hops = 0;
                            for (Transform pp = gb[top].parent; pp != null && hops < 6; pp = pp.parent, hops++) chain += pp.name + " < ";
                            near = "'" + gb[top].name + "' nearest region bone '" + bn + "' at " + (bd * 1000f).ToString("0") + "mm, parents: " + chain;
                        }
                        Debug.Log("[FollowDiag] '" + r.name + "' bone filter: region bones [" + string.Join(", ", new List<string>(names).ToArray())
                            + "], picked (by name, a picked parent, or position): [" + sbm.ToString() + "], most-used " + near);
                    }
                    BoneWeight[] gw = r.sharedMesh.boneWeights;
                    gwAll = gw;
                    if (gw != null && gw.Length == pts.Length)
                    {
                        okVert = new bool[pts.Length];
                        for (int i = 0; i < gw.Length; i++)
                        {
                            BoneWeight w4 = gw[i];
                            okVert[i] = (w4.weight0 > 0.05f && w4.boneIndex0 < pick.Length && pick[w4.boneIndex0])
                                   || (w4.weight1 > 0.05f && w4.boneIndex1 < pick.Length && pick[w4.boneIndex1])
                                   || (w4.weight2 > 0.05f && w4.boneIndex2 < pick.Length && pick[w4.boneIndex2])
                                   || (w4.weight3 > 0.05f && w4.boneIndex3 < pick.Length && pick[w4.boneIndex3]);
                        }
                    }
                }
            }
            J.okVert = okVert;
            bool[] boneOkG = null;
            if (okVert != null)
            {
                boneOkG = new bool[nGlobal];
                for (int i = 0; i < okVert.Length; i++) if (okVert[i]) boneOkG[gOfGlobal[i]] = true;   // any member qualifies the group
            }
            J.boneOkG = boneOkG;
            if (boneOkG != null)
            {
                int okN = 0;
                for (int gg = 0; gg < nGlobal; gg++) if (boneOkG[gg]) okN++;
                if (okN < 8) PrepareFlesh(J, gwAll);
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.bones");

            // ---- the skin guard's grid: rebuilt when the last one is 2 s old ----
            J.guardOk = false;
            if (J.haveSettings)
            {
                if (guardState != null && Time.time - guardState.t < 2f) { J.gstate = guardState; J.guardOk = J.bNormals != null; }
                else if (display != null && bakedVerts != null && bakedNormals != null && bakedNormals.Length == bakedVerts.Length && J.body != null)
                {
                    J.guardRebuild = true; J.guardOk = true;
                    J.guardTrisIn = display.triangles;
                    J.gstate = new GuardState(); J.gstate.t = Time.time;
                }
            }
            // the first binds of a session also run the old code on the same snapshot
            J.stamp = tAll;
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.snap");

            J.diagThis = followDiag && diagReported.Add(r.name);
            bindJob = J;
            if (BindAsync && !J.diagThis)
            {
                BindJob jj = J;
                System.Threading.Thread th = new System.Threading.Thread(delegate () { BindThreadMain(jj); });
                th.IsBackground = true;
                th.Priority = System.Threading.ThreadPriority.BelowNormal;
                th.Name = "SoftFlesh bind";
                th.Start();
            }
            else
            {
                BindThreadMain(J);
                BindJob j2 = bindJob; bindJob = null;
                BindFinish(j2);
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.start", tAll);
        }

        GuardState guardState;

        // the flesh fallback's inputs, read on the main thread (see FleshStage)
        void PrepareFlesh(BindJob J, BoneWeight[] gw)
        {
            EnsureFleshData();
            J.fleshOn = false;
            if (shareBones == null || shareBones.Count == 0 || paintW == null) return;
            Transform[] gb = J.r.bones;
            if (gw == null) gw = J.r.sharedMesh != null ? J.r.sharedMesh.boneWeights : null;
            if (gb == null || gw == null || gw.Length != J.pts.Length) return;
            J.gw = gw;
            J.gbNames = new string[gb.Length];
            J.gbOk = new bool[gb.Length];
            for (int b = 0; b < gb.Length; b++)
            {
                J.gbNames[b] = gb[b] != null ? gb[b].name : null;
                J.gbOk[b] = gb[b] != null && shareBones.Contains(gb[b].name);
            }
            J.paintW = paintW; J.bodyBW = bodyBW; J.bodyBoneNames = bodyBoneNames;
            J.paintGrid = paintGrid; J.paintPts = paintPts;
            J.fleshOn = true;
        }

        // ---- 2. background thread ----
        void BindThreadMain(BindJob J)
        {
            try
            {
                if (J.cancelled) { J.done = true; return; }
                BindCompute(J);
                // the first binds of a session also run the old code over the same snapshot, so the
                // follower shows up a little later then
                if (!J.cancelled && J.O != null && J.O.ok && J.fullCheck && J.gridNew && J.guardRebuild && J.guardOk)
                    BindFullCheck(J);
            }
            catch (System.Exception ex) { J.error = ex; }
            J.done = true;
        }

        // ---- 3. main thread: finish ----
        // called every frame by the follower lifecycle
        // true when it finished one this call
        bool BindPoll()
        {
            BindJob J = bindJob;
            if (J == null || !J.done) return false;
            bindJob = null;
            BindFinish(J);
            return true;
        }

        void BindFinish(BindJob J)
        {
            long tF = SoftBodySuite.Field.FieldDiag.Stamp();
            SkinnedMeshRenderer r = J.r;
            if (J.cancelled || J.gen != bindGen)
            { if (J.bk != null) Object.Destroy(J.bk); return; }
            if (J.error != null)
            {
                Debug.LogWarning("[Jello] follower bind of '" + J.name + "' failed: " + J.error.Message);
                if (J.bk != null) Object.Destroy(J.bk);
                if (r != null) { folFailed.Add(r); folNextTry[r] = Time.realtimeSinceStartup + 30f; }
                return;
            }
            // what the threads made lives on: the search grid, the guard grid, the flesh grid
            if (J.epoch == bindEpoch && J.grid != null && bindGrid == null) bindGrid = J.grid;
            if (J.guardRebuild && J.gstate != null && J.gstate.grid != null) guardState = J.gstate;   // not made when the bind failed early
            if (J.paintGrid != null && paintGrid == null && shareBones != null) { paintGrid = J.paintGrid; paintPts = J.paintPts; }
            BindOut O = J.O;
            for (int i = 0; i < O.logs.Count; i++) { if (J.followDiag || !O.logs[i].StartsWith("[Quiet]")) Debug.Log(O.logs[i]); }
            lastFleshCand = O.lastFleshCand;
            // the garment may have changed under us while the thread worked
            if (r == null || r.sharedMesh == null || go == null || J.bk == null) { if (J.bk != null) Object.Destroy(J.bk); return; }
            if (FollowClaimAlive(r)) { Object.Destroy(J.bk); return; }
            if (OtherStudioProxyAlive(r)) { Object.Destroy(J.bk); Park(r); return; }
            if (!r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff) { Object.Destroy(J.bk); Park(r); return; }
            if (!FollowWanted(r.name)) { Object.Destroy(J.bk); Park(r); return; }
            Mesh bk = J.bk;
            if (!O.ok)
            {
                if (J.diagThis) FollowDiagBind(r, J.pts, O.gOfGlobal, O.gFirst, O.whyG, O.distG, null, J.range, J.whole, J.offSrc, null);
                // Not one group passed the bone filter, flesh fallback included (hair, face,
                // shoes): no pose can change that, only a new paint or region bones, and those
                // start a new follower generation anyway. Retrying such meshes every 5 s re-baked
                // ~15 of them (11k-group twin-tails among them) one per frame: a stutter burst.
                // (Pose can matter for the flesh fallback, so a mesh only counts as dead when
                // not one of its verts has a flesh bone at all; dead ones still retry once a
                // minute, and at once after a paint or region-bone rebuild.)
                Object.Destroy(bk);
                if (O.boneDead) folDead.Add(r);
                else
                {
                    folFailed.Add(r);   // not covered (maybe off-pose): retry later
                    int miss; folMisses.TryGetValue(r, out miss); miss++;
                    folMisses[r] = miss;
                    folNextTry[r] = Time.realtimeSinceStartup + Mathf.Min(5f * (1 << Mathf.Min(miss - 1, 4)), 60f);
                }
                return;
            }
            long tLap = SoftBodySuite.Field.FieldDiag.Stamp();
            Follower f = O.f;
            f.smr = r; f.skinCheck = J.rSkin; f.baked = bk; f.baked.MarkDynamic();
            f.display = Object.Instantiate(bk); f.display.MarkDynamic();
            f.display.name = r.name + "_jellofollow";
            // positions and normals in streams of their own when that uploads faster
            // (decided once, checked bit for bit, else the legacy setters on a fresh copy)
            SoftBodySuite.Field.VertexStreams.Garment(bk, ref f.display);
            f.nameC = r.name; f.proxyNames = ProxyNames(r.name);
            if (followDiag) FollowDiagBind(r, J.pts, O.gOfGlobal, O.gFirst, O.whyG, O.distG, f, J.range, J.whole, J.offSrc, J.tris0, J.diagThis);
            int G = f.gRep.Length;
            Transform rt = r.transform;
            f.go = new GameObject(r.name + "_JelloFollow");
            f.go.transform.SetParent(r.transform, false);
            f.go.transform.localPosition = Vector3.zero;
            f.go.transform.localRotation = Quaternion.identity;
            f.go.transform.localScale = Vector3.one;
            ProxyScale.Sync(f.go.transform, ProxyScale.BakeScale(r, rt.lossyScale, J.rSkin));
            f.mf = f.go.AddComponent<MeshFilter>(); f.mf.sharedMesh = f.display;
            f.mr = f.go.AddComponent<MeshRenderer>();
            f.mr.sharedMaterials = r.sharedMaterials;
            f.mr.shadowCastingMode = r.shadowCastingMode;
            f.mr.receiveShadows = r.receiveShadows;
            ProxyScale.CheckBounds("[Jello]", r, bk.bounds, f.go.transform, J.rSkin);
            r.forceRenderingOff = true;
            followers.Add(f);
            folMisses.Remove(r); folNextTry.Remove(r);   // the back-off counts misses IN A ROW
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.objects");
            Debug.Log("[Jello] cage follower '" + r.name + "': " + f.gMem.Length + "/" + J.pts.Length
                + " verts (" + G + " groups) driven, range " + J.range.ToString("0.000") + " m");
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.finish", tF);
            if (J.stamp != 0L) SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.total", J.stamp);
        }

        // ---- the compute ----
        // Everything between "the garment is baked and welded" and "the follower's arrays exist".
        // Reads only the job; nothing here touches Unity objects, the live body or the proxy's fields.
        void BindCompute(BindJob J)
        {
            BindOut O = new BindOut();
            J.O = O;
            long tw = SoftBodySuite.Field.FieldDiag.Stamp();
            Vector3[] pts = J.pts;
            Matrix4x4 toSrc = J.toSrc;
            Vector3 offSrc = J.offSrc;
            float range = J.range;
            int nGlobal = J.nGlobal; int[] gOfGlobal = J.gOfGlobal, gFirst = J.gFirst; Vector3[] gNormSum = J.gNormSum;
            O.nGlobal = nGlobal; O.gOfGlobal = gOfGlobal; O.gFirst = gFirst; O.gNormSum = gNormSum;
            int[] bindTris = J.bindTris;

            // the search grid over the body: made once per generation, the points follow the pose
            if (J.grid == null)
            {
                int nt = bindTris.Length / 3;
                Vector3[] tn = new Vector3[nt];
                Vector3[] nsrc = J.refN;
                for (int t = 0; t < nt; t++)
                {
                    Vector3 s = nsrc[bindTris[t * 3]] + nsrc[bindTris[t * 3 + 1]] + nsrc[bindTris[t * 3 + 2]];
                    float m = s.magnitude;
                    tn[t] = m > 1e-9f ? s / m : Vector3.up;
                }
                J.grid = new BindGrid(J.bindPts, bindTris, 0.02f);
                J.grid.SetNormals(tn);
                J.gridNew = true;
                if (J.fullCheck)
                {
                    J.refGrid = new RemeshCage.TriGrid(J.bindPts, bindTris, 0.02f);
                    J.refGrid.triNormals = tn;
                }
            }
            else J.grid.SetPoints(J.bindPts);
            BindGrid grid = J.grid;
            Vector3 bMin = J.bindPts[0], bMax = bMin;
            for (int i = 1; i < J.bindPts.Length; i++)
            { bMin = Vector3.Min(bMin, J.bindPts[i]); bMax = Vector3.Max(bMax, J.bindPts[i]); }
            // AABB prefilter keeps far meshes (hair etc.) nearly free. Double-sided cloth:
            // opposing duplicate normals cancel, which leaves an ungated (but range-limited) fallback.
            Vector3 lo = bMin - Vector3.one * range, hi = bMax + Vector3.one * range;
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.grid", tw);

            bool[] boneOkG = J.boneOkG;
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            if (boneOkG != null) FleshStage(J, O, pts, toSrc, gOfGlobal, gFirst, boneOkG);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.flesh", tw);

            // ---- bind each group once (shared by all its duplicates, so seams do not tear) ----
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            int[] localOf = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) localOf[i] = -1;
            int[] rep = new int[nGlobal], A = new int[nGlobal], B = new int[nGlobal], C = new int[nGlobal];
            float[] WA = new float[nGlobal], WB = new float[nGlobal], WC = new float[nGlobal], FF = new float[nGlobal];
            int nRep = 0;
            int[] whyG = new int[nGlobal];      // FD_* reason this group did or did not bind
            float[] distG = new float[nGlobal]; // distance to the nearest body surface (diagnostic, -1 unknown)
            bool diag = J.diagThis;
            float reachQ = range * 1.25f;
            int hintB = -1;
            for (int gg = 0; gg < nGlobal; gg++)
            {
                distG[gg] = -1f;
                Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]) - offSrc;
                if (boneOkG != null && !boneOkG[gg]) { whyG[gg] = FD_BONE; if (diag) distG[gg] = DiagDistJ(grid, q); continue; }
                if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) { whyG[gg] = FD_FAR; continue; }
                Vector3 ns = gNormSum[gg];
                Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
                int bt; Vector3 cp, bar; bool viaGate;
                if (!grid.NearestGatedWithin(q, nq, 0.35f, reachQ, hintB, out bt, out cp, out bar, out viaGate))
                { whyG[gg] = FD_NOHIT; if (diag) distG[gg] = DiagDistJ(grid, q); continue; }
                hintB = bt;
                float dist = (q - cp).magnitude;
                distG[gg] = dist;
                if (dist > range) { whyG[gg] = FD_RANGE; continue; }
                whyG[gg] = FD_BOUND;
                float u = Mathf.Clamp01((dist - range * 0.5f) / (range * 0.5f));
                float fall = 1f - u * u * (3f - 2f * u);   // 1 inside half-range, smooth to 0 at range
                localOf[gg] = nRep;
                rep[nRep] = gFirst[gg];
                A[nRep] = bindTris[bt]; B[nRep] = bindTris[bt + 1]; C[nRep] = bindTris[bt + 2];
                WA[nRep] = bar.x; WB[nRep] = bar.y; WC[nRep] = bar.z; FF[nRep] = fall;
                nRep++;
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.search", tw);
            O.whyG = whyG; O.distG = distG; O.localOf = localOf;
            if (bindChecks < 3) BindCheckJ(J, nGlobal, lo, hi, boneOkG, whyG, distG, localOf, A, B, C, WA, WB, WC);
            if (nRep < 8)
            {
                bool boneDead = false;
                if (boneOkG != null && O.lastFleshCand == 0)
                {
                    boneDead = true;
                    for (int gg = 0; gg < boneOkG.Length; gg++) if (boneOkG[gg]) { boneDead = false; break; }
                }
                O.boneDead = boneDead;
                return;
            }
            int drivenCount = nRep;
            O.drivenCount = drivenCount;

            // ---- VALLEY-GAP INFILL ----
            // Where the region has a valley (cleavage), the cloth bridging it often fails to
            // bind (the walls face away from the bridge). Small/medium unbound islands that
            // sit between bound areas get fill groups: no binding of their own, and their motion
            // is diffused from the surrounding bound cloth every frame ("transfer, average
            // and smooth from nearby"). Large unbound sheets (skirts, straps heading away)
            // stay untracked by design.
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            int[] tris0 = J.tris0;
            {
                int nTri0 = tris0.Length / 3;
                int[] cg = new int[nTri0 * 3];
                for (int k = 0; k < cg.Length; k++) cg[k] = gOfGlobal[tris0[k]];
                int[] adjStart, adjCnt, adjList;
                BuildAdjacency(cg, nTri0, nGlobal, null, out adjStart, out adjCnt, out adjList);
                int fillMax = J.haveSettings ? Mathf.Max(0, J.fillMax) : 600;
                int anchorMin = J.haveSettings ? Mathf.Max(1, J.anchorMin) : 150;

                // size the bound areas first: only components at least `anchorMin` big count
                // as anchors: a stray bound speck can't legitimise filling around itself
                int[] drvComp = new int[nGlobal];
                for (int i = 0; i < nGlobal; i++) drvComp[i] = -1;
                List<int> drvSize = new List<int>();
                int[] stack = new int[nGlobal + 1]; int sp = 0;
                for (int s0 = 0; s0 < nGlobal; s0++)
                {
                    if (drvComp[s0] >= 0 || localOf[s0] < 0) continue;
                    int id = drvSize.Count; drvSize.Add(0);
                    sp = 0; stack[sp++] = s0; drvComp[s0] = id;
                    int size = 0;
                    while (sp > 0)
                    {
                        int g0 = stack[--sp];
                        size++;
                        int e0 = adjStart[g0] + adjCnt[g0];
                        for (int j = adjStart[g0]; j < e0; j++)
                        {
                            int nb = adjList[j];
                            if (localOf[nb] >= 0 && drvComp[nb] < 0) { drvComp[nb] = id; stack[sp++] = nb; }
                        }
                    }
                    drvSize[id] = size;
                }

                bool[] seen = new bool[nGlobal];
                int[] comp = new int[nGlobal]; int nComp;
                for (int s0 = 0; s0 < nGlobal; s0++)
                {
                    if (seen[s0] || localOf[s0] >= 0) continue;
                    nComp = 0; sp = 0; stack[sp++] = s0; seen[s0] = true;
                    int anchoredTouch = 0;
                    while (sp > 0)
                    {
                        int g0 = stack[--sp];
                        comp[nComp++] = g0;
                        int e0 = adjStart[g0] + adjCnt[g0];
                        for (int j = adjStart[g0]; j < e0; j++)
                        {
                            int b0 = adjList[j];
                            if (localOf[b0] >= 0)
                            { if (drvSize[drvComp[b0]] >= anchorMin) anchoredTouch++; continue; }
                            if (!seen[b0]) { seen[b0] = true; stack[sp++] = b0; }
                        }
                    }
                    // small/medium island, meaningfully surrounded by large tracked areas
                    if (fillMax > 0 && nComp <= fillMax && anchoredTouch >= 6 && anchoredTouch * 6 >= nComp)
                        for (int j = 0; j < nComp; j++)
                        {
                            localOf[comp[j]] = nRep;
                            rep[nRep] = gFirst[comp[j]];
                            // A, B, C, WA, WB, WC, FF stay 0 for a fill group
                            nRep++;
                        }
                }
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.fill", tw);

            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            Follower f = new Follower(); f.nameC = J.name;
            int G = nRep;
            f.whole = J.whole;
            f.gRep = Trim(rep, G); f.gA = Trim(A, G); f.gB = Trim(B, G); f.gC = Trim(C, G);
            f.gwA = Trim(WA, G); f.gwB = Trim(WB, G); f.gwC = Trim(WC, G); f.gFall = Trim(FF, G);
            f.verts = new Vector3[pts.Length];
            f.gDisp = new Vector3[G]; f.gDisp2 = new Vector3[G];
            f.gNrm = new Vector3[G]; f.gProt = new float[G]; f.gDnRaw = new float[G];
            f.gIsFill = new bool[G];
            for (int g2 = drivenCount; g2 < G; g2++) f.gIsFill[g2] = true;
            f.hasFill = G > drivenCount;
            f.fillStart = drivenCount;   // fill groups were appended after every driven one
            for (int gg = 0; gg < nGlobal; gg++)
                if (localOf[gg] >= 0 && f.gIsFill[localOf[gg]]) whyG[gg] = FD_FILL;

            // Wrap offsets: each group's rest position expressed in its bound tri's local
            // frame, measured on the clean current-pose surface (bindPts: skinned bra vs
            // skinned body, same frame, sim removed). Per frame the group rides the tri
            // absolutely, so sim, blendshapes and skinning divergence are all tracked 1:1.
            f.gOff = new Vector3[G];
            f.gOffRest = new Vector3[G];
            Vector3[] refN = J.refN;
            Vector3[] bindPts = J.bindPts;
            for (int g2 = 0; g2 < G; g2++)
            {
                if (f.gIsFill[g2]) continue;   // fill groups have no binding to measure
                Vector3 q2 = toSrc.MultiplyPoint3x4(pts[f.gRep[g2]]);
                Vector3 A3 = bindPts[f.gA[g2]], B3 = bindPts[f.gB[g2]], C3 = bindPts[f.gC[g2]];
                Vector3 cpB = A3 * f.gwA[g2] + B3 * f.gwB[g2] + C3 * f.gwC[g2];
                Vector3 e1, e2, n3;
                TriFrame(A3, B3, C3, out e1, out e2, out n3);
                // canonicalize the frame: cage-tri winding isn't guaranteed, and the anti-
                // clip floor must know which way is really out of the body. Same rule
                // is applied per frame, so offsets stay consistent.
                if (Vector3.Dot(n3, refN[f.gA[g2]] + refN[f.gB[g2]] + refN[f.gC[g2]]) < 0f) { n3 = -n3; e2 = -e2; }
                Vector3 d3 = q2 - cpB;
                f.gOffRest[g2] = d3;
                f.gOff[g2] = new Vector3(Vector3.Dot(d3, e1), Vector3.Dot(d3, e2), Vector3.Dot(d3, n3));
            }

            // members CSR (driven groups only)
            int[] cnt = new int[G];
            for (int i = 0; i < pts.Length; i++) { int lg = localOf[gOfGlobal[i]]; if (lg >= 0) cnt[lg]++; }
            f.gMemStart = new int[G + 1];
            for (int g2 = 0; g2 < G; g2++) f.gMemStart[g2 + 1] = f.gMemStart[g2] + cnt[g2];
            f.gMem = new int[f.gMemStart[G]];
            int[] cur = new int[G];
            for (int i = 0; i < pts.Length; i++)
            {
                int lg = localOf[gOfGlobal[i]];
                if (lg >= 0) f.gMem[f.gMemStart[lg] + cur[lg]++] = i;
            }

            // adjacency among driven groups + boundary detection (edge into undriven territory)
            int[] tris = tris0;
            bool[] boundary = new bool[G];
            {
                int nTri = tris.Length / 3;
                int[] cg = new int[nTri * 3];
                for (int k = 0; k < cg.Length; k++) cg[k] = localOf[gOfGlobal[tris[k]]];
                int[] aStart, aCnt, aList;
                BuildAdjacency(cg, nTri, G, boundary, out aStart, out aCnt, out aList);
                f.gAdj = new int[G][];
                for (int g2 = 0; g2 < G; g2++)
                {
                    int[] nb = new int[aCnt[g2]];
                    System.Array.Copy(aList, aStart[g2], nb, 0, nb.Length);
                    f.gAdj[g2] = nb;
                }
            }
            // the seam and smoothing passes' 1f / n and 0.5f / n, the same expressions they
            // computed every pass (a group with no neighbours gets +inf, never read)
            f.gInv1 = new float[G]; f.gInvH = new float[G];
            for (int g2 = 0; g2 < G; g2++)
            {
                int nAdj = f.gAdj[g2].Length;
                f.gInv1[g2] = 1f / nAdj;
                f.gInvH[g2] = 0.5f / nAdj;
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.build", tw);

            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            bool[] off = !J.haveSettings ? null : (J.body != null ? OffSkinFlags(f, toSrc, pts, J.body, J.floatDist) : new bool[G]);
            if (off != null && offChecks < 3) OffSkinCheck(f, toSrc, pts, J.body, J.floatDist, off);
            FindFloatingIslands(f, J.name, off, J.haveSettings, J.floatDist, O.logs);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.islands", tw);
            f.allRigid = f.islN > 0;
            for (int g2 = 0; g2 < f.gRep.Length && f.allRigid; g2++)
                if (!f.gIsFill[g2] && f.gIsl[g2] < 0) f.allRigid = false;
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            if (J.haveSettings && J.guardOk) BuildSkinGuard(J, O, f, toSrc, pts, localOf, tris);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.guard", tw);

            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            BuildSeam(f, pts, boundary);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.seam", tw);
            tw = SoftBodySuite.Field.FieldDiag.Stamp();
            BuildWrapTris(f, drivenCount);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.t.wrap", tw);
            O.f = f; O.ok = true;
        }

        static int[] Trim(int[] a, int n) { int[] r = new int[n]; System.Array.Copy(a, r, n); return r; }
        static float[] Trim(float[] a, int n) { float[] r = new float[n]; System.Array.Copy(a, r, n); return r; }

        // nearest body distance for a vert the binder rejected, ignoring range and gate
        static float DiagDistJ(BindGrid grid, Vector3 q)
        {
            int bt; Vector3 cp, bar; bool via;
            if (!grid.NearestGatedWithin(q, Vector3.zero, 0.35f, 0.10f, out bt, out cp, out bar, out via)) return -1f;
            return (q - cp).magnitude;
        }

        // Neighbour lists of groups from the triangle corners: cg holds each corner's group
        // (negative = none). Each triangle contributes its edges a-b, b-c, a-c in that order,
        // and a group's list holds each neighbour once, in the order the edges first named it,
        // the order the old list-and-Contains code appended them in. Returns the lists as ranges
        // of one array. With a boundary array, also flags every group that has a triangle with a
        // corner outside the groups.
        static void BuildAdjacency(int[] cg, int nTri, int G, bool[] boundary, out int[] start, out int[] cnt, out int[] list)
        {
            int[] deg = new int[G + 1];
            for (int t = 0; t < nTri; t++)
            {
                int a = cg[t * 3], b = cg[t * 3 + 1], c = cg[t * 3 + 2];
                if (a >= 0 && b >= 0 && a != b) { deg[a]++; deg[b]++; }
                if (b >= 0 && c >= 0 && b != c) { deg[b]++; deg[c]++; }
                if (a >= 0 && c >= 0 && a != c) { deg[a]++; deg[c]++; }
            }
            start = new int[G + 1];
            for (int g = 0; g < G; g++) start[g + 1] = start[g] + deg[g];
            int total = start[G];
            int[] ev = new int[total];
            int[] fill = new int[G];
            for (int t = 0; t < nTri; t++)
            {
                int a = cg[t * 3], b = cg[t * 3 + 1], c = cg[t * 3 + 2];
                if (a >= 0 && b >= 0 && a != b) { ev[start[a] + fill[a]++] = b; ev[start[b] + fill[b]++] = a; }
                if (b >= 0 && c >= 0 && b != c) { ev[start[b] + fill[b]++] = c; ev[start[c] + fill[c]++] = b; }
                if (a >= 0 && c >= 0 && a != c) { ev[start[a] + fill[a]++] = c; ev[start[c] + fill[c]++] = a; }
                if (boundary != null)
                {
                    if (a >= 0 && (b < 0 || c < 0)) boundary[a] = true;
                    if (b >= 0 && (a < 0 || c < 0)) boundary[b] = true;
                    if (c >= 0 && (a < 0 || b < 0)) boundary[c] = true;
                }
            }
            cnt = new int[G];
            for (int g = 0; g < G; g++)
            {
                int s0 = start[g], e0 = s0 + deg[g], kept = 0;
                for (int j = s0; j < e0; j++)
                {
                    int v = ev[j];
                    bool dup = false;
                    for (int k = s0; k < s0 + kept; k++) if (ev[k] == v) { dup = true; break; }
                    if (!dup) ev[s0 + kept++] = v;
                }
                cnt[g] = kept;
            }
            list = ev;
        }

        // ---- the flesh fallback for the bone filter, over the job's inputs ----
        // (see EnsureFleshData for what it is for)
        void FleshStage(BindJob J, BindOut O, Vector3[] pts, Matrix4x4 toSrc, int[] gOfGlobal, int[] gFirst, bool[] boneOkG)
        {
            int okN = 0;
            for (int gg = 0; gg < boneOkG.Length; gg++) if (boneOkG[gg]) okN++;
            if (okN >= 8) return;
            int refused;
            int added = FleshBoneGateJ(J, O, pts, toSrc, gOfGlobal, gFirst, boneOkG, out refused);
            if (J.followDiag && refused > 0)
                O.logs.Add("[FollowDiag] '" + J.name + "': flesh fallback refused " + refused
                    + " groups whose painted skin underneath belongs to other bones");
            if (J.followDiag || added > 0)
                O.logs.Add("[FollowDiag] '" + J.name + "': the region bones skin none of it by name ("
                    + okN + " groups); flesh fallback let " + added + " groups through (their bone moves the painted"
                    + " flesh AND the skin under them is painted)");
        }

        int FleshBoneGateJ(BindJob J, BindOut O, Vector3[] pts, Matrix4x4 toSrc, int[] gOfGlobal, int[] gFirst, bool[] boneOkG, out int refused)
        {
            refused = 0;
            O.lastFleshCand = 0;
            if (!J.fleshOn) return 0;
            BoneWeight[] gw = J.gw; string[] gbNames = J.gbNames;
            if (J.paintGrid == null) BuildPaintGrid(J);
            bool[] bOk = J.gbOk;
            bool[] cand = new bool[boneOkG.Length];
            for (int i = 0; i < gw.Length; i++)
            {
                BoneWeight w = gw[i];
                if ((w.weight0 > 0.05f && w.boneIndex0 < bOk.Length && bOk[w.boneIndex0])
                    || (w.weight1 > 0.05f && w.boneIndex1 < bOk.Length && bOk[w.boneIndex1])
                    || (w.weight2 > 0.05f && w.boneIndex2 < bOk.Length && bOk[w.boneIndex2])
                    || (w.weight3 > 0.05f && w.boneIndex3 < bOk.Length && bOk[w.boneIndex3]))
                    cand[gOfGlobal[i]] = true;
            }
            for (int gg = 0; gg < boneOkG.Length; gg++) if (cand[gg] && !boneOkG[gg]) O.lastFleshCand++;
            int added = 0;
            for (int gg = 0; gg < boneOkG.Length; gg++)
            {
                if (boneOkG[gg] || !cand[gg]) continue;
                int nv = NearestBodyVertJ(J, toSrc.MultiplyPoint3x4(pts[gFirst[gg]]), 0.08f);
                if (nv < 0 || J.paintW[nv] < 0.2f) continue;
                // ...and the garment vert and that skin must share a bone. one rig's breasts hang
                // down to her waist, so the skin "under" the skirt's waistband was breast, and
                // the waistband (Hips / Spine) rode the breast jiggle: 92-111 mm. The leg
                // harness (Right Leg) and the thigh skin (Right Leg + Thigh_R) do share one.
                if (!SharesBoneJ(J, gw[gFirst[gg]], gbNames, nv)) { refused++; continue; }
                boneOkG[gg] = true; added++;
            }
            return added;
        }

        // the clean body hashed in 4 cm cells for "what skin is under this garment vert"
        void BuildPaintGrid(BindJob J)
        {
            Vector3[] body = J.body;
            J.paintPts = body;
            Dictionary<long, List<int>> g = new Dictionary<long, List<int>>();
            for (int i = 0; i < body.Length; i++)
            {
                long key = HashCell(body[i], PAINT_CELL, 0, 0, 0);
                List<int> l;
                if (!g.TryGetValue(key, out l)) { l = new List<int>(8); g[key] = l; }
                l.Add(i);
            }
            J.paintGrid = g;
        }

        static int NearestBodyVertJ(BindJob J, Vector3 q, float maxD)
        {
            int best = -1; float bd = maxD * maxD;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        List<int> l;
                        if (!J.paintGrid.TryGetValue(HashCell(q, PAINT_CELL, dx, dy, dz), out l)) continue;
                        for (int j = 0; j < l.Count; j++)
                        {
                            float d2 = (J.paintPts[l[j]] - q).sqrMagnitude;
                            if (d2 < bd) { bd = d2; best = l[j]; }
                        }
                    }
            return best;
        }

        static bool SharesBoneJ(BindJob J, BoneWeight gwv, string[] gbNames, int bodyVert)
        {
            if (J.bodyBW == null || J.bodyBoneNames == null) return true;   // cannot tell: do not refuse
            BoneWeight bv = J.bodyBW[bodyVert];
            return BoneInJ(J, gwv.boneIndex0, gwv.weight0, gbNames, bv) || BoneInJ(J, gwv.boneIndex1, gwv.weight1, gbNames, bv)
                || BoneInJ(J, gwv.boneIndex2, gwv.weight2, gbNames, bv) || BoneInJ(J, gwv.boneIndex3, gwv.weight3, gbNames, bv);
        }

        static bool BoneInJ(BindJob J, int gIdx, float gW, string[] gbNames, BoneWeight bv)
        {
            if (gW <= 0.05f || gIdx < 0 || gIdx >= gbNames.Length || gbNames[gIdx] == null) return false;
            string nm = gbNames[gIdx];
            return NamedJ(J, bv.boneIndex0, bv.weight0, nm) || NamedJ(J, bv.boneIndex1, bv.weight1, nm)
                || NamedJ(J, bv.boneIndex2, bv.weight2, nm) || NamedJ(J, bv.boneIndex3, bv.weight3, nm);
        }

        static bool NamedJ(BindJob J, int bIdx, float w, string nm)
        {
            return w > 0.02f && bIdx >= 0 && bIdx < J.bodyBoneNames.Length && J.bodyBoneNames[bIdx] == nm;
        }

        // 'follower bind': every 16th group is searched again the way the old walk did it (same
        // registration, same points) and compared with what the faster search stored. The first 3
        // binds of a session.
        void BindCheckJ(BindJob J, int nGlobal, Vector3 lo, Vector3 hi, bool[] boneOkG, int[] whyG, float[] distG,
                        int[] localOf, int[] A, int[] B, int[] C, float[] WA, float[] WB, float[] WC)
        {
            bindChecks++;
            int n = 0, bad = 0;
            float largest = 0f;
            BindGrid grid = J.grid;
            Vector3[] pts = J.pts; Matrix4x4 toSrc = J.toSrc; Vector3 offSrc = J.offSrc; float range = J.range;
            for (int gg = 0; gg < nGlobal; gg += 16)
            {
                n++;
                int why; float dist = -1f; int bt0 = -1; Vector3 bar0 = Vector3.zero;
                Vector3 q = toSrc.MultiplyPoint3x4(pts[J.gFirst[gg]]) - offSrc;
                if (boneOkG != null && !boneOkG[gg]) why = FD_BONE;
                else if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) why = FD_FAR;
                else
                {
                    Vector3 ns = J.gNormSum[gg];
                    Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
                    int bt; Vector3 cp, bar; bool viaGate;
                    if (!grid.NearestGatedWithinRef(q, nq, 0.35f, range * 1.25f, out bt, out cp, out bar, out viaGate)) why = FD_NOHIT;
                    else
                    {
                        dist = (q - cp).magnitude;
                        if (dist > range) why = FD_RANGE;
                        else { why = FD_BOUND; bt0 = bt; bar0 = bar; }
                    }
                }
                bool same = why == whyG[gg] && dist == distG[gg];
                if (same && why == FD_BOUND)
                {
                    int l = localOf[gg];
                    same = l >= 0 && J.bindTris[bt0] == A[l] && J.bindTris[bt0 + 1] == B[l] && J.bindTris[bt0 + 2] == C[l]
                        && bar0.x == WA[l] && bar0.y == WB[l] && bar0.z == WC[l];
                }
                if (!same)
                {
                    bad++;
                    float gap = Mathf.Abs(dist - distG[gg]);
                    if (!(gap <= largest)) largest = gap;
                }
            }
            dbgBindBad += bad;
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'follower bind': " + bad + " of " + n + " differ (largest "
                + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        static int bindChecks;
        public static int dbgBindBad, dbgGuardBad;
    }
}
