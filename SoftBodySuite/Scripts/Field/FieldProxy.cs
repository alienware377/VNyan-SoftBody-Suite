using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Field
{
    // the suite's shared types, under the names the neighbouring proxies use
    using FieldMesh = SoftBodySuite.SuiteMesh;
    using FieldConfig = SoftBodySuite.SuiteConfig;
    using FieldSettings = SoftBodySuite.SuiteSettings;
    using MeshColliderCloud = SoftBodySuite.Squish.MeshColliderCloud;

    // Stage 4: the soft-flesh field effect family, on its own remeshed cage.
    //
    // Same shape as SoftBodySuite.Squish.MeshProxy: bake the skinned mesh (or take the
    // previous stage's arrays directly), add a displacement field, push the result into
    // a plain MeshRenderer copy that keeps the original materials. What is different is
    // that the field is not one solver but a registry of sources writing typed channels
    // into one DeformField, finished once by FieldPost.
    //
    // It is a fourth stage, not a replacement for the other three. WobbleSim, JelloSim
    // and SquishSim are ~8,600 lines of tuned behaviour with no field counterpart;
    // replacing them would mean frame 1 is identical to nothing. So this runs after
    // Squish and before the cloth passes, takes upVerts/upNormals, and crossfades its
    // own field in with sfxMix, which is 0 by default, and at 0 this file must publish
    // the bytes it was handed, unchanged. That pass-through is checkable:
    // FieldDiag.VerifyIdentity, maxDelta == 0.0f exactly.
    public class FieldProxy
    {
        public SkinnedMeshRenderer smr;
        public SoftBodySuite.SuiteMesh cfg;
        public static SoftBodySuite.SuiteSettings settingsRef;
        public static SoftBodySuite.SuiteConfig configRef;
        public static bool halfRate;
        public static bool halfRateLerp;
        // Async solve: the capture half stays on the main thread, the solve (which holds no
        // UnityEngine.Object) can move to a worker for one frame of latency. Switched on
        // by the Async Sim tick; a failed worker turns it off for the session (asyncBroken).
        public static bool asyncSim;
        public static bool debugDraw;

        // ---- in-suite chain ---- the stage before this one hands its arrays straight
        // over; reading a hidden mesh back with GetVertices costs a copy each way and
        // puts the stages a frame apart.
        public Vector3[] upVerts, upNormals;

        GameObject go;
        MeshFilter mf;
        MeshRenderer mr;
        Mesh baked;                 // re-baked every frame
        Mesh display;               // what we render (topology copied once)
        VertexStreams streams;      // null: display is written with the legacy setters

        Vector3[] bakedVerts;
        Vector3[] bakedNormals;
        // the normals this frame's solve reads and publish hands out: the stage before's own
        // array when it handed one over (the field never changes normals, so staging a copy
        // of them was 770 KB of memcpy a frame for nothing), else bakedNormals
        Vector3[] nrmIn;
        Vector3[] disp;             // per-render-vertex displacement accumulator

        // Render verts the field can move: every region's projection target (RemeshCage.Project
        // writes disp only there). disp is zero everywhere else, so the add and the copies of
        // disp visit these instead of all of the body (see DispTouch).
        readonly DispTouch touch = new DispTouch();
        int[][] touchSrc = new int[4][];
        // The verts the solve reads from its copy of the body (the cages' bind verts): only
        // those are copied to the worker each frame
        readonly VertGather gather = new VertGather();
        int[][] bindSrc = new int[4][];
        readonly List<Vector3> scratch = new List<Vector3>();

        int[] weldOf;               // mesh vertex -> weld group id
        List<int>[] weldMembers;    // weld group id -> all duplicate vertex indices

        // ---- the field: one solver per painted region ----
        // Each enabled, painted region gets its own cage, field, sources, settings, motion
        // and ripple state, and their displacements add onto the one rendered body
        // (RemeshCage.Project adds into its target). Earlier builds had one cage for
        // the union of all regions, driven by the first region's sliders: adding a thighs
        // region doubled the "region size" every ripple / jiggle value is scaled by (0.23 m ->
        // 0.48 m), overran the cage build's time budget, and the thighs' own sliders did nothing.
        class RegionSolver
        {
            public SoftBodySuite.SuiteRegion reg;
            public SoftBodySuite.FieldRegion tuned;     // This region's sliders
            public string name;
            public int[] sampleIdx;                     // this region's painted render verts
            public SoftBodySuite.Jello.RemeshCage cage, cageBuilding;
            public System.Diagnostics.Stopwatch cageSw;
            public string cageLastStage;
            public DeformField field;
            public FieldRegistry registry;
            public FieldContext ctx;
            public CageGeodesic geo;
            public FieldCollider col;
            public FieldBlur blur;
            public float usedEdge, dens, cageArea;
            // effect family, re-resolved only when FieldRegion.effect actually changes
            public string lastEffect;
            public bool effectResolved;
            public int family = SoftBodySuite.Field.FieldEffects.Squish;
            // flesh motion is per region: thighs and breasts do not move together
            public Vector3 prevCentroidW, prevVel, prevAcc;
            public bool motionPrimed;
            // projected into the render displacement by the last SolveAll
            public bool projected;
            // Decided once a frame on the main thread (RefreshTouch) and read by the solve, so the
            // verts the sparse loops visit and the regions the solve runs always agree: a cage,
            // Field Mix above 0 and at least one source.
            public bool live;
            // the capsules this region's collider got this frame (see ApplyCapsules); grow-only
            public Vector3[] cA, cB;
            public float[] cR;
            public bool[] cV, cL;
            // a second collider holding every capsule, built only for the cull self-check
            public FieldCollider colRef;
            // solves since the last 'field sum' self-check
            public int sumTick;
        }
        readonly List<RegionSolver> solvers = new List<RegionSolver>();
        RegionSolver S0 { get { return solvers.Count > 0 ? solvers[0] : null; } }

        // ---- cage view: the "Show / hide sim cage" button, in green and yellow ----
        // One view per region cage, kept in step with showCage and with the solvers' cages
        // every frame, so a rebuilt cage, a repaint or a region switched off never leaves one behind.
        public static bool showCage;
        const float CageVizLift = 0.003f;
        class CageViz { public SoftBodySuite.Jello.RemeshCage cage; public GameObject go; public Mesh mesh; public Material[] mats; }
        readonly List<CageViz> vizList = new List<CageViz>();
        public int RegionCount { get { return solvers.Count; } }
        public int CagePoints
        {
            get
            {
                int t = 0;
                for (int i = 0; i < solvers.Count; i++) if (solvers[i].cage != null) t += solvers[i].cage.SimVertCount;
                return t;
            }
        }
        public int CagesBuilding
        {
            get
            {
                int t = 0;
                for (int i = 0; i < solvers.Count; i++) if (solvers[i].cageBuilding != null) t++;
                return t;
            }
        }

        void DestroyViz(CageViz v)
        {
            if (v.go != null) { v.go.SetActive(false); Object.Destroy(v.go); }
            if (v.mesh != null) Object.Destroy(v.mesh);
            if (v.mats != null)
                for (int i = 0; i < v.mats.Length; i++) if (v.mats[i] != null) Object.Destroy(v.mats[i]);
        }

        void DestroyAllViz()
        {
            for (int i = 0; i < vizList.Count; i++) DestroyViz(vizList[i]);
            vizList.Clear();
        }

        void CageVizTick()
        {
            bool on = showCage && go != null && smr != null;
            for (int i = vizList.Count - 1; i >= 0; i--)
            {
                CageViz v = vizList[i];
                bool live = on && v.go != null;
                if (live)
                {
                    live = false;
                    for (int k = 0; k < solvers.Count; k++) if (solvers[k].cage == v.cage) { live = true; break; }
                }
                if (!live) { DestroyViz(v); vizList.RemoveAt(i); }
            }
            if (!on) return;
            for (int k = 0; k < solvers.Count; k++)
            {
                SoftBodySuite.Jello.RemeshCage c = solvers[k].cage;
                if (c == null) continue;
                bool have = false;
                for (int i = 0; i < vizList.Count; i++) if (vizList[i].cage == c) { have = true; break; }
                if (have) continue;
                Material[] mats = SoftBodySuite.Jello.RemeshCage.MakeVizMaterials();
                if (mats == null) { showCage = false; Debug.LogWarning("[SfxField] cage view: no usable shader in this build"); return; }
                CageViz nv = new CageViz();
                nv.cage = c; nv.mats = mats;
                nv.mesh = c.MakeVizMesh(new Color(0.1f, 0.75f, 0.35f), new Color(1f, 0.92f, 0.15f));
                nv.go = new GameObject(smr.name + "_FieldCageViz");
                nv.go.transform.SetParent(go.transform, false);
                nv.go.AddComponent<MeshFilter>().sharedMesh = nv.mesh;
                MeshRenderer r2 = nv.go.AddComponent<MeshRenderer>();
                r2.sharedMaterials = mats;
                r2.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r2.receiveShadows = false;
                vizList.Add(nv);
            }
            Vector3[] bv = OutVerts, bn = OutNormals;
            for (int i = 0; i < vizList.Count; i++) vizList[i].cage.UpdateViz(vizList[i].mesh, bv, bn, CageVizLift);
        }
        int cageToken;
        float renderArea;
        Vector3 areaScale;   // the renderer's bake scale when renderArea was measured
        readonly SkinCheck skin = new SkinCheck();   // does Unity skin smr (see ProxyScale)
        // the renderer's scale changed after attach: the display bounds are redone once
        bool boundsStale, scaleLogged;

        GameObject avatarRef;
        Animator animRef;

        // ---- main-thread capture (no source may ever touch a Transform) ----
        SoftBodySuite.SquishCollider[] colCfg;
        Transform[] colTr;
        Vector3[] capA, capB;
        float[] capR;
        bool[] capValid;
        bool[] capLimb;

        // Hands, fingers and arms: the things that press into the flesh and move it. The
        // torso and spine capsules the breast is attached to press all the time and from
        // every side, and averaging them in is what made Lift flip between up and down.
        static bool IsLimbBone(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.Contains("hand") || n.Contains("finger") || n.Contains("thumb") || n.Contains("index")
                || n.Contains("middle") || n.Contains("ring") || n.Contains("little") || n.Contains("pinky")
                || n.Contains("palm") || n.Contains("wrist") || n.Contains("elbow") || n.Contains("arm");
        }
        int capCount;
        Vector3[] capPrevA;
        int capPrevCount;
        // per capsule, worked out once a frame for every region: midpoint, half the length, the
        // radius of the sphere around it (FieldCollider's own broadphase sphere) and the velocity
        // of its A end
        Vector3[] capMid, capVel;
        float[] capHalf, capReach;
        bool capAnyFull;             // at least one capsule a FieldCollider would keep
        // the breast-bone rays in proxy-local space, once a frame (every region filters them by distance)
        Vector3[] nipPosL, nipDirL;
        int nipLCount;

        // Capsule culling, per region. A capsule whose broadphase sphere is further than CullSlack
        // (metres) from the region's reach cannot hold any node of the region, and cannot be the
        // nearest or first-hit primitive for one either, so the region's collider is given only
        // the others. Off: every region gets every capsule, as before.
        public static bool cullCapsules = true;
        const float CullSlack = 0.35f;
        const int CullMinCaps = 6;
        static int cullChecks;
        bool ckCullDue;

        // ---- mesh colliders ----
        readonly Dictionary<string, SkinnedMeshRenderer> colMeshSmr = new Dictionary<string, SkinnedMeshRenderer>();
        readonly Dictionary<string, MeshColliderCloud> colMeshCloud = new Dictionary<string, MeshColliderCloud>();
        List<SkinnedMeshRenderer> allColSmrs;
        readonly List<Vector4> regBounds = new List<Vector4>();
        // painted verts this mesh must not collide with when it is its own collider.
        // Rebuilt in ResolveRegions (attach / rebind / repaint), never in the frame path.
        readonly HashSet<int> selfExcludeSet = new HashSet<int>();

        // ---- sleep gate ----
        int[] sampleIdx;            // painted render verts, for the bound + centroid
        Vector3 boundCenter;
        float boundRadius;
        float sleepT;
        bool asleepZeroed;

        // ---- half rate ----
        Vector3[] heldDisp, heldPrev;
        bool heldValid, frameFlip;

        // ---- diagnostics ----
        Vector3[] idInput;          // pre-field snapshot, only while identityWatch is on
        System.Diagnostics.Stopwatch swDbg = new System.Diagnostics.Stopwatch();
        float msBake, msField, dbgLogT;

        // What the last publish handed out: bakedVerts/bakedNormals, or on a pass-through
        // frame the previous stage's own arrays. Read-only for everyone downstream.
        Vector3[] outV, outN;

        public bool Alive { get { return smr != null && go != null; } }
        public int VertexCount { get { return bakedVerts != null ? bakedVerts.Length : 0; } }
        public Vector3[] OutVerts { get { return outV ?? bakedVerts; } }
        public Vector3[] OutNormals { get { return outN ?? bakedNormals; } }
        public Vector3[] BaseVerts { get { return OutVerts; } }
        // the last field this proxy computed; it is not zeroed on frames that add nothing
        public Vector3[] Disp { get { return disp; } }
        public Transform Root { get { return go != null ? go.transform : null; } }
        // the first region's, for the callers that predate one-solver-per-region
        public SoftBodySuite.Jello.RemeshCage Cage { get { return S0 != null ? S0.cage : null; } }
        public float UsedEdge { get { return S0 != null ? S0.usedEdge : 0f; } }
        public DeformField Field { get { return S0 != null ? S0.field : null; } }
        public FieldRegistry Registry { get { return S0 != null ? S0.registry : null; } }

        // only the last stage that actually runs should be on screen
        public void SetVisible(bool v)
        {
            if (mr != null && mr.enabled != v) mr.enabled = v;
        }

        // keeps the proxy at the inverse of the renderer's world scale (see ProxyScale)
        // every frame, so a scale change after attach is followed
        public void SyncScale()
        {
            if (go == null || smr == null) return;
            Vector3 ls = smr.transform.lossyScale;
            if (!ProxyScale.Sync(go.transform, ProxyScale.BakeScale(smr, ls, skin))) return;
            boundsStale = true;   // pass-through frames would keep the old size
            if (scaleLogged) return;
            scaleLogged = true;
            Debug.Log("[SfxField] '" + smr.name + "' scale changed after attach: lossyScale=" + ls.ToString("0.###"));
        }

        // ==================================================================
        // attach / detach
        // ==================================================================

        public void Attach(SkinnedMeshRenderer target, SoftBodySuite.SuiteMesh meshCfg,
                           GameObject avatar, Animator anim)
        {
            Detach();
            smr = target; cfg = meshCfg;
            skin.Forget();
            if (smr == null || smr.sharedMesh == null) return;

            baked = new Mesh(); baked.MarkDynamic();
            smr.BakeMesh(baked);
            display = Object.Instantiate(baked);
            display.MarkDynamic();
            display.name = smr.name + "_field";
            // positions and normals in streams of their own when that uploads faster
            // (decided once, checked bit for bit, else the legacy setters on a fresh copy)
            streams = VertexStreams.Prepare(baked, ref display, VertexStreams.FieldKind);

            int n = display.vertexCount;
            bakedVerts = new Vector3[n];
            bakedNormals = new Vector3[n];
            disp = new Vector3[n];
            BuildWeldMap();

            go = new GameObject(smr.name + "_FieldProxy");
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

            avatarRef = avatar; animRef = anim;
            meshNameCached = target != null ? target.name : "?";
            renderArea = MeasureRenderArea();
            ResolveRegions();
            ResolveColliderMeshes(avatar);

            Debug.Log("[SfxField] attach '" + smr.name + "' verts=" + n
                + " regions=" + (cfg != null && cfg.regions != null ? cfg.regions.Count : 0)
                + " field regions=" + solvers.Count
                + " renderArea=" + renderArea.ToString("0.0000") + " m^2"
                + " lossyScale=" + smr.transform.lossyScale.ToString("0.###"));
            // scaled renderers only, so an unscaled avatar logs exactly the lines it always did
            if (ProxyScale.Scaled(smr.transform.lossyScale))
            {
                Debug.Log("[SfxField] bounds '" + smr.name + "' bakeBounds=" + baked.bounds.size.ToString("0.###")
                    + " smrLocalBounds=" + smr.localBounds.size.ToString("0.###"));
                ProxyScale.CheckBounds("[SfxField]", smr, baked.bounds, go.transform, skin);
            }

            StartCageBuilds();
        }

        public void Detach() { Detach(false); }

        // keepOriginalHidden: another stage of the suite still draws this mesh, so the skinned
        // original has to stay hidden (it is only handed back when nothing else is on screen).
        public void Detach(bool keepOriginalHidden)
        {
            JoinWorker();
            StopSolveThread();
            if (smr != null) smr.forceRenderingOff = keepOriginalHidden;
            DestroyAllViz();
            if (go != null) { go.SetActive(false); Object.Destroy(go); }   // hide NOW (Destroy is end-of-frame)
            if (baked != null) Object.Destroy(baked);
            if (display != null) Object.Destroy(display);
            go = null; mf = null; mr = null; baked = null; display = null; smr = null; streams = null;
            dbgPool.Clear();   // the pool lived under go and went with it
            dotPool.Clear();
            solvers.Clear(); cageToken++;
            colMeshSmr.Clear(); colMeshCloud.Clear(); allColSmrs = null;
            colCfg = null; colTr = null; capCount = 0; capPrevCount = 0;
            heldValid = false;
            sampleIdx = null; boundRadius = 0f; sleepT = 0f; asleepZeroed = false;
            outV = null; outN = null;   // never hand out another stage's array from a dead proxy
            nrmIn = null; touch.Reset(); gather.Reset();
            ckPassPending = false;
        }

        public void ResetState()
        {
            // Called from the plugin's UI, on the main thread (nothing in the plugin starts a
            // thread of its own). The solve reads the field, the registry and dispWork, so it
            // is finished first; its pending result is dropped along with the rest.
            JoinWorker();
            if (dispWork != null) System.Array.Clear(dispWork, 0, dispWork.Length);
            for (int i = 0; i < solvers.Count; i++)
            {
                RegionSolver r = solvers[i];
                r.field.ClearAll(); r.registry.ResetAll(); r.geo.Invalidate(); r.motionPrimed = false;
            }
            if (disp != null) System.Array.Clear(disp, 0, disp.Length);
            heldValid = false;
            sleepT = 0f; asleepZeroed = false;
            FieldDiag.ResetIdentityWatch();
            FieldDiag.ResetTimers();
        }

        public void RebuildSims(GameObject avatar, Animator anim)
        {
            avatarRef = avatar; animRef = anim;
            cageToken++;
            // the new cage is measured at the renderer's size now; the area it is compared
            // with has to be too if a scaled renderer changed size since attach
            if (smr != null)
            {
                Vector3 ls = ProxyScale.BakeScale(smr, smr.transform.lossyScale, skin);
                if ((ProxyScale.Scaled(ls) || ProxyScale.Scaled(areaScale))
                    && (ls.x != areaScale.x || ls.y != areaScale.y || ls.z != areaScale.z))
                    renderArea = MeasureRenderArea();
            }
            ResolveRegions();   // builds a fresh solver per region
            ResolveColliderMeshes(avatar);
            StartCageBuilds();
        }

        // One solver per painted region (see RegionSolver). Colliders are still merged across
        // every enabled region, so a hand added on the breasts also dents the thighs.
        void ResolveRegions()
        {
            JoinWorker();
            solvers.Clear();
            List<SoftBodySuite.SquishCollider> merged = new List<SoftBodySuite.SquishCollider>();
            if (cfg != null && cfg.regions != null)
            {
                for (int r = 0; r < cfg.regions.Count; r++)
                {
                    SoftBodySuite.SuiteRegion reg = cfg.regions[r];
                    if (reg == null || !reg.enabled) continue;
                    if (reg.vertIndex.Count > 0 && reg.field != null) solvers.Add(NewSolver(reg));
                    for (int c = 0; c < reg.colliders.Count; c++)
                    {
                        SoftBodySuite.SquishCollider sc = reg.colliders[c];
                        bool dup = false;
                        for (int k = 0; k < merged.Count; k++)
                            if (merged[k].bone == sc.bone && merged[k].mesh == sc.mesh) { dup = true; break; }
                        if (!dup) merged.Add(sc);
                    }
                }
            }
            if (solvers.Count > 1)
            {
                string nm = "";
                for (int i = 0; i < solvers.Count; i++) nm += (i > 0 ? ", " : "") + "'" + solvers[i].name + "'";
                Debug.Log("[SfxField] '" + (smr != null ? smr.name : "?") + "': " + solvers.Count
                    + " field regions, each with its own cage and settings: " + nm);
            }

            colCfg = merged.ToArray();
            colTr = new Transform[colCfg.Length];
            for (int c = 0; c < colCfg.Length; c++)
                if (string.IsNullOrEmpty(colCfg[c].mesh))
                    colTr[c] = SoftBodySuite.Squish.MeshProxy.FindBone(avatarRef, animRef, colCfg[c].bone);
            FindNippleBones();

            // painted render verts, for the sleep bound and the flesh centroid
            List<int> samples = new List<int>();
            if (cfg != null && cfg.regions != null)
                for (int r = 0; r < cfg.regions.Count; r++)
                {
                    SoftBodySuite.SuiteRegion reg = cfg.regions[r];
                    if (reg == null || !reg.enabled) continue;
                    for (int v = 0; v < reg.vertIndex.Count; v++)
                        if (reg.weight[v] > 0.05f && reg.vertIndex[v] < bakedVerts.Length)
                            samples.Add(reg.vertIndex[v]);
                }
            sampleIdx = samples.ToArray();

            // self-collider exclusions, built here so the frame path never allocates. Note it
            // spans disabled regions too: a region that is switched off is still flesh, and
            // letting the cloud fit a capsule through it is what makes the mesh collide with
            // itself the moment somebody toggles a region back on.
            selfExcludeSet.Clear();
            if (cfg != null && cfg.regions != null)
                for (int r = 0; r < cfg.regions.Count; r++)
                {
                    SoftBodySuite.SuiteRegion reg = cfg.regions[r];
                    if (reg == null) continue;
                    for (int v = 0; v < reg.vertIndex.Count; v++)
                        if (reg.weight[v] > 0.15f) selfExcludeSet.Add(reg.vertIndex[v]);
                }

            // The sleep bound grows and never shrinks, on purpose. Across a repaint that is
            // wrong: a region shrunk to a quarter of its old size keeps the old radius, which
            // both wakes the proxy early and makes CaptureFrameInputs call the flesh
            // "overlapping", which charges the impulse envelope off nothing.
            boundRadius = 0f;
        }

        // A collider was added or removed: re-merge the collider list and refit the mesh
        // colliders. Cheap; the cages and everything the solvers have built are kept.
        public void RefreshColliders(GameObject avatar)
        {
            if (!Alive) return;
            JoinWorker();
            List<SoftBodySuite.SquishCollider> merged = new List<SoftBodySuite.SquishCollider>();
            if (cfg != null && cfg.regions != null)
                for (int r = 0; r < cfg.regions.Count; r++)
                {
                    SoftBodySuite.SuiteRegion reg = cfg.regions[r];
                    if (reg == null || !reg.enabled) continue;
                    for (int c = 0; c < reg.colliders.Count; c++)
                    {
                        SoftBodySuite.SquishCollider sc = reg.colliders[c];
                        bool dup = false;
                        for (int k = 0; k < merged.Count; k++)
                            if (merged[k].bone == sc.bone && merged[k].mesh == sc.mesh) { dup = true; break; }
                        if (!dup) merged.Add(sc);
                    }
                }
            colCfg = merged.ToArray();
            colTr = new Transform[colCfg.Length];
            for (int c = 0; c < colCfg.Length; c++)
                if (string.IsNullOrEmpty(colCfg[c].mesh))
                    colTr[c] = SoftBodySuite.Squish.MeshProxy.FindBone(avatar != null ? avatar : avatarRef, animRef, colCfg[c].bone);
            capPrevCount = 0;   // slots shift: no fake velocity on the next frame
            ResolveColliderMeshes(avatar != null ? avatar : avatarRef);
        }

        RegionSolver NewSolver(SoftBodySuite.SuiteRegion reg)
        {
            RegionSolver r = new RegionSolver();
            r.reg = reg; r.tuned = reg.field; r.name = reg.name;
            r.field = new DeformField();
            r.registry = new FieldRegistry();
            r.geo = new CageGeodesic();
            r.col = new FieldCollider();
            r.blur = new FieldBlur();
            r.ctx = new FieldContext();
            // The single wiring point. FieldRegistry never constructs a concrete source, and
            // every region gets its own instances, so one region's impulse envelope, events
            // and nipple finder never leak into another's.
            FieldPresets.RegisterAll(r.registry);
            r.registry.SortByOrder();
            List<int> smp = new List<int>();
            for (int v = 0; v < reg.vertIndex.Count; v++)
                if (reg.weight[v] > 0.05f && reg.vertIndex[v] >= 0 && reg.vertIndex[v] < bakedVerts.Length)
                    smp.Add(reg.vertIndex[v]);
            r.sampleIdx = smp.ToArray();
            return r;
        }

        int TotalNodes()
        {
            int t = 0;
            for (int i = 0; i < solvers.Count; i++) if (solvers[i].field != null) t += solvers[i].field.n;
            return t;
        }

        bool AnyFieldActive()
        {
            for (int i = 0; i < solvers.Count; i++)
                if (solvers[i].field != null && solvers[i].field.AnyActive) return true;
            return false;
        }

        public void ResolveColliderMeshes(GameObject avatar)
        {
            colMeshSmr.Clear(); colMeshCloud.Clear(); allColSmrs = null;
            if (avatar == null || cfg == null) return;
            SkinnedMeshRenderer[] rends = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int c = 0; colCfg != null && c < colCfg.Length; c++)
            {
                string nm = colCfg[c].mesh;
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

        // ==================================================================
        // cage
        // ==================================================================

        // Kicked off on a background thread; the field is inert (zero displacement)
        // until the cage arrives, VNyan itself stays responsive. Mirrors
        // JelloProxy.StartCageBuild exactly, including the rule about logging.
        void StartCageBuilds()
        {
            for (int i = 0; i < solvers.Count; i++) StartCageBuild(solvers[i]);
        }

        bool StartCageBuild(RegionSolver s)
        {
            if (display == null || s == null || s.reg == null) return false;
            // This region's paint only
            List<SoftBodySuite.SuiteRegion> one = new List<SoftBodySuite.SuiteRegion>(1);
            one.Add(s.reg);
            float[] wRep = SoftBodySuite.Jello.RemeshCage.UnionWeights(display.vertexCount, one, weldOf);
            if (wRep == null) return false;
            float sz = settingsRef != null ? settingsRef.field.remeshSize : 0.008f;
            float ps = settingsRef != null ? settingsRef.field.remeshPasses : 8f;
            SoftBodySuite.Jello.RemeshCage c = new SoftBodySuite.Jello.RemeshCage();
            c.logTag = "[SfxField]";
            c.keepPieces = settingsRef == null || settingsRef.field.cagePieces;
            float L = Mathf.Clamp(sz, 0.002f, 0.15f);
            int passes = Mathf.Clamp(Mathf.RoundToInt(ps), 5, 20);
            Vector3[] mvp = display.vertices;
            Vector3[] mnrm = display.normals;              // rest normals for the valley gate
            int[] tris = display.triangles;
            int[] wo = weldOf; List<int>[] wm = weldMembers;
            s.cageBuilding = c;
            s.cageLastStage = null;
            s.cageSw = System.Diagnostics.Stopwatch.StartNew();
            Debug.Log("[SfxField] '" + s.name + "' cage build started (edge " + L.ToString("0.0000") + " m, " + passes
                + " passes): running in background");
            System.Threading.Thread th = new System.Threading.Thread(() =>
            {
                // No Debug.Log in here: logging from a worker thread can deadlock
                // against the host's log handler: progress goes via c.stage instead
                try { c.buildOk = c.Build(mvp, tris, wo, wm, wRep, mnrm, L, passes); }
                catch (System.Exception e) { c.note = "exception: " + e.Message; }
                finally { c.buildDone = true; }
            });
            th.IsBackground = true;
            // a one-off build: below normal, so on a busy CPU it waits for spare time instead of
            // taking a core from the frame (it only finishes a little later)
            th.Priority = System.Threading.ThreadPriority.BelowNormal;
            th.Start();
            return true;
        }

        void PollCageBuilds()
        {
            for (int i = 0; i < solvers.Count; i++) PollCageBuild(solvers[i]);
        }

        void PollCageBuild(RegionSolver s)
        {
            SoftBodySuite.Jello.RemeshCage c = s.cageBuilding;
            if (c == null) return;
            if (c.stage != s.cageLastStage)
            {
                s.cageLastStage = c.stage;
                Debug.Log("[SfxField] '" + s.name + "' cage stage: " + c.stage + " ("
                    + (s.cageSw != null ? s.cageSw.ElapsedMilliseconds : 0) + " ms)");
            }
            if (!c.buildDone)
            {
                if (s.cageSw != null && s.cageSw.ElapsedMilliseconds > 30000)
                {
                    Debug.LogWarning("[SfxField] '" + s.name + "' cage build timed out: the field stays inert on this mesh");
                    cageToken++; s.cageBuilding = null;
                }
                return;
            }
            s.cageBuilding = null;
            if (c.stats.Length > 0) Debug.Log("[SfxField] '" + s.name + "' cage build: " + c.stats);
            if (c.note.Length > 0) Debug.LogWarning("[SfxField] '" + s.name + "' cage note: " + c.note);
            if (!c.buildOk)
            {
                Debug.LogWarning("[SfxField] '" + s.name + "' cage remesh failed (stage: " + c.stage
                    + "): the field stays inert on this mesh");
                return;
            }
            FinishCage(s, c);
        }

        void FinishCage(RegionSolver s, SoftBodySuite.Jello.RemeshCage c)
        {
            s.cage = c;
            s.usedEdge = c.usedEdge;
            // The reference edge is 8 mm: the density every default was tuned at.
            // dens = clamp(0.008 / usedEdge, 1, 6).
            s.dens = Mathf.Clamp(0.008f / Mathf.Max(s.usedEdge, 1e-5f), 1f, 6f);

            int nn = c.SimVertCount;
            s.field.Ensure(nn);
            // Ensure reuses the arrays when the node count happens to land the same, and a new
            // cage means new topology under the same indices: excite, the event ring and the
            // accumulators would carry the old cage's values onto different flesh. Clear here
            // rather than rely on every caller having cleared first.
            s.field.ClearAll();
            if (s.registry != null) s.registry.ResetAll();
            for (int i = 0; i < nn; i++) s.field.mask[i] = c.simWeight[i];
            s.field.usedEdge = s.usedEdge;
            s.field.dens = s.dens;
            s.cageArea = TriArea(c.simRest, c.simTris);
            s.field.cageArea = s.cageArea;
            s.field.renderArea = renderArea;

            CageGraph g = CageGeodesic.BuildGraph(c.simRest, c.simTris);
            s.geo.SetGraph(g);
            s.blur.SetGraph(g);

            s.ctx.field = s.field; s.ctx.geo = s.geo; s.ctx.col = s.col; s.ctx.blur = s.blur;
            s.ctx.n = nn; s.ctx.pos = s.field.pos; s.ctx.nrm = s.field.nrm; s.ctx.mask = s.field.mask;
            s.ctx.cageTris = c.simTris; s.ctx.usedEdge = s.usedEdge; s.ctx.dens = s.dens;
            s.ctx.regionRadius = PaintRadius(c.simRest, c.simWeight, nn);
            Debug.Log("[SfxField] '" + s.name + "' painted region radius " + s.ctx.regionRadius.ToString("0.0000")
                + " m (rest pose). Ripple and Fat Jiggle amplitudes are a fraction of this"
                + " unless amplitudeRelative is turned off");

            // A drifted usedEdge silently widens every tuned footprint. The remesher
            // caps the edge against the source mesh, so asking for 8 mm does not always
            // get 8 mm, and every Spread / Shape Smoothing / Corrective Smooth number in
            // the presets assumes it did. Say so out loud rather than letting the whole
            // preset library quietly read wrong.
            bool warn = settingsRef == null || settingsRef.field.warnOnEdgeDrift;
            if (warn && Mathf.Abs(s.usedEdge - 0.008f) > 0.008f * 0.05f)
                Debug.LogWarning("[SfxField] cage edge drifted: asked 0.0080 m, got "
                    + s.usedEdge.ToString("0.00000") + " m ("
                    + ((s.usedEdge / 0.008f - 1f) * 100f).ToString("0.0") + "%): dens="
                    + s.dens.ToString("0.00") + "; every tuned footprint scales with this");
            if (warn && c.note.Length > 0)
                Debug.LogWarning("[SfxField] cage built WITH A NOTE, so treat tuned numbers as suspect: " + c.note);

            Debug.Log("[SfxField] '" + s.name + "' cage LIVE: " + nn + " verts, edge=" + s.usedEdge.ToString("0.00000")
                + " m, dens=" + s.dens.ToString("0.00")
                + ", cageArea=" + s.cageArea.ToString("0.00000") + " m^2"
                + ", renderArea=" + renderArea.ToString("0.00000") + " m^2"
                + ", areaRatio=" + (s.cageArea / Mathf.Max(renderArea, 1e-9f)).ToString("0.0000")
                + ", built in " + (s.cageSw != null ? s.cageSw.ElapsedMilliseconds : 0) + " ms"
                + (c.pieceCount > 1 ? ", " + c.pieceCount + " separate pieces" + (c.keepPieces ? " kept apart" : " NOT kept apart") : "")
                + (c.seamJoins > 0 ? ", " + c.seamJoins + " joined across unwelded seams" : ""));
        }

        static float TriArea(Vector3[] v, int[] t)
        {
            if (v == null || t == null) return 0f;
            float a = 0f;
            for (int i = 0; i + 2 < t.Length; i += 3)
                a += Vector3.Cross(v[t[i + 1]] - v[t[i]], v[t[i + 2]] - v[t[i]]).magnitude * 0.5f;
            return a;
        }

        // The painted region's own radius, in metres: paint-weighted centroid first, then
        // the furthest painted node from it. Rest pose and once per cage build, because a
        // wave height that breathed with the animation would beat against the wave itself.
        //
        // Weighted centroid, unweighted max: a feathered edge should pull the centre
        // towards the solid middle of the paint but must not shrink the radius, or the
        // amplitude would depend on how softly the user feathered rather than on how big
        // the region is. The 1 cm floor is there so a single-vertex dab cannot make every
        // relative amplitude collapse to zero.
        static float PaintRadius(Vector3[] rest, float[] w, int n)
        {
            if (rest == null || w == null || n <= 0) return 0.06f;
            if (n > rest.Length) n = rest.Length;
            if (n > w.Length) n = w.Length;

            Vector3 cen = Vector3.zero;
            float wsum = 0f;
            for (int i = 0; i < n; i++)
            {
                float wi = w[i];
                if (wi <= 0f) continue;
                cen += rest[i] * wi;
                wsum += wi;
            }
            if (wsum <= 0f) return 0.06f;
            cen /= wsum;

            float r2 = 0f;
            for (int i = 0; i < n; i++)
            {
                if (w[i] <= 0f) continue;
                float d2 = (rest[i] - cen).sqrMagnitude;
                if (d2 > r2) r2 = d2;
            }
            return Mathf.Max(Mathf.Sqrt(r2), 0.01f);
        }

        // The whole renderer's rest area, not just the painted part: InflateSource needs
        // cageArea/renderArea because the pressure statistic is defined as a
        // mean over the entire input geometry
        // while our cage only covers the paint.
        float MeasureRenderArea()
        {
            if (smr == null || smr.sharedMesh == null) return 0f;
            Mesh m = smr.sharedMesh;
            // the cage is world sized; a scaled renderer's bind-pose mesh is not (an unskinned
            // renderer's cage is in mesh space like its mesh, and BakeScale gives it 1)
            Vector3 ls = ProxyScale.BakeScale(smr, smr.transform.lossyScale, skin);
            areaScale = ls;
            if (!ProxyScale.Scaled(ls)) return TriArea(m.vertices, m.triangles);
            Vector3[] v = m.vertices;
            for (int i = 0; i < v.Length; i++) v[i] = Vector3.Scale(v[i], ls);
            return TriArea(v, m.triangles);
        }

        // A channel toggle that the current effect family does not include would
        // otherwise do nothing with no explanation. Say so instead, once per family
        // change.
        void WarnGatedChannels(RegionSolver s)
        {
            if (s.tuned == null) return;
            string off = "";
            if (s.tuned.inflateEnable > 0.5f && !SoftBodySuite.Field.FieldEffects.Allows(s.family, "inflate", s.tuned)) off += " Inflate";
            if (s.tuned.organicEnable > 0.5f && !SoftBodySuite.Field.FieldEffects.Allows(s.family, "organic", s.tuned)) off += " Organic";
            if (s.tuned.rippleEnable > 0.5f && !SoftBodySuite.Field.FieldEffects.Allows(s.family, "ripple", s.tuned)) off += " Ripple";
            if (s.tuned.jiggleEnable > 0.5f && !SoftBodySuite.Field.FieldEffects.Allows(s.family, "jiggle", s.tuned)) off += " FatJiggle";
            if (s.tuned.penEnable > 0.5f && !SoftBodySuite.Field.FieldEffects.Allows(s.family, "penetration", s.tuned)) off += " Penetration";
            if (off.Length == 0) return;
            Debug.LogWarning("[SfxField] '" + meshNameCached + "/" + s.name + "' has channels switched on that the "
                + SoftBodySuite.Field.FieldEffects.Name(s.family) + " family does not contain and will NOT run:"
                + off + ". Each effect family is its own effect; press the preset button for the "
                + "family you want (that is what sets it) rather than stacking channels.");
        }

        // ==================================================================
        // frame
        // ==================================================================

        // No substeps parameter, deliberately; see the note on RunField below.
        public void Frame(float dt, Vector3 worldDown, bool simEnabled)
        {
            lapT = FieldDiag.Stamp();
            long t0 = lapT;
            int gc0 = t0 != 0L ? System.GC.CollectionCount(0) : 0;
            msJoin = msUpload = msBounds = 0f;
            FrameBody(dt, worldDown, simEnabled);
            if (showCage || vizList.Count > 0) CageVizTick();
            if (t0 == 0L) return;
            float ms = FieldDiag.MarkSince("m.frame", t0);
            if (ms > SlowStageMs && slowStageLogs < 16)
            {
                // The rare long frames of the stage: say which step it was and what else was going
                // on, so a render-thread wait can be told from a collection or a late solve
                slowStageLogs++;
                Debug.Log("[SfxField] slow field stage " + ms.ToString("0.0") + " ms: join " + msJoin.ToString("0.0")
                    + " upload " + msUpload.ToString("0.0") + " bounds " + msBounds.ToString("0.0")
                    + " | collections during it " + (System.GC.CollectionCount(0) - gc0)
                    + ", solve still running " + (solveRunning && solver != null && !solver.Finished)
                    + ", previous frame " + (Time.unscaledDeltaTime * 1000f).ToString("0.0") + " ms");
            }
        }

        const float SlowStageMs = 2.5f;
        static int slowStageLogs;
        float msJoin, msUpload, msBounds;

        // lap timer for the main-thread rows ("m." in the pass timings); 0 while the timers are off
        long lapT;
        float Lap(string name) { return FieldDiag.Lap(ref lapT, name); }

        void FrameBody(float dt, Vector3 worldDown, bool simEnabled)
        {
            if (!Alive) return;
            passThrough = false;
            if (++ckTick >= 600)
            {
                ckTick = 0;
                ckPassDue = passChecks < 8;
                ckDispDue = dispChecks < 8;
                ckPubDue = pubChecks < 8;
                ckBoxDue = boxChecks < 8;
                ckSnapDue = snapChecks < 8;
                ckCullDue = cullCapsules && cullChecks < 8;
                ckClrDue = clrChecks < 8;
                ckBndDue = bndChecks < 8;
                guardDue = true;
            }
            JoinWorker();   // the cage, the collider and the field are about to be touched
            msJoin = Lap("m.join");
            FlushPendingCheck();
            DrawColliders();
            DrawOrigins();
            swDbg.Reset(); swDbg.Start();
            PollCageBuilds();
            RefreshTouch();

            // Final stage while it is on screen: assert it every frame. An upstream
            // detach re-shows the original for its own fallback and that must never win.
            smr.forceRenderingOff = true;
            Lap("m.pre");

            // handed to us directly by the stage before this one
            if (upVerts != null && upVerts.Length == bakedVerts.Length)
            {
                // Nothing to add this frame (stage off, or no region live): publish the arrays
                // we were handed. SetVertices copies them into the mesh, so staging them in
                // bakedVerts first was the same bytes copied twice. The identity watch keeps
                // the old path, so F9 still compares a real copy.
                bool nrmOk = upNormals != null && upNormals.Length == bakedNormals.Length;
                if (nrmOk && !FieldDiag.identityWatch)
                {
                    string why = null;   // assigned here too: the || may skip AnyLive
                    if (!simEnabled || !AnyLive(out why))
                    {
                        msBake = Mathf.Lerp(msBake, (float)swDbg.Elapsed.TotalMilliseconds, 0.08f);
                        swDbg.Reset(); swDbg.Start();
                        if (ckPassDue) PassCheckBegin();
                        FieldTelemetry(false, !simEnabled ? "stage off" : why);
                        Publish(false, upVerts, upNormals);
                        return;
                    }
                }
                System.Array.Copy(upVerts, bakedVerts, bakedVerts.Length);
                // The normals are not staged: the field never writes them, so the solve and
                // the publish read the handed array itself (a stage after this one reads
                // OutVerts only). 'field publish' compares what it handed out with a copy.
                nrmIn = nrmOk ? upNormals : bakedNormals;
                if (ckPubDue && nrmOk) PubCheckBegin();
                Lap("m.stage");
                RunField(dt, worldDown, simEnabled);
                return;
            }

            smr.BakeMesh(baked);
            baked.GetVertices(scratch);
            if (scratch.Count != bakedVerts.Length)
            {
                // the renderer's mesh was swapped out from under us (outfit systems etc.)
                Debug.LogWarning("[SfxField] '" + smr.name + "' vertex count changed ("
                    + bakedVerts.Length + " -> " + scratch.Count + "): detaching, will rebind");
                Detach();
                return;
            }
            scratch.CopyTo(bakedVerts);
            baked.GetNormals(scratch);
            if (scratch.Count == bakedVerts.Length) scratch.CopyTo(bakedNormals);
            nrmIn = bakedNormals;

            RunField(dt, worldDown, simEnabled);
        }

        // any region with a cage, a mix above 0 and sources to run? `why` says why not.
        bool AnyLive(out string why)
        {
            bool anyLive = false;
            why = solvers.Count == 0 ? "no painted region" : "no cage";
            for (int i = 0; i < solvers.Count; i++)
            {
                RegionSolver r = solvers[i];
                if (r.cage == null) continue;
                if (r.tuned == null || r.tuned.sfxMix <= 0f) { why = "Field Mix is 0"; continue; }
                if (r.registry == null || r.registry.Count == 0) { why = "no sources"; continue; }
                anyLive = true;
            }
            return anyLive;
        }

        // WHY THERE IS NO SUBSTEP LOOP HERE.
        // The other three stages are Verlet integrators: halving their step changes the
        // answer, so Substeps is a real knob for them. The field is not an integrator. Every
        // source is a pure function of this frame's pose (conform, blur, geodesic falloff,
        // noise), so running the pipeline N times per frame would produce the identical
        // displacement N times over: DeformField.BeginFrame clears the accumulators at the
        // top of each pass, so the last one would simply win. The only state the field carries
        // between frames is temporal, and all of it advances in closed form:
        //   MotionExciter.cs:142  energy *= Exp(-dt / relaxTime)
        //   MotionExciter.cs:110  a = 1 - Exp(-dt / tau)   (the EMA chain)
        //   DeformField.AgeEvents age += dt
        // Exp(-dt/T) == Exp(-dt/N/T)^N exactly, so subdividing those changes nothing either.
        // A substep count here could therefore only ever multiply the frame cost and never
        // move a vertex, which is why the fld_substeps row and its config write are gone
        // rather than kept as decoration.
        void RunField(float dt, Vector3 worldDown, bool simEnabled)
        {
            msBake = Mathf.Lerp(msBake, (float)swDbg.Elapsed.TotalMilliseconds, 0.08f);
            swDbg.Reset(); swDbg.Start();
            // disp is NOT cleared here: every path below that reads it overwrites all of it
            // first (SolveAll clears its target, the held and async paths copy a full field
            // in), and the others never read it. 'field disp clear' checks that.

            if (FieldDiag.identityWatch)
            {
                if (idInput == null || idInput.Length != bakedVerts.Length) idInput = new Vector3[bakedVerts.Length];
                System.Array.Copy(bakedVerts, idInput, bakedVerts.Length);
            }

            string idleWhy;
            bool anyLive = AnyLive(out idleWhy);

            // ---- pass-through path ----
            // No sim, no mix, no cage or no sources: publish what arrived, untouched.
            // Straight copy, no arithmetic. Not "add a zero vector", not "Lerp with
            // t = 0": 0.0f + -0.0f is +0.0f, a different bit pattern, and a Lerp
            // rounds. The only bit-exact publish is the one that does nothing.
            if (!simEnabled || !anyLive)
            {
                FieldTelemetry(false, !simEnabled ? "stage off" : idleWhy);
                Publish(false, bakedVerts, nrmIn);
                return;
            }

            frameFlip = !frameFlip;
            bool hrAny = halfRate || halfRateLerp;
            bool computeFrame = !hrAny || frameFlip;

            Transform tr = go.transform;
            bool awake = debugDraw || CheckAwake(dt);
            if (!awake)
            {
                // Asleep: no capture, no InterpBaked, no source, no FieldPost. After the
                // 0.35 s grace this costs one bound refresh and nothing else: "a
                // sleeping avatar must cost zero" is a hard requirement, and a sleeping
                // proxy that still ran cage.InterpBaked would not meet it.
                if (!asleepZeroed)
                {
                    for (int i = 0; i < solvers.Count; i++)
                    {
                        RegionSolver r = solvers[i];
                        r.field.ClearAll();
                        if (r.cage != null) System.Array.Clear(r.cage.simDisp, 0, r.cage.simDisp.Length);
                    }
                    asleepZeroed = true;
                }
                heldValid = false;
                FieldTelemetry(false, "asleep (no motion)");
                Publish(false, bakedVerts, nrmIn);
                return;
            }
            asleepZeroed = false;

            if (asyncSim && !asyncBroken)
            {
                // async replaces half-rate: it already takes the solve off the frame
                KickAsync(tr, dt);
                return;
            }

            if (!computeFrame && heldValid && heldDisp != null && heldDisp.Length == disp.Length)
            {
                // Held frame: reuse the last computed field (fresh skinning still flows
                // through: only the offset field is one frame old)
                System.Array.Copy(heldDisp, disp, disp.Length);
                if (ckDispDue) DispCheck(heldDisp);
                PublishWithDisp();
                return;
            }

            float pdt = hrAny ? Mathf.Min(dt * 2f, 0.05f) : dt;

            // (1) MAIN-THREAD CAPTURE: the only place a Transform is read.
            long tCap = FieldDiag.Stamp();
            UpdateColliderClouds(tr);
            CaptureFrameInputs(tr, pdt);
            if (tCap != 0L) FieldDiag.MarkSince("capture", tCap);

            int[] clr = touch.Dense ? null : touch.idx;
            if (ckClrDue) ClearCheck(disp, clr);
            SolveAll(pdt, Time.time, bakedVerts, nrmIn, disp, clr);
            if (ckDispDue) DispCheck(null);

            if (heldDisp == null || heldDisp.Length != disp.Length)
            { heldDisp = new Vector3[disp.Length]; heldPrev = new Vector3[disp.Length]; }
            if (halfRateLerp && heldValid)
            {
                // Lerp mode: show the midpoint between the previous and the new tick:
                // smoother than holding, at half a physics tick of extra latency
                System.Array.Copy(heldDisp, heldPrev, disp.Length);
                System.Array.Copy(disp, heldDisp, disp.Length);
                for (int li = 0; li < disp.Length; li++) disp[li] = (heldPrev[li] + heldDisp[li]) * 0.5f;
            }
            else System.Array.Copy(disp, heldDisp, disp.Length);
            heldValid = true;

            long tTel = FieldDiag.Stamp();
            FieldTelemetry(true, "");
            if (tTel != 0L) FieldDiag.MarkSince("telemetry", tTel);
            PublishWithDisp();
        }

        // ---- displacement telemetry, always on -------------------------------------
        // Every 2 s, say how far the field actually moved the mesh, and say it even when
        // the answer is "not at all". On screen, a stage doing nothing looks exactly like
        // a stage doing something gently (smooth, clean, no artefacts), for example when
        // every region's mix is 0, so the number is the check to trust.
        float telT; int telFrames, telSkipped; float telMax, telMeanAcc; int telMovers; int telTick, telSampled;
        float telCageMax, telCageMeanAcc; int telCageN;
        float telC, telW, telG; int telClamped, telCapped;

        static float BucketMax(Vector3[] a, float cur)
        {
            if (a == null) return cur;
            for (int i = 0; i < a.Length; i++)
            {
                float m = a[i].magnitude;
                if (m > cur) cur = m;
            }
            return cur;
        }

        string telWhy = "";

        string telQuietWhy;

        void FieldTelemetry(bool computed, string why)
        {
            if (!FieldDiag.verbose)
            {
                string w = computed ? "" : (why ?? "");
                if (w != telQuietWhy)
                {
                    telQuietWhy = w;
                    // (falling asleep between movements, or the cage still building, is
                    // normal and not worth a line)
                    if (w.Length > 0 && w.IndexOf("asleep") < 0 && w != "no cage") Debug.Log("[SfxField] '" + meshNameCached + "': the field is idle (" + w + "), so it passes the body through unchanged.");
                }
                return;
            }
            telFrames++;
            // The full sweep (render + cage + three buckets) costs about 1 ms on a big cage,
            // every frame, for a line printed every 2 s. Sample every 4th computed frame.
            bool sample = (++telTick & 3) == 0;
            if (!computed) { telSkipped++; telWhy = why; }
            else if (disp != null && sample)
            {
                // disp is zero outside the touched verts, and a zero adds nothing to the sum,
                // the maximum or the mover count, so the sweep visits only those
                float mx, sum; int mov;
                touch.Sweep(disp, out mx, out sum, out mov);
                if (mx > telMax) telMax = mx;
                telMeanAcc += sum / Mathf.Max(1, disp.Length);
                telMovers += mov;
                telSampled++;

                // Cage-level vs render-level, measured separately and on purpose.
                // The solver runs on the ~3.9k uniform cage and the result is projected
                // onto the 38.5k render mesh. A shard mess is one of exactly two faults and
                // these two numbers tell them apart without argument:
                //   cage max ~= render max  -> the solver is producing the spike, and the
                //                              projection is faithfully carrying it over.
                //   cage max << render max  -> the solver is smooth and the projection is
                //                              amplifying, i.e. a binding/interpolation bug.
                // Per-bucket attribution. The field keeps three accumulators and they are
                // combined before anything downstream can see them, so a 130 mm spike in the
                // total says nothing about which produced it, and a setting that does not
                // touch that bucket will not move it. dispGuard in particular is the anti-clip,
                // which is applied last and deliberately never smoothed (a smoothed guarantee
                // is not a guarantee), so a large value there is unsmoothed by construction,
                // i.e. shards. Find the bucket before changing settings.
                telClamped += ContactSource.clampedThisFrame;
                ContactSource.clampedThisFrame = 0;
                float cmx = 0f, csum = 0f; int cn = 0;
                for (int si = 0; si < solvers.Count; si++)
                {
                    RegionSolver r = solvers[si];
                    if (r.field != null)
                    {
                        telC = BucketMax(r.field.dispContact, telC);
                        telW = BucketMax(r.field.dispWave, telW);
                        telG = BucketMax(r.field.dispGuard, telG);
                    }
                    if (r.cage == null || r.cage.simDisp == null) continue;
                    for (int k = 0; k < r.cage.simDisp.Length; k++)
                    {
                        float cm = r.cage.simDisp[k].magnitude;
                        csum += cm;
                        if (cm > cmx) cmx = cm;
                    }
                    cn += r.cage.simDisp.Length;
                }
                if (cn > 0)
                {
                    if (cmx > telCageMax) telCageMax = cmx;
                    telCageMeanAcc += csum / cn;
                    telCageN = cn;
                }
            }
            telT += Time.deltaTime;
            if (telT < 2f) return;
            int ran = telFrames - telSkipped;
            int smp = Mathf.Max(1, telSampled);
            if (ran <= 0)
            {
                Debug.LogWarning("[SfxField] MOVED NOTHING for " + telFrames + " frames: "
                    + (telWhy.Length > 0 ? telWhy : "identity path")
                    + ". The field published the body untouched.");
            }
            else
            {
                Debug.Log("[SfxField] disp: ran " + ran + "/" + telFrames + " frames"
                    + "  mean=" + (telMeanAcc / smp * 1000f).ToString("0.00") + "mm"
                    + "  max=" + (telMax * 1000f).ToString("0.0") + "mm"
                    + "  moving>1mm=" + (telMovers / smp) + " of " + disp.Length
                    + "  | cage mean=" + (telCageMeanAcc / smp * 1000f).ToString("0.00") + "mm"
                    + " max=" + (telCageMax * 1000f).ToString("0.0") + "mm of " + telCageN
                    + "  selfRangeRejects=" + FieldCollider.selfRangeRejects
                    + "  | buckets contact=" + (telC * 1000f).ToString("0.0")
                    + "mm wave=" + (telW * 1000f).ToString("0.0")
                    + "mm GUARD=" + (telG * 1000f).ToString("0.0") + "mm"
                    + "  dentClamped=" + telClamped + " capped=" + telCapped
                    + "  capsules=" + capCount
                    + MotionExciter.DiagLine()
                    + LiftSource.DiagLine()
                    + (telSkipped > 0 ? ("  [" + telSkipped + " skipped: " + telWhy + "]") : ""));
            }
            telT = 0f; telFrames = 0; telSkipped = 0; telMax = 0f; telMeanAcc = 0f; telMovers = 0; telWhy = ""; telSampled = 0;
            telCageMax = 0f; telCageMeanAcc = 0f; FieldCollider.selfRangeRejects = 0;
            telC = 0f; telW = 0f; telG = 0f; telClamped = 0; telCapped = 0;
        }

        void PublishWithDisp()
        {
            ApplyDisp(null);
            Publish(true, bakedVerts, nrmIn);
        }

        // The field's share added into bakedVerts, and the box around the result. The async
        // path does this before it starts the next solve (the solve reads its own copy of the
        // body), so the loop pool is free for the box scan.
        // The sparse loops rely on disp (and the worker's dispWork) being zero outside the
        // touched verts. The early checks only look a few times, so every 600 frames the
        // whole arrays are walked once (about 0.1 ms); if anything is ever found outside, say
        // so once and use the whole-array loops for the rest of the session. `src` is the
        // array disp was just copied from (null on the main-thread path, where disp is written
        // directly).
        bool guardDue, guardTripped;

        void DispGuard(Vector3[] src)
        {
            if (guardTripped || touch.idx == null) { guardDue = false; return; }
            // right after a change of cage the arrays may hold the old cage's values outside the
            // new set until the dense frames are over (see DispTouch): wait for them
            if (touch.Dense) return;
            guardDue = false;
            int bad = touch.FirstOutside(disp);
            int where = 0;
            if (bad < 0 && src != null) { bad = touch.FirstOutside(src); where = 1; }
            if (bad < 0) { Lap("m.guard"); return; }
            guardTripped = true;
            touch.Lock();
            // disp was copied sparsely a moment ago: take the whole array this once
            if (src != null) System.Array.Copy(src, disp, disp.Length);
            Debug.LogWarning("[SoftBody] field disp guard: vert " + bad + " outside the projected set holds a displacement ("
                + (where == 0 ? "published field" : "worker copy") + "). Using the whole-array loops from now on.");
            Lap("m.guard");
        }

        void ApplyDisp(Vector3[] src)
        {
            if (guardDue) DispGuard(src);
            // overall jiggle strength: the field's contribution, scaled as it is published
            float js = SoftBodySuite.JiggleGlobal.strength;
            bool chk = ckPubDue && ckPubFrame == Time.frameCount && pubChecks < 8
                && nrmIn != null && nrmIn.Length == bakedVerts.Length;
            if (chk)
            {
                int nv = bakedVerts.Length;
                if (ckPreV == null || ckPreV.Length != nv) { ckPreV = new Vector3[nv]; ckPreN = new Vector3[nv]; }
                System.Array.Copy(bakedVerts, ckPreV, nv);
                System.Array.Copy(nrmIn, ckPreN, nv);
            }
            // bakedVerts holds the body as handed over; only the verts the field can move get
            // their share (everything else would add a zero), and the tight box of the result
            // is taken so the mesh does not need RecalculateBounds (0.3 ms on this body).
            // Add and scan share one hand-off to the loop pool; the first two frames after a
            // cage change add over the whole body instead (see DispTouch) and scan after.
            if (touch.Dense)
            {
                touch.Add(bakedVerts, disp, js);
                Lap("m.add");
                if (chk) PubCheck(js);
                box.ScanAll(bakedVerts);
                Lap("m.box");
            }
            else
            {
                box.AddAndScan(bakedVerts, disp, touch.idx, js);
                Lap("m.add");
                if (chk) PubCheck(js);
            }
            boxFresh = true;
        }
        readonly PosBox box = new PosBox();
        bool boxFresh;

        // `contributed` is the whole story. False = the array handed in is the array
        // handed out, byte for byte, and RecalculateBounds is skipped too because the
        // bake's own bounds already describe these exact vertices.
        // true right after a frame that handed its input out byte for byte
        public bool passThrough;

        // v/nrm: bakedVerts/bakedNormals, or on a pass-through frame the arrays the stage
        // before handed over (SetVertices copies them, so the mesh gets the same bytes)
        void Publish(bool contributed, Vector3[] v, Vector3[] nrm)
        {
            passThrough = !contributed;
            if (streams != null) streams.Upload(display, v, nrm);
            else
            {
                display.SetVertices(v);
                display.SetNormals(nrm);
            }
            outV = v; outN = nrm;
            msUpload = Lap("m.upload");
            if (contributed && boxFresh && box.valid)
            {
                display.bounds = box.Bounds;
                boundsStale = false;
                if (ckBoxDue) BoxCheck();
            }
            else if (contributed || boundsStale) { display.RecalculateBounds(); boundsStale = false; }
            boxFresh = false;
            msBounds = Lap("m.bounds");
            msField = Mathf.Lerp(msField, (float)swDbg.Elapsed.TotalMilliseconds, 0.08f);
            // only meaningful on a pass-through frame: on a contributing frame the delta is the
            // field, and watching it would cry wolf on every dent
            if (!contributed && FieldDiag.identityWatch && idInput != null)
                FieldDiag.WatchFrame(smr.name, idInput, v);
            if (debugDraw && (dbgLogT += Time.deltaTime) > 2f)
            {
                dbgLogT = 0f;
                Debug.Log("[SfxField] perf '" + (smr != null ? smr.name : "?") + "': bake="
                    + msBake.ToString("0.00") + "ms field=" + msField.ToString("0.00")
                    + "ms capsules=" + capCount + " nodes=" + TotalNodes() + " regions=" + solvers.Count);
                Debug.Log(FieldDiag.Report());
            }
        }

        // ---- collider visualisation -----------------------------------------
        // The Show/hide colliders button only ever drove the squish stage's drawing, so with
        // the field running alone nothing appeared and the colliders looked missing. These
        // are the field's own capsules (mesh-collider clouds and bone capsules, skin gap
        // included), exactly as the solver sees them on its last captured frame.
        readonly List<Transform> dbgPool = new List<Transform>();
        static Material dbgMatF;

        void DrawColliders()
        {
            int used = 0;
            if (debugDraw && capA != null && go != null)
            {
                for (int k = 0; k < capCount; k++)
                {
                    if (capValid != null && k < capValid.Length && !capValid[k]) continue;
                    if (used >= dbgPool.Count) dbgPool.Add(MakeDbgCapsule());
                    Transform t = dbgPool[used++];
                    if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                    Vector3 a = capA[k], b = capB[k];
                    float r = capR[k];
                    Vector3 ab = b - a; float len = ab.magnitude;
                    t.localPosition = (a + b) * 0.5f;
                    t.localRotation = len > 1e-5f ? Quaternion.FromToRotation(Vector3.up, ab) : Quaternion.identity;
                    t.localScale = new Vector3(r * 2f, (len + 2f * r) * 0.5f, r * 2f);
                }
            }
            for (int i = used; i < dbgPool.Count; i++)
                if (dbgPool[i] != null && dbgPool[i].gameObject.activeSelf) dbgPool[i].gameObject.SetActive(false);
        }

        Transform MakeDbgCapsule()
        {
            GameObject g = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            Collider c = g.GetComponent<Collider>();
            if (c != null) Object.Destroy(c);
            if (dbgMatF == null)
            {
                dbgMatF = new Material(Shader.Find("Sprites/Default"));
                dbgMatF.color = new Color(1f, 0.55f, 0.1f, 0.4f);   // orange: the field's own
            }
            g.GetComponent<MeshRenderer>().sharedMaterial = dbgMatF;
            g.name = "FieldColDbg";
            g.transform.SetParent(go.transform, false);
            return g.transform;
        }

        public int CapsuleCount { get { return capCount; } }

        // ---- ripple start points: breast bones, marker dots, picking ---------------
        Transform[] nipTip, nipBase;
        static readonly string[] BreastWords = { "breast", "bust", "boob", "oppai", "mune", "chichi", "titty" };

        static bool IsBreastName(string s, bool nippleOnly)
        {
            string l = s.ToLowerInvariant();
            if (l.Contains("nipple")) return true;
            if (nippleOnly) return false;
            for (int i = 0; i < BreastWords.Length; i++) if (l.Contains(BreastWords[i])) return true;
            return false;
        }

        // The end of each breast chain (Breast1 -> Breast2 -> ...), or bones named for the
        // nipple if the rig has them. Mesh objects ("Breast Ribbon") are not bones: skipped.
        void FindNippleBones()
        {
            nipTip = null; nipBase = null;
            if (avatarRef == null) return;
            Transform[] all = avatarRef.GetComponentsInChildren<Transform>(true);
            List<Transform> tips = new List<Transform>(), bases = new List<Transform>();
            // best chain per side of the body (deepest, then longest): a rig with a separate
            // "BreastUpper" helper off the chest otherwise got a third and fourth "nipple"
            Transform av = avatarRef.transform;
            // only bones that skin this body mesh: a bow's "Breast Ribbon L" chain is longer
            // than the real breast chain and won the left side
            // Merged avatars list every bone on every mesh, so membership proves nothing: the
            // bone has to carry real weight on this region's painted verts.
            HashSet<Transform> bodyBones = new HashSet<Transform>();
            if (smr != null && smr.bones != null && smr.sharedMesh != null && cfg != null && cfg.regions != null)
            {
                BoneWeight[] bw = null;
                try { bw = smr.sharedMesh.boneWeights; } catch (System.Exception) { bw = null; }
                Transform[] sb = smr.bones;
                if (bw != null && bw.Length > 0)
                    for (int r = 0; r < cfg.regions.Count; r++)
                    {
                        SoftBodySuite.SuiteRegion reg = cfg.regions[r];
                        if (reg == null || !reg.enabled) continue;
                        for (int v = 0; v < reg.vertIndex.Count; v++)
                        {
                            int vi = reg.vertIndex[v];
                            if (reg.weight[v] < 0.05f || vi < 0 || vi >= bw.Length) continue;
                            BoneWeight w = bw[vi];
                            if (w.weight0 > 0.02f && w.boneIndex0 < sb.Length && sb[w.boneIndex0] != null) bodyBones.Add(sb[w.boneIndex0]);
                            if (w.weight1 > 0.02f && w.boneIndex1 < sb.Length && sb[w.boneIndex1] != null) bodyBones.Add(sb[w.boneIndex1]);
                            if (w.weight2 > 0.02f && w.boneIndex2 < sb.Length && sb[w.boneIndex2] != null) bodyBones.Add(sb[w.boneIndex2]);
                            if (w.weight3 > 0.02f && w.boneIndex3 < sb.Length && sb[w.boneIndex3] != null) bodyBones.Add(sb[w.boneIndex3]);
                        }
                    }
            }
            Transform[] sideTip = new Transform[2], sideBase = new Transform[2];
            int[] sideD = { -1, -1 }; float[] sideLen = { 0f, 0f };
            for (int pass = 0; pass < 2 && sideTip[0] == null && sideTip[1] == null; pass++)
            {
                bool nippleOnly = pass == 0;
                HashSet<Transform> named = new HashSet<Transform>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && all[i].GetComponent<Renderer>() == null && IsBreastName(all[i].name, nippleOnly)
                        && (bodyBones.Count == 0 || bodyBones.Contains(all[i])))
                        named.Add(all[i]);
                // One ray per chain: from each chain's top bone, its deepest named descendant
                // (ties: the one furthest from the top). A rig with side bones (BustRoot ->
                // Bust1.1 -> Bust2, plus Bust1.2/1.3/1.4) otherwise gave four rays on one side.
                foreach (Transform root in named)
                {
                    if (root.parent != null && named.Contains(root.parent)) continue;   // not a chain top
                    Transform deep = root; int deepD = 0; float deepDist = 0f;
                    List<Transform> stack = new List<Transform>(); List<int> depth = new List<int>();
                    stack.Add(root); depth.Add(0);
                    while (stack.Count > 0)
                    {
                        Transform t = stack[stack.Count - 1]; int d = depth[depth.Count - 1];
                        stack.RemoveAt(stack.Count - 1); depth.RemoveAt(depth.Count - 1);
                        float dist = (t.position - root.position).sqrMagnitude;
                        if (d > deepD || (d == deepD && dist > deepDist)) { deep = t; deepD = d; deepDist = dist; }
                        for (int ch = 0; ch < t.childCount; ch++)
                            if (named.Contains(t.GetChild(ch))) { stack.Add(t.GetChild(ch)); depth.Add(d + 1); }
                    }
                    Transform tip = deep, bas = deep.parent;
                    if (deep.childCount > 0 && deep.GetChild(0).GetComponent<Renderer>() == null) { tip = deep.GetChild(0); bas = deep; }
                    if (bas == null) continue;
                    int side = Vector3.Dot(tip.position - av.position, av.right) >= 0f ? 1 : 0;
                    float len = (tip.position - root.position).sqrMagnitude;
                    if (deepD > sideD[side] || (deepD == sideD[side] && len > sideLen[side]))
                    { sideTip[side] = tip; sideBase[side] = bas; sideD[side] = deepD; sideLen[side] = len; }
                }
            }
            for (int sd = 0; sd < 2; sd++) if (sideTip[sd] != null) { tips.Add(sideTip[sd]); bases.Add(sideBase[sd]); }
            if (tips.Count == 0) { Debug.Log("[SfxField] ripple nipple finder: no breast bones, will go by shape"); return; }
            nipTip = tips.ToArray(); nipBase = bases.ToArray();
            string s = "";
            for (int i = 0; i < nipTip.Length; i++) s += (i > 0 ? ", " : "") + nipBase[i].name + " -> " + nipTip[i].name;
            Debug.Log("[SfxField] ripple nipple finder: breast bones " + s);
        }

        public static bool showOrigins;
        readonly List<Transform> dotPool = new List<Transform>();
        static Material dotMatPick, dotMatNip;

        void DrawOrigins()
        {
            int used = 0;
            if ((showOrigins || debugDraw) && go != null)
            {
                float s = 0.014f / Mathf.Max(1e-4f, go.transform.lossyScale.x);
                for (int ri = 0; ri < solvers.Count; ri++)
                {
                    FieldContext cx = solvers[ri].ctx;
                    DeformField fd = solvers[ri].field;
                    if (cx == null) continue;
                    for (int k = 0; k < cx.pickCount; k++) PlaceDot(ref used, cx.pickPts[k], s, true);
                    if (fd != null && fd.pos != null)
                        for (int k = 0; k < cx.markNipCount; k++)
                        {
                            int nd = cx.markNip[k];
                            if (nd >= 0 && nd < fd.pos.Length) PlaceDot(ref used, fd.pos[nd], s, false);
                        }
                }
            }
            for (int i = used; i < dotPool.Count; i++)
                if (dotPool[i] != null && dotPool[i].gameObject.activeSelf) dotPool[i].gameObject.SetActive(false);
        }

        void PlaceDot(ref int used, Vector3 p, float s, bool picked)
        {
            if (used >= dotPool.Count) dotPool.Add(MakeDot());
            Transform t = dotPool[used++];
            if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
            t.localPosition = p;
            t.localScale = Vector3.one * s;
            t.GetComponent<MeshRenderer>().sharedMaterial = picked ? dotMatPick : dotMatNip;
        }

        Transform MakeDot()
        {
            GameObject g = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            Collider cl = g.GetComponent<Collider>();
            if (cl != null) Object.Destroy(cl);
            if (dotMatPick == null)
            {
                dotMatPick = new Material(Shader.Find("Sprites/Default"));
                dotMatPick.color = new Color(0.2f, 0.95f, 1f, 0.9f);   // cyan: picked by hand
                dotMatNip = new Material(Shader.Find("Sprites/Default"));
                dotMatNip.color = new Color(1f, 0.35f, 0.75f, 0.9f);   // pink: found nipples
            }
            g.name = "FieldOriginDot";
            g.transform.SetParent(go.transform, false);
            return g.transform;
        }

        // The render vert under the mouse: nearest the ray within ~12 mm, front-most first.
        public bool PickVertex(Ray worldRay, out int vert)
        {
            vert = -1;
            Vector3[] bv = OutVerts;   // what is on screen
            if (go == null || bv == null) return false;
            Transform t = go.transform;
            Vector3 ro = t.InverseTransformPoint(worldRay.origin);
            Vector3 rd = t.InverseTransformDirection(worldRay.direction).normalized;
            float tol = 0.012f / Mathf.Max(1e-4f, t.lossyScale.x);
            float tol2 = tol * tol;
            int best = -1, bestAny = -1; float bestT = float.MaxValue, bestPerp = float.MaxValue;
            for (int i = 0; i < bv.Length; i++)
            {
                Vector3 v = bv[i] - ro;
                float tt = Vector3.Dot(v, rd);
                if (tt < 0f) continue;
                float perp = (v - rd * tt).sqrMagnitude;
                if (perp < tol2 && tt < bestT) { bestT = tt; best = i; }
                if (perp < bestPerp) { bestPerp = perp; bestAny = i; }
            }
            if (best < 0 && bestAny >= 0 && bestPerp < 9f * tol2) best = bestAny;
            vert = best;
            return best >= 0;
        }

        // index in `pts` of a picked vert within `within` metres of vert v, else -1
        public int NearestPicked(List<int> pts, int v, float within)
        {
            Vector3[] bv = OutVerts;
            if (go == null || bv == null || pts == null || v < 0 || v >= bv.Length) return -1;
            float w = within / Mathf.Max(1e-4f, go.transform.lossyScale.x);
            int best = -1; float bd = w * w;
            for (int k = 0; k < pts.Count; k++)
            {
                if (pts[k] < 0 || pts[k] >= bv.Length) continue;
                float d2 = (bv[pts[k]] - bv[v]).sqrMagnitude;
                if (d2 <= bd) { bd = d2; best = k; }
            }
            return best;
        }

        // ==================================================================
        // The solve: steps (2)-(6), everything after the capture and before the publish.
        // Pure array maths (no Transform, no Time, no Mesh), which is what lets it run on
        // a worker thread when Async Sim is on. `bk`/`bn` are the skinned surface it reads
        // and `outDisp` the render-mesh displacement it writes; in async mode those are
        // private snapshots, so the main thread can move on to the next frame meanwhile.
        // ==================================================================
        // Every live region solves on its own cage and adds its result into outDisp.
        // clearIdx: the verts that can hold a displacement (DispTouch.idx) when the array is known
        // to be zero everywhere else, else null for the whole array.
        void SolveAll(float pdt, float now, Vector3[] bk, Vector3[] bn, Vector3[] outDisp, int[] clearIdx)
        {
            // Project adds into its target. The async buffer was once never cleared and summed
            // every frame since startup (measured: 44 m on the render mesh). Clear once, here,
            // and let each region add its own share.
            if (clearIdx == null) System.Array.Clear(outDisp, 0, outDisp.Length);
            else ClearSparse(outDisp, clearIdx);
            for (int i = 0; i < solvers.Count; i++)
            {
                RegionSolver r = solvers[i];
                r.projected = false;
                if (!r.live) continue;
                SolveOne(r, pdt, now, bk, bn, outDisp);
                r.projected = true;
            }
        }

        // zero at the given verts only (the same bits Array.Clear leaves)
        static void ClearSparse(Vector3[] a, int[] idx)
        {
            for (int k = 0; k < idx.Length; k++) a[idx[k]] = new Vector3(0f, 0f, 0f);
        }

        void SolveOne(RegionSolver s, float pdt, float now, Vector3[] bk, Vector3[] bn, Vector3[] outDisp)
        {
            float mix = Mathf.Clamp01(s.tuned.sfxMix);
            // (2) pull the skinned surface onto the cage
            long tm = FieldDiag.Stamp();
            s.cage.InterpBaked(bk, bn);
            System.Array.Copy(s.cage.simBaked, s.field.pos, s.field.n);
            System.Array.Copy(s.cage.simNormals, s.field.nrm, s.field.n);
            System.Array.Copy(s.cage.simWeight, s.field.mask, s.field.n);
            FieldDiag.MarkSince("interp", tm);

            // (3) frame reset; events age before the sources so every source in this
            //     frame sees the same ages
            s.field.BeginFrame(pdt, now);
            s.field.AgeEvents(pdt, 2.5f);

            s.ctx.p = s.tuned;
            s.ctx.dt = pdt; s.ctx.time = now;
            s.ctx.n = s.field.n;
            s.ctx.pos = s.field.pos; s.ctx.nrm = s.field.nrm; s.ctx.mask = s.field.mask;
            s.ctx.cageTris = s.cage.simTris;
            s.ctx.usedEdge = s.usedEdge; s.ctx.dens = s.dens;
            s.ctx.coreOverride = false; s.ctx.ovMask = null; s.ctx.ovIntensity = 0f;
            s.ctx.contactActive = false; s.ctx.axisQuality = 0f;

            // Amplitudes -> metres, once a frame, never written back into `tuned`. The
            // config keeps the fraction the user typed; the sources read only these.
            float ampScale = s.tuned.amplitudeRelative ? Mathf.Max(s.ctx.regionRadius, 1e-4f) : 1f;
            s.ctx.rippleAmpM = s.tuned.rippleAmplitude * ampScale;
            // The wave's speed, width, range and decay get the same treatment the amplitude
            // already had. In metres, Wave Speed 4 crossed a 46 cm breast in about 0.1 s,
            // which reads as the whole ball pulsing at once: resizing, not rippling.
            s.ctx.waveScale = ampScale;
            s.ctx.wobbleAmpM = s.tuned.wobbleAmplitude * ampScale;

            // Effect family. Resolved only when the string changes: FieldEffects.Resolve
            // lower-cases, which allocates, and this is the per-frame path.
            if (!s.effectResolved || !string.Equals(s.lastEffect, s.tuned.effect))
            {
                s.effectResolved = true;
                s.lastEffect = s.tuned.effect;
                s.family = SoftBodySuite.Field.FieldEffects.Resolve(s.lastEffect);
                Debug.Log("[SfxField] '" + meshNameCached + "/" + s.name + "' effect family: "
                          + SoftBodySuite.Field.FieldEffects.Name(s.family)
                          + " (from \"" + (s.lastEffect == null ? "" : s.lastEffect) + "\")");
                WarnGatedChannels(s);
                // Switching family is switching to a different effect. Every source that is about to be
                // gated out stops being prepared, so anything it was integrating would freeze
                // at its last value instead of decaying, MotionExciter's energy envelope in
                // particular, which feeds f.excite, which DeformField.AnyActive treats as "not
                // finished yet" and which would therefore have kept the proxy awake forever.
                // Reset the whole registry and the shared field so the new family starts clean.
                s.registry.ResetAll();
                s.field.ClearAll();
            }
            s.ctx.family = s.family;
            s.ctx.contactFootprint = SoftBodySuite.Field.FieldEffects.FootprintOnly(s.family);
            s.ctx.contactFootprintDent = SoftBodySuite.Field.FieldEffects.FootprintUsesDent(s.family);

            // The self hull is built by FieldPost, from the deformed cage, because that is the
            // surface the rays are actually shot against (FieldPost.cs:109-111). This used to
            // hand SetCageForSelf the undeformed field.pos here, every frame, before any source
            // had run, and because SetCageForSelf only rebuilds its grid once per SelfRebuild
            // (0.2 s) and this call always got there first, FieldPost's own rebuild request was
            // always refused by the timer. The triangles RayCage read were the deformed ones
            // (selfP is an alias) but the spatial buckets they were sorted into were the rest
            // pose's, so the DDA walked cells listing triangles that had moved out of them.
            // Nothing is armed from here now; all this does is release the hull when the
            // channel is off, so a stale alias cannot outlive the toggle.
            // (The old comment claiming SetCageForSelf reads Time.realtimeSinceStartup was
            // wrong: it takes `now` as a parameter, as FieldCollider.cs:374-378 says.)
            if (s.tuned == null || s.tuned.selfCollision <= 0.5f) s.col.SetCageForSelf(null, null, now);

            // (4) Prepare pass, then Write pass: two passes over the whole registry,
            //     never merged. A reduction one source computes in Prepare has to be
            //     visible to every source's Write, not just the ones that sort later.
            tm = FieldDiag.Stamp();
            s.registry.PrepareAll(s.ctx);
            FieldDiag.MarkSince("prepare", tm);

            for (int si = 0; si < s.registry.Count; si++)
            {
                FieldSource src = s.registry.Get(si);
                // WasActive, not IsActive: OrganicSource publishes ctx.coreOverride from
                // IsActive, and asking again mid-frame would answer a different question.
                if (!s.registry.WasActive(si)) continue;
                tm = FieldDiag.Stamp();
                src.Write(s.ctx, s.field);
                FieldDiag.MarkSince(src.Id, tm);
            }

            // (5) one shared finisher, each pass gated on postFlags
            tm = FieldDiag.Stamp();
            FieldPost.Run(s.ctx, s.field);
            FieldDiag.MarkSince("post", tm);

            // (6) sum the three accumulators, scale by the crossfade, project to render
            tm = FieldDiag.Stamp();
            Vector3[] sd = s.cage.simDisp;
            // ---- THE LIMITER, MADE AN ACTUAL GUARANTEE ----------------------------------
            // Clamping the contact seed to maxDent was not enough: the blur-and-pile pass
            // that follows roughly doubles it, so a 50 mm cap still produced a 95 mm contact
            // bucket. Measured. The cap has to be applied where the number is final.
            //
            // The contact bucket is clamped and the other two are not, on purpose:
            //   * dispWave is the ripple/fat crest: an effect, sized by its own amplitude
            //     slider, and already a fraction of the region radius.
            //   * dispGuard is the anti-clip. It is the guarantee that flesh does not end up
            //     inside the clothes, and clamping a guarantee turns it into a suggestion.
            //     It shrinks on its own as the dent shrinks, which is the right dependency:
            //     measured 74 mm -> 42 mm from the seed clamp alone.
            float dentCap = 0f;
            if (s.tuned != null && s.tuned.maxDent > 0f) dentCap = s.tuned.maxDent;
            bool sumCk = ++s.sumTick >= 600 && sumChecks < 8;
            if (s.sumTick >= 600) s.sumTick = 0;
            Vector3[] ckC = null;
            if (sumCk) ckC = SumCheckBegin(s);
            int fn = s.field.n;
            SumDisp(s.field.dispContact, s.field.dispWave, s.field.dispGuard, sd, fn, dentCap, mix);
            if (ckC != null) SumCheckEnd(s, ckC, sd, dentCap, mix);
            float projAvg = settingsRef != null ? settingsRef.field.projAvg : 0f;
            float proxySmooth = settingsRef != null ? settingsRef.field.proxySmooth : 0f;
            if (projAvg > 0.5f || proxySmooth > 0.5f)
                s.cage.SmoothDisp(Mathf.RoundToInt(proxySmooth), Mathf.RoundToInt(projAvg));
            s.cage.Project(outDisp);
            FieldDiag.MarkSince("project", tm);
        }

        // The limiter and the sum, written per component (the Vector3 operators are calls on
        // Mono). Every value the operators would have stored is stored here too, in the same
        // order: the contact bucket is capped to `cap` first (cap 0: not at all), then
        // (contact + wave + guard) * mix. SumDispRef is the operator version.
        int SumDisp(Vector3[] dc, Vector3[] dw, Vector3[] dg, Vector3[] sd, int n, float cap, float mix)
        {
            int capped = 0;
            if (cap > 0f)
            {
                for (int i = 0; i < n; i++)
                {
                    Vector3 c = dc[i];
                    float m = (float)System.Math.Sqrt(c.x * c.x + c.y * c.y + c.z * c.z);
                    if (m > cap)
                    {
                        float k = cap / m;
                        dc[i] = new Vector3(c.x * k, c.y * k, c.z * k);
                        capped++;
                    }
                }
            }
            for (int i = 0; i < n; i++)
            {
                Vector3 c = dc[i], w = dw[i], g = dg[i];
                float x = c.x + w.x, y = c.y + w.y, z = c.z + w.z;
                x = x + g.x; y = y + g.y; z = z + g.z;
                x = x * mix; y = y * mix; z = z * mix;
                sd[i] = new Vector3(x, y, z);
            }
            telCapped += capped;
            return capped;
        }

        static void SumDispRef(Vector3[] dc, Vector3[] dw, Vector3[] dg, Vector3[] sd, int n, float cap, float mix)
        {
            if (cap > 0f)
            {
                for (int i = 0; i < n; i++)
                {
                    float m = dc[i].magnitude;
                    if (m > cap) dc[i] *= cap / m;
                }
            }
            for (int i = 0; i < n; i++) sd[i] = (dc[i] + dw[i] + dg[i]) * mix;
        }

        // ---- ASYNC SIM ---------------------------------------------------------
        // Frame N: join the solve kicked in frame N-1, publish its result, capture this
        // frame's colliders and pose on the main thread, snapshot the skinned surface,
        // and kick the next solve. It runs while Unity renders and the other plugins
        // update, and its result shows one frame later (Squish's async mode does the
        // same). Any exception turns async off for the session and says why.
        // Unity object names may only be read on the main thread; the solve logs this copy
        string meshNameCached = "?";
        Vector3[] workBaked, workNormals, dispWork;
        bool asyncHaveResult, asyncBroken;

        // The solve runs on one thread of its own that sleeps between frames, not on a Task
        // from the thread pool: a Task per frame is a closure, a delegate and a Task object
        // (about 400 bytes) every frame, and the wake-up goes through the pool's queue. The
        // inputs sit in fields, written before the thread is woken and read after, so nothing
        // is allocated or captured per frame.
        sealed class SolveThread
        {
            readonly System.Threading.ManualResetEventSlim go = new System.Threading.ManualResetEventSlim(false);
            readonly System.Threading.ManualResetEventSlim done = new System.Threading.ManualResetEventSlim(true);
            readonly FieldProxy owner;
            volatile bool quit;
            readonly System.Threading.Thread thread;
            public volatile string err;
            public float pdt, now;
            public Vector3[] bk, bn, outDisp;
            public int[] clearIdx;

            public SolveThread(FieldProxy p)
            {
                owner = p;
                thread = new System.Threading.Thread(Run);
                thread.IsBackground = true;
                thread.Name = "SoftFleshField solve";
                thread.Start();
            }

            public bool Finished { get { return done.IsSet; } }

            // inputs are set by the caller first
            public void Start()
            {
                err = null;
                done.Reset();
                go.Set();
            }

            public void Wait() { done.Wait(); }

            // Wakes the thread so it returns, waits for it to be gone, then lets go of the events:
            // once it has exited nothing else can be inside a Wait or Set on them. If it does not
            // exit within a second (it should be parked, so this does not happen) they are left
            // for the finalizer.
            public void Stop()
            {
                quit = true;
                go.Set();
                if (thread.Join(1000)) { go.Dispose(); done.Dispose(); }
            }

            void Run()
            {
                while (true)
                {
                    go.Wait();
                    go.Reset();
                    if (quit) return;
                    try { owner.SolveAll(pdt, now, bk, bn, outDisp, clearIdx); }
                    catch (System.Exception e) { err = e.GetBaseException().ToString(); }
                    done.Set();
                }
            }
        }
        SolveThread solver;
        bool solveRunning;   // kicked, not collected yet

        void JoinWorker()
        {
            if (!solveRunning) return;
            solveRunning = false;
            if (!solver.Finished)
            {
                // the frame had to wait for the job: how often and how long is what the
                // m.join.wait row shows
                long t0 = FieldDiag.Stamp();
                solver.Wait();
                if (t0 != 0L) FieldDiag.MarkSince("m.join.wait", t0);
            }
            string err = solver.err;
            if (err != null)
            {
                asyncBroken = true; asyncHaveResult = false;
                StopSolveThread();
                Debug.LogWarning("[SfxField] async solve failed, falling back to the main thread: " + err);
                return;
            }
            asyncHaveResult = true;
        }

        void StopSolveThread()
        {
            if (solver != null) solver.Stop();
            solver = null; solveRunning = false;
        }

        void KickAsync(Transform tr, float pdt)
        {
            UpdateColliderClouds(tr);
            CaptureFrameInputs(tr, pdt);
            Lap("m.capture");
            int nv = bakedVerts.Length;
            if (workBaked == null || workBaked.Length != nv)
            {
                workBaked = new Vector3[nv]; workNormals = new Vector3[nv];
                dispWork = new Vector3[disp.Length]; asyncHaveResult = false;
            }
            // The solve reads the body only at the cages' bind verts (RemeshCage.InterpBaked is
            // its one reader of these two arrays), so those are all that is copied
            bool nrmCopy = nrmIn != null && nrmIn.Length == nv;
            if (gather.idx != null)
            {
                gather.Copy(bakedVerts, workBaked, nrmCopy ? nrmIn : null, nrmCopy ? workNormals : null);
                if (ckSnapDue) SnapCheck();
            }
            else
            {
                System.Array.Copy(bakedVerts, workBaked, nv);
                if (nrmCopy) System.Array.Copy(nrmIn, workNormals, nv);
            }
            bool had = asyncHaveResult;
            if (had)
            {
                // dispWork is zero outside the touched verts (SolveAll clears it, Project writes
                // only there), and so is disp, so those are the only ones that can differ
                touch.Copy(dispWork, disp);
                if (ckDispDue) DispCheck(dispWork);   // before the next solve starts writing dispWork
            }
            Lap("m.snapshot");
            if (had)
            {
                FieldTelemetry(true, "");   // reads disp as copied above: before the add counts a dense frame off
                Lap("m.telemetry");
                ApplyDisp(dispWork);
            }
            if (solver == null) solver = new SolveThread(this);
            solver.pdt = pdt; solver.now = Time.time;
            solver.bk = workBaked; solver.bn = workNormals; solver.outDisp = dispWork;
            // dispWork is zero outside the touched verts once the first dense frames are over
            solver.clearIdx = touch.Dense ? null : touch.idx;
            if (ckClrDue) ClearCheck(dispWork, solver.clearIdx);
            solveRunning = true;
            solver.Start();
            Lap("m.kick");
            if (had) Publish(true, bakedVerts, nrmIn);
            else Publish(false, bakedVerts, nrmIn);
        }

        // ==================================================================
        // capture (the only code here that reads a Transform)
        // ==================================================================

        void CaptureFrameInputs(Transform tr, float dt)
        {
            float ps = Mathf.Max(1e-4f, tr.lossyScale.x);
            int need = colCfg != null ? colCfg.Length : 0;
            foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud) need += kv.Value.nd;
            if (capA == null || capA.Length < need)
            {
                int cap = Mathf.Max(need, 16);
                capA = new Vector3[cap]; capB = new Vector3[cap];
                capR = new float[cap]; capValid = new bool[cap]; capLimb = new bool[cap];
                capPrevA = new Vector3[cap];
                capMid = new Vector3[cap]; capVel = new Vector3[cap];
                capHalf = new float[cap]; capReach = new float[cap];
                // the new capPrevA is all zeroes; leaving capPrevCount alone would make the
                // next relSpeed read (capA[c] - 0)/dt, i.e. a several-hundred-m/s phantom slap
                // that charges the impulse envelope and pushes a ripple event out of nothing
                capPrevCount = 0;
            }

            int cnt = 0;
            bool handsOut = Handoff.HandsOut;   // another plugin (SoftDent) presses the hands in itself
            for (int c = 0; colCfg != null && c < colCfg.Length; c++)
            {
                if (!colCfg[c].enabled || !string.IsNullOrEmpty(colCfg[c].mesh)) continue;
                Transform ct = colTr != null ? colTr[c] : null;
                if (ct == null || (handsOut && Handoff.IsHandBone(ct))) continue;
                capA[cnt] = tr.InverseTransformPoint(ct.position);
                capR[cnt] = colCfg[c].radius / ps;
                capB[cnt] = colCfg[c].length > 0f
                    ? tr.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length) : capA[cnt];
                capValid[cnt] = true;
                capLimb[cnt] = true;   // a collider the user placed on purpose counts as a presser
                cnt++;
            }
            // mesh colliders arrive as capsules too: MeshColliderCloud already reduces
            // a whole skinned mesh to auto-fitted bone capsules, so there is nothing for
            // a sphere path to do that this does not do better.
            foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud)
            {
                MeshColliderCloud cl = kv.Value;
                for (int k = 0; k < cl.nd && cnt < capA.Length; k++)
                {
                    capA[cnt] = cl.ca[k]; capB[cnt] = cl.cb[k];
                    capR[cnt] = cl.cr[k] + cl.radius;
                    capValid[cnt] = true;
                    capLimb[cnt] = cl.cbone != null && k < cl.cbone.Length && IsLimbBone(cl.cbone[k]);
                    cnt++;
                }
            }
            capCount = cnt;

            // What every region needs from the capsules, worked out once here. The sphere is the one
            // FieldCollider.SetCapsules builds for its own broadphase, with the same arithmetic.
            capAnyFull = false;
            for (int c = 0; c < cnt; c++)
            {
                Vector3 a = capA[c], b = capB[c];
                capMid[c] = (a + b) * 0.5f;
                float half = (b - a).magnitude * 0.5f;
                capHalf[c] = half;
                capReach[c] = half + capR[c];
                if (capValid[c] && !(capR[c] <= 0f)) capAnyFull = true;
            }

            float idt = dt > 1e-6f ? 1f / dt : 0f;
            // A changed capsule count means slot c is not the same collider it was last frame
            // (a disabled collider shifts every later one down), so the difference is not a
            // velocity. Skip the derivative for that one frame rather than fire a fake impact.
            bool prevOk = capPrevCount == cnt;
            capVelIdt = idt; capVelReady = false;
            CaptureNipples(tr);
            // the same two vectors for every region
            Vector3 upL = tr.InverseTransformDirection(Vector3.up).normalized;
            Vector3 fwdL = avatarRef != null
                ? tr.InverseTransformDirection(avatarRef.transform.forward).normalized : Vector3.forward;
            for (int si = 0; si < solvers.Count; si++) CaptureRegion(solvers[si], tr, dt, idt, prevOk, ps, upL, fwdL);
            for (int c = 0; c < capCount; c++) capPrevA[c] = capA[c];
            capPrevCount = capCount;
        }

        float capVelIdt;
        bool capVelReady;

        // The breast-bone rays, in proxy-local space: every region reads the same ones and only
        // picks by distance. A bone without a pair, or with no length, is not a ray.
        void CaptureNipples(Transform tr)
        {
            nipLCount = 0;
            if (nipTip == null || nipBase == null) return;
            if (nipPosL == null || nipPosL.Length < nipTip.Length)
            { nipPosL = new Vector3[nipTip.Length]; nipDirL = new Vector3[nipTip.Length]; }
            for (int k = 0; k < nipTip.Length; k++)
            {
                if (nipTip[k] == null || nipBase[k] == null) continue;
                Vector3 tp = nipTip[k].position;
                Vector3 o = tr.InverseTransformPoint(tp);
                Vector3 d = tr.InverseTransformDirection(tp - nipBase[k].position);
                if (d.sqrMagnitude < 1e-10f) continue;
                nipPosL[nipLCount] = o; nipDirL[nipLCount] = d.normalized; nipLCount++;
            }
        }

        // Per region: its own flesh motion, its own picked ripple points, the nipple rays
        // near it, and whether a collider is touching it.
        void CaptureRegion(RegionSolver s, Transform tr, float dt, float idt, bool prevOk, float ps, Vector3 upL, Vector3 fwdL)
        {
            FieldContext ctx = s.ctx;
            int[] si = s.sampleIdx;
            // A region that is not solved (Field Mix 0, no sources) only needs its centroid kept
            // moving, so the speed, acceleration and jerk are right the frame it is switched on.
            // The marker dots of the debug views want the rest.
            bool full = s.live || showOrigins || debugDraw;
            // flesh motion, proxy-local. The proxy is parented to the renderer, so a
            // proxy-local centroid does not move when the body does, so the derivative has
            // to be taken in world space and brought back into local axes, or every
            // motion-driven effect goes dead the moment the avatar is standing still
            // relative to its own mesh.
            Vector3 lc = Vector3.zero;
            float rr = 0f;
            if (si != null && si.Length > 0)
            {
                // the sum in float locals: the same adds in the same order as `lc += v`, without
                // a Vector3 copied in and out of each one (Mono does not inline those away)
                float sx = 0f, sy = 0f, sz = 0f;
                Vector3[] bv = bakedVerts;
                for (int i = 0; i < si.Length; i++)
                {
                    Vector3 p = bv[si[i]];
                    sx += p.x; sy += p.y; sz += p.z;
                }
                float cn = si.Length;
                lc = new Vector3(sx / cn, sy / cn, sz / cn);
                if (full)
                {
                    int stride = Mathf.Max(1, si.Length / 128);
                    for (int i = 0; i < si.Length; i += stride)
                    {
                        float d2 = (bakedVerts[si[i]] - lc).sqrMagnitude;
                        if (d2 > rr) rr = d2;
                    }
                }
            }
            Vector3 wc = tr.TransformPoint(lc);
            Vector3 velW = s.motionPrimed ? (wc - s.prevCentroidW) * idt : Vector3.zero;
            Vector3 accW = s.motionPrimed ? (velW - s.prevVel) * idt : Vector3.zero;
            Vector3 jerkW = s.motionPrimed ? (accW - s.prevAcc) * idt : Vector3.zero;
            s.prevCentroidW = wc; s.prevVel = velW; s.prevAcc = accW; s.motionPrimed = true;
            ctx.fleshCentroid = lc;
            if (!full) return;

            // ripple start points: this region's picks, and the breast-bone rays near it
            int pc = 0;
            List<int> rpts = s.tuned != null ? s.tuned.ripplePoints : null;
            if (rpts != null)
                for (int k = 0; k < rpts.Count && pc < ctx.pickPts.Length; k++)
                    if (rpts[k] >= 0 && rpts[k] < bakedVerts.Length) ctx.pickPts[pc++] = bakedVerts[rpts[k]];
            ctx.pickCount = pc;
            int nc = 0;
            float nipReach = 3f * Mathf.Max(ctx.regionRadius, 0.02f);
            for (int k = 0; k < nipLCount && nc < ctx.nipO.Length; k++)
            {
                Vector3 o = nipPosL[k];
                // bones far from this paint belong to another body part
                if ((o - lc).magnitude > nipReach) continue;
                ctx.nipO[nc] = o; ctx.nipD[nc] = nipDirL[k]; nc++;
            }
            ctx.nipCount = nc;
            ctx.fleshVel = tr.InverseTransformVector(velW);
            ctx.upLocal = upL;
            ctx.fwdLocal = fwdL;
            ctx.fleshAcc = tr.InverseTransformVector(accW);
            ctx.fleshJerk = tr.InverseTransformVector(jerkW);
            // how far the flesh would lag this frame if it did not follow at all: the
            // direction soft tissue drags toward, in metres, ready to scale by a slider
            ctx.dragVec = -ctx.fleshVel * dt;

            // relative collider/flesh speed while overlapping this region: the "was that a
            // slap or a rest" number. Capsule A-ends are enough: a capsule that rotates about
            // its own axis is not a hit.
            bool overlap = false;
            float reach = Mathf.Sqrt(rr) * 1.15f;
            for (int c = 0; c < capCount; c++)
            {
                // a capsule is never closer to the centroid than its midpoint less half its
                // length: far ones are skipped before the exact test (the margin is far
                // above the float error of either side)
                float mx = lc.x - capMid[c].x, my = lc.y - capMid[c].y, mz = lc.z - capMid[c].z;
                float lim = capHalf[c] + capR[c] + reach + 0.001f;
                if (mx * mx + my * my + mz * mz > lim * lim) continue;
                Vector3 cp = ClosestOnSegment(capA[c], capB[c], lc);
                if ((lc - cp).magnitude < capR[c] + reach) { overlap = true; break; }
            }
            float rel = 0f;
            if (overlap && prevOk)
            {
                if (!capVelReady)
                {
                    for (int c = 0; c < capPrevCount; c++) capVel[c] = (capA[c] - capPrevA[c]) * capVelIdt;
                    capVelReady = true;
                }
                for (int c = 0; c < capCount && c < capPrevCount; c++)
                {
                    float rs = (capVel[c] - ctx.fleshVel).magnitude;
                    if (rs > rel) rel = rs;
                }
            }
            ctx.relSpeed = overlap ? rel : 0f;
            ctx.overlapping = overlap;

            if (s.live) ApplyCapsules(s, lc, si != null && si.Length > 0, rr, ps);
        }

        // Gives the region's collider the capsules that can reach it. A node can only be inside a
        // capsule whose broadphase sphere (the one InsideAnalytic tests first) holds it, and the
        // nearest-surface and ray queries only ever see a primitive that close to the node (the
        // exits are thrown away past FieldCollider.SELF_RANGE, 0.10 m), so with CullSlack metres to
        // spare around the region the rest change nothing. Capsules are kept in their order.
        // A region that keeps none still gets one tiny capsule far away: FieldCollider.Any, which
        // decides whether the contact sources run at all, stays what it was for the whole body.
        void ApplyCapsules(RegionSolver s, Vector3 lc, bool haveCentre, float rr, float ps)
        {
            FieldCollider col = s.col;
            int keep = 0, drop = 0;
            float R = 0f;
            bool cull = cullCapsules && haveCentre && capAnyFull && capCount >= CullMinCaps;
            if (cull)
            {
                R = Mathf.Sqrt(rr) * 1.3f + CullSlack / ps;
                for (int c = 0; c < capCount; c++)
                {
                    if (!capValid[c] || capR[c] <= 0f) continue;
                    float dx = lc.x - capMid[c].x, dy = lc.y - capMid[c].y, dz = lc.z - capMid[c].z;
                    float lim = capReach[c] + R;
                    if (!(dx * dx + dy * dy + dz * dz > lim * lim)) keep++; else drop++;
                }
            }
            if (drop == 0)
            {
                col.SetCapsules(capA, capB, capR, capValid, capLimb, capCount);
                s.ctx.capsNear = capAnyFull;
                return;
            }
            int want = keep + 1;
            if (s.cA == null || s.cA.Length < want)
            {
                int cap = Mathf.Max(want, 16);
                s.cA = new Vector3[cap]; s.cB = new Vector3[cap]; s.cR = new float[cap];
                s.cV = new bool[cap]; s.cL = new bool[cap];
            }
            int w = 0;
            for (int c = 0; c < capCount; c++)
            {
                if (!capValid[c] || capR[c] <= 0f) continue;
                float dx = lc.x - capMid[c].x, dy = lc.y - capMid[c].y, dz = lc.z - capMid[c].z;
                float lim = capReach[c] + R;
                if (dx * dx + dy * dy + dz * dz > lim * lim) continue;
                s.cA[w] = capA[c]; s.cB[w] = capB[c]; s.cR[w] = capR[c]; s.cV[w] = true; s.cL[w] = capLimb[c];
                w++;
            }
            if (w == 0)
            {
                Vector3 far = new Vector3(1e6f, 1e6f, 1e6f);
                s.cA[0] = far; s.cB[0] = far; s.cR[0] = 0.001f; s.cV[0] = true; s.cL[0] = false;
                w = 1;
            }
            col.SetCapsules(s.cA, s.cB, s.cR, s.cV, s.cL, w);
            s.ctx.capsNear = keep > 0;
            if (ckCullDue) CullCheck(s, keep > 0 ? w : 0, lc);
        }

        // 'field capsule cull': the node tests a region's collider answers with the capsules it
        // was given, against a collider holding every capsule: inside test, conform and a ray along
        // the normal. Probes are the cage as the last solve left it, the same pressed 2 cm into the
        // surface, and the axis of every capsule the region kept (a node inside one of those is where
        // a dropped capsule could still matter). Everything must come back identical.
        void CullCheck(RegionSolver s, int kept, Vector3 lc)
        {
            if (cullChecks >= 8) { ckCullDue = false; return; }
            DeformField f = s.field;
            if (f == null || f.n == 0 || f.pos == null || f.nrm == null) return;
            ckCullDue = false;
            cullChecks++;
            if (s.colRef == null) s.colRef = new FieldCollider();
            s.colRef.SetCapsules(capA, capB, capR, capValid, capLimb, capCount);
            float largest = 0f;
            int bad = 0, probes = 0;
            for (int i = 0; i < f.n; i++)
            {
                Vector3 nn = f.nrm[i];
                if (CullProbe(s, f.pos[i], nn, ref largest)) bad++;
                if (CullProbe(s, f.pos[i] - nn * 0.02f, nn, ref largest)) bad++;
                probes += 2;
            }
            for (int k = 0; k < kept; k++)
            {
                Vector3 mid = (s.cA[k] + s.cB[k]) * 0.5f;
                Vector3 toward = (lc - mid).normalized;
                if (CullProbe(s, mid, toward, ref largest)) bad++;
                if (CullProbe(s, s.cA[k], toward, ref largest)) bad++;
                if (CullProbe(s, mid + toward * (s.cR[k] * 0.5f), toward, ref largest)) bad++;
                probes += 3;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field capsule cull': " + bad + " of " + probes
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        // true when the culled and the full collider answer differently at q
        bool CullProbe(RegionSolver s, Vector3 q, Vector3 nn, ref float largest)
        {
            float d1, d2, p1, p2; Vector3 cp1, cp2, cn1, cn2, cf1, cf2;
            bool h1 = s.col.InsideAnalytic(q, out d1, out cp1, out cn1);
            bool h2 = s.colRef.InsideAnalytic(q, out d2, out cp2, out cn2);
            bool d = h1 != h2;
            if (!d && h1) d = CkVec(cp1, cp2, ref largest) | CkVec(cn1, cn2, ref largest) | CkDiff(d1, d2, ref largest);
            bool c1 = s.col.Conform(q, nn, 0.005f, out cf1, out p1);
            bool c2 = s.colRef.Conform(q, nn, 0.005f, out cf2, out p2);
            d |= c1 != c2;
            if (!d && c1) d = CkVec(cf1, cf2, ref largest) | CkDiff(p1, p2, ref largest);
            float t1, t2; Vector3 hp1, hp2, hn1, hn2;
            bool r1 = s.col.Ray(q, nn, 0f, out t1, out hp1, out hn1);
            bool r2 = s.colRef.Ray(q, nn, 0f, out t2, out hp2, out hn2);
            d |= r1 != r2;
            if (!d && r1) d = CkVec(hp1, hp2, ref largest) | CkVec(hn1, hn2, ref largest) | CkDiff(t1, t2, ref largest);
            return d;
        }

        static bool CkVec(Vector3 a, Vector3 b, ref float largest)
        {
            return CkDiff(a.x, b.x, ref largest) | CkDiff(a.y, b.y, ref largest) | CkDiff(a.z, b.z, ref largest);
        }

        // Reduce every referenced collider mesh once to auto-fitted bone capsules: no
        // per-frame baking. When the collider is this mesh itself, painted vertices are
        // excluded so the region does not collide with its own flesh; hands on the same
        // mesh still squash it.
        void UpdateColliderClouds(Transform tr)
        {
            if (colMeshSmr.Count == 0) return;
            regBounds.Clear();
            if (sampleIdx != null && sampleIdx.Length > 0)
            {
                Vector4 rb = RegionSphere(bakedVerts, sampleIdx);
                regBounds.Add(rb);
                if (ckBndDue) BoundsCheck(rb);
            }

            // Built once per paint in ResolveRegions, not per frame. MeshProxy rebuilds this
            // set inside its own frame loop; here that is a HashSet plus one Add per painted
            // vertex every single frame that a self mesh collider is configured, and
            // allocation in the per-frame path is not allowed.
            HashSet<int> selfExclude = selfExcludeSet;
            foreach (KeyValuePair<string, SkinnedMeshRenderer> kv in colMeshSmr)
            {
                SkinnedMeshRenderer csmr = kv.Value;
                bool all = kv.Key == "*";
                if (csmr == null && !all) continue;
                bool self = all || ReferenceEquals(csmr, smr);

                MeshColliderCloud cloud;
                if (!colMeshCloud.TryGetValue(kv.Key, out cloud))
                { cloud = new MeshColliderCloud(); colMeshCloud[kv.Key] = cloud; }

                float rad = 0.015f;
                for (int c = 0; colCfg != null && c < colCfg.Length; c++)
                    if (colCfg[c].mesh == kv.Key && colCfg[c].radius > rad) rad = colCfg[c].radius;
                cloud.radius = rad;

                int excluded = self && selfExclude != null ? selfExclude.Count : 0;
                if (!cloud.HasBuild(excluded))
                {
                    List<Vector3> regionWorld = new List<Vector3>();
                    if (sampleIdx != null)
                        for (int i = 0; i < sampleIdx.Length; i++)
                            regionWorld.Add(tr.TransformPoint(bakedVerts[sampleIdx[i]]));
                    if (all) cloud.BuildFromSkinMulti(allColSmrs, smr, selfExclude, regionWorld);
                    else cloud.BuildFromSkin(csmr, self ? selfExclude : null, regionWorld);
                    Debug.Log("[SfxField] built " + (all ? "(all meshes)" : kv.Key) + " capsule colliders");
                }
                cloud.UpdateFrame(tr, regBounds);
            }
        }

        // The sphere round every painted vert (centroid, farthest vert + 14 cm) the mesh colliders
        // are culled against. The sums run in float locals, in the order the Vector3 operators
        // did them; RegionSphereRef is the operator version.
        static Vector4 RegionSphere(Vector3[] v, int[] idx)
        {
            float sx = 0f, sy = 0f, sz = 0f;
            for (int i = 0; i < idx.Length; i++)
            {
                Vector3 p = v[idx[i]];
                sx += p.x; sy += p.y; sz += p.z;
            }
            float cn = idx.Length;
            float cx = sx / cn, cy = sy / cn, cz = sz / cn;
            float rr = 0f;
            for (int i = 0; i < idx.Length; i++)
            {
                Vector3 p = v[idx[i]];
                float dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
                float d = dx * dx + dy * dy + dz * dz;
                if (d > rr) rr = d;
            }
            return new Vector4(cx, cy, cz, Mathf.Sqrt(rr) + 0.14f);
        }

        static Vector4 RegionSphereRef(Vector3[] v, int[] idx)
        {
            Vector3 cen = Vector3.zero;
            for (int i = 0; i < idx.Length; i++) cen += v[idx[i]];
            cen /= idx.Length;
            float rr = 0f;
            for (int i = 0; i < idx.Length; i++)
            {
                float d = (v[idx[i]] - cen).sqrMagnitude;
                if (d > rr) rr = d;
            }
            return new Vector4(cen.x, cen.y, cen.z, Mathf.Sqrt(rr) + 0.14f);
        }

        // ==================================================================
        // sleep gate
        // ==================================================================

        // Mirrors SquishSim.CheckAwake (SquishSim.cs:434-484): a sparse-stride bound
        // centre refreshed every frame (the region rides the animation even asleep) and
        // a bound radius that grows with the sample and never shrinks: a frozen radius
        // under blendshape growth would quietly erode the pre-wake margin.
        bool CheckAwake(float dt)
        {
            if (sampleIdx == null || sampleIdx.Length == 0) return false;
            int stride = Mathf.Max(1, sampleIdx.Length / 128);
            Vector3 acc = Vector3.zero; int cnt = 0;
            for (int i = 0; i < sampleIdx.Length; i += stride) { acc += bakedVerts[sampleIdx[i]]; cnt++; }
            if (cnt > 0) boundCenter = acc / cnt;
            float rMaxS = 0f;
            for (int i = 0; i < sampleIdx.Length; i += stride)
            {
                float rd2 = (bakedVerts[sampleIdx[i]] - boundCenter).sqrMagnitude;
                if (rd2 > rMaxS) rMaxS = rd2;
            }
            boundRadius = Mathf.Max(boundRadius, Mathf.Sqrt(rMaxS) * 1.15f);
            float reach = boundRadius + 0.12f;   // wake ~12 cm before contact: no first-touch lag

            bool near = false;
            Transform tr = go.transform;
            float ps = Mathf.Max(1e-4f, tr.lossyScale.x);
            for (int c = 0; colCfg != null && c < colCfg.Length && !near; c++)
            {
                if (!colCfg[c].enabled) continue;
                if (!string.IsNullOrEmpty(colCfg[c].mesh))
                {
                    MeshColliderCloud cl;
                    if (colMeshCloud.TryGetValue(colCfg[c].mesh, out cl) && cl.SphereNear(boundCenter, reach))
                        near = true;
                }
                else
                {
                    Transform ct = colTr != null ? colTr[c] : null;
                    if (ct == null || (Handoff.HandsOut && Handoff.IsHandBone(ct))) continue;
                    Vector3 cp0 = tr.InverseTransformPoint(ct.position);
                    float rad = colCfg[c].radius / ps;
                    Vector3 cp = cp0;
                    if (colCfg[c].length > 0f)
                    {
                        Vector3 b3 = tr.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length);
                        cp = ClosestOnSegment(cp0, b3, boundCenter);
                    }
                    if ((boundCenter - cp).magnitude < rad + reach) near = true;
                }
            }

            if (near || AnyFieldActive()) { sleepT = 0f; return true; }
            sleepT += dt;
            return sleepT < 0.35f;   // grace: let residual fields settle before going quiet
        }

        static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = Vector3.Dot(p - a, ab) / Mathf.Max(1e-8f, ab.sqrMagnitude);
            return a + ab * Mathf.Clamp01(t);
        }

        // ==================================================================
        // weld map
        // ==================================================================

        // Game meshes duplicate vertices wherever UVs or normals split; the cage build
        // depends on this hash matching SquishProxy's (SquishProxy.cs:1676-1687): a
        // 21-bit-per-axis packed long at 0.1 mm. Do not 'improve' it.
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
                       | (long)(uint)(Mathf.RoundToInt(v[i].z * 10000f) & 0x1FFFFF);
                int g;
                if (!groupOf.TryGetValue(k, out g)) { g = groups.Count; groupOf[k] = g; groups.Add(new List<int>(2)); }
                groups[g].Add(i);
                weldOf[i] = g;
            }
            weldMembers = groups.ToArray();
        }

        // ==================================================================
        // diagnostics
        // ==================================================================

        public void LogFieldInfo()
        {
            if (solvers.Count == 0)
                Debug.Log("[SfxField] '" + (smr != null ? smr.name : "?") + "': no painted region, no field");
            for (int ri = 0; ri < solvers.Count; ri++)
            {
                RegionSolver s = solvers[ri];
                Debug.Log("[SfxField] '" + (smr != null ? smr.name : "?") + "/" + s.name + "': cage="
                    + (s.cage != null ? s.cage.SimVertCount.ToString() : "none")
                    + " edge=" + s.usedEdge.ToString("0.00000")
                    + " dens=" + s.dens.ToString("0.00")
                    + " cageArea=" + s.cageArea.ToString("0.00000")
                    + " renderArea=" + renderArea.ToString("0.00000")
                    + " radius=" + (s.ctx != null ? s.ctx.regionRadius.ToString("0.0000") : "-")
                    + " sources=" + (s.registry != null ? s.registry.Count : 0)
                    + " effect=" + SoftBodySuite.Field.FieldEffects.Name(s.family)
                    + " sfxMix=" + (s.tuned != null ? s.tuned.sfxMix.ToString("0.00") : "n/a")
                    + " asyncSim=" + asyncSim);
                if (s.registry != null)
                    for (int i = 0; i < s.registry.Count; i++)
                    {
                        FieldSource src = s.registry.Get(i);
                        Debug.Log("[SfxField]   source " + src.Order + " " + src.Id
                            + " inFamily=" + SoftBodySuite.Field.FieldEffects.Allows(s.family, src.Id)
                            + " active=" + s.registry.WasActive(i));
                    }
            }
            Debug.Log(FieldDiag.Report());
        }

        // F11: per-node field dump for offline analysis
        public void DumpDebug()
        {
            if (!Alive) return;
            for (int i = 0; i < solvers.Count; i++)
            {
                if (solvers[i].field == null) continue;
                string p = FieldDiag.WriteCsv(smr.name + "_" + solvers[i].name, solvers[i].ctx, solvers[i].field);
                if (p.Length > 0) Debug.Log("[SfxField] dumped " + p);
            }
        }

        // One-shot identity check against the arrays that arrived this frame. Only
        // meaningful on a frame that ran the pass-through path; on a contributing frame the
        // delta is the field, which is the point.
        public bool VerifyIdentityNow(out float maxDelta)
        {
            maxDelta = 0f;
            if (!Alive || idInput == null) return false;
            uint ck;
            FieldDiag.VerifyIdentity(idInput, OutVerts, out maxDelta, out ck);
            return maxDelta == 0f;
        }

        // ==================================================================
        // self-checks for the skipped work
        // ==================================================================
        // Every 600 frames (the first 8 times each per session) the old work runs on copies
        // and the result is compared value by value (float ==, NaN equal to NaN):
        //   'field pass-through': the handed arrays are published as they are. The old
        //     staging copy is made into ckV/ckN, and once the clothes have read the body
        //     (PassCheckEnd, called by the plugin) what was handed out must still match it.
        //   'field disp clear': disp is not zeroed at the top of RunField any more. The
        //     path's own write into disp is repeated over a zeroed copy (the old start).
        static int passChecks, dispChecks, pubChecks;
        int ckTick, ckPassFrame;
        bool ckPassDue, ckDispDue, ckPassPending, ckPubDue;
        Vector3[] ckV, ckN, ckD, ckPreV, ckPreN;

        void PassCheckBegin()
        {
            ckPassDue = false;
            int nv = upVerts.Length;
            if (ckV == null || ckV.Length != nv) { ckV = new Vector3[nv]; ckN = new Vector3[nv]; }
            // the copies the old path staged into bakedVerts/bakedNormals
            System.Array.Copy(upVerts, ckV, nv);
            System.Array.Copy(upNormals, ckN, nv);
            ckPassPending = true;
            ckPassFrame = Time.frameCount;
        }

        // After the clothes pass: the old OutVerts/OutNormals (the staged copies) against
        // what this frame actually handed out.
        public void PassCheckEnd()
        {
            if (!ckPassPending) return;
            ckPassPending = false;
            if (ckPassFrame != Time.frameCount) return;   // the frame was cut short
            if (passChecks >= 8) { ckV = null; ckN = null; return; }   // another mesh took the last one
            Vector3[] ov = OutVerts, on = OutNormals;
            if (ov == null || on == null || ov.Length != ckV.Length || on.Length != ckN.Length) return;
            passChecks++;
            float largest = 0f;
            int bad = 0;
            for (int i = 0; i < ckV.Length; i++)
            {
                bool d = CkDiff(ckV[i].x, ov[i].x, ref largest) | CkDiff(ckV[i].y, ov[i].y, ref largest) | CkDiff(ckV[i].z, ov[i].z, ref largest)
                       | CkDiff(ckN[i].x, on[i].x, ref largest) | CkDiff(ckN[i].y, on[i].y, ref largest) | CkDiff(ckN[i].z, on[i].z, ref largest);
                if (d) bad++;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field pass-through': " + bad + " of " + ckV.Length
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            if (passChecks >= 8) { ckV = null; ckN = null; }   // no more checks: drop the copies
        }

        // The removed clear, on a copy: zero, then the write the frame's path made into
        // disp (src copied in, or with src null SolveAll's own clear plus every projected
        // region's share), compared with disp as this frame left it.
        void DispCheck(Vector3[] src)
        {
            ckDispDue = false;
            if (dispChecks >= 8) { ckD = null; return; }   // another mesh took the last one
            int nd = disp.Length;
            if (ckD == null || ckD.Length != nd) ckD = new Vector3[nd];
            DispStartRef(ckD);
            if (src != null) System.Array.Copy(src, ckD, nd);
            else
            {
                System.Array.Clear(ckD, 0, nd);
                for (int i = 0; i < solvers.Count; i++)
                    if (solvers[i].projected && solvers[i].cage != null) solvers[i].cage.Project(ckD);
            }
            dispChecks++;
            float largest = 0f;
            int bad = 0;
            for (int i = 0; i < nd; i++)
            {
                bool d = CkDiff(ckD[i].x, disp[i].x, ref largest) | CkDiff(ckD[i].y, disp[i].y, ref largest) | CkDiff(ckD[i].z, disp[i].z, ref largest);
                if (d) bad++;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field disp clear': " + bad + " of " + nd
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            if (dispChecks >= 8) ckD = null;
        }

        // ---- the verts the field can move ----

        // every region's projection targets, handed to DispTouch (it rebuilds only on a change)
        // A region whose Field Mix is 0 (or that has no sources) is not solved, so it neither
        // writes the displacement nor reads the body: it is left out of both sets until it is
        // live again, and the first frames after that run the whole-array loops (see DispTouch).
        // Same test as the solve's old one, read once here so both agree for the whole frame.
        static bool RegionIsLive(RegionSolver r)
        {
            return r.cage != null && r.tuned != null && !(r.tuned.sfxMix <= 0f)
                && r.registry != null && r.registry.Count != 0;
        }

        void RefreshTouch()
        {
            int n = solvers.Count;
            if (touchSrc.Length < n) touchSrc = new int[n][];
            if (bindSrc.Length < n) bindSrc = new int[n][];
            for (int i = 0; i < n; i++)
            {
                RegionSolver r = solvers[i];
                r.live = RegionIsLive(r);
                touchSrc[i] = r.live ? r.cage.ProjVerts : null;
                bindSrc[i] = r.live ? r.cage.BindVerts : null;
            }
            touch.Refresh(touchSrc, n, bakedVerts.Length);
            gather.Refresh(bindSrc, n, bakedVerts.Length);
        }

        // 'field publish': the body as it was handed over plus disp over ALL of it (the add as
        // it always was), against what the sparse add left in bakedVerts. The copy of the
        // handed-over body is taken just before the add.
        // Only marks the frame: the copies are made in ApplyDisp, so a frame that never gets
        // there (asleep, idle) costs nothing while the check waits for one that does.
        void PubCheckBegin()
        {
            ckPubDue = true;
            ckPubFrame = Time.frameCount;
        }
        int ckPubFrame;

        void PubCheck(float js)
        {
            ckPubDue = false;
            if (pubChecks >= 8) { ckPreV = null; ckPreN = null; return; }   // another mesh took the last one
            if (ckPubFrame != Time.frameCount) return;
            pubChecks++;
            int nv = bakedVerts.Length;
            float largest = 0f;
            int bad = 0;
            for (int i = 0; i < nv; i++)
            {
                Vector3 want = js != 1f ? ckPreV[i] + disp[i] * js : ckPreV[i] + disp[i];
                Vector3 got = bakedVerts[i], wn = ckPreN[i], gn = nrmIn[i];
                bool d = CkDiff(want.x, got.x, ref largest) | CkDiff(want.y, got.y, ref largest) | CkDiff(want.z, got.z, ref largest)
                       | CkDiff(wn.x, gn.x, ref largest) | CkDiff(wn.y, gn.y, ref largest) | CkDiff(wn.z, gn.z, ref largest);
                if (d) bad++;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field publish': " + bad + " of " + nv
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            if (pubChecks >= 8) { ckPreV = null; ckPreN = null; }
        }

        // 'field snapshot': the worker's copy of the body is filled only at the bind verts. Here
        // a private copy that starts as all NaN gets the same gather, and every cage is
        // interpolated from it and from the whole body (RemeshCage.InterpBakedRef, the plain
        // loop): a vert read from outside the gathered set would come out NaN and differ.
        static int snapChecks;
        bool ckSnapDue;
        Vector3[] ckWb, ckWn;

        void SnapCheck()
        {
            ckSnapDue = false;
            if (snapChecks >= 8) return;   // another mesh took the last one
            snapChecks++;
            int nv = bakedVerts.Length;
            if (ckWb == null || ckWb.Length != nv) { ckWb = new Vector3[nv]; ckWn = new Vector3[nv]; }
            Vector3 nan = new Vector3(float.NaN, float.NaN, float.NaN);
            for (int i = 0; i < nv; i++) { ckWb[i] = nan; ckWn[i] = nan; }
            gather.Copy(bakedVerts, ckWb, nrmIn, ckWn);
            float largest = 0f;
            int bad = 0, all = 0;
            for (int si = 0; si < solvers.Count; si++)
            {
                SoftBodySuite.Jello.RemeshCage c = solvers[si].cage;
                // a region that is not solved reads nothing: its bind verts are not in the copy
                if (c == null || c.simBaked == null || !solvers[si].live) continue;
                int n = c.simBaked.Length;
                Vector3[] a = new Vector3[n], b = new Vector3[n], a2 = new Vector3[n], b2 = new Vector3[n];
                c.InterpBakedRef(bakedVerts, nrmIn, a, b);
                c.InterpBakedRef(ckWb, ckWn, a2, b2);
                for (int i = 0; i < n; i++)
                {
                    bool d = CkDiff(a[i].x, a2[i].x, ref largest) | CkDiff(a[i].y, a2[i].y, ref largest) | CkDiff(a[i].z, a2[i].z, ref largest)
                           | CkDiff(b[i].x, b2[i].x, ref largest) | CkDiff(b[i].y, b2[i].y, ref largest) | CkDiff(b[i].z, b2[i].z, ref largest);
                    if (d) bad++;
                }
                all += n;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field snapshot': " + bad + " of " + all
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            if (snapChecks >= 8) { ckWb = null; ckWn = null; }
        }

        // 'field bounds': the box set on the mesh against every published vert (all inside)
        // and against what Mesh.RecalculateBounds gives for the same mesh (centre and extents
        // within 1e-5 m). The mesh keeps the box it was given.
        static int boxChecks;
        bool ckBoxDue;

        void BoxCheck()
        {
            ckBoxDue = false;
            if (boxChecks >= 8) return;   // another mesh took the last one
            boxChecks++;
            Bounds mine = display.bounds;
            Vector3 lo = mine.min, hi = mine.max;
            const float tol = 1e-5f;
            float largest = 0f;
            int bad = 0;
            Vector3[] v = bakedVerts;
            for (int i = 0; i < v.Length; i++)
            {
                Vector3 p = v[i];
                float o = Mathf.Max(Mathf.Max(lo.x - p.x, p.x - hi.x), Mathf.Max(Mathf.Max(lo.y - p.y, p.y - hi.y), Mathf.Max(lo.z - p.z, p.z - hi.z)));
                if (o > tol) { bad++; if (o > largest) largest = o; }
            }
            display.RecalculateBounds();
            Bounds unity = display.bounds;
            display.bounds = mine;
            Vector3 dc = mine.center - unity.center, de = mine.extents - unity.extents;
            float[] d = { dc.x, dc.y, dc.z, de.x, de.y, de.z };
            for (int k = 0; k < 6; k++)
            {
                float a = Mathf.Abs(d[k]);
                if (a > tol) { bad++; if (a > largest) largest = a; }
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field bounds': " + bad + " of " + (v.Length + 6)
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        // 'field solve clear': the solve now zeroes only the verts that can hold a displacement
        // (DispTouch.idx) when the array is known to be zero everywhere else. On a copy of the
        // array as the solve is about to find it, the sparse clear is run and the whole copy must
        // be zero, which is what the old whole-array clear left. With the whole-array loops on
        // (idx null) there is nothing to compare, and the check waits for a frame with the sparse one.
        static int clrChecks;
        bool ckClrDue;
        Vector3[] ckClr;

        void ClearCheck(Vector3[] target, int[] idx)
        {
            if (idx == null) return;
            ckClrDue = false;
            if (clrChecks >= 8) { ckClr = null; return; }   // another mesh took the last one
            clrChecks++;
            int nd = target.Length;
            if (ckClr == null || ckClr.Length != nd) ckClr = new Vector3[nd];
            System.Array.Copy(target, ckClr, nd);
            ClearSparse(ckClr, idx);
            float largest = 0f;
            int bad = 0;
            for (int i = 0; i < nd; i++)
            {
                Vector3 v = ckClr[i];
                bool d = CkDiff(0f, v.x, ref largest) | CkDiff(0f, v.y, ref largest) | CkDiff(0f, v.z, ref largest);
                if (d) bad++;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field solve clear': " + bad + " of " + nd
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            if (clrChecks >= 8) ckClr = null;
        }

        // 'field sum': the limiter and the (contact + wave + guard) * mix sum, per component,
        // against the Vector3 operator version on copies of the same three buckets. The solve
        // may be on the worker, so the line is handed to the main thread (FlushPendingCheck).
        static int sumChecks;
        string pendingCk;
        Vector3[] ckSumC, ckSumW, ckSumG, ckSumD;

        Vector3[] SumCheckBegin(RegionSolver s)
        {
            int n = s.field.n;
            if (ckSumC == null || ckSumC.Length != n)
            { ckSumC = new Vector3[n]; ckSumW = new Vector3[n]; ckSumG = new Vector3[n]; ckSumD = new Vector3[n]; }
            System.Array.Copy(s.field.dispContact, ckSumC, n);
            System.Array.Copy(s.field.dispWave, ckSumW, n);
            System.Array.Copy(s.field.dispGuard, ckSumG, n);
            return ckSumC;
        }

        void SumCheckEnd(RegionSolver s, Vector3[] ckC, Vector3[] sd, float cap, float mix)
        {
            int n = s.field.n;
            sumChecks++;
            SumDispRef(ckC, ckSumW, ckSumG, ckSumD, n, cap, mix);
            float largest = 0f;
            int bad = 0;
            for (int i = 0; i < n; i++)
            {
                Vector3 a = ckSumD[i], b = sd[i], c = ckC[i], d = s.field.dispContact[i];
                bool x = CkDiff(a.x, b.x, ref largest) | CkDiff(a.y, b.y, ref largest) | CkDiff(a.z, b.z, ref largest)
                       | CkDiff(c.x, d.x, ref largest) | CkDiff(c.y, d.y, ref largest) | CkDiff(c.z, d.z, ref largest);
                if (x) bad++;
            }
            pendingCk = "[SoftBody] pass2 check 'field sum': " + bad + " of " + n
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
            if (sumChecks >= 8) { ckSumC = null; ckSumW = null; ckSumG = null; ckSumD = null; }
        }

        void FlushPendingCheck()
        {
            if (pendingCk == null) return;
            string m = System.Threading.Interlocked.Exchange(ref pendingCk, null);
            if (m == null) return;
            SoftBodySuite.Field.FieldDiag.Check(m);
        }

        // 'field cloud bounds': the sphere the mesh colliders are culled against, per component,
        // against the Vector3 operator version.
        static int bndChecks;
        bool ckBndDue;

        void BoundsCheck(Vector4 got)
        {
            ckBndDue = false;
            if (bndChecks >= 8) return;   // another mesh took the last one
            bndChecks++;
            Vector4 want = RegionSphereRef(bakedVerts, sampleIdx);
            float largest = 0f;
            bool d = CkDiff(want.x, got.x, ref largest) | CkDiff(want.y, got.y, ref largest)
                   | CkDiff(want.z, got.z, ref largest) | CkDiff(want.w, got.w, ref largest);
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'field cloud bounds': " + (d ? 1 : 0) + " of 1"
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        // what RunField used to do to disp before anything else
        static void DispStartRef(Vector3[] d)
        {
            System.Array.Clear(d, 0, d.Length);
        }

        static bool CkDiff(float a, float b, ref float largest)
        {
            if (a == b || (float.IsNaN(a) && float.IsNaN(b))) return false;
            float d = Mathf.Abs(a - b);
            if (d > largest || float.IsNaN(d)) largest = d;
            return true;
        }
    }
}
