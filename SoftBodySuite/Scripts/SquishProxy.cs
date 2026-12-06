using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Squish
{
    // the suite's shared types, seen under the names this file was written against
    using SquishMesh = SoftBodySuite.SuiteMesh;
    using SquishConfig = SoftBodySuite.SuiteConfig;
    using SquishSettings = SoftBodySuite.SuiteSettings;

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
        // The stage before this one hands its arrays straight over. The old build passed
        // the body between plugins by writing a hidden mesh and reading it back with
        // GetVertices, which cost a copy each way and put the stages a frame apart.
        public Vector3[] upVerts, upNormals;

        // what the next stage (and, at the very end, the cloth pass) reads
        public Vector3[] OutVerts { get { return bakedVerts; } }
        public Vector3[] OutNormals { get { return bakedNormals; } }
        public Vector3[] BaseVerts { get { return bakedVerts; } }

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
        readonly List<Vector3> scratch = new List<Vector3>();

        // Chaining with Wobble Studio: if that plugin already deforms this mesh, read ITS
        // output (jiggled vertices) as our base instead of re-baking the raw skin: the two
        // plugins stack (Wobble at execution order 19000, Squish at 20000) instead of
        // rendering two fighting copies. Its renderer is hidden; ours is the final image.
        MeshFilter wobbleSrc;
        MeshRenderer wobbleMR;
        int chainCheck;

        // overlay (weight-paint heatmap, Blender-style)
        GameObject overlayGO;
        MeshRenderer overlayMR;
        Material overlayMat;
        Color32[] overlayColors;
        public bool overlayOn;
        public float overlayOpacity = 0.75f;

        // ================= CLIP GUARD =================
        // Garments that cover this body's painted regions. Each painted body vertex binds
        // ONCE to the nearest garment triangle (barycentric + signed offset along the garment
        // normal). Every frame, at the FINAL write of the whole pipeline, any body vertex
        // that has reached or crossed its garment shell is pushed back inside. Because it
        // runs on the array that becomes the rendered mesh, nothing downstream can re-open
        // a poke-through, and it does not care how well the cloth tracks the body.
        public class ClipTarget
        {
            public SkinnedMeshRenderer smr;
            public readonly SkinCheck skin = new SkinCheck();   // does Unity skin smr (see ProxyScale)
            public Mesh bake;                       // reused garment bake
            public MeshFilter follow;               // a deformer's display copy, if one drives it
            public string followName;               // that copy's object name, built once
            public Vector3[] gv, gn;                // garment verts / normals (current frame)
            public int[] gt;                        // garment triangles
            public int[] bV, bG, bA, bB, bC;        // body vert (and its weld group) -> garment tri verts
            public float[] bwA, bwB, bwC, bW;       // barycentric + guard weight (paint * rim fade)
            public float[] bRest;                   // signed distance at bind time (the fit to preserve)
            public int[] need;                      // the garment verts the bindings read, ascending
            public bool bound;                      // bindings computed (binding is amortised)
            public int pen; public float penMax;    // measured penetration this window
            // what the garment's last bake was made from: a bake is repeated only when it changed
            public bool bakeValid; public Mesh bakedMesh;
            public Transform[] bones; public Matrix4x4[] boneM; public Matrix4x4 rendM; public float[] shapeW;
            public int bonesAge;
            // gv and gn hold the bake as of lastM; the next refresh may be skipped if that still stands
            public bool gvValid; public Matrix4x4 lastM;
        }
        readonly List<Vector3> clipScratch = new List<Vector3>();
        readonly List<ClipTarget> clipTargets = new List<ClipTarget>();
        bool clipBound; float clipBindT;
        int clipLastRange, clipLastClear, clipLastRim;
        int clipLastSig;                            // which garments the list excludes, as of the last bind
        public static SquishSettings settingsRef;   // plugin-global settings (clip guard options)
        public static SquishConfig configRef;
        GameObject avatarRef;
        ClipCore clipCore;                          // the correction state (see ClipCore)
        bool clipDirty = true;                      // the state restarts from nothing on the next frame
        int[] clipAdjStart, clipAdjNb;              // weld-group adjacency (correction smoothing)
        int[] clipMemStart, clipMemIdx;             // weld group -> its mesh vertices
        readonly List<ClipTarget> clipElig = new List<ClipTarget>();   // garments with bindings this frame
        readonly List<bool> clipOk = new List<bool>();                 // ...and whether each one refreshed
        List<int>[] clipAdjFor;                     // the weld map that adjacency was built from

        public bool Alive { get { return smr != null && go != null; } }
        public int VertexCount { get { return bakedVerts != null ? bakedVerts.Length : 0; } }
        public Vector3[] BakedVerts { get { return bakedVerts; } }
        public Transform Root { get { return go != null ? go.transform : null; } }

        // keeps the proxy at the inverse of the renderer's world scale (see ProxyScale)
        // every frame, so a scale change after attach is followed
        bool scaleLogged;
        Vector3 clipScale;   // the renderer's bake scale when the clip guard was last bound
        readonly SkinCheck skin = new SkinCheck();   // does Unity skin smr (see ProxyScale)
        public void SyncScale()
        {
            if (go == null || smr == null) return;
            Vector3 ls = smr.transform.lossyScale;
            Vector3 bs = ProxyScale.BakeScale(smr, ls, skin);
            if (!ProxyScale.Sync(go.transform, bs)) return;
            // the guard's rest distances are metres at the old size: bind again past 1%
            if ((bs - clipScale).sqrMagnitude > 1e-4f * clipScale.sqrMagnitude) { clipScale = bs; ClipGuardInvalidate(); }
            if (scaleLogged) return;
            scaleLogged = true;
            Debug.Log("[Squish] '" + smr.name + "' scale changed after attach: lossyScale=" + ls.ToString("0.###"));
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
            BuildWeldMap();

            go = new GameObject(smr.name + "_SquishProxy");
            go.transform.SetParent(smr.transform, false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            clipScale = ProxyScale.BakeScale(smr, smr.transform.lossyScale, skin);
            ProxyScale.Sync(go.transform, clipScale);
            mf = go.AddComponent<MeshFilter>(); mf.sharedMesh = display;
            mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = smr.sharedMaterials;
            mr.shadowCastingMode = smr.shadowCastingMode;
            mr.receiveShadows = smr.receiveShadows;

            smr.forceRenderingOff = true;   // hide original but keep it animating
            FindWobbleProxy();

            // one-shot diagnostics: scale/space mismatches show up here in the log
            Debug.Log("[Squish] attach '" + smr.name + "' verts=" + n
                + " lossyScale=" + smr.transform.lossyScale.ToString("0.###")
                + " bakeBounds=" + baked.bounds.size.ToString("0.###")
                + " smrLocalBounds=" + smr.localBounds.size.ToString("0.###"));
            ProxyScale.CheckBounds("[Squish]", smr, baked.bounds, go.transform, skin);

            avatarRef = avatar;
            // build sims
            sims.Clear();
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishSim s = new SquishSim();
                s.Build(cfg.regions[r].squish, display, weldOf, weldMembers);
                BuildEvacClusters(s, cfg.regions[r].squish);
                ResolveRegionRefs(s, avatar, anim);
                sims.Add(s);
            }
            ResolveColliderMeshes(avatar);
            BuildTouched();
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

        List<SkinnedMeshRenderer> allColSmrs;   // resolved targets for a "*" (all meshes) collider

        public void ResolveColliderMeshes(GameObject avatar)
        {
            colMeshSmr.Clear(); colMeshCloud.Clear(); allColSmrs = null;
            if (avatar == null || cfg == null) return;
            SkinnedMeshRenderer[] rends = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int r = 0; r < cfg.regions.Count; r++)
                for (int c = 0; c < cfg.regions[r].squish.colliders.Count; c++)
                {
                    string nm = cfg.regions[r].squish.colliders[c].mesh;
                    if (string.IsNullOrEmpty(nm) || colMeshSmr.ContainsKey(nm)) continue;
                    if (nm == "*")
                    {
                        colMeshSmr["*"] = null;
                        allColSmrs = new List<SkinnedMeshRenderer>();
                        for (int i = 0; i < rends.Length; i++)
                            if (rends[i] != null && rends[i].sharedMesh != null) allColSmrs.Add(rends[i]);
                        continue;
                    }
                    for (int i = 0; i < rends.Length; i++)
                        if (rends[i] != null && rends[i].name == nm) { colMeshSmr[nm] = rends[i]; break; }
                }
        }

        // Reduce every referenced collider mesh ONCE to auto-fitted bone capsules (see
        // MeshColliderCloud): no per-frame baking. When the collider is the region's OWN
        // mesh, painted vertices are excluded so the region doesn't collide with itself:
        // hands (same mesh) still squish the chest.
        // scratch for the per-frame region scans (a copy of each region's paint lists)
        readonly List<Vector4> regBoundsL = new List<Vector4>();
        int[] scanVi; float[] scanW; bool[] scanMark;

        void CopyPaint(SquishRegion reg)
        {
            int cv = reg.vertIndex.Count > reg.weight.Count ? reg.vertIndex.Count : reg.weight.Count;
            if (scanVi == null || scanVi.Length < cv) { scanVi = new int[cv + 256]; scanW = new float[cv + 256]; }
            reg.vertIndex.CopyTo(scanVi);
            reg.weight.CopyTo(scanW, 0);
        }

        // how many different vertices the regions paint above the self-collider cut (what the
        // cloud's build was made against); the set itself is only made when a build needs it
        int CountSelfExcluded()
        {
            if (scanMark == null || scanMark.Length < bakedVerts.Length) scanMark = new bool[bakedVerts.Length];
            int count = 0; bool outside = false;
            for (int r = 0; r < cfg.regions.Count && !outside; r++)
            {
                SquishRegion reg = cfg.regions[r].squish;
                CopyPaint(reg);
                for (int v = 0; v < reg.vertIndex.Count; v++)
                {
                    if (scanW[v] <= 0.15f) continue;
                    int vi = scanVi[v];
                    if (vi < 0 || vi >= scanMark.Length) { outside = true; break; }
                    if (!scanMark[vi]) { scanMark[vi] = true; count++; }
                }
            }
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishRegion reg = cfg.regions[r].squish;
                CopyPaint(reg);
                for (int v = 0; v < reg.vertIndex.Count; v++)
                {
                    int vi = scanVi[v];
                    if (vi >= 0 && vi < scanMark.Length) scanMark[vi] = false;
                }
            }
            return outside ? SelfExcludeSet().Count : count;
        }

        HashSet<int> SelfExcludeSet()
        {
            HashSet<int> set = new HashSet<int>();
            for (int r = 0; r < cfg.regions.Count; r++)
                for (int v = 0; v < cfg.regions[r].squish.vertIndex.Count; v++)
                    if (cfg.regions[r].squish.weight[v] > 0.15f) set.Add(cfg.regions[r].squish.vertIndex[v]);
            return set;
        }

        void UpdateColliderClouds()
        {
            if (colMeshSmr.Count == 0) return;
            if (colBakeScratch == null) { colBakeScratch = new Mesh(); colBakeScratch.MarkDynamic(); }
            Transform tr = go.transform;

            // bounding spheres of the painted regions (proxy-local): only discs near these
            // stay active, so far-away body parts cost nothing
            List<Vector4> regBounds = regBoundsL;
            regBounds.Clear();
            int nbv = bakedVerts.Length;
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishRegion reg = cfg.regions[r].squish;
                if (!reg.enabled || reg.vertIndex.Count == 0) continue;
                CopyPaint(reg);
                int cv = reg.vertIndex.Count;
                float sx = 0f, sy = 0f, sz = 0f; int cnt = 0;
                for (int v = 0; v < cv; v++)
                {
                    int vi = scanVi[v];
                    if (vi < nbv && scanW[v] > 0.05f) { Vector3 b = bakedVerts[vi]; sx = sx + b.x; sy = sy + b.y; sz = sz + b.z; cnt++; }
                }
                if (cnt == 0) continue;
                float cx = sx / cnt, cy = sy / cnt, cz = sz / cnt;
                float rr = 0f;
                for (int v = 0; v < cv; v++)
                {
                    int vi = scanVi[v];
                    if (vi < nbv && scanW[v] > 0.05f)
                    {
                        Vector3 b = bakedVerts[vi];
                        float dx = b.x - cx, dy = b.y - cy, dz = b.z - cz;
                        float d = dx * dx + dy * dy + dz * dz;
                        if (d > rr) rr = d;
                    }
                }
                regBounds.Add(new Vector4(cx, cy, cz, Mathf.Sqrt(rr) + 0.14f));   // slack >= the sleep gate's pre-wake margin
            }

            int selfCount = -1;
            foreach (KeyValuePair<string, SkinnedMeshRenderer> kv in colMeshSmr)
            {
                SkinnedMeshRenderer csmr = kv.Value;
                bool all = kv.Key == "*";
                if (csmr == null && !all) continue;
                bool self = all || ReferenceEquals(csmr, smr);
                if (self && selfCount < 0) selfCount = CountSelfExcluded();

                MeshColliderCloud cloud;
                if (!colMeshCloud.TryGetValue(kv.Key, out cloud)) { cloud = new MeshColliderCloud(); colMeshCloud[kv.Key] = cloud; }

                // skin gap: use the largest radius any collider entry asked for on this mesh
                float rad = 0.015f;
                for (int r = 0; r < cfg.regions.Count; r++)
                    for (int c = 0; c < cfg.regions[r].squish.colliders.Count; c++)
                        if (cfg.regions[r].squish.colliders[c].mesh == kv.Key && cfg.regions[r].squish.colliders[c].radius > rad)
                            rad = cfg.regions[r].squish.colliders[c].radius;
                cloud.radius = rad;

                int excluded = self && selfCount >= 0 ? selfCount : 0;
                if (!cloud.HasBuild(excluded))
                {
                    HashSet<int> selfExclude = self ? SelfExcludeSet() : null;
                    List<Vector3> regionWorld = new List<Vector3>();
                    for (int r = 0; r < cfg.regions.Count; r++)
                    {
                        SquishRegion reg = cfg.regions[r].squish;
                        for (int v = 0; v < reg.vertIndex.Count; v++)
                        {
                            int vi = reg.vertIndex[v];
                            if (vi < bakedVerts.Length && reg.weight[v] > 0.15f)
                                regionWorld.Add(tr.TransformPoint(bakedVerts[vi]));
                        }
                    }
                    if (all) cloud.BuildFromSkinMulti(allColSmrs, smr, selfExclude, regionWorld);
                    else cloud.BuildFromSkin(csmr, selfExclude, regionWorld);
                    Debug.Log("[Squish] built " + (all ? "(all meshes)" : kv.Key) + " capsule colliders");
                }
                cloud.UpdateFrame(tr, regBounds);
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

        // union-select from MULTIPLE bone groups (weights summed, then clamped). Kept as it was
        // for the multi-mesh apply, which picks garment regions from the body's bones.
        public static void SelectFromBonesOn(SkinnedMeshRenderer smr, SoftBodySuite.SuiteRegion region,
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

        // What the last group pick found, one entry per ticked group, for the status line.
        public static string lastPickReport = "";

        // The group pick in the window. Each ticked group (a bone, plus its children when
        // that is on) is scaled so its own strongest vert is 1 before the groups are added
        // up, and the threshold is a share of that peak. Without this, a group whose bone
        // only ever owns a third of a vert (butt and thigh helper bones that share their
        // verts with the hips and legs) fell under the absolute threshold almost everywhere:
        // ticking two such groups showed only the one that happened to reach it, and the
        // little that got through was painted so faintly it barely moved. Groups whose
        // bones already reach 1 (breast bones) come out exactly as before.
        // Reads every influence of the vert (GetAllBoneWeights), not just the first four,
        // and every bone carrying a ticked name, not only the first one found.
        public static void SelectFromBoneGroups(SkinnedMeshRenderer smr, SoftBodySuite.SuiteRegion region,
                                                List<string> boneNames, float threshold, bool includeChildren)
        {
            lastPickReport = "";
            if (smr == null || smr.sharedMesh == null || boneNames == null || boneNames.Count == 0) return;
            Transform[] bones = smr.bones;
            int K = boneNames.Count;
            // which groups each bone belongs to (a bone can sit in two ticked branches)
            List<int>[] groupsOf = new List<int>[bones.Length];
            bool[] found = new bool[K];
            HashSet<Transform> skinBones = new HashSet<Transform>();
            for (int b = 0; b < bones.Length; b++) if (bones[b] != null) skinBones.Add(bones[b]);
            for (int k = 0; k < K; k++)
            {
                for (int b = 0; b < bones.Length; b++)
                {
                    Transform t = bones[b]; if (t == null) continue;
                    bool inGroup = t.name == boneNames[k];
                    if (!inGroup && includeChildren)
                        for (Transform pp = t.parent; pp != null; pp = pp.parent)
                            if (pp.name == boneNames[k] && skinBones.Contains(pp)) { inGroup = true; break; }
                    if (!inGroup) continue;
                    if (t.name == boneNames[k]) found[k] = true;
                    if (groupsOf[b] == null) groupsOf[b] = new List<int>(2);
                    if (!groupsOf[b].Contains(k)) groupsOf[b].Add(k);
                }
            }

            Mesh mesh = smr.sharedMesh;
            int nv = mesh.vertexCount;
            var bpv = mesh.GetBonesPerVertex();
            var all = mesh.GetAllBoneWeights();
            bool full = bpv.Length == nv && all.Length > 0;
            BoneWeight[] bw = full ? null : mesh.boneWeights;
            if (!full && (bw == null || bw.Length != nv)) return;

            float[] acc = new float[K];
            float[] peak = new float[K];
            int[] touched = new int[K];
            // pass 1: each group's own strongest vert
            int run = 0;
            for (int v = 0; v < nv; v++)
            {
                System.Array.Clear(acc, 0, K);
                if (full)
                {
                    int n = bpv[v];
                    for (int j = 0; j < n; j++) AddInfluence(acc, groupsOf, all[run + j].boneIndex, all[run + j].weight);
                    run += n;
                }
                else AddLegacy(acc, groupsOf, bw[v]);
                for (int k = 0; k < K; k++)
                {
                    if (acc[k] > peak[k]) peak[k] = acc[k];
                    if (acc[k] > 0.001f) touched[k]++;
                }
            }
            // pass 2: add the scaled groups, keep what clears the threshold
            region.vertIndex.Clear(); region.weight.Clear();
            run = 0;
            for (int v = 0; v < nv; v++)
            {
                System.Array.Clear(acc, 0, K);
                if (full)
                {
                    int n = bpv[v];
                    for (int j = 0; j < n; j++) AddInfluence(acc, groupsOf, all[run + j].boneIndex, all[run + j].weight);
                    run += n;
                }
                else AddLegacy(acc, groupsOf, bw[v]);
                float wv = 0f;
                for (int k = 0; k < K; k++) if (peak[k] > 1e-4f) wv += acc[k] / peak[k];
                if (wv > 0f && wv >= threshold) { region.vertIndex.Add(v); region.weight.Add(Mathf.Clamp01(wv)); }
            }

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int k = 0; k < K; k++)
            {
                if (k > 0) sb.Append(", ");
                sb.Append(boneNames[k]);
                if (!found[k]) sb.Append(" (not on this mesh)");
                else if (peak[k] <= 1e-4f) sb.Append(" (no skin weight)");
                else sb.Append(" reaches ").Append((peak[k] * 100f).ToString("0")).Append("%");
            }
            lastPickReport = sb.ToString();
            Debug.Log("[Squish] group pick for '" + region.name + "' on '" + smr.name + "' ("
                + (full ? "all influences" : "first 4 influences") + ", threshold "
                + (threshold * 100f).ToString("0") + "% of each group's peak): " + lastPickReport
                + " -> " + region.vertIndex.Count + " verts");
        }

        static void AddInfluence(float[] acc, List<int>[] groupsOf, int bone, float w)
        {
            if (w <= 0f || bone < 0 || bone >= groupsOf.Length) return;
            List<int> g = groupsOf[bone];
            if (g == null) return;
            for (int i = 0; i < g.Count; i++) acc[g[i]] += w;
        }

        static void AddLegacy(float[] acc, List<int>[] groupsOf, BoneWeight b)
        {
            AddInfluence(acc, groupsOf, b.boneIndex0, b.weight0);
            AddInfluence(acc, groupsOf, b.boneIndex1, b.weight1);
            AddInfluence(acc, groupsOf, b.boneIndex2, b.weight2);
            AddInfluence(acc, groupsOf, b.boneIndex3, b.weight3);
        }

        // Derive which bones "own" a painted region: accumulate each bone's skin weight
        // across the painted verts (scaled by paint weight), keep bones holding at least
        // `shareCutoff` of the total. Uses the FULL multi-weight arrays (not the legacy
        // 4-wide API) so >4-influence meshes count every influence. Strongest first.
        public List<string> DeriveRegionBones(SoftBodySuite.SuiteRegion region, float shareCutoff)
        {
            List<string> outNames = new List<string>();
            if (smr == null || smr.sharedMesh == null || region == null || region.vertIndex.Count == 0) return outNames;
            Mesh mesh = smr.sharedMesh;
            var bpv = mesh.GetBonesPerVertex();
            var all = mesh.GetAllBoneWeights();
            Dictionary<int, float> tally = new Dictionary<int, float>();
            float total = 0f;
            if (bpv.Length > 0)
            {
                // prefix offsets so the sparse painted verts can index their weight runs
                int[] start = new int[bpv.Length];
                int run = 0;
                for (int v = 0; v < bpv.Length; v++) { start[v] = run; run += bpv[v]; }
                for (int i = 0; i < region.vertIndex.Count; i++)
                {
                    int vi = region.vertIndex[i];
                    if (vi < 0 || vi >= bpv.Length) continue;
                    float pw = region.weight[i];
                    int s = start[vi], n = bpv[vi];
                    for (int j = 0; j < n; j++)
                    {
                        BoneWeight1 b1 = all[s + j];
                        float c = b1.weight * pw;
                        if (c <= 0f) continue;
                        float cur; tally.TryGetValue(b1.boneIndex, out cur); tally[b1.boneIndex] = cur + c;
                        total += c;
                    }
                }
            }
            else
            {
                BoneWeight[] bw = mesh.boneWeights;
                for (int i = 0; i < region.vertIndex.Count; i++)
                {
                    int vi = region.vertIndex[i];
                    if (vi < 0 || vi >= bw.Length) continue;
                    float pw = region.weight[i];
                    Acc(tally, bw[vi].boneIndex0, bw[vi].weight0 * pw);
                    Acc(tally, bw[vi].boneIndex1, bw[vi].weight1 * pw);
                    Acc(tally, bw[vi].boneIndex2, bw[vi].weight2 * pw);
                    Acc(tally, bw[vi].boneIndex3, bw[vi].weight3 * pw);
                }
                foreach (KeyValuePair<int, float> kv in tally) total += kv.Value;
            }
            if (total <= 0f) return outNames;
            List<KeyValuePair<int, float>> ranked = new List<KeyValuePair<int, float>>(tally);
            ranked.Sort(delegate(KeyValuePair<int, float> a, KeyValuePair<int, float> b) { return b.Value.CompareTo(a.Value); });
            for (int i = 0; i < ranked.Count; i++)
            {
                if (ranked[i].Value / total < shareCutoff) break;   // sorted, safe to stop
                int bi = ranked[i].Key;
                if (bi >= 0 && bi < smr.bones.Length && smr.bones[bi] != null) outNames.Add(smr.bones[bi].name);
            }
            return outNames;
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
            CollectAsync();   // never tear arrays out from under a running worker
            RestoreEvacBones();
            if (wobbleMR != null) wobbleMR.enabled = true;   // hand rendering back to Wobble
            wobbleSrc = null; wobbleMR = null;
            // keep the original hidden if Wobble Studio still drives this mesh
            if (smr != null)
                smr.forceRenderingOff = FindChainSource() != null;   // any LIVE upstream proxy keeps it hidden
            if (go != null) { go.SetActive(false); Object.Destroy(go); }        // hide NOW (Destroy is end-of-frame)
            if (overlayGO != null) { overlayGO.SetActive(false); Object.Destroy(overlayGO); }
            if (baked != null) Object.Destroy(baked);
            if (display != null) Object.Destroy(display);
            if (colBakeScratch != null) Object.Destroy(colBakeScratch);
            ClipGuardInvalidate();   // destroys the per-garment bake meshes
            go = null; overlayGO = null; baked = null; display = null; smr = null; colBakeScratch = null;
            sims.Clear(); colMeshSmr.Clear(); colMeshCloud.Clear();
            for (int i = 0; i < dbgPool.Count; i++) if (dbgPool[i] != null) Object.Destroy(dbgPool[i].gameObject);
            dbgPool.Clear();
        }

        // Squish is the FINAL chain stage: take the most-processed upstream output
        // (Jello > SoftBody > Wobble) so the marshmallow squish lands on top of the jiggle
        // The suite hands verts over directly, so looking for an upstream proxy
        // GameObject is not just unnecessary: it is wrong. A stage that is switched
        // off keeps its last mesh, and reading it would freeze the body.
        public static bool directChain;

        Transform FindChainSource()
        {
            if (directChain) return null;
            if (smr == null) return null;
            Transform t = smr.transform.Find(smr.name + "_JelloProxy");
            if (t != null && t.gameObject.activeSelf) return t;
            t = smr.transform.Find(smr.name + "_SoftBodyProxy");
            if (t != null && t.gameObject.activeSelf) return t;
            t = smr.transform.Find(smr.name + "_WobbleProxy");
            return (t != null && t.gameObject.activeSelf) ? t : null;   // pending-destroy corpses are inactive
        }

        void FindWobbleProxy()
        {
            wobbleSrc = null; wobbleMR = null;
            Transform t = FindChainSource();
            if (t == null) return;
            MeshFilter mfW = t.GetComponent<MeshFilter>();
            if (mfW == null || mfW.sharedMesh == null || mfW.sharedMesh.vertexCount != bakedVerts.Length) return;
            wobbleSrc = mfW;
            wobbleMR = t.GetComponent<MeshRenderer>();
            if (wobbleMR != null) wobbleMR.enabled = false;   // we render the final result
            Debug.Log("[Squish] chaining to " + t.name + " output on '" + smr.name + "'");
        }

        // ---------- troubleshooting: F10 toggles collider draw + perf log ----------
        public static bool debugDraw;
        List<Transform> dbgPool = new List<Transform>();
        static Material dbgMat;
        float msBake, msSim, dbgLogT;
        bool dispBoundsSet;
        public static bool halfRate;                 // set by the plugin from settings
        public static bool halfRateLerp;
        public static bool asyncSim;
        bool frameFlip; Vector3[] heldDisp, heldPrev; bool heldValid;
        // async worker state: inputs captured main-side, worker writes asyncOut, main
        // applies it NEXT frame (1 frame of physics latency). Joined in Frame() before
        // anything touches sim arrays or clouds.
        readonly System.Threading.ManualResetEventSlim asyncDone = new System.Threading.ManualResetEventSlim(true);
        Vector3[] asyncBaked, asyncNormals, asyncOut;
        bool[] asyncAwake; bool asyncKicked, asyncBroken;
        float asyncPdt; Vector3 asyncLocalDown; int asyncSubsteps;

        void CollectAsync()
        {
            if (!asyncKicked) return;
            if (!asyncDone.Wait(100))
            {
                asyncBroken = true;
                Debug.LogWarning("[Squish] async physics worker timed out: reverting to synchronous");
            }
            asyncKicked = false;
            for (int r = 0; r < sims.Count; r++)
                if (sims[r].pendingBlewUp)
                {
                    sims[r].pendingBlewUp = false;
                    Debug.LogWarning("[Squish] region '" + sims[r].cfg.name + "' destabilised (NaN/huge offset): state reset");
                }
            PollChecks();
        }

        // self-check results are written by whichever thread ran the sim and logged here
        void PollChecks()
        {
            for (int r = 0; r < sims.Count; r++)
            {
                string m = sims[r].p2Log;
                if (m == null) continue;
                sims[r].p2Log = null;
                string[] lines = m.Split(new char[] { (char)10 });
                for (int i = 0; i < lines.Length; i++) SoftBodySuite.Field.FieldDiag.Check(lines[i]);
            }
        }

        // The mesh vertices the sims can move, in index order. Their displacement is zero
        // everywhere else, so clearing, scaling and adding it only needs these.
        int[] touchIdx;

        void BuildTouched()
        {
            CollectAsync();
            int nv = bakedVerts != null ? bakedVerts.Length : 0;
            bool[] mark = new bool[nv];
            for (int r = 0; r < sims.Count; r++) sims[r].MarkMembers(mark);
            int c = 0;
            for (int v = 0; v < nv; v++) if (mark[v]) c++;
            touchIdx = new int[c];
            c = 0;
            for (int v = 0; v < nv; v++) if (mark[v]) touchIdx[c++] = v;
            // whatever the old set left in the displacement arrays is dropped with it
            if (disp != null) System.Array.Clear(disp, 0, disp.Length);
            if (heldDisp != null) System.Array.Clear(heldDisp, 0, heldDisp.Length);
            if (heldPrev != null) System.Array.Clear(heldPrev, 0, heldPrev.Length);
            if (asyncOut != null) System.Array.Clear(asyncOut, 0, asyncOut.Length);
        }

        void AsyncJob(object state)
        {
            try
            {
                float sdt = asyncPdt / Mathf.Max(1, asyncSubsteps);
                for (int r = 0; r < sims.Count; r++)
                {
                    SquishSim sim = sims[r];
                    if (sim.cfg == null || !sim.cfg.enabled) continue;
                    if (asyncAwake != null && r < asyncAwake.Length && asyncAwake[r])
                    {
                        sim.StepDynamicsMulti(asyncBaked, asyncNormals, sdt, asyncSubsteps, asyncLocalDown);
                        sim.FieldAndWrite(asyncBaked, asyncNormals, asyncOut, asyncPdt, sims, null);
                    }
                    else sim.SleepFrame(asyncOut, asyncPdt);
                }
            }
            catch (System.Exception) { }
            finally { asyncDone.Set(); }
        }
        System.Diagnostics.Stopwatch swDbg = new System.Diagnostics.Stopwatch();

        // ---------- evacuation driver bones ----------
        // Bones dedicated to a region (breast bones etc.) get TRANSLATED away when a press
        // exceeds the dent limiter. Messy-rig rules: pick only bones whose influence is
        // mostly inside the region (>60%), then drive only the TOPMOST bone of each chain:
        // nested/overlapping children just ride along, so bones can never fight each other.
        // No scaling is applied to bones at all (squash lives in the mesh blob layer).
        void BuildEvacClusters(SquishSim sim, SquishRegion region)
        {
            sim.evacBones = null; sim.evacClusterCount = 0;
            sim.evacBones2 = null; sim.evacCluster2Count = 0;
            Mesh mesh = smr != null ? smr.sharedMesh : null;
            BoneWeight[] bw = mesh != null ? mesh.boneWeights : null;
            Transform[] bones = smr != null ? smr.bones : null;
            if (bw == null || bw.Length == 0 || bones == null || bones.Length == 0) return;
            int nb = bones.Length;
            float[] regW = new float[nb]; float[] totW = new float[nb];
            for (int i = 0; i < bw.Length; i++)
            {
                BoneWeight b4 = bw[i];
                if (b4.boneIndex0 >= 0 && b4.boneIndex0 < nb) totW[b4.boneIndex0] += b4.weight0;
                if (b4.boneIndex1 >= 0 && b4.boneIndex1 < nb) totW[b4.boneIndex1] += b4.weight1;
                if (b4.boneIndex2 >= 0 && b4.boneIndex2 < nb) totW[b4.boneIndex2] += b4.weight2;
                if (b4.boneIndex3 >= 0 && b4.boneIndex3 < nb) totW[b4.boneIndex3] += b4.weight3;
            }
            for (int v = 0; v < region.vertIndex.Count; v++)
            {
                int vi = region.vertIndex[v];
                if (vi >= bw.Length || region.weight[v] < 0.2f) continue;
                BoneWeight b4 = bw[vi];
                if (b4.boneIndex0 >= 0 && b4.boneIndex0 < nb) regW[b4.boneIndex0] += b4.weight0;
                if (b4.boneIndex1 >= 0 && b4.boneIndex1 < nb) regW[b4.boneIndex1] += b4.weight1;
                if (b4.boneIndex2 >= 0 && b4.boneIndex2 < nb) regW[b4.boneIndex2] += b4.weight2;
                if (b4.boneIndex3 >= 0 && b4.boneIndex3 < nb) regW[b4.boneIndex3] += b4.weight3;
            }
            float regTotal = 0f;
            for (int b = 0; b < nb; b++) regTotal += regW[b];
            if (regTotal < 1f) return;
            List<int> cand = new List<int>();
            for (int b = 0; b < nb; b++)
                if (bones[b] != null && regW[b] > regTotal * 0.03f && regW[b] > totW[b] * 0.6f)
                    cand.Add(b);
            List<Transform> roots = new List<Transform>();
            for (int ci = 0; ci < cand.Count; ci++)
            {
                int b = cand[ci];
                bool hasAnc = false;
                for (int ai = 0; ai < cand.Count && !hasAnc; ai++)
                {
                    if (cand[ai] == b) continue;
                    for (Transform pp = bones[b].parent; pp != null; pp = pp.parent)
                        if (pp == bones[cand[ai]]) { hasAnc = true; break; }
                }
                if (!hasAnc && !roots.Contains(bones[b])) roots.Add(bones[b]);
            }
            if (roots.Count == 0) return;
            sim.evacBones = roots.ToArray();
            sim.evacClusterCount = roots.Count;
            sim.evacClusterPos = new Vector3[roots.Count];
            sim.evacClusterDir = new Vector3[roots.Count];
            sim.evacClusterExc = new float[roots.Count];
            sim.evacCurW = new Vector3[roots.Count];
            sim.evacAppliedW = new Vector3[roots.Count];
            string[] names = new string[roots.Count];
            for (int i = 0; i < roots.Count; i++) names[i] = roots[i].name;
            Debug.Log("[Squish] evac driver bones for '" + region.name + "': " + string.Join(", ", names));
            // "evacuate ALL bones": every candidate that is NOT a chain root becomes a
            // second-set driver (nested breast bones etc.). Always built: the slider
            // gates the gain live, so 0 keeps today's exact behaviour with no rebuild.
            List<Transform> kids = new List<Transform>();
            for (int ci = 0; ci < cand.Count; ci++)
                if (!roots.Contains(bones[cand[ci]]) && !kids.Contains(bones[cand[ci]]))
                    kids.Add(bones[cand[ci]]);
            if (kids.Count > 0)
            {
                sim.evacBones2 = kids.ToArray();
                sim.evacCluster2Count = kids.Count;
                sim.evacCluster2Pos = new Vector3[kids.Count];
                sim.evacCluster2Dir = new Vector3[kids.Count];
                sim.evacCluster2Exc = new float[kids.Count];
                sim.evacCur2W = new Vector3[kids.Count];
                sim.evacApplied2W = new Vector3[kids.Count];
                string[] kn = new string[kids.Count];
                for (int i = 0; i < kids.Count; i++) kn[i] = kids[i].name;
                Debug.Log("[Squish] evac CHILD bones for '" + region.name + "': " + string.Join(", ", kn));
            }
        }

        // per frame BEFORE baking: undo last frame's offsets, spring toward the sim's
        // latest per-cluster targets, apply. Purely additive translation per frame, so it
        // composes with animation/tracking and never accumulates.
        void ApplyEvacBones(float dt)
        {
            float ease = 1f - Mathf.Exp(-8f * dt);
            for (int s = 0; s < sims.Count; s++)
            {
                SquishSim sim = sims[s];
                if (sim.evacBones == null) continue;
                float gain = Mathf.Clamp(sim.cfg.evacBone, 0f, 2f);
                for (int k = 0; k < sim.evacBones.Length; k++)
                {
                    Transform b = sim.evacBones[k];
                    if (b == null) continue;
                    // undo in PARENT-LOCAL space. A world-space undo leaks (R−I)·offset into
                    // localPosition every frame an ancestor ROTATES (dance anims): offsets
                    // ratcheted up over loops and the breasts slowly extended. Local
                    // add/subtract is exact under any ancestor motion.
                    b.localPosition -= sim.evacAppliedW[k];
                    sim.evacClusterPos[k] = go.transform.InverseTransformPoint(b.position);
                    Vector3 tgtL = sim.cfg.enabled ? sim.evacClusterDir[k] * (sim.evacClusterExc[k] * gain * 3f) : Vector3.zero;
                    float tm = tgtL.magnitude;
                    if (tm > 0.2f) tgtL *= 0.2f / tm;
                    sim.evacCurW[k] = Vector3.Lerp(sim.evacCurW[k], go.transform.TransformVector(tgtL), ease);
                    Vector3 loc = b.parent != null ? b.parent.InverseTransformVector(sim.evacCurW[k]) : sim.evacCurW[k];
                    b.localPosition += loc;
                    sim.evacAppliedW[k] = loc;   // parent-local from here on
                }
                // CHILD set second (roots first: children inherit the parent's fresh shift
                // through the hierarchy, then add their own on top). World-space per-bone
                // undo/apply composes exactly through nesting; feedback keeps it stable.
                if (sim.evacBones2 != null)
                {
                    float gain2 = gain * Mathf.Clamp(sim.cfg.evacAllBones, 0f, 2f);
                    for (int k = 0; k < sim.evacBones2.Length; k++)
                    {
                        Transform b = sim.evacBones2[k];
                        if (b == null) continue;
                        b.localPosition -= sim.evacApplied2W[k];   // parent-local undo (see roots)
                        sim.evacCluster2Pos[k] = go.transform.InverseTransformPoint(b.position);
                        Vector3 tgtL = (sim.cfg.enabled && gain2 > 0.001f)
                            ? sim.evacCluster2Dir[k] * (sim.evacCluster2Exc[k] * gain2 * 3f) : Vector3.zero;
                        float tm = tgtL.magnitude;
                        if (tm > 0.2f) tgtL *= 0.2f / tm;
                        sim.evacCur2W[k] = Vector3.Lerp(sim.evacCur2W[k], go.transform.TransformVector(tgtL), ease);
                        Vector3 loc = b.parent != null ? b.parent.InverseTransformVector(sim.evacCur2W[k]) : sim.evacCur2W[k];
                        b.localPosition += loc;
                        sim.evacApplied2W[k] = loc;   // parent-local
                    }
                }
            }
        }

        void RestoreEvacBones()
        {
            for (int s = 0; s < sims.Count; s++)
            {
                SquishSim sim = sims[s];
                if (sim.evacBones == null) continue;
                for (int k = 0; k < sim.evacBones.Length; k++)
                {
                    if (sim.evacBones[k] != null) sim.evacBones[k].localPosition -= sim.evacAppliedW[k];
                    sim.evacAppliedW[k] = Vector3.zero; sim.evacCurW[k] = Vector3.zero;
                }
                if (sim.evacBones2 != null)
                    for (int k = 0; k < sim.evacBones2.Length; k++)
                    {
                        if (sim.evacBones2[k] != null) sim.evacBones2[k].localPosition -= sim.evacApplied2W[k];
                        sim.evacApplied2W[k] = Vector3.zero; sim.evacCur2W[k] = Vector3.zero;
                    }
            }
        }

        public void Frame(float dt, int substeps, Vector3 worldDown, bool simEnabled)
        {
            if (!Alive) { return; }
            swDbg.Restart();
            CollectAsync();   // join last frame's worker before touching sim state
            if (simEnabled) ApplyEvacBones(dt);   // move driver bones BEFORE baking

            // FINAL stage: we own the rendered image, so assert it EVERY frame (an upstream
            // detach re-shows the original for its own fallback; that must never win)
            smr.forceRenderingOff = true;

            // handed to us directly by the stage before this one
            if (upVerts != null && upVerts.Length == bakedVerts.Length)
            {
                if (wobbleSrc != null) { wobbleSrc = null; wobbleMR = null; }
                System.Array.Copy(upVerts, bakedVerts, bakedVerts.Length);
                if (upNormals != null && upNormals.Length == bakedNormals.Length)
                    System.Array.Copy(upNormals, bakedNormals, bakedNormals.Length);
                RunSim(dt, substeps, worldDown, simEnabled);
                return;
            }
            // re-chain INSTANTLY while unchained/lost; 1x/second only for upgrade checks
            if (wobbleSrc == null) FindWobbleProxy();
            if (++chainCheck >= 60)
            {
                chainCheck = 0;
                Transform best = FindChainSource();
                if (best == null) { wobbleSrc = null; wobbleMR = null; }
                else if (wobbleSrc == null || wobbleSrc.transform != best) FindWobbleProxy();
            }

            if (wobbleSrc != null)
            {
                if (wobbleMR != null && wobbleMR.enabled) wobbleMR.enabled = false;
                wobbleSrc.sharedMesh.GetVertices(scratch);   // base = Wobble's jiggled output
            }
            else smr.BakeMesh(baked);

            if (wobbleSrc != null)
            {
                if (scratch.Count != bakedVerts.Length) { Detach(); return; }
                scratch.CopyTo(bakedVerts);
                wobbleSrc.sharedMesh.GetNormals(scratch);
                if (scratch.Count == bakedVerts.Length) scratch.CopyTo(bakedNormals);
                RunSim(dt, substeps, worldDown, simEnabled);
                return;
            }

            baked.GetVertices(scratch);
            if (scratch.Count != bakedVerts.Length)
            {
                // the renderer's mesh was swapped out from under us (outfit systems etc.)
                Debug.LogWarning("[Squish] '" + smr.name + "' vertex count changed ("
                    + bakedVerts.Length + " -> " + scratch.Count + "): detaching, will rebind");
                Detach();
                return;
            }
            scratch.CopyTo(bakedVerts);
            baked.GetNormals(scratch);
            if (scratch.Count == bakedVerts.Length)
                scratch.CopyTo(bakedNormals);

            RunSim(dt, substeps, worldDown, simEnabled);
        }

        float dtLast = 0.016f;

        void RunSim(float dt, int substeps, Vector3 worldDown, bool simEnabled)
        {
            msBake = Mathf.Lerp(msBake, (float)swDbg.Elapsed.TotalMilliseconds, 0.08f);
            swDbg.Restart();
            if (touchIdx == null) BuildTouched();
            int[] touch = touchIdx;
            for (int t = 0; t < touch.Length; t++) disp[touch[t]] = Vector3.zero;

            frameFlip = !frameFlip;
            bool useAsync = asyncSim && !debugDraw && !asyncBroken && simEnabled;
            bool hrAny = halfRate || halfRateLerp;
            // ASYNC AND HALF-RATE ARE ORTHOGONAL: async decides WHERE the physics runs,
            // half-rate decides HOW OFTEN. Combined, the worker is only kicked on compute
            // frames (half the jobs) and the newest finished result is shown meanwhile.
            bool computeFrame = !hrAny || frameFlip;
            if (useAsync)
            {
                // show the freshest worker result (1 frame of physics latency); with lerp
                // on, ease toward it instead of snapping when a new one lands
                if (asyncOut != null && asyncOut.Length == disp.Length)
                {
                    if (halfRateLerp)
                    {
                        if (heldDisp == null || heldDisp.Length != disp.Length) heldDisp = new Vector3[disp.Length];
                        for (int li = 0; li < disp.Length; li++)
                            heldDisp[li] = Vector3.Lerp(heldDisp[li], asyncOut[li], 0.5f);
                        System.Array.Copy(heldDisp, disp, disp.Length);
                    }
                    else System.Array.Copy(asyncOut, disp, disp.Length);
                }
                if (!computeFrame) goto asyncDone;   // held frame: nothing new to kick
                UpdateColliderClouds();
                Vector3 aDown = go.transform.InverseTransformDirection(worldDown);
                if (asyncBaked == null || asyncBaked.Length != bakedVerts.Length)
                { asyncBaked = new Vector3[bakedVerts.Length]; asyncNormals = new Vector3[bakedVerts.Length]; }
                if (asyncOut == null || asyncOut.Length != disp.Length) asyncOut = new Vector3[disp.Length];
                // the worker only reads the vertices the regions use
                for (int t = 0; t < touch.Length; t++) { int v = touch[t]; asyncBaked[v] = bakedVerts[v]; asyncNormals[v] = bakedNormals[v]; }
                if (asyncAwake == null || asyncAwake.Length != sims.Count) asyncAwake = new bool[sims.Count];
                for (int r = 0; r < sims.Count; r++)
                {
                    SquishSim sim = sims[r];
                    sim.CaptureFrameInputs(go.transform);
                    asyncAwake[r] = sim.cfg.enabled && sim.CheckAwake(bakedVerts, go.transform, SimsAsList(), dt);
                }
                asyncPdt = hrAny ? Mathf.Min(dt * 2f, 0.05f) : dt;   // spans the held frame
                asyncLocalDown = aDown; asyncSubsteps = substeps;
                for (int t = 0; t < touch.Length; t++) asyncOut[touch[t]] = Vector3.zero;
                asyncDone.Reset(); asyncKicked = true;
                System.Threading.ThreadPool.QueueUserWorkItem(AsyncJob);
                asyncDone: ;
            }
            else if (simEnabled && hrAny && !frameFlip && heldValid && heldDisp != null && heldDisp.Length == disp.Length)
            {
                // HELD frame: reuse last computed displacement (fresh skinning still flows
                // through: only the offset field is one frame old)
                System.Array.Copy(heldDisp, disp, disp.Length);
            }
            else if (simEnabled)
            {
                float pdt = hrAny ? Mathf.Min(dt * 2f, 0.05f) : dt;   // physics dt spans the held frame
                UpdateColliderClouds();
                Vector3 localDown = go.transform.InverseTransformDirection(worldDown);
                float sdt = pdt / Mathf.Max(1, substeps);
                // dynamics substepped; collision field + output written ONCE per frame.
                // SLEEP GATE: the expensive field pipeline only runs while a collider is
                // near (12cm pre-wake margin) or residual dent/evac energy exists:
                // measured 17-19ms/frame ALWAYS without it, ~0 idle with it.
                for (int r = 0; r < sims.Count; r++)
                {
                    SquishSim sim = sims[r];
                    if (!sim.cfg.enabled) continue;
                    sim.CaptureFrameInputs(go.transform);
                    if (debugDraw || sim.CheckAwake(bakedVerts, go.transform, SimsAsList(), pdt))
                    {
                        sim.StepDynamicsMulti(bakedVerts, bakedNormals, sdt, substeps, localDown);
                        sim.FieldAndWrite(bakedVerts, bakedNormals, disp, pdt, SimsAsList(), go.transform);
                    }
                    else sim.SleepFrame(disp, pdt);
                    if (sim.pendingBlewUp)
                    {
                        sim.pendingBlewUp = false;
                        Debug.LogWarning("[Squish] region '" + sim.cfg.name + "' destabilised (NaN/huge offset): state reset");
                    }
                }
                PollChecks();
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

            {
                // overall jiggle strength (the held/lerp state above stays raw)
                float js = SoftBodySuite.JiggleGlobal.strength;
                if (js != 1f)
                    for (int t = 0; t < touch.Length; t++) { int v = touch[t]; Vector3 d = disp[v]; disp[v] = new Vector3(d.x * js, d.y * js, d.z * js); }
            }
            for (int t = 0; t < touch.Length; t++)
            {
                int v = touch[t];
                Vector3 b = bakedVerts[v], d = disp[v];
                bakedVerts[v] = new Vector3(b.x + d.x, b.y + d.y, b.z + d.z);
            }
            // FINAL guarantee, on the very array that becomes the rendered body: the flesh
            // cannot cross the clothes covering it, no matter what any earlier stage did.
            dtLast = dt;
            display.SetVertices(bakedVerts);
            display.SetNormals(bakedNormals);
            // fixed expanded bounds once: per-frame RecalculateBounds is a full-mesh scan
            if (!dispBoundsSet) { display.bounds = new Bounds(display.bounds.center, display.bounds.size + Vector3.one * 2f); dispBoundsSet = true; }

            msSim = Mathf.Lerp(msSim, (float)swDbg.Elapsed.TotalMilliseconds, 0.08f);
            DrawDebug();
            if (debugDraw && (dbgLogT += dt) > 2f)
            {
                dbgLogT = 0f;
                int act = 0; foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud) act += kv.Value.nd;
                Debug.Log("[Squish] perf '" + (smr != null ? smr.name : "?") + "': bake+chain=" + msBake.ToString("0.00")
                    + "ms sim+write=" + msSim.ToString("0.00") + "ms activeCapsules=" + act);
                // clip guard telemetry: the SYMPTOM itself (how often and how deep the flesh
                // reached the cloth before correction): the only number that says "it worked"
                for (int ci = 0; ci < clipTargets.Count; ci++)
                {
                    ClipTarget ct = clipTargets[ci];
                    if (ct.bV == null) continue;
                    Debug.Log("[Squish] clip '" + (ct.smr != null ? ct.smr.name : "?") + "': bound=" + ct.bV.Length
                        + " corrected=" + ct.pen + " maxDepth=" + (ct.penMax * 1000f).ToString("0.0") + "mm"
                        + (ct.follow != null ? " (vs deformed cloth)" : " (vs skinned cloth)"));
                    ct.pen = 0; ct.penMax = 0f;
                }
            }
        }

        // translucent primitives showing every ACTIVE capsule (skin gap included)
        void DrawDebug()
        {
            int used = 0;
            if (debugDraw)
            {
                foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud)
                {
                    MeshColliderCloud cl = kv.Value;
                    for (int k = 0; k < cl.nd; k++)
                    {
                        if (used >= dbgPool.Count) dbgPool.Add(MakeDbg());
                        Transform t = dbgPool[used++];
                        if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                        Vector3 a = cl.ca[k], b = cl.cb[k];
                        float r = cl.cr[k] + cl.radius;
                        Vector3 ab = b - a; float len = ab.magnitude;
                        t.localPosition = (a + b) * 0.5f;
                        t.localRotation = len > 1e-5f ? Quaternion.FromToRotation(Vector3.up, ab) : Quaternion.identity;
                        t.localScale = new Vector3(r * 2f, (len + 2f * r) * 0.5f, r * 2f);
                    }
                }
            }
            for (int i = used; i < dbgPool.Count; i++)
                if (dbgPool[i] != null && dbgPool[i].gameObject.activeSelf) dbgPool[i].gameObject.SetActive(false);
        }

        Transform MakeDbg()
        {
            GameObject g = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            Collider c = g.GetComponent<Collider>();
            if (c != null) Object.Destroy(c);
            if (dbgMat == null)
            {
                dbgMat = new Material(Shader.Find("Sprites/Default"));
                dbgMat.color = new Color(0f, 1f, 1f, 0.4f);
            }
            g.GetComponent<MeshRenderer>().sharedMaterial = dbgMat;
            g.transform.SetParent(go.transform, false);
            return g.transform;
        }

        public void LogColliderInfo()
        {
            foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud)
                Debug.Log("[Squish] colliders from '" + kv.Key + "': " + kv.Value.buildInfo);
        }

        // F11: dump displaced mesh + rest mesh + per-node solver fields for offline analysis
        public void DumpDebug()
        {
            if (!Alive) return;
            try
            {
                string dir = System.IO.Path.Combine(Application.persistentDataPath, "squishdebug");
                System.IO.Directory.CreateDirectory(dir);
                int[] tris = display.triangles;
                System.Text.StringBuilder sb = new System.Text.StringBuilder(1 << 23);
                for (int i = 0; i < bakedVerts.Length; i++)
                {
                    Vector3 v = bakedVerts[i];
                    sb.Append("v ").Append(v.x.ToString("0.00000")).Append(' ')
                      .Append(v.y.ToString("0.00000")).Append(' ').Append(v.z.ToString("0.00000")).Append('\n');
                }
                for (int t = 0; t < tris.Length; t += 3)
                    sb.Append("f ").Append(tris[t] + 1).Append(' ').Append(tris[t + 1] + 1).Append(' ').Append(tris[t + 2] + 1).Append('\n');
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, smr.name + "_disp.obj"), sb.ToString());

                sb.Length = 0;
                for (int i = 0; i < bakedVerts.Length; i++)
                {
                    Vector3 v = bakedVerts[i] - disp[i];   // pre-displacement (this frame)
                    sb.Append("v ").Append(v.x.ToString("0.00000")).Append(' ')
                      .Append(v.y.ToString("0.00000")).Append(' ').Append(v.z.ToString("0.00000")).Append('\n');
                }
                for (int t = 0; t < tris.Length; t += 3)
                    sb.Append("f ").Append(tris[t] + 1).Append(' ').Append(tris[t + 1] + 1).Append(' ').Append(tris[t + 2] + 1).Append('\n');
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, smr.name + "_rest.obj"), sb.ToString());

                sb.Length = 0;
                sb.Append("vi,w,need,soft,hard,rawpen\n");
                for (int s = 0; s < sims.Count; s++) sims[s].DumpCsv(sb);
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, smr.name + "_fields.csv"), sb.ToString());

                // active capsules
                sb.Length = 0;
                sb.Append("ax,ay,az,bx,by,bz,r\n");
                foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud)
                {
                    MeshColliderCloud cl = kv.Value;
                    for (int k = 0; k < cl.nd; k++)
                        sb.Append(cl.ca[k].x.ToString("0.0000")).Append(',').Append(cl.ca[k].y.ToString("0.0000")).Append(',').Append(cl.ca[k].z.ToString("0.0000")).Append(',')
                          .Append(cl.cb[k].x.ToString("0.0000")).Append(',').Append(cl.cb[k].y.ToString("0.0000")).Append(',').Append(cl.cb[k].z.ToString("0.0000")).Append(',')
                          .Append((cl.cr[k] + cl.radius).ToString("0.0000")).Append('\n');
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, smr.name + "_capsules.csv"), sb.ToString());
                Debug.Log("[Squish] debug dump written to " + dir);
            }
            catch (System.Exception e) { Debug.LogWarning("[Squish] dump failed: " + e.Message); }
        }

        List<SquishSim> SimsAsList() { return sims; }

        // ---------- weight-paint overlay ----------
        public void SetOverlay(bool on)
        {
            overlayOn = on;
            if (!on)
            {
                if (overlayGO != null) Object.Destroy(overlayGO);
                overlayGO = null; overlayMR = null;
                if (mr != null) mr.enabled = true;            // hand rendering back to the textured mesh
                return;
            }
            if (!Alive) return;
            if (overlayGO == null)
            {
                overlayGO = new GameObject(smr.name + "_SquishOverlay");
                overlayGO.transform.SetParent(go.transform, false);
                MeshFilter omf = overlayGO.AddComponent<MeshFilter>();
                omf.sharedMesh = display;                     // same live mesh
                overlayMR = overlayGO.AddComponent<MeshRenderer>();
                Shader sh = Shader.Find("Sprites/Default");   // vertex colors + Cull Off (double-sided)
                if (sh == null) sh = Shader.Find("Unlit/Color");
                overlayMat = new Material(sh);
                overlayMat.color = new Color(1f, 1f, 1f, overlayOpacity);
                overlayMR.sharedMaterial = overlayMat;
            }
            // Blender-style: the heatmap REPLACES the textured surface while painting.
            // Rendering both at the same depth z-fought, and on some meshes the textured
            // side won the front faces, leaving the overlay visible only from inside.
            if (mr != null) mr.enabled = false;
        }

        public void SetOverlayOpacity(float o)
        {
            overlayOpacity = Mathf.Clamp01(o);
            if (overlayMat != null) overlayMat.color = new Color(1f, 1f, 1f, overlayOpacity);
        }

        // paint the classic blue->cyan->green->yellow->red ramp for one region's weights
        public void RefreshOverlayColors(SoftBodySuite.SuiteRegion region)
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
            Mesh mesh = smr.sharedMesh;
            bool[] used = new bool[smr.bones.Length];
            var all = mesh.GetAllBoneWeights();
            if (all.Length > 0)
            {
                for (int i = 0; i < all.Length; i++)
                    if (all[i].weight > 0.01f && all[i].boneIndex >= 0 && all[i].boneIndex < used.Length) used[all[i].boneIndex] = true;
            }
            else
            {
                BoneWeight[] bw = mesh.boneWeights;
                for (int i = 0; i < bw.Length; i++)
                {
                    if (bw[i].weight0 > 0.01f && bw[i].boneIndex0 < used.Length) used[bw[i].boneIndex0] = true;
                    if (bw[i].weight1 > 0.01f && bw[i].boneIndex1 < used.Length) used[bw[i].boneIndex1] = true;
                    if (bw[i].weight2 > 0.01f && bw[i].boneIndex2 < used.Length) used[bw[i].boneIndex2] = true;
                    if (bw[i].weight3 > 0.01f && bw[i].boneIndex3 < used.Length) used[bw[i].boneIndex3] = true;
                }
            }
            for (int b = 0; b < used.Length; b++)
                if (used[b] && smr.bones[b] != null && !names.Contains(smr.bones[b].name)) names.Add(smr.bones[b].name);
            names.Sort();
            return names;
        }

        // Set a region's weights from a bone's skin weights (>= threshold). With
        // includeChildren, every bone further down that branch of the rig (all
        // descendants that skin this mesh) contributes too, e.g. picking a breast
        // root also grabs its tip/secondary bones.
        public void SelectFromBone(SoftBodySuite.SuiteRegion region, string boneName, float threshold, bool includeChildren)
        {
            SelectFromBoneOn(smr, region, boneName, threshold, includeChildren);
        }

        // Static variant usable on ANY SkinnedMeshRenderer (no proxy needed): lets the
        // same vertex-group selection be applied across multiple meshes.
        public static void SelectFromBoneOn(SkinnedMeshRenderer smr, SoftBodySuite.SuiteRegion region,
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
        // Fresh-bakes the source SMR rather than reading bakedVerts: by this point in the
        // frame bakedVerts holds the SIM-DISPLACED surface (jiggle/sag/chained wobble),
        // while TransferWeights raw-bakes the target: sampling the same raw skinned pose
        // on both sides keeps overlapping surfaces aligned within the search radius.
        public List<Vector4> RegionWorldSamples(SoftBodySuite.SuiteRegion region)
        {
            List<Vector4> pts = new List<Vector4>();
            if (!Alive || region == null) return pts;
            Mesh tmp = new Mesh();
            smr.BakeMesh(tmp);
            Vector3[] verts = tmp.vertices;
            Transform tr = smr.transform;
            // a scaled renderer's bake is already world sized when Unity skins it: position and
            // rotation only
            bool sScaled = ProxyScale.Scaled(ProxyScale.BakeScale(smr, tr.lossyScale, skin));
            Matrix4x4 sM = sScaled ? ProxyScale.BakeToWorld(tr) : Matrix4x4.identity;
            for (int i = 0; i < region.vertIndex.Count; i++)
            {
                int vi = region.vertIndex[i];
                if (vi >= verts.Length) continue;
                Vector3 wp = sScaled ? sM.MultiplyPoint3x4(verts[vi]) : tr.TransformPoint(verts[vi]);
                pts.Add(new Vector4(wp.x, wp.y, wp.z, region.weight[i]));
            }
            Object.Destroy(tmp);
            return pts;
        }

        // Project world-space weight samples onto a target mesh: each target vertex takes
        // the max falloff-weighted sample within `radius`. Spatial-hashed so Body->cloth
        // transfers stay fast even on high-poly meshes. Both meshes are baked in the SAME
        // avatar pose, so overlapping surfaces line up.
        public static int TransferWeights(SkinnedMeshRenderer target, SoftBodySuite.SuiteRegion region,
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
            if (!Alive || cfg == null) return;
            CollectAsync();   // the worker must be done with the old sims
            sims.Clear();
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishSim s = new SquishSim();
                s.Build(cfg.regions[r].squish, display, weldOf, weldMembers);
                BuildEvacClusters(s, cfg.regions[r].squish);
                ResolveRegionRefs(s, avatar, anim);
                sims.Add(s);
            }
            ResolveColliderMeshes(avatar);
            BuildTouched();
        }

        // ---------- vertex welding (dupes along UV seams / hard edges) ----------
        // Game meshes duplicate vertices wherever UVs or normals split; simulating the
        // copies independently TEARS the surface. Weld by position so the sim runs one
        // node per unique point and every duplicate moves identically.
        // ---------------- CLIP GUARD ----------------
        static Vector3 ClosestOnTri(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            Vector3 cp2 = p - c;
            float d5 = Vector3.Dot(ab, cp2), d6 = Vector3.Dot(ac, cp2);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
                return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float denom = 1f / (va + vb + vc);
            return a + ab * (vb * denom) + ac * (vc * denom);
        }

        static Vector3 Bary(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 v0 = b - a, v1 = c - a, v2 = p - a;
            float d00 = Vector3.Dot(v0, v0), d01 = Vector3.Dot(v0, v1), d11 = Vector3.Dot(v1, v1);
            float d20 = Vector3.Dot(v2, v0), d21 = Vector3.Dot(v2, v1);
            float den = d00 * d11 - d01 * d01;
            if (Mathf.Abs(den) < 1e-16f) return new Vector3(1f, 0f, 0f);
            float v = (d11 * d20 - d01 * d21) / den;
            float w = (d00 * d21 - d01 * d20) / den;
            return new Vector3(1f - v - w, v, w);
        }

        public void ClipGuardInvalidate()
        {
            clipBound = false;
            for (int i = 0; i < clipTargets.Count; i++)
                if (clipTargets[i].bake != null) { Object.Destroy(clipTargets[i].bake); clipTargets[i].bake = null; }
            clipTargets.Clear();
            clipDirty = true;   // the eased correction starts again from nothing
        }

        // Which meshes count as garments over this body: every other skinned mesh that is
        // visible and is not itself a configured soft-body mesh.
        Bounds paintBoundsWorld;
        float[] clipPaint;      // max paint weight per body vert (weld-aware)

        // Weld-group adjacency, flat: the neighbours of group g are clipAdjNb[clipAdjStart[g] ..
        // clipAdjStart[g + 1]), in the order the triangles first named them. Built again when the
        // weld map is (a new attach makes a new one).
        void EnsureClipAdj()
        {
            if (display == null || weldMembers == null) return;
            if (clipAdjStart != null && ReferenceEquals(clipAdjFor, weldMembers)) return;
            int g = weldMembers.Length;
            List<int>[] adj = new List<int>[g];
            for (int i = 0; i < g; i++) adj[i] = new List<int>(6);
            int[] tris = display.triangles;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = weldOf[tris[t]], b = weldOf[tris[t + 1]], c = weldOf[tris[t + 2]];
                if (a != b && !adj[a].Contains(b)) { adj[a].Add(b); adj[b].Add(a); }
                if (b != c && !adj[b].Contains(c)) { adj[b].Add(c); adj[c].Add(b); }
                if (a != c && !adj[a].Contains(c)) { adj[a].Add(c); adj[c].Add(a); }
            }
            int total = 0;
            for (int i = 0; i < g; i++) total += adj[i].Count;
            int[] start = new int[g + 1];
            int[] nb = new int[total];
            int at = 0;
            for (int i = 0; i < g; i++)
            {
                start[i] = at;
                List<int> l = adj[i];
                for (int j = 0; j < l.Count; j++) nb[at++] = l[j];
            }
            start[g] = at;
            // the mesh vertices of each weld group, flat as well
            int[] ms = new int[g + 1];
            int totalV = 0;
            for (int i = 0; i < g; i++) { ms[i] = totalV; totalV += weldMembers[i].Count; }
            ms[g] = totalV;
            int[] mi = new int[totalV];
            for (int i = 0; i < g; i++) { List<int> mem = weldMembers[i]; int b0 = ms[i]; for (int j = 0; j < mem.Count; j++) mi[b0 + j] = mem[j]; }
            clipAdjStart = start; clipAdjNb = nb; clipMemStart = ms; clipMemIdx = mi; clipAdjFor = weldMembers;
        }

        // union paint weight per body vert, taken as the MAX over each weld group so seam
        // duplicates can't leave a group unprotected; plus a world AABB of the painted flesh
        void BuildClipPaint(float range)
        {
            int n = bakedVerts.Length;
            if (clipPaint == null || clipPaint.Length != n) clipPaint = new float[n];
            else System.Array.Clear(clipPaint, 0, n);
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishRegion reg = cfg.regions[r].squish;
                if (!reg.enabled) continue;
                for (int i = 0; i < reg.vertIndex.Count; i++)
                {
                    int vi = reg.vertIndex[i];
                    if (vi >= 0 && vi < n && reg.weight[i] > clipPaint[vi]) clipPaint[vi] = reg.weight[i];
                }
            }
            for (int g = 0; g < weldMembers.Length; g++)
            {
                List<int> mem = weldMembers[g];
                float mx = 0f;
                for (int m = 0; m < mem.Count; m++) if (clipPaint[mem[m]] > mx) mx = clipPaint[mem[m]];
                if (mx <= 0f) continue;
                for (int m = 0; m < mem.Count; m++) clipPaint[mem[m]] = mx;
            }
            bool first = true;
            Bounds b = new Bounds(Vector3.zero, Vector3.zero);
            Transform tr = go.transform;
            for (int i = 0; i < n; i++)
            {
                if (clipPaint[i] <= 0.02f) continue;
                Vector3 wp = tr.TransformPoint(bakedVerts[i]);
                if (first) { b = new Bounds(wp, Vector3.zero); first = false; } else b.Encapsulate(wp);
            }
            b.Expand(range * 2f);
            paintBoundsWorld = b;
        }

        void CollectClipTargets()
        {
            clipTargets.Clear();
            if (avatarRef == null || smr == null) return;
            SkinnedMeshRenderer[] rends = avatarRef.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < rends.Length; i++)
            {
                SkinnedMeshRenderer r = rends[i];
                if (r == null || r == smr || r.sharedMesh == null) continue;
                if (!r.gameObject.activeInHierarchy) continue;
                // A disabled renderer is an outfit variant the user is NOT wearing. Guarding
                // against invisible alternates makes contradictory constraints (two skirts in
                // different places both "containing" the same flesh) and shreds the body.
                if (!r.enabled) continue;
                string rn = r.name;
                bool isBody = false;
                if (configRef != null && configRef.meshes != null)
                    for (int m = 0; m < configRef.meshes.Count; m++)
                        if (configRef.meshes[m] != null && configRef.meshes[m].enabled &&
                            configRef.meshes[m].mesh == rn) { isBody = true; break; }
                if (isBody) continue;
                // switched off for the guard in the garment list
                if (settingsRef != null && !ClothRules.Guards(settingsRef.cloth, rn)) continue;
                // any studio's body proxy lives on the mesh it deforms, and that's a body, not cloth
                if (r.transform.Find(rn + "_SquishProxy") != null ||
                    r.transform.Find(rn + "_JelloProxy") != null ||
                    r.transform.Find(rn + "_WobbleProxy") != null ||
                    r.transform.Find(rn + "_SoftBodyProxy") != null) continue;
                // cheap reject: nothing near the painted flesh (hair, shoes, props stay free)
                if (!r.bounds.Intersects(paintBoundsWorld)) continue;
                ClipTarget t = new ClipTarget();
                t.smr = r; t.bake = new Mesh(); t.bake.MarkDynamic();
                t.followName = rn + "_JelloFollow";
                clipTargets.Add(t);
            }
        }

        // the garment's deformer copy, when one is drawing it (looked up by a name kept
        // with the target, so a frame without one costs a search and no string)
        void ResolveClipFollow(ClipTarget t)
        {
            if (t.follow == null)
            {
                if (t.followName == null) t.followName = t.smr.name + "_JelloFollow";
                Transform ft = t.smr.transform.Find(t.followName);
                if (ft != null && ft.gameObject.activeSelf) t.follow = ft.GetComponent<MeshFilter>();
            }
            else if (t.follow.gameObject == null || !t.follow.gameObject.activeSelf) t.follow = null;
        }

        // garment bake space -> this proxy's local space (see ProxyScale)
        Matrix4x4 ClipBakeMatrix(ClipTarget t, Transform space)
        {
            return go.transform.worldToLocalMatrix
                * (ProxyScale.Scaled(ProxyScale.BakeScale(t.smr, space.lossyScale, t.skin)) ? ProxyScale.BakeToWorld(space) : space.localToWorldMatrix);
        }

        static bool SameMatrix(ref Matrix4x4 a, ref Matrix4x4 b)
        {
            return a.m00 == b.m00 && a.m01 == b.m01 && a.m02 == b.m02 && a.m03 == b.m03
                && a.m10 == b.m10 && a.m11 == b.m11 && a.m12 == b.m12 && a.m13 == b.m13
                && a.m20 == b.m20 && a.m21 == b.m21 && a.m22 == b.m22 && a.m23 == b.m23
                && a.m30 == b.m30 && a.m31 == b.m31 && a.m32 == b.m32 && a.m33 == b.m33;
        }

        // True when a garment has to be baked again: its renderer, any of its bones or any
        // blend shape weight is not bit for bit what it was at the last bake, or the mesh
        // changed. A bake only reads those, so an unchanged set gives the same bake and the
        // work on it is skipped. Reads the current state into the target either way.
        static bool ClipBakeStale(ClipTarget t)
        {
            SkinnedMeshRenderer r = t.smr;
            Mesh m = r.sharedMesh;
            bool stale = !t.bakeValid || t.bake == null || m == null || m != t.bakedMesh;
            if (t.bones == null || ++t.bonesAge >= 300)
            {
                t.bonesAge = 0;
                Transform[] nb = r.bones;
                bool same = t.bones != null && nb != null && nb.Length == t.bones.Length;
                for (int i = 0; same && i < nb.Length; i++) if (!ReferenceEquals(nb[i], t.bones[i])) same = false;
                if (!same)
                {
                    t.bones = nb;
                    t.boneM = new Matrix4x4[nb != null ? nb.Length : 0];
                    stale = true;
                }
            }
            Matrix4x4 rm = r.transform.localToWorldMatrix;
            if (!SameMatrix(ref rm, ref t.rendM)) { t.rendM = rm; stale = true; }
            Transform[] bones = t.bones;
            Matrix4x4[] bm = t.boneM;
            if (bones != null)
                for (int i = 0; i < bones.Length; i++)
                {
                    Transform b = bones[i];
                    if (b == null) { stale = true; continue; }
                    Matrix4x4 cur = b.localToWorldMatrix;
                    if (!SameMatrix(ref cur, ref bm[i])) { bm[i] = cur; stale = true; }
                }
            int bc = m != null ? m.blendShapeCount : 0;
            if (bc > 128) stale = true;   // too many to watch cheaply: bake every frame
            else if (bc > 0)
            {
                if (t.shapeW == null || t.shapeW.Length != bc) { t.shapeW = new float[bc]; stale = true; }
                for (int i = 0; i < bc; i++)
                {
                    float w = r.GetBlendShapeWeight(i);
                    if (w != t.shapeW[i]) { t.shapeW[i] = w; stale = true; }
                }
            }
            t.bakedMesh = m;
            t.bakeValid = true;
            return stale;
        }

        // Refresh a garment's current surface: prefer a deformer's display copy (so the guard
        // measures against the cloth the viewer actually sees), else its own skinned bake.
        // Everything is expressed in THIS proxy's local space. This is the whole-garment
        // version the binder needs; the per frame one below reads only what the bindings use.
        bool RefreshClipTarget(ClipTarget t)
        {
            if (t.smr == null || go == null) return false;
            ResolveClipFollow(t);

            Mesh src;
            Transform space;
            bool followed = t.follow != null && t.follow.sharedMesh != null;
            if (followed)
            { src = t.follow.sharedMesh; space = t.follow.transform; }
            else
            {
                ClipBakeStale(t);   // notes the state this bake is made from
                t.smr.BakeMesh(t.bake);
                src = t.bake; space = t.smr.transform;
            }
            src.GetVertices(clipScratch);
            int n = clipScratch.Count;
            if (n < 3) return false;
            if (t.gv == null || t.gv.Length != n) { t.gv = new Vector3[n]; t.gn = new Vector3[n]; t.bV = null; }
            // a garment's own bake is world sized when it is scaled and skinned; a jell-o
            // follower's mesh is drawn by a transform that is already unscaled. An unskinned
            // garment's bake and follower are both in mesh space: the full matrix.
            Matrix4x4 M = ClipBakeMatrix(t, space);
            for (int i = 0; i < n; i++) t.gv[i] = M.MultiplyPoint3x4(clipScratch[i]);
            src.GetNormals(clipScratch);
            if (clipScratch.Count == n) for (int i = 0; i < n; i++) t.gn[i] = M.MultiplyVector(clipScratch[i]);
            if (t.gt == null || t.gt.Length == 0) t.gt = src.triangles;
            t.lastM = M; t.gvValid = !followed;
            return true;
        }

        // Every frame: the garment verts and normals the bindings read, and nothing else
        // (a binding names three verts of a garment of tens of thousands). A bake is skipped
        // when nothing it reads has moved, and the whole step when the matrix is the same too.
        bool RefreshClipTargetFast(ClipTarget t)
        {
            if (t.smr == null || go == null) return false;
            ResolveClipFollow(t);

            Mesh src;
            Transform space;
            bool baked = false;
            bool followed = t.follow != null && t.follow.sharedMesh != null;
            if (followed)
            { src = t.follow.sharedMesh; space = t.follow.transform; }
            else
            {
                baked = ClipBakeStale(t);
                if (baked) t.smr.BakeMesh(t.bake);
                src = t.bake; space = t.smr.transform;
            }
            Matrix4x4 M = ClipBakeMatrix(t, space);
            if (!followed && !baked && t.gvValid && t.need != null && SameMatrix(ref M, ref t.lastM)) return true;
            src.GetVertices(clipScratch);
            int n = clipScratch.Count;
            if (n < 3) return false;
            if (t.gv == null || t.gv.Length != n || t.need == null)
            {
                // the mesh is not the one that was bound (outfit swapped): the caller rebinds
                t.gv = new Vector3[n]; t.gn = new Vector3[n]; t.bV = null; t.need = null; t.gvValid = false;
                return true;
            }
            ClipCore.XformPoints(t.need, clipScratch, ref M, t.gv);
            src.GetNormals(clipScratch);
            if (clipScratch.Count == n) ClipCore.XformVectors(t.need, clipScratch, ref M, t.gn);
            t.lastM = M; t.gvValid = !followed;
            return true;
        }

        // The refresh as it was before it learned to read only what is bound: a fresh bake
        // into a mesh of its own, the whole garment, into arrays given. For the self-check.
        bool RefreshClipTargetRef(ClipTarget t, Mesh bakeMesh, Vector3[] outV, Vector3[] outN)
        {
            if (t.smr == null || go == null) return false;
            Mesh src;
            Transform space;
            if (t.follow != null && t.follow.sharedMesh != null)
            { src = t.follow.sharedMesh; space = t.follow.transform; }
            else
            {
                t.smr.BakeMesh(bakeMesh);
                src = bakeMesh; space = t.smr.transform;
            }
            src.GetVertices(clipScratch);
            int n = clipScratch.Count;
            if (n < 3 || outV.Length != n) return false;
            Matrix4x4 M = go.transform.worldToLocalMatrix
                * (ProxyScale.Scaled(ProxyScale.BakeScale(t.smr, space.lossyScale, t.skin)) ? ProxyScale.BakeToWorld(space) : space.localToWorldMatrix);
            for (int i = 0; i < n; i++) outV[i] = M.MultiplyPoint3x4(clipScratch[i]);
            src.GetNormals(clipScratch);
            if (clipScratch.Count == n) for (int i = 0; i < n; i++) outN[i] = M.MultiplyVector(clipScratch[i]);
            return true;
        }

        // ---- binding ----

        // scratch the binder keeps between garments (a bind is one garment per frame)
        long[] bindEdgeKey; int[] bindEdgeCnt;
        int[] bindCellStart, bindCellTri, bindMark, bindTmpA, bindTmpB, bindTmpC;
        float[] bindBox, bindCellBox;
        Vector3[] bindRim;
        int bindMarkGen;

        // Bind every painted body vertex to its nearest garment triangle (one-time, per
        // garment). Spatial grid over garment tris; rim triangles fade out so the guard can't
        // build a ridge at a hem.
        void BindClipTarget(ClipTarget t, float range, float rimFade)
        {
            if (!RefreshClipTarget(t) || t.gt.Length < 3) return;
            long t0 = SoftBodySuite.Field.FieldDiag.Stamp();
            if (!BuildClipBinding(t, t.gv, t.gn, t.gt, range, rimFade)) BuildClipBindingRef(t, t.gv, t.gn, t.gt, range, rimFade);
            FinishClipBinding(t);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.clip bind", t0);
            if (t.bV.Length > 0)
                Debug.Log("[Squish] clip guard '" + smr.name + "' vs '" + t.smr.name + "': "
                    + t.bV.Length + " body verts bound (range " + range.ToString("0.000") + " m"
                    + (t.follow != null ? ", measuring the deformed cloth" : ", measuring the skinned cloth") + ")");
        }

        // what the per frame step wants besides the bindings: each bound vert's weld group,
        // and the garment verts the bindings read
        void FinishClipBinding(ClipTarget t)
        {
            int cnt = t.bV.Length;
            t.bG = new int[cnt];
            for (int k = 0; k < cnt; k++) t.bG[k] = weldOf[t.bV[k]];
            int nv = t.gv.Length;
            if (bindMark == null || bindMark.Length < nv) { bindMark = new int[nv]; bindMarkGen = 0; }
            bindMarkGen++;
            int[] mark = bindMark; int gen = bindMarkGen;
            int uniq = 0;
            for (int k = 0; k < cnt; k++)
            {
                int a = t.bA[k], b = t.bB[k], c = t.bC[k];
                if (mark[a] != gen) { mark[a] = gen; uniq++; }
                if (mark[b] != gen) { mark[b] = gen; uniq++; }
                if (mark[c] != gen) { mark[c] = gen; uniq++; }
            }
            int[] need = new int[uniq];
            int at = 0;
            for (int i = 0; i < nv && at < uniq; i++) if (mark[i] == gen) need[at++] = i;   // ascending: reads walk the arrays in order
            t.need = need;
            t.bound = true;
        }

        // rest of one painted body vertex against its nearest triangle: the shared tail of
        // both binders (the nearest-triangle search is the only part that differs)
        // Returns false when the vertex is not bound.
        bool ClipBindTail(ClipTarget t, Vector3[] gv, Vector3[] gn, int[] gt, int vi, Vector3 p, int bt, Vector3 bcp,
            out Vector3 bar, out float restSd)
        {
            bar = Vector3.zero; restSd = 0f;
            Vector3 a = gv[gt[bt]], b = gv[gt[bt + 1]], c3 = gv[gt[bt + 2]];
            bar = Bary(bcp, a, b, c3);
            Vector3 nRest = gn[gt[bt]] * bar.x + gn[gt[bt + 1]] * bar.y + gn[gt[bt + 2]] * bar.z;
            float nrm2 = nRest.magnitude;
            if (nrm2 < 1e-6f) return false;
            nRest /= nrm2;
            // ORIENTATION: a garment's stored normals may point at the body (modelled
            // thickness, inner shells, flipped/mirrored normals). Canonicalize against the
            // BODY's own outward normal so "+N" always means "out of the flesh", without
            // this the constraint inverts and drags flesh INTO the cloth.
            if (Vector3.Dot(nRest, bakedNormals[vi]) < 0f) nRest = -nRest;
            restSd = Vector3.Dot(p - bcp, nRest);
            // only guard flesh that rests INSIDE this garment; skin sitting outside the
            // shell (next to a hem, through a cut-out) must stay free to move
            if (restSd > -0.0002f) return false;
            return true;
        }

        static void SetCellRange(int[] cx, int[] cy, int[] cz, int n, out int mnx, out int mny, out int mnz, out int mxx, out int mxy, out int mxz)
        {
            mnx = mny = mnz = int.MaxValue; mxx = mxy = mxz = int.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (cx[i] < mnx) mnx = cx[i]; if (cx[i] > mxx) mxx = cx[i];
                if (cy[i] < mny) mny = cy[i]; if (cy[i] > mxy) mxy = cy[i];
                if (cz[i] < mnz) mnz = cz[i]; if (cz[i] > mxz) mxz = cz[i];
            }
        }

        // The binder with a dense grid for the triangles, a box test before the exact
        // closest-point maths and a grid for the hem points. Picks the same triangle, weights
        // and rest distance as the original search (BuildClipBindingRef) on the same input:
        // the cells are the same cells walked in the same order, a triangle is only skipped
        // when its box is farther away than the best so far, and the hem fade only needs the
        // nearest hem point when one is closer than the fade distance. False if the garment
        // is too spread out for a grid (the original search runs then).
        bool BuildClipBinding(ClipTarget t, Vector3[] gv, Vector3[] gn, int[] gt, float range, float rimFade)
        {
            float cell = Mathf.Max(0.01f, range);
            int nTri = gt.Length / 3;
            if (nTri == 0) return false;
            if (bindTmpA == null || bindTmpA.Length < nTri) { bindTmpA = new int[nTri]; bindTmpB = new int[nTri]; bindTmpC = new int[nTri]; }
            int[] tcx = bindTmpA, tcy = bindTmpB, tcz = bindTmpC;
            if (bindBox == null || bindBox.Length < nTri * 6) bindBox = new float[nTri * 6];
            float[] box = bindBox;
            for (int ti = 0; ti < nTri; ti++)
            {
                int tri = ti * 3;
                Vector3 va = gv[gt[tri]], vb = gv[gt[tri + 1]], vc = gv[gt[tri + 2]];
                Vector3 c = (va + vb + vc) / 3f;
                tcx[ti] = Mathf.FloorToInt(c.x / cell); tcy[ti] = Mathf.FloorToInt(c.y / cell); tcz[ti] = Mathf.FloorToInt(c.z / cell);
                int o = ti * 6;
                box[o] = Mathf.Min(va.x, Mathf.Min(vb.x, vc.x)); box[o + 1] = Mathf.Max(va.x, Mathf.Max(vb.x, vc.x));
                box[o + 2] = Mathf.Min(va.y, Mathf.Min(vb.y, vc.y)); box[o + 3] = Mathf.Max(va.y, Mathf.Max(vb.y, vc.y));
                box[o + 4] = Mathf.Min(va.z, Mathf.Min(vb.z, vc.z)); box[o + 5] = Mathf.Max(va.z, Mathf.Max(vb.z, vc.z));
            }
            int mnx, mny, mnz, mxx, mxy, mxz;
            SetCellRange(tcx, tcy, tcz, nTri, out mnx, out mny, out mnz, out mxx, out mxy, out mxz);
            long dimX = (long)mxx - mnx + 1, dimY = (long)mxy - mny + 1, dimZ = (long)mxz - mnz + 1;
            if (dimX * dimY * dimZ > 4000000L) return false;
            int nx = (int)dimX, ny = (int)dimY, nz = (int)dimZ;
            int cells = nx * ny * nz;
            if (bindCellStart == null || bindCellStart.Length < cells + 1) bindCellStart = new int[cells + 1];
            if (bindCellTri == null || bindCellTri.Length < nTri) bindCellTri = new int[nTri];
            int[] cstart = bindCellStart, ctri = bindCellTri;
            System.Array.Clear(cstart, 0, cells + 1);
            for (int ti = 0; ti < nTri; ti++) cstart[((tcx[ti] - mnx) * ny + (tcy[ti] - mny)) * nz + (tcz[ti] - mnz) + 1]++;
            for (int i = 0; i < cells; i++) cstart[i + 1] += cstart[i];
            // the box around every triangle of a cell, so a whole cell can be left out
            if (bindCellBox == null || bindCellBox.Length < cells * 6) bindCellBox = new float[cells * 6];
            float[] cbox = bindCellBox;
            for (int i = 0; i < cells; i++)
            {
                int o = i * 6;
                cbox[o] = float.MaxValue; cbox[o + 1] = -float.MaxValue; cbox[o + 2] = float.MaxValue; cbox[o + 3] = -float.MaxValue; cbox[o + 4] = float.MaxValue; cbox[o + 5] = -float.MaxValue;
            }
            for (int ti = 0; ti < nTri; ti++)
            {
                int ci = ((tcx[ti] - mnx) * ny + (tcy[ti] - mny)) * nz + (tcz[ti] - mnz);
                ctri[cstart[ci]++] = ti * 3;   // ascending tri order inside a cell, as the original lists had
                int o = ci * 6, q = ti * 6;
                if (box[q] < cbox[o]) cbox[o] = box[q]; if (box[q + 1] > cbox[o + 1]) cbox[o + 1] = box[q + 1];
                if (box[q + 2] < cbox[o + 2]) cbox[o + 2] = box[q + 2]; if (box[q + 3] > cbox[o + 3]) cbox[o + 3] = box[q + 3];
                if (box[q + 4] < cbox[o + 4]) cbox[o + 4] = box[q + 4]; if (box[q + 5] > cbox[o + 5]) cbox[o + 5] = box[q + 5];
            }
            for (int i = cells; i > 0; i--) cstart[i] = cstart[i - 1];
            cstart[0] = 0;

            // rim detection: an edge used by a single triangle is a boundary edge
            int rimN = 0;
            {
                int cap = 1024;
                while (cap < gt.Length * 2) cap <<= 1;
                if (bindEdgeKey == null || bindEdgeKey.Length < cap) { bindEdgeKey = new long[cap]; bindEdgeCnt = new int[cap]; }
                long[] ek = bindEdgeKey; int[] ec = bindEdgeCnt;
                for (int i = 0; i < cap; i++) { ek[i] = -1L; ec[i] = 0; }
                int mask = cap - 1;
                for (int tri = 0; tri < gt.Length; tri += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int v0 = gt[tri + e], v1 = gt[tri + (e + 1) % 3];
                        long key = v0 < v1 ? ((long)v0 << 32) | (uint)v1 : ((long)v1 << 32) | (uint)v0;
                        int s = (int)(((ulong)key * 11400714819323198485UL) >> 40) & mask;
                        while (ek[s] != -1L && ek[s] != key) s = (s + 1) & mask;
                        ek[s] = key; ec[s]++;
                    }
                int nv = gv.Length;
                if (bindMark == null || bindMark.Length < nv) { bindMark = new int[nv]; bindMarkGen = 0; }
                bindMarkGen++;
                int[] mark = bindMark; int gen = bindMarkGen;
                int rimCount = 0;
                for (int i = 0; i < cap; i++)
                {
                    if (ek[i] == -1L || ec[i] != 1) continue;
                    int r0 = (int)(ek[i] >> 32), r1 = (int)(ek[i] & 0xFFFFFFFF);
                    if (r0 >= 0 && r0 < nv && mark[r0] != gen) { mark[r0] = gen; rimCount++; }
                    if (r1 >= 0 && r1 < nv && mark[r1] != gen) { mark[r1] = gen; rimCount++; }
                }
                if (bindRim == null || bindRim.Length < rimCount) bindRim = new Vector3[rimCount];
                for (int i = 0; i < nv && rimN < rimCount; i++) if (mark[i] == gen) bindRim[rimN++] = gv[i];
            }
            bool fade = rimFade > 0.0005f && rimN > 0;
            // the hem points on a grid of cells a hair wider than the fade distance: anything
            // outside the 27 cells around a point is farther than the fade, where the fade is 1
            float rcell = rimFade * 1.001f;
            int rnx = 0, rny = 0, rnz = 0, rmx = 0, rmy = 0, rmz = 0;
            int[] rstart = null, rpt = null;
            if (fade)
            {
                int[] rcx = new int[rimN], rcy = new int[rimN], rcz = new int[rimN];
                for (int i = 0; i < rimN; i++)
                {
                    rcx[i] = Mathf.FloorToInt(bindRim[i].x / rcell); rcy[i] = Mathf.FloorToInt(bindRim[i].y / rcell); rcz[i] = Mathf.FloorToInt(bindRim[i].z / rcell);
                }
                int a0, a1, a2, b0, b1, b2;
                SetCellRange(rcx, rcy, rcz, rimN, out a0, out a1, out a2, out b0, out b1, out b2);
                rmx = a0; rmy = a1; rmz = a2;
                long dx = (long)b0 - a0 + 1, dy = (long)b1 - a1 + 1, dz = (long)b2 - a2 + 1;
                if (dx * dy * dz > 2000000L) fade = false;   // hem too spread for a grid: search the list below
                else
                {
                    rnx = (int)dx; rny = (int)dy; rnz = (int)dz;
                    int rc = rnx * rny * rnz;
                    rstart = new int[rc + 1]; rpt = new int[rimN];
                    for (int i = 0; i < rimN; i++) rstart[((rcx[i] - rmx) * rny + (rcy[i] - rmy)) * rnz + (rcz[i] - rmz) + 1]++;
                    for (int i = 0; i < rc; i++) rstart[i + 1] += rstart[i];
                    for (int i = 0; i < rimN; i++) { int ci = ((rcx[i] - rmx) * rny + (rcy[i] - rmy)) * rnz + (rcz[i] - rmz); rpt[rstart[ci]++] = i; }
                    for (int i = rc; i > 0; i--) rstart[i] = rstart[i - 1];
                    rstart[0] = 0;
                }
            }
            bool fadeBrute = !fade && rimFade > 0.0005f && rimN > 0;

            float[] paint = clipPaint;
            List<int> V = new List<int>(), A = new List<int>(), B = new List<int>(), C = new List<int>();
            List<float> WA = new List<float>(), WB = new List<float>(), WC = new List<float>(), GW = new List<float>();
            List<float> RS = new List<float>();
            float r2 = range * range;
            for (int vi = 0; vi < bakedVerts.Length; vi++)
            {
                if (paint[vi] <= 0.02f) continue;
                if (weldMembers[weldOf[vi]][0] != vi) continue;   // one binding per weld group
                // measure the fit against the CLEAN skinned body: bakedVerts already carries
                // this frame's displacement, so binding mid-squish would freeze the dent in
                Vector3 p = bakedVerts[vi] - disp[vi];
                int cx = Mathf.FloorToInt(p.x / cell), cy = Mathf.FloorToInt(p.y / cell), cz = Mathf.FloorToInt(p.z / cell);
                float best = float.MaxValue; int bt = -1; Vector3 bcp = p;
                int bestRank = int.MaxValue, bestJ = int.MaxValue;
                // The original walked the 27 cells in order and kept the first triangle of the
                // smallest distance. Here the centre cell goes first so the best is tight early
                // and far cells drop out whole; a tie still goes to whoever came first in the
                // original order (cell rank, then place in the cell).
                for (int oi = 0; oi < 27; oi++)
                {
                    int rank = oi == 0 ? 13 : (oi <= 13 ? oi - 1 : oi);   // centre first, then the rest in order
                    int dx = rank / 9 - 1, dy = (rank / 3) % 3 - 1, dz = rank % 3 - 1;
                    int ix = cx + dx - mnx; if (ix < 0 || ix >= nx) continue;
                    int iy = cy + dy - mny; if (iy < 0 || iy >= ny) continue;
                    int iz = cz + dz - mnz; if (iz < 0 || iz >= nz) continue;
                    int ci = (ix * ny + iy) * nz + iz;
                    int j0 = cstart[ci], j1 = cstart[ci + 1];
                    if (j0 == j1) continue;
                    int co = ci * 6;
                    float cex = p.x < cbox[co] ? cbox[co] - p.x : (p.x > cbox[co + 1] ? p.x - cbox[co + 1] : 0f);
                    float cey = p.y < cbox[co + 2] ? cbox[co + 2] - p.y : (p.y > cbox[co + 3] ? p.y - cbox[co + 3] : 0f);
                    float cez = p.z < cbox[co + 4] ? cbox[co + 4] - p.z : (p.z > cbox[co + 5] ? p.z - cbox[co + 5] : 0f);
                    float clb = cex * cex + cey * cey + cez * cez;
                    if (clb > best * 1.002f + 1e-9f) continue;
                    for (int j = j0; j < j1; j++)
                    {
                        int tri = ctri[j];
                        int o = (tri / 3) * 6;
                        float ex = p.x < box[o] ? box[o] - p.x : (p.x > box[o + 1] ? p.x - box[o + 1] : 0f);
                        float ey = p.y < box[o + 2] ? box[o + 2] - p.y : (p.y > box[o + 3] ? p.y - box[o + 3] : 0f);
                        float ez = p.z < box[o + 4] ? box[o + 4] - p.z : (p.z > box[o + 5] ? p.z - box[o + 5] : 0f);
                        float lb = ex * ex + ey * ey + ez * ez;
                        if (lb > best * 1.002f + 1e-9f) continue;   // cannot beat the best so far
                        Vector3 cp = ClosestOnTri(p, gv[gt[tri]], gv[gt[tri + 1]], gv[gt[tri + 2]]);
                        float d = (p - cp).sqrMagnitude;
                        if (d < best || (d == best && (rank < bestRank || (rank == bestRank && j < bestJ))))
                        { best = d; bt = tri; bcp = cp; bestRank = rank; bestJ = j; }
                    }
                }
                if (bt < 0 || best > r2) continue;
                Vector3 bar; float restSd;
                if (!ClipBindTail(t, gv, gn, gt, vi, p, bt, bcp, out bar, out restSd)) continue;

                float w = paint[vi];
                // rim fade: taper smoothly with distance to the garment's hem so the guard
                // can't build a ridge where the cloth ends
                if (fade)
                {
                    float dr2 = float.MaxValue;
                    int hx = Mathf.FloorToInt(bcp.x / rcell) - rmx, hy = Mathf.FloorToInt(bcp.y / rcell) - rmy, hz = Mathf.FloorToInt(bcp.z / rcell) - rmz;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int ix = hx + dx; if (ix < 0 || ix >= rnx) continue;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int iy = hy + dy; if (iy < 0 || iy >= rny) continue;
                            for (int dz = -1; dz <= 1; dz++)
                            {
                                int iz = hz + dz; if (iz < 0 || iz >= rnz) continue;
                                int ci = (ix * rny + iy) * rnz + iz;
                                for (int j = rstart[ci]; j < rstart[ci + 1]; j++)
                                {
                                    float dd = (bcp - bindRim[rpt[j]]).sqrMagnitude;
                                    if (dd < dr2) dr2 = dd;
                                }
                            }
                        }
                    }
                    if (dr2 != float.MaxValue)
                    {
                        float u = Mathf.Clamp01(Mathf.Sqrt(dr2) / rimFade);
                        w *= u * u * (3f - 2f * u);
                    }
                }
                else if (fadeBrute)
                {
                    float dr2 = float.MaxValue;
                    for (int q = 0; q < rimN; q++)
                    {
                        float dd = (bcp - bindRim[q]).sqrMagnitude;
                        if (dd < dr2) dr2 = dd;
                    }
                    float u = Mathf.Clamp01(Mathf.Sqrt(dr2) / rimFade);
                    w *= u * u * (3f - 2f * u);
                }
                V.Add(vi); A.Add(gt[bt]); B.Add(gt[bt + 1]); C.Add(gt[bt + 2]);
                WA.Add(bar.x); WB.Add(bar.y); WC.Add(bar.z); GW.Add(w); RS.Add(restSd);
            }
            t.bV = V.ToArray(); t.bA = A.ToArray(); t.bB = B.ToArray(); t.bC = C.ToArray();
            t.bwA = WA.ToArray(); t.bwB = WB.ToArray(); t.bwC = WC.ToArray(); t.bW = GW.ToArray();
            t.bRest = RS.ToArray();
            return true;
        }

        // The original search, kept as it was: hash of triangle centres, every hem point
        // tried for every vertex. Runs when a garment is too spread out for the grid, and as
        // the reference the self-check binds against.
        void BuildClipBindingRef(ClipTarget t, Vector3[] gv, Vector3[] gn, int[] gt, float range, float rimFade)
        {
            float cell = Mathf.Max(0.01f, range);
            Dictionary<long, List<int>> hash = new Dictionary<long, List<int>>();
            for (int tri = 0; tri < gt.Length; tri += 3)
            {
                Vector3 c = (gv[gt[tri]] + gv[gt[tri + 1]] + gv[gt[tri + 2]]) / 3f;
                long k = Key(Mathf.FloorToInt(c.x / cell), Mathf.FloorToInt(c.y / cell), Mathf.FloorToInt(c.z / cell));
                List<int> l; if (!hash.TryGetValue(k, out l)) { l = new List<int>(); hash[k] = l; }
                l.Add(tri);
            }
            // rim detection: an edge used by a single triangle is a boundary edge
            Dictionary<long, int> edge = new Dictionary<long, int>();
            for (int tri = 0; tri < gt.Length; tri += 3)
                for (int e = 0; e < 3; e++)
                {
                    int v0 = gt[tri + e], v1 = gt[tri + (e + 1) % 3];
                    long ek = v0 < v1 ? ((long)v0 << 32) | (uint)v1 : ((long)v1 << 32) | (uint)v0;
                    int c2; edge.TryGetValue(ek, out c2); edge[ek] = c2 + 1;
                }
            List<Vector3> rimPts = new List<Vector3>();
            {
                HashSet<int> rim = new HashSet<int>();
                foreach (KeyValuePair<long, int> kv in edge)
                    if (kv.Value == 1) { rim.Add((int)(kv.Key >> 32)); rim.Add((int)(kv.Key & 0xFFFFFFFF)); }
                foreach (int rv in rim) if (rv >= 0 && rv < gv.Length) rimPts.Add(gv[rv]);
            }
            float[] paint = clipPaint;

            List<int> V = new List<int>(), A = new List<int>(), B = new List<int>(), C = new List<int>();
            List<float> WA = new List<float>(), WB = new List<float>(), WC = new List<float>(), GW = new List<float>();
            List<float> RS = new List<float>();
            float r2 = range * range;
            for (int vi = 0; vi < bakedVerts.Length; vi++)
            {
                if (paint[vi] <= 0.02f) continue;
                if (weldMembers[weldOf[vi]][0] != vi) continue;   // one binding per weld group
                Vector3 p = bakedVerts[vi] - disp[vi];
                int cx = Mathf.FloorToInt(p.x / cell), cy = Mathf.FloorToInt(p.y / cell), cz = Mathf.FloorToInt(p.z / cell);
                float best = float.MaxValue; int bt = -1; Vector3 bcp = p;
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            List<int> l;
                            if (!hash.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out l)) continue;
                            for (int j = 0; j < l.Count; j++)
                            {
                                int tri = l[j];
                                Vector3 cp = ClosestOnTri(p, gv[gt[tri]], gv[gt[tri + 1]], gv[gt[tri + 2]]);
                                float d = (p - cp).sqrMagnitude;
                                if (d < best) { best = d; bt = tri; bcp = cp; }
                            }
                        }
                if (bt < 0 || best > r2) continue;
                Vector3 bar; float restSd;
                if (!ClipBindTail(t, gv, gn, gt, vi, p, bt, bcp, out bar, out restSd)) continue;

                float w = paint[vi];
                if (rimFade > 0.0005f && rimPts.Count > 0)
                {
                    float dr2 = float.MaxValue;
                    for (int q = 0; q < rimPts.Count; q++)
                    {
                        float dd = (bcp - rimPts[q]).sqrMagnitude;
                        if (dd < dr2) dr2 = dd;
                    }
                    float u = Mathf.Clamp01(Mathf.Sqrt(dr2) / rimFade);
                    w *= u * u * (3f - 2f * u);
                }
                V.Add(vi); A.Add(gt[bt]); B.Add(gt[bt + 1]); C.Add(gt[bt + 2]);
                WA.Add(bar.x); WB.Add(bar.y); WC.Add(bar.z); GW.Add(w); RS.Add(restSd);
            }
            t.bV = V.ToArray(); t.bA = A.ToArray(); t.bB = B.ToArray(); t.bC = C.ToArray();
            t.bwA = WA.ToArray(); t.bwB = WB.ToArray(); t.bwC = WC.ToArray(); t.bW = GW.ToArray();
            t.bRest = RS.ToArray();
        }

        // The guarantee: push any body vertex that reached its garment shell back inside.
        // The guard used to run inline in the middle of the frame, measuring against a
        // garment the cloth pass had moved a frame EARLIER. It now runs at the very end of
        // the suite, after the clothes have been fitted to the finished body this frame,
        // and re-publishes only what it changed.
        public void RunClipGuard()
        {
            if (!Alive) return;
            long t0 = SoftBodySuite.Field.FieldDiag.Stamp();
            bool changed = EnforceClipGuard();
            long t1 = SoftBodySuite.Field.FieldDiag.Stamp();
            // the body array only differs from the mesh the stage just wrote when the guard moved something
            if (changed) display.SetVertices(bakedVerts);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.clip publish", t1);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.clip guard", t0);
        }

        // true when it moved any body vertex
        bool EnforceClipGuard()
        {
            if (settingsRef == null || !settingsRef.cloth.guard.enabled) { if (clipBound) ClipGuardInvalidate(); return false; }
            if (bakedVerts == null || weldOf == null) return false;
            float range = Mathf.Clamp(settingsRef.cloth.guard.range, 0.005f, 0.3f);
            float clear = Mathf.Clamp(settingsRef.cloth.guard.clearance, 0f, 0.05f);
            float strength = Mathf.Clamp01(settingsRef.cloth.guard.strength);
            float rimFade = Mathf.Max(0f, settingsRef.cloth.guard.rimFade);
            // re-bind when the shape of the problem changes (slider moves are quantised so a
            // drag doesn't rebind every tick)
            int qr = Mathf.RoundToInt(range * 1000f), qc = Mathf.RoundToInt(clear * 1000f), qf = Mathf.RoundToInt(rimFade * 1000f);
            if (clipBound && (qr != clipLastRange || qc != clipLastClear || qf != clipLastRim)) { clipBindT = 0.4f; clipLastRange = qr; clipLastClear = qc; clipLastRim = qf; }
            if (clipBindT > 0f) { clipBindT -= Time.deltaTime; if (clipBindT <= 0f) ClipGuardInvalidate(); }
            // the garment list changed which meshes the guard may use: pick the targets again
            int gsig = ClothRules.GuardSignature(settingsRef.cloth);
            if (clipBound && gsig != clipLastSig) ClipGuardInvalidate();
            if (!clipBound)
            {
                BuildClipPaint(range);
                CollectClipTargets();
                clipLastRange = qr; clipLastClear = qc; clipLastRim = qf;
                clipLastSig = gsig;
                clipBound = true;
            }
            // bind at most ONE garment per frame: binding several thousand verts against
            // several meshes in a single frame is a visible hitch
            for (int i = 0; i < clipTargets.Count; i++)
                if (!clipTargets[i].bound) { BindClipTarget(clipTargets[i], range, rimFade); break; }

            EnsureClipAdj();
            if (clipMemStart == null) return false;
            if (clipCore == null) clipCore = new ClipCore();
            clipCore.Setup(weldMembers.Length, clipAdjStart, clipAdjNb, clipMemStart, clipMemIdx);
            if (clipDirty) { clipCore.Clear(); clipDirty = false; }
            // a correction is a nudge, never a teleport: a few mm past the rest fit is all a
            // guard should ever need, and a large cap turns one bad binding into a spike
            float maxCorr = Mathf.Clamp(clear + 0.008f, 0.002f, 0.02f);
            float rate = Mathf.Clamp01(12f * Mathf.Max(dtLast, 0.001f));

            bool ckDue = false;
            if (++clipCkTick >= 600)
            {
                clipCkTick = 0;
                ckDue = SoftBodySuite.Field.FieldDiag.verbose && clipCkDone < 8 && clipTargets.Count > 0;
            }
            Vector3[] ckBody = null, ckPrev = null;
            if (ckDue) ClipCheckBegin(out ckBody, out ckPrev);

            long tr0 = 0, tp0 = 0; float msRefresh = 0f;
            bool diag = SoftBodySuite.Field.FieldDiag.verbose;
            clipElig.Clear(); clipOk.Clear();
            for (int ti = clipTargets.Count - 1; ti >= 0; ti--)
            {
                ClipTarget t = clipTargets[ti];
                if (t.smr == null) { clipTargets.RemoveAt(ti); continue; }
                if (!t.bound || t.bV == null || t.bV.Length == 0) continue;
                int hadVerts = t.gv != null ? t.gv.Length : 0;
                if (diag) tr0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool ok = RefreshClipTargetFast(t);
                if (diag) { tp0 = System.Diagnostics.Stopwatch.GetTimestamp(); msRefresh += (float)((tp0 - tr0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency); }
                if (ok && (t.gv.Length != hadVerts || t.bV == null)) { ClipGuardInvalidate(); return false; }   // outfit swapped
                clipElig.Add(t); clipOk.Add(ok);
            }
            long tp1 = SoftBodySuite.Field.FieldDiag.Stamp();
            clipCore.Use(clipElig, clipOk);
            clipCore.PushAll(bakedVerts, bakedNormals, clear, maxCorr, strength, debugDraw);
            if (diag) SoftBodySuite.Field.FieldDiag.Mark("m.clip refresh", msRefresh);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.clip push", tp1);
            long tf0 = SoftBodySuite.Field.FieldDiag.Stamp();
            bool changed = clipCore.Finish(rate, bakedVerts);
            SoftBodySuite.Field.FieldDiag.MarkSince("m.clip finish", tf0);
            if (ckDue) ClipCheckEnd(ckBody, ckPrev, clear, maxCorr, strength, rate, changed);
            return changed;
        }

        // ---- self-check: the guard as it was, run on copies of the same input ----

        int clipCkTick, clipCkDone;

        void ClipCheckBegin(out Vector3[] body, out Vector3[] prevByVert)
        {
            body = (Vector3[])bakedVerts.Clone();
            // the eased corrections the way the original kept them: one slot per body vertex,
            // at the first vertex of the weld group
            prevByVert = new Vector3[bakedVerts.Length];
            for (int g = 0; g < weldMembers.Length; g++) prevByVert[weldMembers[g][0]] = clipCore.prev[g];
        }

        static bool CkDiff(float a, float b, ref float largest)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return false;
            float d = Mathf.Abs(a - b);
            if (d > largest || float.IsNaN(d)) largest = d;
            return true;
        }

        void ClipCheckEnd(Vector3[] body, Vector3[] prev, float clear, float maxCorr, float strength, float rate, bool changedNew)
        {
            clipCkDone++;
            Mesh ckMesh = new Mesh();
            int nt = clipTargets.Count;
            int nBind = 0; float bindLargest = 0f; int bindBad = 0;
            int nGar = 0; float garLargest = 0f; int garBad = 0;
            Vector3[][] rv = new Vector3[nt][], rn = new Vector3[nt][];
            for (int ti = 0; ti < nt; ti++)
            {
                ClipTarget t = clipTargets[ti];
                if (t.smr == null || !t.bound || t.bV == null || t.bV.Length == 0 || t.gv == null) continue;
                rv[ti] = new Vector3[t.gv.Length]; rn[ti] = new Vector3[t.gv.Length];
                if (!RefreshClipTargetRef(t, ckMesh, rv[ti], rn[ti])) { rv[ti] = null; continue; }
                // the garment verts the bindings read, against the whole refresh
                for (int j = 0; j < t.need.Length; j++)
                {
                    int i = t.need[j];
                    nGar++;
                    bool d = CkDiff(rv[ti][i].x, t.gv[i].x, ref garLargest) | CkDiff(rv[ti][i].y, t.gv[i].y, ref garLargest) | CkDiff(rv[ti][i].z, t.gv[i].z, ref garLargest)
                           | CkDiff(rn[ti][i].x, t.gn[i].x, ref garLargest) | CkDiff(rn[ti][i].y, t.gn[i].y, ref garLargest) | CkDiff(rn[ti][i].z, t.gn[i].z, ref garLargest);
                    if (d) garBad++;
                }
                // and the binder: the original search on the same garment gives the same bindings.
                // The old search takes seconds per garment, so each round checks one garment.
                if (ti != (clipCkDone - 1) % nt) continue;
                float brange = Mathf.Clamp(settingsRef.cloth.guard.range, 0.005f, 0.3f), bfade = Mathf.Max(0f, settingsRef.cloth.guard.rimFade);
                ClipTarget bn = new ClipTarget(), br = new ClipTarget();
                if (!BuildClipBinding(bn, rv[ti], rn[ti], t.gt, brange, bfade)) BuildClipBindingRef(bn, rv[ti], rn[ti], t.gt, brange, bfade);
                BuildClipBindingRef(br, rv[ti], rn[ti], t.gt, brange, bfade);
                bool same = br.bV.Length == bn.bV.Length;
                for (int k = 0; same && k < br.bV.Length; k++)
                {
                    nBind++;
                    bool d = br.bV[k] != bn.bV[k] || br.bA[k] != bn.bA[k] || br.bB[k] != bn.bB[k] || br.bC[k] != bn.bC[k];
                    d |= CkDiff(br.bwA[k], bn.bwA[k], ref bindLargest) | CkDiff(br.bwB[k], bn.bwB[k], ref bindLargest) | CkDiff(br.bwC[k], bn.bwC[k], ref bindLargest);
                    d |= CkDiff(br.bW[k], bn.bW[k], ref bindLargest) | CkDiff(br.bRest[k], bn.bRest[k], ref bindLargest);
                    if (d) bindBad++;
                }
                if (!same) { int mx = System.Math.Max(br.bV.Length, bn.bV.Length); bindBad += mx; nBind += mx; }
            }
            Object.Destroy(ckMesh);
            string cult = "G6";
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'clip guard garment': " + garBad + " of " + nGar
                + " differ (largest " + garLargest.ToString(cult, System.Globalization.CultureInfo.InvariantCulture) + " m)");
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'clip guard bind': " + bindBad + " of " + nBind
                + " differ (largest " + bindLargest.ToString(cult, System.Globalization.CultureInfo.InvariantCulture) + ")");

            // the push, smoothing, easing and scatter, the original way, on the garments just rebuilt
            bool changedRef = EnforceClipGuardRef(body, prev, rv, clear, maxCorr, strength, rate);
            float largest = 0f; int bad = 0;
            for (int i = 0; i < body.Length; i++)
            {
                bool d = CkDiff(body[i].x, bakedVerts[i].x, ref largest) | CkDiff(body[i].y, bakedVerts[i].y, ref largest) | CkDiff(body[i].z, bakedVerts[i].z, ref largest);
                if (d) bad++;
            }
            for (int g = 0; g < weldMembers.Length; g++)
            {
                Vector3 a = prev[weldMembers[g][0]], b = clipCore.prev[g];
                if (CkDiff(a.x, b.x, ref largest) | CkDiff(a.y, b.y, ref largest) | CkDiff(a.z, b.z, ref largest)) bad++;
            }
            if (changedRef != changedNew) bad++;
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'clip guard push': " + bad + " of " + (body.Length + weldMembers.Length)
                + " differ (largest " + largest.ToString(cult, System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        // The correction pass as it stood before the sparse rewrite: whole-body arrays,
        // every weld group visited. Works on the copies it is given. Returns what it moved.
        bool EnforceClipGuardRef(Vector3[] body, Vector3[] prev, Vector3[][] gvs, float clear, float maxCorr, float strength, float rate)
        {
            int n = body.Length;
            Vector3[] push = new Vector3[n], tmp = new Vector3[n];
            float[] near = new float[n];
            for (int i = 0; i < n; i++) near[i] = float.MaxValue;
            bool any = false;
            for (int ti = clipTargets.Count - 1; ti >= 0; ti--)
            {
                ClipTarget t = clipTargets[ti];
                if (ti >= gvs.Length || gvs[ti] == null) continue;
                Vector3[] gv = gvs[ti];
                Vector3[] gn = t.gn;   // the normals were checked against a whole refresh above
                for (int k = 0; k < t.bV.Length; k++)
                {
                    int vi = t.bV[k];
                    int ia = t.bA[k], ib = t.bB[k], ic = t.bC[k];
                    Vector3 P = gv[ia] * t.bwA[k] + gv[ib] * t.bwB[k] + gv[ic] * t.bwC[k];
                    Vector3 N = gn[ia] * t.bwA[k] + gn[ib] * t.bwB[k] + gn[ic] * t.bwC[k];
                    float nm = N.magnitude;
                    if (nm < 1e-6f) continue;
                    N /= nm;
                    if (Vector3.Dot(N, bakedNormals[vi]) < 0f) N = -N;
                    float sd = Vector3.Dot(body[vi] - P, N);
                    float limit = t.bRest[k] - clear;
                    if (sd <= limit) continue;
                    float depth = sd - limit;
                    if (depth > maxCorr) depth = maxCorr;
                    float nr = Mathf.Abs(t.bRest[k]);
                    if (nr >= near[vi]) continue;
                    near[vi] = nr;
                    push[vi] = N * (-depth * t.bW[k] * strength);
                    any = true;
                }
            }
            if (clipAdjStart != null)
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int g = 0; g < weldMembers.Length; g++)
                    {
                        int rep = weldMembers[g][0];
                        int s0 = clipAdjStart[g], s1 = clipAdjStart[g + 1];
                        if (s1 - s0 < 2) { tmp[rep] = push[rep]; continue; }
                        Vector3 avg = Vector3.zero;
                        for (int j = s0; j < s1; j++) avg += push[weldMembers[clipAdjNb[j]][0]];
                        avg /= (s1 - s0);
                        tmp[rep] = Vector3.Lerp(push[rep], avg, 0.5f);
                    }
                    for (int g = 0; g < weldMembers.Length; g++)
                    { int rep = weldMembers[g][0]; push[rep] = tmp[rep]; }
                }
            }
            for (int i = 0; i < n; i++)
            {
                if (push[i].sqrMagnitude < 1e-12f && prev[i].sqrMagnitude < 1e-12f) continue;
                prev[i] = Vector3.Lerp(prev[i], push[i], rate);
                if (prev[i].sqrMagnitude > 1e-12f) any = true;
            }
            if (!any) return false;
            bool moved = false;
            for (int g = 0; g < weldMembers.Length; g++)
            {
                List<int> mem = weldMembers[g];
                if (mem.Count == 0) continue;
                Vector3 d = prev[mem[0]];
                if (d.sqrMagnitude < 1e-12f) continue;
                moved = true;
                for (int m = 0; m < mem.Count; m++) body[mem[m]] += d;
            }
            return moved;
        }

        // The guard's correction state and the passes over it, kept apart from the proxy so
        // they can be run and timed on their own. Everything is indexed by weld group, and
        // every pass visits only the groups that can hold a correction: the ones a bound
        // vertex pushed, their neighbours, and the ones still easing back out.
        public sealed class ClipCore
        {
            public int G;
            public Vector3[] push, prev, tmp;   // this frame's push, the eased correction, scratch
            int[] adjStart, adjNb;              // weld group -> neighbouring groups
            int[] memStart, memIdx;             // weld group -> its mesh vertices
            int[] mark; int gen;
            int[] sList; int sCount;            // groups pushed this frame
            int[] aList;                        // pushed groups plus the two rings the smoothing spreads them to
            int[] actCur, actNext; int actCount;   // groups whose eased correction is still above the floor
            bool anyPush;

            // every binding of every garment, grouped by weld group and, inside a group, by
            // how close the garment sat at bind time (the nearest garment that reaches the
            // flesh is the one that governs it)
            readonly List<ClipTarget> built = new List<ClipTarget>();
            readonly List<int[]> builtBV = new List<int[]>();
            int mCount;
            int[] mSlot, mV, mG, mA, mB, mC;
            float[] mWA, mWB, mWC, mW, mRest;
            int[] runStart; int runCount;       // [runStart[r], runStart[r + 1]) = the bindings of one group
            bool[] valid;                       // garment refreshed this frame
            Vector3[][] slotGv, slotGn;
            int[] penCnt; float[] penMax;

            public void Setup(int groups, int[] start, int[] nb, int[] mStart, int[] mIdx)
            {
                if (push != null && groups == G && ReferenceEquals(start, adjStart) && ReferenceEquals(mStart, memStart)) return;
                G = groups; adjStart = start; adjNb = nb; memStart = mStart; memIdx = mIdx;
                push = new Vector3[G]; prev = new Vector3[G]; tmp = new Vector3[G];
                mark = new int[G]; gen = 0;
                sList = new int[G]; aList = new int[G]; actCur = new int[G]; actNext = new int[G];
                runStart = null; built.Clear(); builtBV.Clear(); mCount = 0;
                Clear();
            }

            public void Clear()
            {
                System.Array.Clear(push, 0, G);
                System.Array.Clear(prev, 0, G);
                sCount = 0; actCount = 0; anyPush = false;
            }

            // Hand over this frame's garments (those with bindings, in the order they are
            // applied) and whether each refreshed. The merged binding list is made again only
            // when the garments or their bindings are not the ones it was made from.
            public void Use(List<ClipTarget> list, List<bool> ok)
            {
                bool same = runStart != null && list.Count == built.Count;
                for (int i = 0; same && i < list.Count; i++)
                    if (!ReferenceEquals(list[i], built[i]) || !ReferenceEquals(list[i].bV, builtBV[i])) same = false;
                if (!same) Build(list);
                for (int s = 0; s < list.Count; s++)
                {
                    valid[s] = ok[s];
                    slotGv[s] = list[s].gv; slotGn[s] = list[s].gn;
                }
            }

            void Build(List<ClipTarget> list)
            {
                built.Clear(); builtBV.Clear();
                int total = 0;
                for (int s = 0; s < list.Count; s++) { built.Add(list[s]); builtBV.Add(list[s].bV); total += list[s].bV.Length; }
                int ns = list.Count;
                valid = new bool[ns]; slotGv = new Vector3[ns][]; slotGn = new Vector3[ns][];
                penCnt = new int[ns]; penMax = new float[ns];
                mCount = total;
                mSlot = new int[total]; mV = new int[total]; mG = new int[total]; mA = new int[total]; mB = new int[total]; mC = new int[total];
                mWA = new float[total]; mWB = new float[total]; mWC = new float[total]; mW = new float[total]; mRest = new float[total];
                // count per group, then place every binding at its group's slot range
                int[] cnt = new int[G + 1];
                for (int s = 0; s < ns; s++) { int[] gs = list[s].bG; for (int k = 0; k < gs.Length; k++) cnt[gs[k] + 1]++; }
                for (int i = 0; i < G; i++) cnt[i + 1] += cnt[i];
                int[] fill = new int[G];
                for (int s = 0; s < ns; s++)
                {
                    ClipTarget t = list[s];
                    for (int k = 0; k < t.bV.Length; k++)
                    {
                        int g = t.bG[k];
                        int at = cnt[g] + fill[g]++;
                        // insertion sort inside the group: nearest first, equal distances in application order
                        float nr = t.bRest[k] < 0f ? -t.bRest[k] : t.bRest[k];
                        while (at > cnt[g] && (mNearOf(at - 1) > nr))
                        { Move(at - 1, at); at--; }
                        mSlot[at] = s; mV[at] = t.bV[k]; mG[at] = g; mA[at] = t.bA[k]; mB[at] = t.bB[k]; mC[at] = t.bC[k];
                        mWA[at] = t.bwA[k]; mWB[at] = t.bwB[k]; mWC[at] = t.bwC[k]; mW[at] = t.bW[k]; mRest[at] = t.bRest[k];
                    }
                }
                int runs = 0;
                for (int i = 0; i < G; i++) if (cnt[i + 1] > cnt[i]) runs++;
                runStart = new int[runs + 1]; runCount = runs;
                int r = 0;
                for (int i = 0; i < G; i++) if (cnt[i + 1] > cnt[i]) runStart[r++] = cnt[i];
                runStart[runs] = total;
            }

            float mNearOf(int i) { return mRest[i] < 0f ? -mRest[i] : mRest[i]; }

            void Move(int from, int to)
            {
                mSlot[to] = mSlot[from]; mV[to] = mV[from]; mG[to] = mG[from]; mA[to] = mA[from]; mB[to] = mB[from]; mC[to] = mC[from];
                mWA[to] = mWA[from]; mWB[to] = mWB[from]; mWC[to] = mWC[from]; mW[to] = mW[from]; mRest[to] = mRest[from];
            }

            // The garment verts and normals the bindings read, through a matrix: the same
            // sums as Matrix4x4.MultiplyPoint3x4 and MultiplyVector, without a call each.
            public static void XformPoints(int[] need, List<Vector3> src, ref Matrix4x4 M, Vector3[] dst)
            {
                float m00 = M.m00, m01 = M.m01, m02 = M.m02, m03 = M.m03;
                float m10 = M.m10, m11 = M.m11, m12 = M.m12, m13 = M.m13;
                float m20 = M.m20, m21 = M.m21, m22 = M.m22, m23 = M.m23;
                for (int j = 0; j < need.Length; j++)
                {
                    int i = need[j];
                    Vector3 p = src[i];
                    dst[i] = new Vector3((m00 * p.x + m01 * p.y + m02 * p.z) + m03,
                                         (m10 * p.x + m11 * p.y + m12 * p.z) + m13,
                                         (m20 * p.x + m21 * p.y + m22 * p.z) + m23);
                }
            }

            public static void XformVectors(int[] need, List<Vector3> src, ref Matrix4x4 M, Vector3[] dst)
            {
                float m00 = M.m00, m01 = M.m01, m02 = M.m02;
                float m10 = M.m10, m11 = M.m11, m12 = M.m12;
                float m20 = M.m20, m21 = M.m21, m22 = M.m22;
                for (int j = 0; j < need.Length; j++)
                {
                    int i = need[j];
                    Vector3 p = src[i];
                    dst[i] = new Vector3(m00 * p.x + m01 * p.y + m02 * p.z,
                                         m10 * p.x + m11 * p.y + m12 * p.z,
                                         m20 * p.x + m21 * p.y + m22 * p.z);
                }
            }

            // Every bound vertex against its garment, the nearest garment first, and a vertex
            // stops at the first garment that reaches it (the nearest one governs). With
            // stats on, the rest of its garments are measured too, for the telemetry line.
            // Same arithmetic as the original loop, per component with each intermediate
            // kept as a float.
            public void PushAll(Vector3[] body, Vector3[] bodyN, float clear, float maxCorr, float strength, bool stats)
            {
                int[] V = mV, A = mA, B = mB, C = mC, Sl = mSlot;
                float[] WA = mWA, WB = mWB, WC = mWC, W = mW, R = mRest;
                Vector3[] pushA = push; int[] sl = sList; bool[] ok = valid;
                Vector3[][] sgv = slotGv, sgn = slotGn;
                int sc = 0; bool any = false;
                if (stats) { System.Array.Clear(penCnt, 0, penCnt.Length); System.Array.Clear(penMax, 0, penMax.Length); }
                for (int r = 0; r < runCount; r++)
                {
                    bool done = false;
                    for (int k = runStart[r], e = runStart[r + 1]; k < e; k++)
                    {
                        int slot = Sl[k];
                        if (!ok[slot]) continue;
                        Vector3[] gv = sgv[slot], gn = sgn[slot];
                        int ia = A[k], ib = B[k], ic = C[k];
                        float wa = WA[k], wb = WB[k], wc = WC[k];
                        Vector3 n0 = gn[ia], n1 = gn[ib], n2 = gn[ic];
                        float nx0 = n0.x * wa, nx1 = n1.x * wb; float nx01 = nx0 + nx1; float nx2 = n2.x * wc; float nx = nx01 + nx2;
                        float ny0 = n0.y * wa, ny1 = n1.y * wb; float ny01 = ny0 + ny1; float ny2 = n2.y * wc; float ny = ny01 + ny2;
                        float nz0 = n0.z * wa, nz1 = n1.z * wb; float nz01 = nz0 + nz1; float nz2 = n2.z * wc; float nz = nz01 + nz2;
                        float nm = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                        if (nm < 1e-6f) continue;
                        float ux = nx / nm, uy = ny / nm, uz = nz / nm;
                        int vi = V[k];
                        Vector3 bn = bodyN[vi];
                        float orient = ux * bn.x + uy * bn.y + uz * bn.z;
                        if (orient < 0f) { ux = -ux; uy = -uy; uz = -uz; }
                        Vector3 g0 = gv[ia], g1 = gv[ib], g2 = gv[ic];
                        float px0 = g0.x * wa, px1 = g1.x * wb; float px01 = px0 + px1; float px2 = g2.x * wc; float px = px01 + px2;
                        float py0 = g0.y * wa, py1 = g1.y * wb; float py01 = py0 + py1; float py2 = g2.y * wc; float py = py01 + py2;
                        float pz0 = g0.z * wa, pz1 = g1.z * wb; float pz01 = pz0 + pz1; float pz2 = g2.z * wc; float pz = pz01 + pz2;
                        Vector3 bv = body[vi];
                        float dx = bv.x - px, dy = bv.y - py, dz = bv.z - pz;
                        float sd = dx * ux + dy * uy + dz * uz;
                        float limit = R[k] - clear;
                        if (sd <= limit) continue;
                        float depth = sd - limit;
                        if (stats)
                        {
                            if (depth > penMax[slot]) penMax[slot] = depth;
                            penCnt[slot]++;
                        }
                        if (done) continue;
                        // CLAMP rather than abandon: an absolute give-up test switched the guard
                        // off exactly when penetration was deepest, which popped
                        if (depth > maxCorr) depth = maxCorr;
                        float sc2 = -depth * W[k] * strength;
                        int g = mG[k];
                        pushA[g] = new Vector3(ux * sc2, uy * sc2, uz * sc2);
                        sl[sc++] = g;
                        any = true;
                        done = true;
                        if (!stats) break;
                    }
                }
                sCount = sc; anyPush = any;
                if (stats)
                    for (int s = 0; s < built.Count; s++) { built[s].pen += penCnt[s]; if (penMax[s] > built[s].penMax) built[s].penMax = penMax[s]; }
            }

            // Smooth the pushes over the surface, ease the correction toward them, and add what
            // is left to the body. True when a body vertex moved.
            public bool Finish(float rate, Vector3[] body)
            {
                if (++gen == int.MaxValue) { System.Array.Clear(mark, 0, mark.Length); gen = 1; }
                int aCount = 0;
                if (sCount > 0)
                {
                    int[] al = aList, mk = mark;
                    for (int i = 0; i < sCount; i++) { int g = sList[i]; mk[g] = gen; al[aCount++] = g; }
                    if (adjStart != null)
                    {
                        int[] st = adjStart, nb = adjNb;
                        for (int i = 0; i < sCount; i++)
                        {
                            int g = sList[i];
                            for (int j = st[g]; j < st[g + 1]; j++) { int o = nb[j]; if (mk[o] != gen) { mk[o] = gen; al[aCount++] = o; } }
                        }
                        int ring1 = aCount;
                        SmoothPass(ring1);
                        for (int i = 0; i < ring1; i++)
                        {
                            int g = al[i];
                            for (int j = st[g]; j < st[g + 1]; j++) { int o = nb[j]; if (mk[o] != gen) { mk[o] = gen; al[aCount++] = o; } }
                        }
                        SmoothPass(aCount);
                    }
                }
                // ease each correction toward its target instead of snapping, so a vertex
                // entering or leaving the guard can't pop for a frame
                bool any = anyPush;
                int next = 0;
                for (int i = 0; i < aCount; i++) next = Ease(aList[i], rate, ref any, next);
                for (int i = 0; i < actCount; i++)
                {
                    int g = actCur[i];
                    if (mark[g] == gen) continue;   // already eased above
                    next = Ease(g, rate, ref any, next);
                }
                int[] sw = actCur; actCur = actNext; actNext = sw; actCount = next;
                bool moved = false;
                // scatter over weld groups so UV seams can't tear
                if (any)
                {
                    int[] ms = memStart, mi = memIdx; Vector3[] pr = prev;
                    for (int i = 0; i < actCount; i++)
                    {
                        int g = actCur[i];
                        Vector3 d = pr[g];
                        float dx = d.x, dy = d.y, dz = d.z;
                        if (dx * dx + dy * dy + dz * dz < 1e-12f) continue;
                        for (int m = ms[g], me = ms[g + 1]; m < me; m++)
                        {
                            int v = mi[m];
                            Vector3 b = body[v];
                            body[v] = new Vector3(b.x + dx, b.y + dy, b.z + dz);
                        }
                        moved = true;
                    }
                }
                // leave the pushes as found: all clear
                for (int i = 0; i < aCount; i++) push[aList[i]] = new Vector3(0f, 0f, 0f);
                sCount = 0; anyPush = false;
                return moved;
            }

            int Ease(int g, float rate, ref bool any, int next)
            {
                Vector3 p = push[g], q = prev[g];
                float ps = p.x * p.x + p.y * p.y + p.z * p.z;
                float qs = q.x * q.x + q.y * q.y + q.z * q.z;
                if (ps < 1e-12f && qs < 1e-12f) return next;
                float qx = q.x + (p.x - q.x) * rate;
                float qy = q.y + (p.y - q.y) * rate;
                float qz = q.z + (p.z - q.z) * rate;
                prev[g] = new Vector3(qx, qy, qz);
                float s = qx * qx + qy * qy + qz * qz;
                if (s > 1e-12f) any = true;
                if (s >= 1e-12f) actNext[next++] = g;
                return next;
            }

            void SmoothPass(int count)
            {
                int[] st = adjStart, nb = adjNb, al = aList;
                Vector3[] pu = push, tm = tmp;
                for (int i = 0; i < count; i++)
                {
                    int g = al[i];
                    int s0 = st[g], s1 = st[g + 1];
                    if (s1 - s0 < 2) { tm[g] = pu[g]; continue; }
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = s0; j < s1; j++)
                    {
                        Vector3 q = pu[nb[j]];
                        ax = ax + q.x; ay = ay + q.y; az = az + q.z;
                    }
                    float cnt = (float)(s1 - s0);
                    float bx = ax / cnt, by = ay / cnt, bz = az / cnt;
                    Vector3 a = pu[g];
                    tm[g] = new Vector3(a.x + (bx - a.x) * 0.5f, a.y + (by - a.y) * 0.5f, a.z + (bz - a.z) * 0.5f);
                }
                for (int i = 0; i < count; i++) { int g = al[i]; pu[g] = tm[g]; }
            }
        }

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
        public void BlurRegion(SoftBodySuite.SuiteRegion region, float amount)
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
        public bool PaintStroke(SoftBodySuite.SuiteRegion region, Ray worldRay, float radius, float strength, int mode)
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
