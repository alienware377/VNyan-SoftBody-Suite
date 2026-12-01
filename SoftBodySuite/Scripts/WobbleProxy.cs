using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Wobble
{
    // the suite's shared types, seen under the names this file was written against
    using SquishMesh = SoftBodySuite.SuiteMesh;
    using SquishConfig = SoftBodySuite.SuiteConfig;
    using SquishSettings = SoftBodySuite.SuiteSettings;
    using SquishRegion = SoftBodySuite.WobbleRegion;

    // Live deformable copy of a SkinnedMeshRenderer.
    //
    // Every frame: bake the skinned mesh (pose + blendshapes included), add each
    // region's simulated displacement, push the result into a plain MeshRenderer copy
    // that uses the ORIGINAL materials (Poiyomi etc. untouched). The original renderer
    // is hidden while the proxy is live and restored when it isn't. Because the bake
    // happens after animation/tracking, this works on any rig, however messy.
    public class MeshProxy
    {
        public SkinnedMeshRenderer smr;
        public SquishMesh cfg;
        public readonly List<SquishSim> sims = new List<SquishSim>();

        // ---- in-suite chain ----
        // Wobble runs first, so it is the one that bakes; it only ever hands arrays on.
        // what the next stage (and, at the very end, the cloth pass) reads
        public Vector3[] OutVerts { get { return bakedVerts; } }
        public Vector3[] OutNormals { get { return bakedNormals; } }
        public Vector3[] BaseVerts { get { return bakedVerts; } }

        // this stage's own contribution, which the clothes need to see
        public Vector3[] Disp { get { return disp; } }

        // only the last stage that actually runs should be on screen
        public void SetVisible(bool v)
        {
            if (mr != null && mr.enabled != v) mr.enabled = v;
        }

        GameObject go;
        MeshFilter mf;
        MeshRenderer mr;
        Mesh baked;                 // re-baked every frame
        Mesh display;               // what we render (topology copied once)

        Vector3[] bakedVerts;
        Vector3[] bakedNormals;
        Vector3[] disp;             // per-vertex displacement accumulator
        // one list each for the baked positions and normals, touched by nothing else: once a
        // list's array is exactly the vertex count, Unity refills it in place every frame and
        // it becomes bakedVerts / bakedNormals itself (no copy)
        List<Vector3> scratchV = new List<Vector3>(), scratchN = new List<Vector3>();
        static readonly System.Reflection.FieldInfo listItems = typeof(List<Vector3>).GetField("_items",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        // overlay (weight-paint heatmap, Blender-style)
        GameObject overlayGO;
        MeshRenderer overlayMR;
        Material overlayMat;
        Color32[] overlayColors;
        public bool overlayOn;
        public float overlayOpacity = 0.75f;

        public bool Alive { get { return smr != null && go != null; } }
        public int VertexCount { get { return bakedVerts != null ? bakedVerts.Length : 0; } }
        public Vector3[] BakedVerts { get { return bakedVerts; } }
        public Transform Root { get { return go != null ? go.transform : null; } }

        // keeps the proxy at the inverse of the renderer's world scale (see ProxyScale)
        // every frame, so a scale change after attach is followed
        bool scaleLogged;
        readonly SkinCheck skin = new SkinCheck();   // does Unity skin smr (see ProxyScale)
        public void SyncScale()
        {
            if (go == null || smr == null) return;
            Vector3 ls = smr.transform.lossyScale;
            if (!ProxyScale.Sync(go.transform, ProxyScale.BakeScale(smr, ls, skin)) || scaleLogged) return;
            scaleLogged = true;
            Debug.Log("[Wobble] '" + smr.name + "' scale changed after attach: lossyScale=" + ls.ToString("0.###"));
        }

        public void Attach(SkinnedMeshRenderer target, SquishMesh meshCfg, GameObject avatar, Animator anim)
        {
            Detach();
            smr = target; cfg = meshCfg;
            skin.Forget();
            if (smr == null || smr.sharedMesh == null) return;

            baked = new Mesh(); baked.MarkDynamic();
            smr.BakeMesh(baked);
            display = Object.Instantiate(baked);
            display.MarkDynamic();
            display.name = smr.name + "_squish";

            int n = display.vertexCount;
            bakedVerts = new Vector3[n];
            bakedNormals = new Vector3[n];
            disp = new Vector3[n];
            scratchV = new List<Vector3>(); scratchN = new List<Vector3>();
            BuildWeldMap();

            go = new GameObject(smr.name + "_WobbleProxy");
            go.transform.SetParent(smr.transform, false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            ProxyScale.Sync(go.transform, ProxyScale.BakeScale(smr, smr.transform.lossyScale, skin));
            mf = go.AddComponent<MeshFilter>(); mf.sharedMesh = display;
            mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = smr.sharedMaterials;
            mr.shadowCastingMode = smr.shadowCastingMode;
            mr.receiveShadows = smr.receiveShadows;

            smr.forceRenderingOff = true;   // hide original but keep it animating

            // one-shot diagnostics: scale/space mismatches show up here in the log
            Debug.Log("[Wobble] attach '" + smr.name + "' verts=" + n
                + " lossyScale=" + smr.transform.lossyScale.ToString("0.###")
                + " bakeBounds=" + baked.bounds.size.ToString("0.###")
                + " smrLocalBounds=" + smr.localBounds.size.ToString("0.###"));
            ProxyScale.CheckBounds("[Wobble]", smr, baked.bounds, go.transform, skin);

            // build sims
            sims.Clear();
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishSim s = new SquishSim();
                s.Build(cfg.regions[r].wobble, display, weldOf, weldMembers);
                ResolveRegionRefs(s, avatar, anim);
                sims.Add(s);
            }
            ResolveColliderMeshes(avatar);
            BuildIndexLists();
        }

        public void ResolveRegionRefs(SquishSim s, GameObject avatar, Animator anim)
        {
            // reference bone for pose-gated gravity: explicit name, else highest-skin-weight bone
            Transform rb = null;
            if (!string.IsNullOrEmpty(s.cfg.refBone)) rb = FindBone(avatar, anim, s.cfg.refBone);
            if (rb == null) rb = AutoRefBone(s);
            s.refBone = rb;
            if (rb != null) { s.refRest = rb.localRotation; s.refCaptured = true; }

            // colliders
            int nc = s.cfg.colliders.Count;
            s.colTr = new Transform[nc];
            s.colCfg = new SquishCollider[nc];
            s.clouds = new MeshColliderCloud[nc];
            for (int c = 0; c < nc; c++)
            {
                s.colCfg[c] = s.cfg.colliders[c];
                if (string.IsNullOrEmpty(s.cfg.colliders[c].mesh))
                    s.colTr[c] = FindBone(avatar, anim, s.cfg.colliders[c].bone);
            }
        }

        // mesh-collider machinery: SMRs resolved once, clouds rebuilt each frame
        readonly Dictionary<string, SkinnedMeshRenderer> colMeshSmr = new Dictionary<string, SkinnedMeshRenderer>();
        readonly Dictionary<string, MeshColliderCloud> colMeshCloud = new Dictionary<string, MeshColliderCloud>();
        Mesh colBakeScratch;

        public void ResolveColliderMeshes(GameObject avatar)
        {
            colMeshSmr.Clear(); colMeshCloud.Clear();
            if (avatar == null || cfg == null) return;
            SkinnedMeshRenderer[] rends = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int r = 0; r < cfg.regions.Count; r++)
                for (int c = 0; c < cfg.regions[r].wobble.colliders.Count; c++)
                {
                    string nm = cfg.regions[r].wobble.colliders[c].mesh;
                    if (string.IsNullOrEmpty(nm) || colMeshSmr.ContainsKey(nm)) continue;
                    for (int i = 0; i < rends.Length; i++)
                        if (rends[i] != null && rends[i].name == nm) { colMeshSmr[nm] = rends[i]; break; }
                }
        }

        // Bake every referenced collider mesh into a proxy-local point cloud (stride-sampled
        // so even a 60k-vert body stays ~2k samples). When the collider is the region's OWN
        // mesh, painted vertices are excluded so the region doesn't collide with itself:
        // hands (same mesh) still squish the chest.
        void UpdateColliderClouds()
        {
            if (colMeshSmr.Count == 0) return;
            if (colBakeScratch == null) { colBakeScratch = new Mesh(); colBakeScratch.MarkDynamic(); }
            Transform tr = go.transform;

            HashSet<int> selfExclude = null;
            foreach (KeyValuePair<string, SkinnedMeshRenderer> kv in colMeshSmr)
            {
                SkinnedMeshRenderer csmr = kv.Value;
                if (csmr == null) continue;
                bool self = ReferenceEquals(csmr, smr);
                if (self && selfExclude == null)
                {
                    selfExclude = new HashSet<int>();
                    for (int r = 0; r < cfg.regions.Count; r++)
                        for (int v = 0; v < cfg.regions[r].wobble.vertIndex.Count; v++)
                            if (cfg.regions[r].wobble.weight[v] > 0.15f) selfExclude.Add(cfg.regions[r].wobble.vertIndex[v]);
                }

                csmr.BakeMesh(colBakeScratch);
                Vector3[] cv = colBakeScratch.vertices;
                int stride = Mathf.Max(1, cv.Length / 4000);

                MeshColliderCloud cloud;
                if (!colMeshCloud.TryGetValue(kv.Key, out cloud)) { cloud = new MeshColliderCloud(); colMeshCloud[kv.Key] = cloud; }
                cloud.pts.Clear();
                Transform ctr = csmr.transform;
                bool cScaled = ProxyScale.Scaled(ProxyScale.BakeScale(csmr, ctr.lossyScale));
                Matrix4x4 cM = cScaled ? ProxyScale.BakeToWorld(ctr) : Matrix4x4.identity;
                // another plugin (SoftDent) presses the hands in itself: leave hand skin out
                bool[] handV = Handoff.HandsOut ? Handoff.HandVerts(csmr) : null;
                if (handV != null && handV.Length != cv.Length) handV = null;
                for (int i = 0; i < cv.Length; i += stride)
                {
                    if (self && selfExclude != null && selfExclude.Contains(i)) continue;
                    if (handV != null && handV[i]) continue;
                    cloud.pts.Add(tr.InverseTransformPoint(cScaled ? cM.MultiplyPoint3x4(cv[i]) : ctr.TransformPoint(cv[i])));
                }
                // radius: use the largest radius any collider entry asked for on this mesh
                float rad = 0.015f;
                for (int r = 0; r < cfg.regions.Count; r++)
                    for (int c = 0; c < cfg.regions[r].wobble.colliders.Count; c++)
                        if (cfg.regions[r].wobble.colliders[c].mesh == kv.Key && cfg.regions[r].wobble.colliders[c].radius > rad)
                            rad = cfg.regions[r].wobble.colliders[c].radius;
                cloud.Build(rad);
            }

            // hand each sim its per-collider cloud references
            for (int s = 0; s < sims.Count; s++)
            {
                SquishSim sim = sims[s];
                if (sim.clouds == null) continue;
                for (int c = 0; c < sim.colCfg.Length; c++)
                {
                    string nm = sim.colCfg[c].mesh;
                    sim.clouds[c] = (!string.IsNullOrEmpty(nm) && colMeshCloud.ContainsKey(nm)) ? colMeshCloud[nm] : null;
                }
            }
        }

        // union-select from MULTIPLE bone groups (weights summed, then clamped)
        public static void SelectFromBonesOn(SkinnedMeshRenderer smr, SquishRegion region,
                                             List<string> boneNames, float threshold, bool includeChildren)
        {
            if (smr == null || smr.sharedMesh == null || boneNames == null || boneNames.Count == 0) return;
            bool[] pick = new bool[smr.bones.Length];
            for (int nmi = 0; nmi < boneNames.Count; nmi++)
            {
                Transform rootBone = null;
                for (int b = 0; b < smr.bones.Length; b++)
                    if (smr.bones[b] != null && smr.bones[b].name == boneNames[nmi]) { rootBone = smr.bones[b]; break; }
                if (rootBone == null) continue;
                for (int b = 0; b < smr.bones.Length; b++)
                {
                    Transform t = smr.bones[b]; if (t == null || pick[b]) continue;
                    if (t == rootBone) { pick[b] = true; continue; }
                    if (includeChildren)
                        for (Transform pp = t.parent; pp != null; pp = pp.parent)
                            if (pp == rootBone) { pick[b] = true; break; }
                }
            }
            BoneWeight[] bw = smr.sharedMesh.boneWeights;
            region.vertIndex.Clear(); region.weight.Clear();
            for (int i = 0; i < bw.Length; i++)
            {
                float wv = 0f;
                if (bw[i].boneIndex0 < pick.Length && pick[bw[i].boneIndex0]) wv += bw[i].weight0;
                if (bw[i].boneIndex1 < pick.Length && pick[bw[i].boneIndex1]) wv += bw[i].weight1;
                if (bw[i].boneIndex2 < pick.Length && pick[bw[i].boneIndex2]) wv += bw[i].weight2;
                if (bw[i].boneIndex3 < pick.Length && pick[bw[i].boneIndex3]) wv += bw[i].weight3;
                if (wv >= threshold) { region.vertIndex.Add(i); region.weight.Add(Mathf.Clamp01(wv)); }
            }
        }

        Transform AutoRefBone(SquishSim s)
        {
            if (smr.sharedMesh == null || smr.bones == null || smr.bones.Length == 0) return null;
            BoneWeight[] bw = smr.sharedMesh.boneWeights;
            if (bw == null || bw.Length == 0) return null;
            Dictionary<int, float> tally = new Dictionary<int, float>();
            for (int i = 0; i < s.idx.Length; i++)
            {
                int vi = s.idx[i]; if (vi >= bw.Length) continue;
                Acc(tally, bw[vi].boneIndex0, bw[vi].weight0 * s.w[i]);
                Acc(tally, bw[vi].boneIndex1, bw[vi].weight1 * s.w[i]);
                Acc(tally, bw[vi].boneIndex2, bw[vi].weight2 * s.w[i]);
                Acc(tally, bw[vi].boneIndex3, bw[vi].weight3 * s.w[i]);
            }
            int best = -1; float bestW = 0f;
            foreach (KeyValuePair<int, float> kv in tally)
                if (kv.Value > bestW) { bestW = kv.Value; best = kv.Key; }
            // walk one level up: the deform bone's PARENT is what rotates the region around
            if (best >= 0 && best < smr.bones.Length && smr.bones[best] != null)
            {
                Transform b = smr.bones[best];
                return b.parent != null ? b.parent : b;
            }
            return null;
        }

        static void Acc(Dictionary<int, float> d, int k, float v)
        {
            if (v <= 0f) return;
            float cur; d.TryGetValue(k, out cur); d[k] = cur + v;
        }

        public static Transform FindBone(GameObject avatar, Animator anim, string name)
        {
            if (avatar == null || string.IsNullOrEmpty(name)) return null;
            if (anim != null && anim.isHuman)
            {
                HumanBodyBones hb;
                if (System.Enum.TryParse<HumanBodyBones>(name, true, out hb) && hb != HumanBodyBones.LastBone)
                {
                    Transform t = anim.GetBoneTransform(hb);
                    if (t != null) return t;
                }
            }
            return FindRecursive(avatar.transform, name.ToLowerInvariant());
        }
        static Transform FindRecursive(Transform t, string lower)
        {
            if (t.name.ToLowerInvariant() == lower) return t;
            for (int i = 0; i < t.childCount; i++)
            {
                Transform r = FindRecursive(t.GetChild(i), lower);
                if (r != null) return r;
            }
            return null;
        }

        public void Detach()
        {
            CollectAsync();
            if (smr != null) smr.forceRenderingOff = false;
            if (go != null) { go.SetActive(false); Object.Destroy(go); }        // hide NOW (Destroy is end-of-frame)
            if (overlayGO != null) { overlayGO.SetActive(false); Object.Destroy(overlayGO); }
            if (baked != null) Object.Destroy(baked);
            if (display != null) Object.Destroy(display);
            if (colBakeScratch != null) Object.Destroy(colBakeScratch);
            go = null; overlayGO = null; baked = null; display = null; smr = null; colBakeScratch = null;
            sims.Clear(); colMeshSmr.Clear(); colMeshCloud.Clear();
            // no index lists until the next Attach finishes: if it stops partway, the full
            // passes run instead of lists that belong to another mesh
            dispIdx = null; readIdx = null;
        }

        public void Frame(float dt, int substeps, Vector3 worldDown, bool simEnabled)
        {
            if (!Alive) { return; }
            long tm = SoftBodySuite.Field.FieldDiag.Stamp();
            // With asyncNoWait on, a worker that is still busy is not waited for: this frame
            // keeps the last offsets and skips the kick (see HoldFrame). Off by default.
            // (never more than a few in a row, so a worker that hangs still gets noticed)
            bool busyHold = asyncNoWait && asyncKicked && dispIdx != null && holdRun < 4 && !asyncDone.IsSet;
            if (!busyHold) { holdRun = 0; CollectAsync(); }   // never tear arrays out from under a running worker
            SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.wait");
            // rare self-checks of the faster paths below (the P2 methods)
            bool p2 = ++p2Tick >= 600;
            if (p2) { p2Tick = 0; p2KickDue = true; }
            smr.BakeMesh(baked);
            SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.bake");
            // a mesh of another size goes into a list of its own: scratchV's array may be
            // bakedVerts itself, and reading it there would overwrite the last good frame
            List<Vector3> scratch = baked.vertexCount == bakedVerts.Length ? scratchV : new List<Vector3>();
            baked.GetVertices(scratch);
            SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.readV");
            if (scratch.Count != bakedVerts.Length)
            {
                // the renderer's mesh was swapped out from under us (outfit systems etc.)
                Debug.LogWarning("[Wobble] '" + smr.name + "' vertex count changed ("
                    + bakedVerts.Length + " -> " + scratch.Count + "): detaching, will rebind");
                Detach();
                return;
            }
            Vector3[] la = ListItems(scratchV);
            if (la != null && la.Length == bakedVerts.Length) bakedVerts = la;
            else scratchV.CopyTo(bakedVerts);
            // a region switched back on starts from rest: its motion trackers sat frozen
            // while it was off and would read the whole gap as one big jerk
            // (not on a hold frame: the worker is still stepping these sims)
            if (!busyHold)
                for (int r = 0; r < sims.Count; r++)
                {
                    if (sims[r].pendingLog != null) { Debug.Log(sims[r].pendingLog); sims[r].pendingLog = null; }
                    if (sims[r].p2Log != null) { SoftBodySuite.Field.FieldDiag.Check(sims[r].p2Log); sims[r].p2Log = null; }
                    if (p2 && SquishSim.p2SpringChecks < 8) sims[r].p2Due = true;
                    if (p2) sims[r].P3Due();
                    bool on = sims[r].cfg.enabled;
                    if (on && !sims[r].wasOn) sims[r].ResetState();
                    sims[r].wasOn = on;
                }
            // a mesh without normals keeps the last ones: reading would only empty the list,
            // whose array may be bakedNormals itself
            if (baked.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Normal))
            {
                baked.GetNormals(scratchN);
                if (scratchN.Count == bakedVerts.Length)
                {
                    Vector3[] ln = ListItems(scratchN);
                    if (ln != null && ln.Length == bakedNormals.Length) bakedNormals = ln;
                    else scratchN.CopyTo(bakedNormals);
                }
            }
            SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.readN");
            if (p2 && p2ReadChecks < 8) P2ReadCheck();
            if (busyHold) { HoldFrame(); return; }

            frameFlip = !frameFlip;
            bool hrAny = halfRate || halfRateLerp;
            bool useAsync = asyncSim && !asyncBroken && simEnabled;
            bool computeFrame = !hrAny || frameFlip;
            // decided before the kick below can allocate asyncOut: a new one holds no result
            bool showAsync = useAsync && asyncOut != null && asyncOut.Length == disp.Length;
            // Last frame's offsets only ever sit on the vertices a region can write, so only
            // those are cleared. The async show writes every one of them anyway, which makes
            // the clear redundant there.
            if (p2 && p2DispChecks < 8 && dispIdx != null) P2DispCheck();
            if (!(showAsync && dispIdx != null)) ClearDisp();
            SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.clear");
            // overall jiggle strength: scale the shown offset (the sim's own state is untouched,
            // so the motion keeps its timing and shape). Downstream stages read this disp.
            float js = SoftBodySuite.JiggleGlobal.strength;
            bool scale = js != 1f;
            bool added = false;   // disp already scaled and added into bakedVerts
            if (useAsync)
            {
                // the kick checks wait for the next frame that kicks (600 is even, so with half
                // rate a check frame could always fall on a frame that does not)
                bool kickChk = computeFrame && p2KickDue;
                if (kickChk) p2KickDue = false;
                if (computeFrame)
                {
                    // the worker's inputs, taken before this frame's offsets go into bakedVerts
                    Vector3 aDown = go.transform.InverseTransformDirection(worldDown);
                    if (asyncBaked == null || asyncBaked.Length != bakedVerts.Length)
                    { asyncBaked = new Vector3[bakedVerts.Length]; asyncNormals = new Vector3[bakedVerts.Length]; }
                    if (asyncOut == null || asyncOut.Length != disp.Length) asyncOut = new Vector3[disp.Length];
                    if (readIdx != null)
                    {
                        // the worker only ever reads each node's own vertex: copy just those
                        int[] ri = readIdx;
                        Vector3[] bv = bakedVerts, bn = bakedNormals, ab = asyncBaked, an = asyncNormals;
                        for (int k = 0; k < ri.Length; k++) { int v = ri[k]; ab[v] = bv[v]; an[v] = bn[v]; }
                        if (kickChk && p2GatherChecks < 8) P2GatherCheck();
                    }
                    else
                    {
                        System.Array.Copy(bakedVerts, asyncBaked, bakedVerts.Length);
                        System.Array.Copy(bakedNormals, asyncNormals, bakedNormals.Length);
                    }
                    for (int r = 0; r < sims.Count; r++) sims[r].CaptureFrameInputs(go.transform);
                    asyncPdt = hrAny ? Mathf.Min(dt * 2f, 0.05f) : dt;
                    asyncLocalDown = aDown; asyncSubsteps = substeps;
                }
                SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.gather");
                // show the freshest worker result; with lerp on, ease toward it
                if (showAsync)
                {
                    if (halfRateLerp && (heldDisp == null || heldDisp.Length != disp.Length)) heldDisp = new Vector3[disp.Length];
                    ShowAsync(halfRateLerp, scale, js, p2);
                    added = true;
                }
                SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.show");
                // the worker is idle here: the result just shown and its wave numbers match
                if (ClapWaveFeed.Wanted) ShareClapWave();
                if (computeFrame)
                {
                    if (kickChk && p2ClearChecks < 8 && dispIdx != null) P2ClearCheck();
                    // asyncOut is cleared by the worker itself: nothing here reads it again
                    // before the next frame's CollectAsync
                    asyncDone.Reset(); asyncKicked = true;
                    if (asyncCb == null) asyncCb = AsyncJob;
                    System.Threading.ThreadPool.QueueUserWorkItem(asyncCb);
                }
                SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.kick");
            }
            else if (simEnabled && hrAny && !frameFlip && heldValid && heldDisp != null && heldDisp.Length == disp.Length)
            {
                // HELD frame: reuse last computed jiggle offsets (fresh skinning still
                // flows through: only the offset field is one frame old)
                System.Array.Copy(heldDisp, disp, disp.Length);
            }
            else if (simEnabled)
            {
                float pdt = hrAny ? Mathf.Min(dt * 2f, 0.05f) : dt;   // physics dt spans the held frame
                // collision lives in Squish Studio: no collider clouds here (was baking the
                // whole collider mesh every frame for nothing)
                Vector3 localDown = go.transform.InverseTransformDirection(worldDown);
                float sdt = pdt / Mathf.Max(1, substeps);
                // dynamics substepped; collision field + output written ONCE per frame
                for (int s = 0; s < substeps; s++)
                    for (int r = 0; r < sims.Count; r++)
                        if (sims[r].cfg.enabled)
                            sims[r].StepDynamics(bakedVerts, bakedNormals, sdt, localDown, go.transform);
                for (int r = 0; r < sims.Count; r++)
                    if (sims[r].cfg.enabled)
                        sims[r].FieldAndWrite(bakedVerts, bakedNormals, disp, pdt, SimsAsList(), go.transform);
                if (ClapWaveFeed.Wanted) ShareClapWave();
                if (heldDisp == null || heldDisp.Length != disp.Length) { heldDisp = new Vector3[disp.Length]; heldPrev = new Vector3[disp.Length]; }
                if (heldPrev == null || heldPrev.Length != disp.Length) heldPrev = new Vector3[disp.Length];
                if (halfRateLerp && heldValid)
                {
                    // LERP mode: show the midpoint between the previous and the new tick:
                    // smoother than holding, at half a physics tick of extra latency
                    System.Array.Copy(heldDisp, heldPrev, disp.Length);
                    System.Array.Copy(disp, heldDisp, disp.Length);
                    for (int li = 0; li < disp.Length; li++) disp[li] = (heldPrev[li] + heldDisp[li]) * 0.5f;
                }
                else System.Array.Copy(disp, heldDisp, disp.Length);
                heldValid = true;
            }

            if (!added)
            {
                int[] di = dispIdx;
                // Everywhere outside dispIdx disp is zero and stays zero when scaled by a
                // non-negative factor, so adding it there changes nothing (a negative factor
                // would leave minus zeros behind, so that case takes the whole body).
                if (di != null && (!scale || js >= 0f))
                {
                    bool chk = p2 && p2AddChecks < 8;
                    if (chk) P2AddSnap();
                    AddOffsets(di, bakedVerts, disp, scale, js);
                    if (chk) P2AddCompare(scale, js);
                }
                else
                {
                    Vector3[] bvw = bakedVerts, dpw = disp;
                    float jsw = js; bool scw = scale;
                    // (scaled and added in one pass over the body instead of two)
                    SoftBodySuite.Field.ParallelLoop.For(bvw.Length, delegate (int lo, int hi)
                    {
                        for (int i = lo; i < hi; i++)
                        {
                            if (scw) dpw[i] *= jsw;
                            bvw[i] += dpw[i];
                        }
                    });
                }
            }
            FinishFrame();
            SoftBodySuite.Field.FieldDiag.Lap(ref tm, "m.wob.add");
        }

        // Upload only what someone can see. In the suite jell-o always runs after us,
        // so this mesh is hidden and the next stage takes our arrays directly: pushing
        // all 38k verts + normals into it every frame was pure cost.
        void FinishFrame()
        {
            if ((mr != null && mr.enabled) || overlayGO != null) UploadDisplay();
            wobFramed = true;
            // fixed expanded bounds once: per-frame RecalculateBounds is a full-mesh scan
            if (!dispBoundsSet) { display.bounds = new Bounds(display.bounds.center, display.bounds.size + Vector3.one * 2f); dispBoundsSet = true; }
        }

        // disp is zero outside dispIdx (see BuildIndexLists), so those are the only entries to clear
        void ClearDisp()
        {
            int[] di = dispIdx;
            if (di == null) { System.Array.Clear(disp, 0, disp.Length); return; }
            Vector3[] d = disp; Vector3 z = Vector3.zero;
            for (int k = 0; k < di.Length; k++) d[di[k]] = z;
        }

        // scale (when asked) and add the offsets into the body, on the vertices a region writes
        static void AddOffsets(int[] di, Vector3[] bv, Vector3[] dp, bool scale, float js)
        {
            if (scale)
                for (int k = 0; k < di.Length; k++)
                {
                    int m = di[k];
                    Vector3 d = dp[m];
                    d.x *= js; d.y *= js; d.z *= js;
                    dp[m] = d;
                    Vector3 p = bv[m];
                    bv[m] = new Vector3(p.x + d.x, p.y + d.y, p.z + d.z);
                }
            else
                for (int k = 0; k < di.Length; k++)
                {
                    int m = di[k];
                    Vector3 d = dp[m], p = bv[m];
                    bv[m] = new Vector3(p.x + d.x, p.y + d.y, p.z + d.z);
                }
        }

        // Frame on which the worker had not finished and asyncNoWait is on: the fresh skinning
        // still goes out, with the offsets of the frame before (disp was left alone). The sims
        // are not touched at all, since the worker is stepping them.
        void HoldFrame()
        {
            int[] di = dispIdx; Vector3[] bv = bakedVerts, dp = disp;
            for (int k = 0; k < di.Length; k++)
            {
                int m = di[k];
                Vector3 d = dp[m], p = bv[m];
                bv[m] = new Vector3(p.x + d.x, p.y + d.y, p.z + d.z);
            }
            holdRun++;
            FinishFrame();
        }
        public static bool asyncNoWait;              // option: do not wait for a late worker, hold the last offsets
        int holdRun;

        bool wobFramed;   // bakedVerts holds a real frame (all zeros before the first one)
        void UploadDisplay()
        {
            display.SetVertices(bakedVerts);
            display.SetNormals(bakedNormals);
        }

        public static bool asyncSim;                 // physics on a worker thread
        // inputs are captured main-side, the worker writes asyncOut, and the main thread
        // shows it the NEXT frame (one frame of physics latency). Joined before anything
        // touches sim arrays.
        readonly System.Threading.ManualResetEventSlim asyncDone = new System.Threading.ManualResetEventSlim(true);
        Vector3[] asyncBaked, asyncNormals, asyncOut;
        bool asyncKicked, asyncBroken;
        float asyncPdt; Vector3 asyncLocalDown; int asyncSubsteps;
        System.Threading.WaitCallback asyncCb;

        void CollectAsync()
        {
            if (!asyncKicked) return;
            if (!asyncDone.Wait(100))
            {
                asyncBroken = true;
                Debug.LogWarning("[Wobble] async physics worker timed out: reverting to synchronous");
            }
            asyncKicked = false;
        }

        // Hands the clap flesh wave to SoftDent (ClapWaveFeed): the per-vertex distances and
        // weights twice a second, this frame's fronts and depths every frame.
        float cwShareNext;
        float[] cwShareVert;

        void ShareClapWave()
        {
            SquishSim s = null;
            for (int r = 0; r < sims.Count; r++)
                if (sims[r].cfg.enabled && sims[r].ClapWaveShareable) { s = sims[r]; break; }
            if (s == null || smr == null || smr.sharedMesh == null) return;
            if (Time.unscaledTime >= cwShareNext || !ReferenceEquals(ClapWaveFeed.mesh, smr))
            {
                cwShareNext = Time.unscaledTime + 0.5f;
                int nv = smr.sharedMesh.vertexCount;
                if (cwShareVert == null || cwShareVert.Length != 2 * nv) cwShareVert = new float[2 * nv];
                for (int i = 0; i < nv; i++) { cwShareVert[2 * i] = -1f; cwShareVert[2 * i + 1] = 0f; }
                s.ClapWaveVerts(cwShareVert);
                ClapWaveFeed.mesh = smr;
                ClapWaveFeed.vert = cwShareVert;
                ClapWaveFeed.vertVersion++;
            }
            s.ClapWaveFrame(ClapWaveFeed.frame, go.transform);
            ClapWaveFeed.frameAt = Time.frameCount;
        }

        void AsyncJob(object state)
        {
            try
            {
                // the last result is cleared here rather than on the main thread, and only where
                // a region can have written: the rest of asyncOut has stayed zero all along
                int[] di = dispIdx; Vector3[] ao = asyncOut;
                if (di != null) { Vector3 z = Vector3.zero; for (int k = 0; k < di.Length; k++) ao[di[k]] = z; }
                else System.Array.Clear(ao, 0, ao.Length);
                float sdt = asyncPdt / Mathf.Max(1, asyncSubsteps);
                for (int s2 = 0; s2 < asyncSubsteps; s2++)
                    for (int r = 0; r < sims.Count; r++)
                        if (sims[r].cfg.enabled)
                            sims[r].StepDynamics(asyncBaked, asyncNormals, sdt, asyncLocalDown, null);
                for (int r = 0; r < sims.Count; r++)
                    if (sims[r].cfg.enabled)
                        sims[r].FieldAndWrite(asyncBaked, asyncNormals, asyncOut, asyncPdt, SimsAsList(), null);
            }
            catch (System.Exception) { }
            finally { asyncDone.Set(); }
        }

        public static bool halfRate;                 // set by the plugin from settings
        public static bool halfRateLerp;
        bool frameFlip; Vector3[] heldDisp, heldPrev; bool heldValid; bool dispBoundsSet;

        List<SquishSim> SimsAsList() { return sims; }

        // the list's own array (GetVertices / GetNormals fill it in place)
        static Vector3[] ListItems(List<Vector3> l)
        {
            if (listItems == null) return null;
            try { return listItems.GetValue(l) as Vector3[]; }
            catch (System.Exception) { return null; }
        }

        // ---------- index lists for the passes over the body ----------
        // dispIdx: every vertex a region has ever been able to write, ascending. It only grows
        // while disp keeps its size: heldDisp goes on easing a removed region's last offsets
        // toward zero (they halve down to the smallest denormal and stay there), so those
        // vertices must stay in the pass. Everywhere else heldDisp, asyncOut and disp are zero.
        // readIdx: every node's own vertex, all the worker ever reads from asyncBaked/asyncNormals.
        // Rebuilt wherever the sims change (Attach, RebuildSims), never while the worker runs.
        bool[] everMember;
        int[] dispIdx, readIdx;

        void BuildIndexLists()
        {
            int nv = disp != null ? disp.Length : 0;
            if (everMember == null || everMember.Length != nv) everMember = new bool[nv];
            bool[] rd = new bool[nv];
            for (int r = 0; r < sims.Count; r++)
            {
                SquishSim s = sims[r];
                int[][] mem = s.Members;
                if (mem != null)
                    for (int i = 0; i < mem.Length; i++)
                    {
                        int[] mm = mem[i];
                        if (mm == null) continue;
                        for (int j = 0; j < mm.Length; j++) if (mm[j] >= 0 && mm[j] < nv) everMember[mm[j]] = true;
                    }
                if (s.idx != null)
                    for (int i = 0; i < s.idx.Length; i++) if (s.idx[i] >= 0 && s.idx[i] < nv) rd[s.idx[i]] = true;
            }
            // and whatever an older result still holds
            MarkNonZero(heldDisp, everMember);
            MarkNonZero(asyncOut, everMember);
            dispIdx = Indices(everMember);
            readIdx = Indices(rd);
        }

        // marks every entry that is not exactly +0 (1/x tells -0 apart; NaN fails the == test)
        static void MarkNonZero(Vector3[] a, bool[] mask)
        {
            if (a == null || a.Length != mask.Length) return;
            for (int i = 0; i < a.Length; i++)
            {
                Vector3 v = a[i];
                if (!(v.x == 0f && v.y == 0f && v.z == 0f) || 1f / v.x < 0f || 1f / v.y < 0f || 1f / v.z < 0f) mask[i] = true;
            }
        }

        static int[] Indices(bool[] mask)
        {
            int c = 0;
            for (int i = 0; i < mask.Length; i++) if (mask[i]) c++;
            int[] r = new int[c];
            c = 0;
            for (int i = 0; i < mask.Length; i++) if (mask[i]) r[c++] = i;
            return r;
        }

        // ---------- async show: one pass over dispIdx ----------
        // Ease heldDisp toward the worker's result (or take it as it is), scale it, add it to the
        // body. Per vertex these are the float operations of the old lerp pass followed by the
        // old scale/add pass (FuseRef), stored in the same order: Vector3.Lerp is
        // a + (b - a) * Clamp01(t) per component, op_Multiply and op_Addition one expression each.
        // Outside dispIdx the old passes only ever added zero.
        int[] fIdx; Vector3[] fHd, fAo, fDd, fBv; float fJs; bool fScale, fLerp;

        void ShowAsync(bool lerp, bool scale, float js, bool p2)
        {
            if (dispIdx == null)
            {
                FuseRef(lerp ? heldDisp : null, asyncOut, disp, bakedVerts, lerp, scale, js);
                return;
            }
            bool chk = p2 && p2FuseChecks < 8;
            if (chk) P2FuseSnap();
            fIdx = dispIdx; fHd = heldDisp; fAo = asyncOut; fDd = disp; fBv = bakedVerts;
            fJs = js; fScale = scale; fLerp = lerp;
            // one thread: a few thousand vertices are less work than waking the pool for them
            FuseChunk(0, fIdx.Length);
            if (chk) P2FuseCompare(lerp, scale, js);
        }

        void FuseChunk(int lo, int hi)
        {
            int[] di = fIdx; Vector3[] hd = fHd, ao = fAo, dd = fDd, bv = fBv;
            float js = fJs; bool scale = fScale, lerp = fLerp;
            for (int k = lo; k < hi; k++)
            {
                int m = di[k];
                Vector3 a = ao[m];
                float vx, vy, vz;
                if (lerp)
                {
                    Vector3 h = hd[m];
                    vx = h.x + (a.x - h.x) * 0.5f;
                    vy = h.y + (a.y - h.y) * 0.5f;
                    vz = h.z + (a.z - h.z) * 0.5f;
                    hd[m] = new Vector3(vx, vy, vz);
                }
                else { vx = a.x; vy = a.y; vz = a.z; }
                if (scale) { vx = vx * js; vy = vy * js; vz = vz * js; }
                dd[m] = new Vector3(vx, vy, vz);
                Vector3 p = bv[m];
                bv[m] = new Vector3(p.x + vx, p.y + vy, p.z + vz);
            }
        }

        // the two passes over the whole body that ShowAsync replaced, kept for its self-check
        static void FuseRef(Vector3[] hd, Vector3[] ao, Vector3[] dd, Vector3[] bv, bool lerp, bool scale, float js)
        {
            if (lerp)
                for (int li = 0; li < hd.Length; li++) { Vector3 v = Vector3.Lerp(hd[li], ao[li], 0.5f); hd[li] = v; dd[li] = v; }
            else System.Array.Copy(ao, dd, dd.Length);
            for (int i = 0; i < bv.Length; i++)
            {
                if (scale) dd[i] *= js;
                bv[i] += dd[i];
            }
        }

        // ---------- pass 2 self-checks ----------
        // Once every 600 frames, the first 8 of each per session: the old code runs on copies
        // of the same inputs and the results are compared element by element.
        int p2Tick; bool p2KickDue;
        static int p2ReadChecks, p2GatherChecks, p2ClearChecks, p2FuseChecks, p2DispChecks, p2AddChecks;
        Vector3[] chkHd, chkAo, chkDd, chkBv; bool chkHdOk;
        List<Vector3> chkListV, chkListN;

        static Vector3[] P2Copy(Vector3[] src, Vector3[] dst)
        {
            if (dst == null || dst.Length != src.Length) dst = new Vector3[src.Length];
            System.Array.Copy(src, dst, src.Length);
            return dst;
        }

        // bakedVerts / bakedNormals read straight from the lists: read the mesh again the old
        // way and compare
        void P2ReadCheck()
        {
            p2ReadChecks++;
            if (chkListV == null) { chkListV = new List<Vector3>(); chkListN = new List<Vector3>(); }
            baked.GetVertices(chkListV);
            bool nrm = baked.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Normal);
            if (nrm) baked.GetNormals(chkListN);
            int nv = bakedVerts.Length, diff = 0; float big = 0f;
            bool vOk = chkListV.Count == nv, nOk = nrm && chkListN.Count == nv;
            for (int i = 0; i < nv; i++)
            {
                bool d = false;
                if (vOk && !SquishSim.P2Same(chkListV[i], bakedVerts[i])) { d = true; SquishSim.P2Big(chkListV[i], bakedVerts[i], ref big); }
                if (nOk && !SquishSim.P2Same(chkListN[i], bakedNormals[i])) d = true;
                if (d) diff++;
            }
            if (!vOk) diff = nv;   // the old copy would not have happened at all
            SoftBodySuite.Field.FieldDiag.Check(SquishSim.P2Line("wobble bake read", diff, nv, big));
            if (p2ReadChecks >= 8) { chkListV = null; chkListN = null; }
        }

        // the worker gets only readIdx: the full copy it skipped must agree at every vertex
        // any region reads
        void P2GatherCheck()
        {
            p2GatherChecks++;
            int diff = 0, total = 0; float big = 0f;
            int nv = asyncBaked.Length;
            for (int r = 0; r < sims.Count; r++)
            {
                int[] id = sims[r].idx;
                if (id == null) continue;
                for (int i = 0; i < id.Length; i++)
                {
                    int v = id[i];
                    if (v < 0 || v >= nv) continue;
                    total++;
                    bool d = false;
                    if (!SquishSim.P2Same(asyncBaked[v], bakedVerts[v])) { d = true; SquishSim.P2Big(asyncBaked[v], bakedVerts[v], ref big); }
                    if (!SquishSim.P2Same(asyncNormals[v], bakedNormals[v])) d = true;
                    if (d) diff++;
                }
            }
            SoftBodySuite.Field.FieldDiag.Check(SquishSim.P2Line("wobble kick gather", diff, total, big));
        }

        // the worker clears only dispIdx of asyncOut: the full clear it skipped would have
        // changed nothing if everything else is already zero
        void P2ClearCheck()
        {
            p2ClearChecks++;
            int diff = 0, total = 0; float big = 0f;
            Vector3 z = Vector3.zero;
            int nv = Mathf.Min(asyncOut.Length, everMember != null ? everMember.Length : 0);
            for (int i = 0; i < nv; i++)
            {
                if (everMember[i]) continue;
                total++;
                if (!SquishSim.P2Same(asyncOut[i], z)) { diff++; SquishSim.P2Big(asyncOut[i], z, ref big); }
            }
            SoftBodySuite.Field.FieldDiag.Check(SquishSim.P2Line("wobble kick clear", diff, total, big));
        }

        // disp must hold only zeros outside dispIdx, or clearing dispIdx alone would leave
        // something behind that the full clear removed
        void P2DispCheck()
        {
            p2DispChecks++;
            int diff = 0, total = 0; float big = 0f;
            Vector3 z = Vector3.zero;
            int nv = Mathf.Min(disp.Length, everMember != null ? everMember.Length : 0);
            for (int i = 0; i < nv; i++)
            {
                if (everMember[i]) continue;
                total++;
                if (!SquishSim.P2Same(disp[i], z)) { diff++; SquishSim.P2Big(disp[i], z, ref big); }
            }
            SoftBodySuite.Field.FieldDiag.Check(SquishSim.P2Line("wobble disp clear", diff, total, big));
        }

        // the scale-and-add over dispIdx against the old pass over the whole body
        Vector3[] chkAddD, chkAddV;
        void P2AddSnap()
        {
            chkAddD = P2Copy(disp, chkAddD);
            chkAddV = P2Copy(bakedVerts, chkAddV);
        }

        void P2AddCompare(bool scale, float js)
        {
            p2AddChecks++;
            for (int i = 0; i < chkAddV.Length; i++)
            {
                if (scale) chkAddD[i] *= js;
                chkAddV[i] += chkAddD[i];
            }
            int nv = disp.Length, diff = 0; float big = 0f;
            for (int i = 0; i < nv; i++)
            {
                bool d = false;
                if (!SquishSim.P2Same(chkAddD[i], disp[i])) { d = true; SquishSim.P2Big(chkAddD[i], disp[i], ref big); }
                if (!SquishSim.P2Same(chkAddV[i], bakedVerts[i])) { d = true; SquishSim.P2Big(chkAddV[i], bakedVerts[i], ref big); }
                if (d) diff++;
            }
            SoftBodySuite.Field.FieldDiag.Check(SquishSim.P2Line("wobble sync add", diff, nv, big));
            if (p2AddChecks >= 8) { chkAddD = null; chkAddV = null; }
        }

        void P2FuseSnap()
        {
            chkHdOk = heldDisp != null && heldDisp.Length == disp.Length;
            if (chkHdOk) chkHd = P2Copy(heldDisp, chkHd);
            chkAo = P2Copy(asyncOut, chkAo);
            chkDd = P2Copy(disp, chkDd);
            chkBv = P2Copy(bakedVerts, chkBv);
        }

        void P2FuseCompare(bool lerp, bool scale, float js)
        {
            p2FuseChecks++;
            FuseRef(chkHdOk ? chkHd : null, chkAo, chkDd, chkBv, lerp, scale, js);
            int nv = disp.Length, diff = 0; float big = 0f;
            for (int i = 0; i < nv; i++)
            {
                bool d = false;
                if (!SquishSim.P2Same(chkDd[i], disp[i])) { d = true; SquishSim.P2Big(chkDd[i], disp[i], ref big); }
                if (!SquishSim.P2Same(chkBv[i], bakedVerts[i])) { d = true; SquishSim.P2Big(chkBv[i], bakedVerts[i], ref big); }
                if (chkHdOk && !SquishSim.P2Same(chkHd[i], heldDisp[i])) { d = true; SquishSim.P2Big(chkHd[i], heldDisp[i], ref big); }
                if (d) diff++;
            }
            SoftBodySuite.Field.FieldDiag.Check(SquishSim.P2Line("wobble async show", diff, nv, big));
            if (p2FuseChecks >= 8) { chkHd = null; chkAo = null; chkDd = null; chkBv = null; }
        }

        // ---------- weight-paint overlay ----------
        public void SetOverlay(bool on)
        {
            overlayOn = on;
            if (!on) { if (overlayGO != null) Object.Destroy(overlayGO); overlayGO = null; overlayMR = null; return; }
            if (!Alive) return;
            if (overlayGO == null)
            {
                overlayGO = new GameObject(smr.name + "_WobbleOverlay");
                overlayGO.transform.SetParent(go.transform, false);
                MeshFilter omf = overlayGO.AddComponent<MeshFilter>();
                omf.sharedMesh = display;                     // same live mesh
                overlayMR = overlayGO.AddComponent<MeshRenderer>();
                Shader sh = Shader.Find("Sprites/Default");
                if (sh == null) sh = Shader.Find("Unlit/Color");
                overlayMat = new Material(sh);
                overlayMat.color = new Color(1f, 1f, 1f, overlayOpacity);
                overlayMR.sharedMaterial = overlayMat;
            }
        }

        public void SetOverlayOpacity(float o)
        {
            overlayOpacity = Mathf.Clamp01(o);
            if (overlayMat != null) overlayMat.color = new Color(1f, 1f, 1f, overlayOpacity);
        }

        // paint the classic blue->cyan->green->yellow->red ramp for one region's weights
        public void RefreshOverlayColors(SquishRegion region)
        {
            if (display == null) return;
            int n = display.vertexCount;
            if (overlayColors == null || overlayColors.Length != n) overlayColors = new Color32[n];
            for (int i = 0; i < n; i++) overlayColors[i] = new Color32(40, 40, 160, 255);
            if (region != null)
                for (int i = 0; i < region.vertIndex.Count; i++)
                {
                    int vi = region.vertIndex[i]; if (vi >= n) continue;
                    overlayColors[vi] = Ramp(region.weight[i]);
                }
            display.colors32 = overlayColors;
        }

        static Color32 Ramp(float t)
        {
            t = Mathf.Clamp01(t);
            Color c;
            if (t < 0.25f) c = Color.Lerp(new Color(0.15f, 0.15f, 0.63f), Color.cyan, t / 0.25f);
            else if (t < 0.5f) c = Color.Lerp(Color.cyan, Color.green, (t - 0.25f) / 0.25f);
            else if (t < 0.75f) c = Color.Lerp(Color.green, Color.yellow, (t - 0.5f) / 0.25f);
            else c = Color.Lerp(Color.yellow, Color.red, (t - 0.75f) / 0.25f);
            return c;
        }

        // ---------- quick-select from skin weights ("vertex groups") ----------
        public List<string> BoneNamesWithWeights()
        {
            List<string> names = new List<string>();
            if (smr == null || smr.sharedMesh == null) return names;
            BoneWeight[] bw = smr.sharedMesh.boneWeights;
            bool[] used = new bool[smr.bones.Length];
            for (int i = 0; i < bw.Length; i++)
            {
                if (bw[i].weight0 > 0.01f && bw[i].boneIndex0 < used.Length) used[bw[i].boneIndex0] = true;
                if (bw[i].weight1 > 0.01f && bw[i].boneIndex1 < used.Length) used[bw[i].boneIndex1] = true;
                if (bw[i].weight2 > 0.01f && bw[i].boneIndex2 < used.Length) used[bw[i].boneIndex2] = true;
                if (bw[i].weight3 > 0.01f && bw[i].boneIndex3 < used.Length) used[bw[i].boneIndex3] = true;
            }
            for (int b = 0; b < used.Length; b++)
                if (used[b] && smr.bones[b] != null) names.Add(smr.bones[b].name);
            names.Sort();
            return names;
        }

        // Set a region's weights from a bone's skin weights (>= threshold). With
        // includeChildren, every bone further down that branch of the rig (all
        // descendants that skin this mesh) contributes too, e.g. picking a breast
        // root also grabs its tip/secondary bones.
        public void SelectFromBone(SquishRegion region, string boneName, float threshold, bool includeChildren)
        {
            SelectFromBoneOn(smr, region, boneName, threshold, includeChildren);
        }

        // Static variant usable on ANY SkinnedMeshRenderer (no proxy needed): lets the
        // same vertex-group selection be applied across multiple meshes.
        public static void SelectFromBoneOn(SkinnedMeshRenderer smr, SquishRegion region,
                                            string boneName, float threshold, bool includeChildren)
        {
            if (smr == null || smr.sharedMesh == null) return;
            Transform rootBone = null;
            for (int b = 0; b < smr.bones.Length; b++)
                if (smr.bones[b] != null && smr.bones[b].name == boneName) { rootBone = smr.bones[b]; break; }
            if (rootBone == null) return;

            bool[] pick = new bool[smr.bones.Length];
            for (int b = 0; b < smr.bones.Length; b++)
            {
                Transform t = smr.bones[b]; if (t == null) continue;
                if (t == rootBone) { pick[b] = true; continue; }
                if (includeChildren)
                    for (Transform p = t.parent; p != null; p = p.parent)
                        if (p == rootBone) { pick[b] = true; break; }
            }

            BoneWeight[] bw = smr.sharedMesh.boneWeights;
            region.vertIndex.Clear(); region.weight.Clear();
            for (int i = 0; i < bw.Length; i++)
            {
                float wv = 0f;
                if (bw[i].boneIndex0 < pick.Length && pick[bw[i].boneIndex0]) wv += bw[i].weight0;
                if (bw[i].boneIndex1 < pick.Length && pick[bw[i].boneIndex1]) wv += bw[i].weight1;
                if (bw[i].boneIndex2 < pick.Length && pick[bw[i].boneIndex2]) wv += bw[i].weight2;
                if (bw[i].boneIndex3 < pick.Length && pick[bw[i].boneIndex3]) wv += bw[i].weight3;
                if (wv >= threshold) { region.vertIndex.Add(i); region.weight.Add(Mathf.Clamp01(wv)); }
            }
        }

        // ---------- surface transfer (project weights onto another mesh) ----------
        // Collect this proxy's painted region as WORLD-space (position, weight) samples.
        public List<Vector4> RegionWorldSamples(SquishRegion region)
        {
            List<Vector4> pts = new List<Vector4>();
            if (!Alive || region == null) return pts;
            Transform tr = go.transform;
            for (int i = 0; i < region.vertIndex.Count; i++)
            {
                int vi = region.vertIndex[i];
                if (vi >= bakedVerts.Length) continue;
                Vector3 wp = tr.TransformPoint(bakedVerts[vi]);
                pts.Add(new Vector4(wp.x, wp.y, wp.z, region.weight[i]));
            }
            return pts;
        }

        // Project world-space weight samples onto a target mesh: each target vertex takes
        // the max falloff-weighted sample within `radius`. Spatial-hashed so Body->cloth
        // transfers stay fast even on high-poly meshes. Both meshes are baked in the SAME
        // avatar pose, so overlapping surfaces line up.
        public static int TransferWeights(SkinnedMeshRenderer target, SquishRegion region,
                                          List<Vector4> samples, float radius)
        {
            if (target == null || samples == null || samples.Count == 0) return 0;
            Mesh tmp = new Mesh();
            target.BakeMesh(tmp);
            Vector3[] tv = tmp.vertices;
            Transform tt = target.transform;
            bool tScaled = ProxyScale.Scaled(ProxyScale.BakeScale(target, tt.lossyScale));
            Matrix4x4 tM = tScaled ? ProxyScale.BakeToWorld(tt) : Matrix4x4.identity;

            float cell = Mathf.Max(0.005f, radius);
            Dictionary<long, List<int>> hash = new Dictionary<long, List<int>>();
            for (int s = 0; s < samples.Count; s++)
            {
                long k = CellKey(samples[s], cell);
                List<int> lst; if (!hash.TryGetValue(k, out lst)) { lst = new List<int>(); hash[k] = lst; }
                lst.Add(s);
            }

            region.vertIndex.Clear(); region.weight.Clear();
            float r2 = radius * radius;
            for (int i = 0; i < tv.Length; i++)
            {
                Vector3 wp = tScaled ? tM.MultiplyPoint3x4(tv[i]) : tt.TransformPoint(tv[i]);
                int cx = Mathf.FloorToInt(wp.x / cell), cy = Mathf.FloorToInt(wp.y / cell), cz = Mathf.FloorToInt(wp.z / cell);
                float best = 0f;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    long k = Key(cx + dx, cy + dy, cz + dz);
                    List<int> lst; if (!hash.TryGetValue(k, out lst)) continue;
                    for (int j = 0; j < lst.Count; j++)
                    {
                        Vector4 sm = samples[lst[j]];
                        float ddx = wp.x - sm.x, ddy = wp.y - sm.y, ddz = wp.z - sm.z;
                        float d2 = ddx * ddx + ddy * ddy + ddz * ddz;
                        if (d2 > r2) continue;
                        float w = sm.w * (1f - Mathf.Sqrt(d2) / radius);
                        if (w > best) best = w;
                    }
                }
                if (best > 0.01f) { region.vertIndex.Add(i); region.weight.Add(best); }
            }
            Object.Destroy(tmp);
            return region.vertIndex.Count;
        }

        static long CellKey(Vector4 p, float cell)
        {
            return Key(Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell), Mathf.FloorToInt(p.z / cell));
        }
        static long Key(int x, int y, int z)
        {
            return ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
        }

        // Rebuild only the sims from the current region weights (much lighter than a
        // full re-attach; used after paint strokes / blur / undo).
        public void RebuildSims(GameObject avatar, Animator anim)
        {
            // a paint rebuild comes in mid-frame, while this frame's worker may still be
            // stepping the old sims: let it finish before the list changes under it
            CollectAsync();
            if (!Alive || cfg == null) return;
            // full passes until the lists match the new sims (a region that fails to build
            // must not leave writes outside them)
            dispIdx = null; readIdx = null;
            // the sims are built from the display mesh, which is no longer uploaded while
            // hidden: give it this frame's shape first, exactly what it used to hold
            if (wobFramed && bakedVerts != null && display != null && display.vertexCount == bakedVerts.Length) UploadDisplay();
            sims.Clear();
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishSim s = new SquishSim();
                s.Build(cfg.regions[r].wobble, display, weldOf, weldMembers);
                ResolveRegionRefs(s, avatar, anim);
                sims.Add(s);
            }
            ResolveColliderMeshes(avatar);
            BuildIndexLists();
        }

        // ---------- vertex welding (dupes along UV seams / hard edges) ----------
        // Game meshes duplicate vertices wherever UVs or normals split; simulating the
        // copies independently TEARS the surface. Weld by position so the sim runs one
        // node per unique point and every duplicate moves identically.
        int[] weldOf;                 // mesh vertex -> weld group id
        List<int>[] weldMembers;      // weld group id -> all duplicate vertex indices

        void BuildWeldMap()
        {
            Vector3[] v = display.vertices;
            int n = v.Length;
            weldOf = new int[n];
            Dictionary<long, int> groupOf = new Dictionary<long, int>(n);
            List<List<int>> groups = new List<List<int>>();
            for (int i = 0; i < n; i++)
            {
                long k = ((long)(Mathf.RoundToInt(v[i].x * 10000f) & 0x1FFFFF) << 42)
                       | ((long)(Mathf.RoundToInt(v[i].y * 10000f) & 0x1FFFFF) << 21)
                       | (long)(Mathf.RoundToInt(v[i].z * 10000f) & 0x1FFFFF);
                int g;
                if (!groupOf.TryGetValue(k, out g)) { g = groups.Count; groupOf[k] = g; groups.Add(new List<int>(2)); }
                groups[g].Add(i);
                weldOf[i] = g;
            }
            weldMembers = groups.ToArray();
        }

        // ---------- blur (Laplacian smoothing of the painted weights) ----------
        int[][] meshAdj;   // full-mesh vertex adjacency, built lazily
        void EnsureAdjacency()
        {
            if (meshAdj != null || display == null) return;
            int n = display.vertexCount;
            List<int>[] adj = new List<int>[n];
            for (int i = 0; i < n; i++) adj[i] = new List<int>(6);
            int[] tris = display.triangles;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], cc = tris[t + 2];
                if (!adj[a].Contains(b)) { adj[a].Add(b); adj[b].Add(a); }
                if (!adj[b].Contains(cc)) { adj[b].Add(cc); adj[cc].Add(b); }
                if (!adj[a].Contains(cc)) { adj[a].Add(cc); adj[cc].Add(a); }
            }
            meshAdj = new int[n][];
            for (int i = 0; i < n; i++) meshAdj[i] = adj[i].ToArray();
        }

        // One smoothing pass: each affected vertex moves toward the average of its
        // neighbours' weights. The region EXPANDS into the one-ring around it so the
        // edge feathers outward instead of clipping.
        public void BlurRegion(SquishRegion region, float amount)
        {
            if (region == null || display == null) return;
            EnsureAdjacency();
            int n = display.vertexCount;
            float[] wFull = new float[n];
            for (int i = 0; i < region.vertIndex.Count; i++)
                if (region.vertIndex[i] < n) wFull[region.vertIndex[i]] = region.weight[i];

            // affected = region + its one-ring
            HashSet<int> touch = new HashSet<int>();
            for (int i = 0; i < region.vertIndex.Count; i++)
            {
                int vi = region.vertIndex[i]; if (vi >= n) continue;
                touch.Add(vi);
                int[] nb = meshAdj[vi];
                for (int j = 0; j < nb.Length; j++) touch.Add(nb[j]);
            }

            Dictionary<int, float> outW = new Dictionary<int, float>();
            foreach (int vi in touch)
            {
                int[] nb = meshAdj[vi];
                if (nb.Length == 0) { outW[vi] = wFull[vi]; continue; }
                float avg = 0f;
                for (int j = 0; j < nb.Length; j++) avg += wFull[nb[j]];
                avg /= nb.Length;
                outW[vi] = Mathf.Clamp01(Mathf.Lerp(wFull[vi], avg, amount));
            }

            region.vertIndex.Clear(); region.weight.Clear();
            foreach (KeyValuePair<int, float> kv in outW)
                if (kv.Value > 0.003f) { region.vertIndex.Add(kv.Key); region.weight.Add(kv.Value); }
        }

        // ---------- brush painting ----------
        // add/subtract weight around the point where the mouse ray passes the surface
        public bool PaintStroke(SquishRegion region, Ray worldRay, float radius, float strength, int mode)
        {
            if (!Alive || region == null) return false;
            Transform tr = go.transform;
            Vector3 ro = tr.InverseTransformPoint(worldRay.origin);
            Vector3 rd = tr.InverseTransformDirection(worldRay.direction).normalized;

            // nearest vertex to the ray = brush centre
            int hit = -1; float bestT = float.MaxValue; float bestD = radius;
            for (int i = 0; i < bakedVerts.Length; i++)
            {
                Vector3 v = bakedVerts[i] - ro;
                float t = Vector3.Dot(v, rd); if (t < 0f) continue;
                float d = (v - rd * t).magnitude;
                if (d < bestD || (d < bestD + 0.001f && t < bestT)) { bestD = d; hit = i; bestT = t; }
            }
            if (hit < 0) return false;

            Vector3 center = bakedVerts[hit];
            // sparse map for the region
            Dictionary<int, int> pos = new Dictionary<int, int>(region.vertIndex.Count);
            for (int i = 0; i < region.vertIndex.Count; i++) pos[region.vertIndex[i]] = i;

            float r2 = radius * radius;
            for (int i = 0; i < bakedVerts.Length; i++)
            {
                float d2 = (bakedVerts[i] - center).sqrMagnitude;
                if (d2 > r2) continue;
                float fall = 1f - Mathf.Sqrt(d2) / radius;      // linear falloff
                float delta = strength * fall * (mode == 1 ? -1f : 1f);
                int at;
                if (pos.TryGetValue(i, out at))
                {
                    float nw = Mathf.Clamp01(region.weight[at] + delta);
                    region.weight[at] = nw;
                }
                else if (delta > 0f)
                {
                    pos[i] = region.vertIndex.Count;
                    region.vertIndex.Add(i);
                    region.weight.Add(Mathf.Clamp01(delta));
                }
            }
            // prune zeros
            for (int i = region.vertIndex.Count - 1; i >= 0; i--)
                if (region.weight[i] <= 0.001f) { region.vertIndex.RemoveAt(i); region.weight.RemoveAt(i); }
            return true;
        }
    }
}
