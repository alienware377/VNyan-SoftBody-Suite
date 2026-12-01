using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    // the suite's shared types, seen under the names this file was written against
    using SquishMesh = SoftBodySuite.SuiteMesh;
    using SquishConfig = SoftBodySuite.SuiteConfig;
    using SquishSettings = SoftBodySuite.SuiteSettings;
    using SquishRegion = SoftBodySuite.JelloRegion;

    // Live deformable copy of a SkinnedMeshRenderer.
    //
    // Every frame: bake the skinned mesh (pose + blendshapes included), add each
    // region's simulated displacement, push the result into a plain MeshRenderer copy
    // that uses the original materials (Poiyomi etc. untouched). The original renderer
    // is hidden while the proxy is live and restored when it isn't. Because the bake
    // happens after animation/tracking, this works on any rig, however messy.
    public partial class MeshProxy
    {
        public SkinnedMeshRenderer smr;
        public SquishMesh cfg;
        public readonly List<SquishSim> sims = new List<SquishSim>();

        // ---- in-suite chain ----
        // The stage before this one hands its arrays straight over. The old build passed
        // the body between plugins by writing a hidden mesh and reading it back with
        // GetVertices, which cost a copy each way and put the stages a frame apart.
        public Vector3[] upVerts, upNormals;
        // What the stage before us added this frame (wobble's jiggle). The clothes must be
        // attached against the body without it: see cageClean.
        public Vector3[] upDisp;
        // The cage surface of the clean, un-wobbled body. The clothes take their resting fit
        // from this, never from the wobbling surface, or whatever swing the body happened to
        // be in at attach time gets saved as the garment's normal shape.
        Vector3[] cageClean;

        // what the next stage (and, at the very end, the cloth pass) reads
        public Vector3[] OutVerts { get { return bakedVerts; } }
        public Vector3[] OutNormals { get { return bakedNormals; } }
        // this stage's own offset this frame (zeros with the sim off), for the look probe
        public Vector3[] Disp { get { return disp; } }
        public Vector3[] BaseVerts { get { return bakedVerts; } }

        // only the last stage that actually runs should be on screen
        public void SetVisible(bool v)
        {
            // coming back on screen: the hidden frames were not uploaded, so push this one now
            // or one stale frame would flash
            if (v && mr != null && !mr.enabled && display != null && framedOnce && bakedVerts != null)
            {
                display.SetVertices(bakedVerts);
                if (bakedNormals != null) display.SetNormals(bakedNormals);
            }
            if (mr != null && mr.enabled != v) mr.enabled = v;
        }

        GameObject go;
        MeshFilter mf;
        MeshRenderer mr;
        Mesh baked;                 // re-baked every frame
        Mesh display;               // what we render (topology copied once)

        Vector3[] bakedVerts;       // ownVerts, or the stage before us's array, read in place
        Vector3[] ownVerts;         // this stage's own buffer (the body pass and the unchained bake write here)
        Vector3[] bakedNormals;     // ownNormals, or the stage before us's array, read in place
        Vector3[] ownNormals;       // this stage's own buffer (the unchained bake writes here)
        Vector3[] disp;             // per-vertex displacement accumulator
        readonly List<Vector3> scratch = new List<Vector3>();

        // Chaining with Wobble Studio: if that plugin already deforms this mesh, read its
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
        public static Material overlayMatOverride;
        public static SquishSettings settingsRef;   // plugin-global settings (remesh cage options)
        public static SquishConfig configRef;       // full config (follower exclusion checks)
        public RemeshCage cage; public SquishSim cageSim; public SquishRegion cageSrc;
        SquishRegion[] cageSrcs, cageRegs;            // cage, several regions: [0] = cageSrc / cageSim.cfg
        public static bool perRegionCage = true;      // false = one set of numbers for the whole cage (A/B)

        // ----- cage followers: other meshes (clothing etc.) driven by this mesh's cage -----
        // One shared sim: each follower vert binds to its normal-gated nearest cage tri at
        // rest and replays the same smoothed cage displacement field every frame, so the
        // clothing moves with the body instead of running its own diverging sim (no clipping).
        class Follower
        {
            public SkinnedMeshRenderer smr;
            public SkinCheck skinCheck;         // does Unity skin smr (see ProxyScale)
            public GameObject go; public MeshFilter mf; public MeshRenderer mr;
            public Mesh baked, display;
            public Vector3[] verts;
            public bool boundsSet;
            public bool whole;                  // bound to the whole body surface vs the region cage
            // driven weld groups (UV-seam duplicates merged: per-render smoothing would tear)
            public int[] gRep;                  // group -> representative render vert
            public int[] gMemStart, gMem;       // CSR: members (render verts) per group
            public int[] gA, gB, gC;            // bound tri verts: cage indices, or source render indices (whole)
            public float[] gwA, gwB, gwC, gFall;
            public Vector3[] gOff;              // rest offset in the bound tri's local frame (wrap bind)
            public Vector3[] gOffRest;          // ...and as a plain vector, for long-lever damping
            public int[][] gAdj;                // adjacency among driven groups
            public float[] gSeam;               // metric distance to the driven-area boundary
            public int[] gBand;                 // groups sorted by gSeam (active band = prefix)
            public Vector3[] gDisp, gDisp2;     // per-frame scratch
            public Vector3[] gNrm;              // per-frame bound-tri normal (anti-clip enforcement)
            public float[] gProt;               // per-frame protected outward component (anti-clip floor)
            public float[] gDnRaw;              // full-wrap normal component (clearance reference)
            public bool[] gIsFill;              // valley-gap groups: no binding, diffused from neighbors
            public bool hasFill;
            public int fillStart;               // fill groups are exactly [fillStart, G)
            // ---- wrap: each bound triangle once per frame (see WrapAllTri), null = per group ----
            public int[] tA, tB, tC;            // unique bound triangles (same vertex order as gA/gB/gC)
            public int[] gTri;                  // group -> its triangle (-1 = fill)
            public float[] tF;                  // per frame, WT floats per triangle
            public bool[] tDeg;                 // per frame: degenerate triangle
            public float[] gTl, gWClip;         // bind constants: rotate weight, anti-clip floor weight
            // ---- names checked every frame, built once at bind ----
            public string nameC;
            public string[] proxyNames;
            // ---- self-check scratch (allocated on the first check) ----
            public Vector3[] ckG, ckV; public Quaternion[] ckQ;
            // ---- FOLLOW DIAGNOSTICS (see FollowDiag* below) ----
            public int[] dEdgeA, dEdgeB;        // unique render-vert edges, one per welded pair
            public int[] dState;                // per render vert: FD_* state code
            public int[] dBone;                 // per render vert: dominant bone index into dBoneNames
            public string[] dBoneNames;
            public Vector3[] skin;              // this frame's plain skinned verts, before we move them
            public Vector3[] dCp, dN;           // per group: bound surface point + outward normal (src space)
            public bool[] dOk;
            public float dT; public int dFrames;
            public float dMaxDisp, dMaxStretch, dMinClear; public int dOver20, dStretch2, dClip;
            public int dWorstA = -1, dWorstB = -1; public float dWorstDispA, dWorstDispB;
            // ---- floating islands, moved rigidly (see RigidIslands) ----
            public int[] gIsl;                  // per group: island id, -1 = not rigid
            public int islN;
            public Quaternion[] islQ;           // last frame's fit, warm start
            public int[][] islMem;              // per island: its groups, ascending (built with gIsl)
            public int[][] islBin;              // islands packed into bins, heaviest bin first (see IslandBins)
            // ---- seam and smoothing constants: 1/n and 0.5/n per group (n = its neighbours),
            // and the seam band's weights for the seam range they were made for ----
            public float[] gInv1, gInvH;
            public float[] bwC; public float srangeC; public int activeC;
            public Vector3[] ck3A, ck3B; public Quaternion[] ck3Q;   // pass3 self-check scratch
            public FollowJob fj;                // the chain as pool stages (see FusedPrep)
            public FollowCk ck4;                // pass4 self-check scratch
            // ---- baked early this frame (while jell-o's solve runs on a worker) ----
            public readonly List<Vector3> nrm = new List<Vector3>();
            public bool haveN;
            public Matrix4x4 frameM;
            public int bakedFrame = -1;
            // fast-wrap self-check scratch (allocated on the first check)
            public Vector3[] ckD, ckN, ckD2, ckN2; public float[] ckP, ckR, ckP2, ckR2; public bool ckLogged;
            public bool allRigid;               // every bound group is in a rigid island (a bow)
            // ---- skin guard: final push-out against the body on screen (see ApplySkinGuard) ----
            public int[] kRep;                  // watched weld group -> representative render vert
            public int[] kMemStart, kMem;       // CSR: members (render verts) per watched group
            public int[] kTA, kTB, kTC;         // body render triangle under the group at bind
            public Vector3[] kBar;              // barycentric point on it
            public float[] kSign, kRest;        // winding fix so the normal points out; rest gap (m)
            public bool[] kFix;                 // sunk into the skin on the model itself: guarded even at rest
            public bool kAnyFix;                // any kFix group at all
            public int[][] kAdj;                // adjacency among watched groups
            public float[][] kAdjLen;           // ...and the rest length of each of those edges
            public MinHeap kHeap;               // cone-spread sweep, reused every frame
            public Vector3[] kCorr, kCorr2, kNl, kNs; public float[] kNeed;   // per-frame scratch
            public int[] kSeed;                 // per frame: the pushed group a spread push came from
            public int kWatched;                // groups that can push (the rest only carry the falloff)
            public int dGuardHits, dGuardDeep; public float dGuardMax;
            public int dTear; public float dTearMax;   // edges grown by more than 5 mm (absolute, not a ratio)
            public int dTearA = -1, dTearB = -1; public float dTearDispA, dTearDispB;
            public float[] dGuardV;              // per render vert: the guard's push this frame (diag only)
            public bool kFound;                  // the find step already ran in this frame's pool job
            public Vector3[] kFin; public Matrix4x4 kMi; public float kGap;   // the find step's inputs this frame
            public System.Action<int, int> kFind;   // the find step as a loop body, made once
            public System.Action<int, int, int> kSpread;   // the rounding passes of the guard, made once
            public TightData tf;                // tight fit (see TightFit.cs), null when off
        }
        readonly List<Follower> followers = new List<Follower>();
        FitProbe fit;                  // fit ruler (see FitProbe.cs), null unless softfleshfield.fit.on exists
        readonly List<SkinnedMeshRenderer> folQueue = new List<SkinnedMeshRenderer>();  // bind 1/frame
        RemeshCage folCage;            // cage the current followers/queue were built against
        bool folGenActive;             // a follower generation exists (whole mode has no cage)
        bool folLastWhole;
        int folLastBoneFilter, folLastFillMax, folLastAnchor;
        float folLastRange, folRangeT, folRetryT;
        readonly List<SkinnedMeshRenderer> folFailed = new List<SkinnedMeshRenderer>();
        // meshes no bone of which skins the paint (hair, face...): slow retry only
        readonly List<SkinnedMeshRenderer> folDead = new List<SkinnedMeshRenderer>();
        // failed binds back off: each miss in a row doubles the wait (5, 10, 20, 40, then
        // every 60 s). Every try is a ~20 ms main-thread hitch, and a garment that missed
        // several times in a row is rarely about to fit on the next one.
        readonly Dictionary<SkinnedMeshRenderer, int> folMisses = new Dictionary<SkinnedMeshRenderer, int>();
        readonly Dictionary<SkinnedMeshRenderer, float> folNextTry = new Dictionary<SkinnedMeshRenderer, float>();
        // garments that could not be followed for a reason that can change (switched off or
        // hidden, another studio driving it, briefly claimed, mesh swapped): looked at once a
        // second and queued again as soon as they can be followed. Before this, an outfit piece
        // toggled off and back on stayed unfollowed until the next follower generation.
        readonly List<SkinnedMeshRenderer> folParked = new List<SkinnedMeshRenderer>();
        float folParkT;
        // The garment list was edited (null = every garment). A garment that failed to bind keeps a
        // back-off of up to a minute, or sits in the dead list; switching it Off and Both again
        // has to clear that, or it looks as if the choice did nothing.
        public static void NudgeFollow(string meshName) { nudgeMesh = meshName; nudgeSerial++; }
        static string nudgeMesh;
        static int nudgeSerial;
        int nudgeSeen;

        void ApplyNudge()
        {
            if (nudgeSeen == nudgeSerial) return;
            nudgeSeen = nudgeSerial;
            string only = nudgeMesh;
            for (int i = folDead.Count - 1; i >= 0; i--)
            {
                SkinnedMeshRenderer d = folDead[i];
                if (d != null && (only == null || d.name == only)) { folFailed.Add(d); folDead.RemoveAt(i); }
            }
            if (only == null) { folMisses.Clear(); folNextTry.Clear(); }
            else
                for (int i = 0; i < folFailed.Count; i++)
                    if (folFailed[i] != null && folFailed[i].name == only) { folMisses.Remove(folFailed[i]); folNextTry.Remove(folFailed[i]); }
            folParkT = 1.01f;   // look at the parked garments and the failed ones on the next frame
            folRetryT = 1.01f;
        }
        float folDeadT;
        int lastFleshCand;   // set by FleshBoneGate: groups that had a flesh bone at all
        // bind-generation search structures: a current-pose grid (rest-space search mis-bound
        // verts and froze pose error into the fit)
        RemeshCage.TriGrid bindGrid;
        Vector3[] bindPts;             // positions the grid indexes (refreshed in place per bind call)
        int[] bindTris;                // triangle array the grid's results index into
        // skin guard: a grid over the clean body render mesh, rebuilt when a garment binds
        // more than 2 s after the last build (the pose has moved by then)
        RemeshCage.TriGrid guardGrid; Vector3[] guardPts; int[] guardTris; float guardGridT = -999f;
        Vector3[] guardFin;            // this frame's finished body (what is on screen), or null
        bool guardPassThrough;         // ...and it is our own output, bit for bit (field pass-through)
        const float GUARD_WELD = 0.001f;    // garment verts closer than this share ONE guard group (seam slivers)
        const float GUARD_DEEP = 0.08f;     // deeper than this = the wrong surface: leave it alone
                                            // (was 0.12; real flesh motion here peaks near 80 mm)
        const int GUARD_SPREAD = 2;         // light rounding passes after the cone spread
        float folLastGuardReach, folLastGuardSunk;
        const float GUARD_LIFT = 0.002f;    // where sunk cloth is lifted to: just above the skin
        Vector3[] cageOut, cageHeld, cagePrev, cageRaw, cagePreBoost;   // follower-side field mirror
        bool cageHeldValid;

        // orthonormal frame of a triangle (for wrap offsets); false = degenerate
        static bool TriFrame(Vector3 A, Vector3 B, Vector3 C, out Vector3 e1, out Vector3 e2, out Vector3 n)
        {
            e1 = B - A; float m1 = e1.magnitude;
            Vector3 ac = C - A;
            n = Vector3.Cross(e1, ac); float mn = n.magnitude;
            if (m1 < 1e-9f || mn < 1e-12f) { e1 = Vector3.right; e2 = Vector3.up; n = Vector3.forward; return false; }
            e1 /= m1; n /= mn; e2 = Vector3.Cross(n, e1);
            return true;
        }

        // pending-destroy corpses are inactive: same hazard ProxyAlive guards against
        static bool FollowClaimAlive(SkinnedMeshRenderer r)
        {
            Transform t = r.transform.Find(r.name + "_JelloFollow");
            return t != null && t.gameObject.activeSelf;
        }

        // is this mesh already rendered/driven by any studio's proxy (incl. another Jello)?
        static bool OtherStudioProxyAlive(SkinnedMeshRenderer r)
        {
            for (int i = 0; i < ProxySfx.Length; i++)
            {
                Transform t = r.transform.Find(r.name + ProxySfx[i]);
                if (t != null && t.gameObject.activeSelf) return true;
            }
            return false;
        }
        static readonly string[] ProxySfx = { "_WobbleProxy", "_SoftBodyProxy", "_SquishProxy", "_JelloProxy" };

        // the same check with the proxy names built once at bind (a followed garment is
        // checked every frame, and building the names was 4 strings and an array each time)
        static bool OtherStudioProxyAlive(SkinnedMeshRenderer r, string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                Transform t = r.transform.Find(names[i]);
                if (t != null && t.gameObject.activeSelf) return true;
            }
            return false;
        }

        static string[] ProxyNames(string meshName)
        {
            string[] s = new string[ProxySfx.Length];
            for (int i = 0; i < s.Length; i++) s[i] = meshName + ProxySfx[i];
            return s;
        }
        Mesh cageMesh; Mesh cageVizMesh; GameObject cageVizGo;
        RemeshCage cageVizCage; Material[] cageVizMats;
        // the "Show / hide sim cage" button: every proxy reads this each frame, so the view
        // follows a rebind, a rebuilt cage or a new avatar without anyone re-creating it
        public static bool showCage;
        const float CAGE_VIZ_LIFT = 0.003f;
        public bool CageBuilding { get { return cageBuilding != null; } }
        public int CagePoints { get { return cage != null ? cage.SimVertCount : 0; } }
        public bool CageShown { get { return cageVizGo != null; } }
        // async cage build: remeshing runs on a worker thread so VNyan never freezes
        RemeshCage cageBuilding; int cageToken;
        System.Diagnostics.Stopwatch cageSw;
        GameObject avatarRef; Animator animRef;
        public bool overlayOn;
        public int overlayMode;      // 0 = paint weights, 1 = sharpness heatmap (jaggedness)
        int[] sharpTris; Vector3[] faceNorm; int[] vFaceOff, vFaceIdx; float[] sharpVal;
        public float overlayOpacity = 0.75f;

        public bool Alive { get { return smr != null && go != null; } }
        public int VertexCount { get { return bakedVerts != null ? bakedVerts.Length : 0; } }
        public Vector3[] BakedVerts { get { return bakedVerts; } }
        public Transform Root { get { return go != null ? go.transform : null; } }

        // keeps the body proxy at the inverse of the renderer's world scale (see ProxyScale)
        // every frame, so a scale change after attach is followed; the followers do the same
        // in BakeFollower
        bool scaleLogged;
        readonly SkinCheck skin = new SkinCheck();   // does Unity skin smr (see ProxyScale)
        public void SyncScale()
        {
            if (go == null || smr == null) return;
            Vector3 ls = smr.transform.lossyScale;
            if (!ProxyScale.Sync(go.transform, ProxyScale.BakeScale(smr, ls, skin)) || scaleLogged) return;
            scaleLogged = true;
            Debug.Log("[Jello] '" + smr.name + "' scale changed after attach: lossyScale=" + ls.ToString("0.###"));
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
            ownVerts = bakedVerts;
            bakedNormals = new Vector3[n];
            ownNormals = bakedNormals;
            disp = new Vector3[n];
            BuildWeldMap();

            go = new GameObject(smr.name + "_JelloProxy");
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
            FindWobbleProxy();

            // one-shot diagnostics: scale/space mismatches show up here in the log
            Debug.Log("[Jello] attach '" + smr.name + "' verts=" + n
                + " lossyScale=" + smr.transform.lossyScale.ToString("0.###")
                + " bakeBounds=" + baked.bounds.size.ToString("0.###")
                + " smrLocalBounds=" + smr.localBounds.size.ToString("0.###"));
            ProxyScale.CheckBounds("[Jello]", smr, baked.bounds, go.transform, skin);

            // build sims
            BuildSims(avatar, anim);
            ResolveColliderMeshes(avatar);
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

        HashSet<int> cachedSelfExclude;

        public void ResolveColliderMeshes(GameObject avatar)
        {
            colMeshSmr.Clear(); colMeshCloud.Clear(); allColSmrs = null; cachedSelfExclude = null;
            if (avatar == null || cfg == null) return;
            SkinnedMeshRenderer[] rends = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int r = 0; r < cfg.regions.Count; r++)
                for (int c = 0; c < cfg.regions[r].jello.colliders.Count; c++)
                {
                    string nm = cfg.regions[r].jello.colliders[c].mesh;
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

        // Reduce every referenced collider mesh once to auto-fitted bone capsules (see
        // MeshColliderCloud): no per-frame baking. When the collider is the region's own
        // mesh, painted vertices are excluded so the region doesn't collide with itself:
        // hands (same mesh) still squish the chest.
        void UpdateColliderClouds()
        {
            if (colMeshSmr.Count == 0) return;
            if (colBakeScratch == null) { colBakeScratch = new Mesh(); colBakeScratch.MarkDynamic(); }
            Transform tr = go.transform;

            // bounding spheres of the painted regions (proxy-local): only discs near these
            // stay active, so far-away body parts cost nothing
            List<Vector4> regBounds = RegionBounds();
            if ((jcDue & (1 << JC_BOUNDS)) != 0 && JcTake(JC_BOUNDS)) RegionBoundsCheck(regBounds);
            if ((j3Due & (1 << J3_BOUNDS)) != 0 && J3Take(J3_BOUNDS)) BoundsCheck3(regBounds);

            // the self-collision exclude set depends only on the paint, and was rebuilt
            // (9k hash inserts) every frame; it is cleared with the collider set on rebuild
            HashSet<int> selfExclude = cachedSelfExclude;
            foreach (KeyValuePair<string, SkinnedMeshRenderer> kv in colMeshSmr)
            {
                SkinnedMeshRenderer csmr = kv.Value;
                bool all = kv.Key == "*";
                if (csmr == null && !all) continue;
                bool self = all || ReferenceEquals(csmr, smr);
                if (self && selfExclude == null)
                {
                    selfExclude = new HashSet<int>();
                    for (int r = 0; r < cfg.regions.Count; r++)
                        for (int v = 0; v < cfg.regions[r].jello.vertIndex.Count; v++)
                            if (cfg.regions[r].jello.weight[v] > 0.15f) selfExclude.Add(cfg.regions[r].jello.vertIndex[v]);
                    cachedSelfExclude = selfExclude;
                }

                MeshColliderCloud cloud;
                if (!colMeshCloud.TryGetValue(kv.Key, out cloud)) { cloud = new MeshColliderCloud(); colMeshCloud[kv.Key] = cloud; }

                // skin gap: use the largest radius any collider entry asked for on this mesh
                float rad = 0.015f;
                for (int r = 0; r < cfg.regions.Count; r++)
                    for (int c = 0; c < cfg.regions[r].jello.colliders.Count; c++)
                        if (cfg.regions[r].jello.colliders[c].mesh == kv.Key && cfg.regions[r].jello.colliders[c].radius > rad)
                            rad = cfg.regions[r].jello.colliders[c].radius;
                cloud.radius = rad;

                int excluded = self && selfExclude != null ? selfExclude.Count : 0;
                if (!cloud.HasBuild(excluded))
                {
                    List<Vector3> regionWorld = new List<Vector3>();
                    for (int r = 0; r < cfg.regions.Count; r++)
                    {
                        SquishRegion reg = cfg.regions[r].jello;
                        for (int v = 0; v < reg.vertIndex.Count; v++)
                        {
                            int vi = reg.vertIndex[v];
                            if (vi < bakedVerts.Length && reg.weight[v] > 0.15f)
                                regionWorld.Add(tr.TransformPoint(bakedVerts[vi]));
                        }
                    }
                    if (all) cloud.BuildFromSkinMulti(allColSmrs, smr, selfExclude, regionWorld);
                    else cloud.BuildFromSkin(csmr, self ? selfExclude : null, regionWorld);
                    Debug.Log("[Jello] built " + (all ? "(all meshes)" : kv.Key) + " capsule colliders");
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

        // One walk of each region's paint list per frame (the paint can change between any two
        // frames, so nothing is kept): the verts it takes go into a plain index array for the
        // radius pass, and the sums are per component with every Vector3 operator result as a
        // float, so the spheres are the same numbers as RegionBoundsRef. The list is reused
        // (UpdateFrame only reads it). Each paint list is read through one CopyTo per list
        // rather than an indexer call per entry (Mono does not inline List's getter).
        readonly List<Vector4> regBoundsBuf = new List<Vector4>();
        int[] regBoundsIdx = new int[0];
        int[] rbIx = new int[0]; float[] rbW = new float[0];

        List<Vector4> RegionBounds()
        {
            List<Vector4> regBounds = regBoundsBuf;
            regBounds.Clear();
            Vector3[] bv = bakedVerts;
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishRegion reg = cfg.regions[r].jello;
                if (!reg.enabled || reg.vertIndex.Count == 0) continue;
                List<int> vix = reg.vertIndex; List<float> wt = reg.weight;
                int nv = vix.Count;
                if (regBoundsIdx.Length < nv) regBoundsIdx = new int[nv];
                int[] idx = regBoundsIdx;
                float cx = 0f, cy = 0f, cz = 0f; int cnt = 0;
                if (wt.Count < nv)
                {
                    // a weight list shorter than the index list: the indexer loop, so it
                    // throws (or not) exactly where it always did
                    for (int v = 0; v < nv; v++)
                    {
                        int vi = vix[v];
                        if (vi < bv.Length && wt[v] > 0.05f)
                        {
                            Vector3 p = bv[vi];
                            cx = cx + p.x; cy = cy + p.y; cz = cz + p.z;
                            idx[cnt++] = vi;
                        }
                    }
                }
                else
                {
                    if (rbIx.Length < nv) rbIx = new int[nv];
                    if (rbW.Length < nv) rbW = new float[nv];
                    int[] ix = rbIx; float[] w = rbW;
                    vix.CopyTo(0, ix, 0, nv);
                    wt.CopyTo(0, w, 0, nv);
                    for (int v = 0; v < nv; v++)
                    {
                        int vi = ix[v];
                        if (vi < bv.Length && w[v] > 0.05f)
                        {
                            Vector3 p = bv[vi];
                            cx = cx + p.x; cy = cy + p.y; cz = cz + p.z;
                            idx[cnt++] = vi;
                        }
                    }
                }
                if (cnt == 0) continue;
                float fc = cnt;
                cx = cx / fc; cy = cy / fc; cz = cz / fc;
                float rr = 0f;
                for (int k = 0; k < cnt; k++)
                {
                    Vector3 p = bv[idx[k]];
                    float dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
                    float d = dx * dx + dy * dy + dz * dz;
                    if (d > rr) rr = d;
                }
                regBounds.Add(new Vector4(cx, cy, cz, Mathf.Sqrt(rr) + 0.06f));
            }
            return regBounds;
        }

        List<Vector4> RegionBoundsRef()
        {
            List<Vector4> regBounds = new List<Vector4>();
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishRegion reg = cfg.regions[r].jello;
                if (!reg.enabled || reg.vertIndex.Count == 0) continue;
                Vector3 cen = Vector3.zero; int cnt = 0;
                for (int v = 0; v < reg.vertIndex.Count; v++)
                {
                    int vi = reg.vertIndex[v];
                    if (vi < bakedVerts.Length && reg.weight[v] > 0.05f) { cen += bakedVerts[vi]; cnt++; }
                }
                if (cnt == 0) continue;
                cen /= cnt;
                float rr = 0f;
                for (int v = 0; v < reg.vertIndex.Count; v++)
                {
                    int vi = reg.vertIndex[v];
                    if (vi < bakedVerts.Length && reg.weight[v] > 0.05f)
                    { float d = (bakedVerts[vi] - cen).sqrMagnitude; if (d > rr) rr = d; }
                }
                regBounds.Add(new Vector4(cen.x, cen.y, cen.z, Mathf.Sqrt(rr) + 0.06f));
            }
            return regBounds;
        }

        void RegionBoundsCheck(List<Vector4> got)
        {
            List<Vector4> want = RegionBoundsRef();
            int n = Mathf.Max(got.Count, want.Count);
            for (int i = 0; i < n; i++)
            {
                if (i >= got.Count || i >= want.Count) { JcCount(false, float.PositiveInfinity); continue; }
                Vector4 a = got[i], b = want[i];
                bool same = JcSame(a.x, b.x) && JcSame(a.y, b.y) && JcSame(a.z, b.z) && JcSame(a.w, b.w);
                JcCount(same, same ? 0f : Mathf.Max(Mathf.Max(JcGap(a.x, b.x), JcGap(a.y, b.y)), Mathf.Max(JcGap(a.z, b.z), JcGap(a.w, b.w))));
            }
            JcLog(JC_BOUNDS);
        }

        // the same comparison for the CopyTo reads (pass3 scheme, see J3Take)
        void BoundsCheck3(List<Vector4> got)
        {
            List<Vector4> want = RegionBoundsRef();
            int n = Mathf.Max(got.Count, want.Count);
            for (int i = 0; i < n; i++)
            {
                if (i >= got.Count || i >= want.Count) { J3Count(false, float.PositiveInfinity); continue; }
                Vector4 a = got[i], b = want[i];
                bool same = JcSame(a.x, b.x) && JcSame(a.y, b.y) && JcSame(a.z, b.z) && JcSame(a.w, b.w);
                J3Count(same, same ? 0f : Mathf.Max(Mathf.Max(JcGap(a.x, b.x), JcGap(a.y, b.y)), Mathf.Max(JcGap(a.z, b.z), JcGap(a.w, b.w))));
            }
            J3Log(J3_BOUNDS);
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
            // walk one level up: the deform bone's parent is what rotates the region around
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

        // ---------- late cloth pass (runs after the last body deformer) ----------
        // Jello sits mid-chain: Wobble/SoftBody feed its input (so their motion is already
        // in the cage), but Squish runs downstream and renders the final body. Driving the
        // cloth from here (and folding Squish's contribution onto the cage) means the
        // garments follow the whole pipeline instead of a mid-chain snapshot.
        static readonly List<Vector3> lateScratch = new List<Vector3>();

        // Set by the suite to the last stage that actually runs. Before the merge this
        // had to be found by GameObject name and read back out of a mesh; now it is just
        // the downstream stage's array.
        public System.Func<Vector3[]> finalBodySource;

        // What the stage before us added this frame. Without it the clothes only
        // ever saw the jell-o wobble and slid straight through anything wobble did.
        public System.Func<Vector3[]> upstreamExtra;
        // perf probe: the slowest follower-lifecycle frame (binds, retries) this window
        public static float bindMaxMs;
        // true when the final body this frame is our own output, unchanged (set by the plugin)
        public System.Func<bool> finalIsOwnOutput;

        Vector3[] FinalBodyVerts()
        {
            if (smr == null || bakedVerts == null) return null;
            if (finalBodySource != null)
            {
                Vector3[] fv = finalBodySource();
                return (fv != null && fv.Length == bakedVerts.Length) ? fv : null;
            }
            Transform t = smr.transform.Find(smr.name + "_SquishProxy");
            if (t == null || !t.gameObject.activeSelf) return null;
            MeshFilter mfS = t.GetComponent<MeshFilter>();
            if (mfS == null || mfS.sharedMesh == null) return null;
            if (mfS.sharedMesh.vertexCount != bakedVerts.Length) return null;
            mfS.sharedMesh.GetVertices(lateScratch);
            if (lateScratch.Count != bakedVerts.Length) return null;
            if (finalVerts == null || finalVerts.Length != bakedVerts.Length)
                finalVerts = new Vector3[bakedVerts.Length];
            lateScratch.CopyTo(finalVerts);
            return finalVerts;
        }

        // Clothes cost probe: each step summed over all garments, marked once a frame, so
        // the [Perf] block says where the clothes pass spends its time.
        readonly System.Diagnostics.Stopwatch cloSw = new System.Diagnostics.Stopwatch();
        float cloBake, cloWrap, cloSeam, cloSmooth, cloRigid, cloGuard, cloUpload, cloDiag;
        float CloLap() { float ms = (float)cloSw.Elapsed.TotalMilliseconds; cloSw.Reset(); cloSw.Start(); return ms; }

        public void LateFollowUpdate()
        {
            if (!Alive || !framedOnce) return;   // bakedVerts is still all zeros before the first Frame()
            cloSw.Reset(); cloSw.Start();
            if (FitProbe.FlagOn()) { if (fit == null) fit = new FitProbe(); }
            else if (fit != null) { fit.Dispose(); fit = null; }
            // difference between the rendered body and our own output = everything the
            // downstream stage added this frame
            // a downstream stage disables our renderer when it chains onto us; until it
            // does, its mesh is not derived from our output and subtracting would be wrong
            bool wantFollow = settingsRef != null && settingsRef.cloth.follow.enabled;
            bool chainedDownstream = wantFollow &&
                (finalBodySource != null || (mr != null && !mr.enabled));
            Vector3[] fin = chainedDownstream ? FinalBodyVerts() : null;
            Vector3[] up = upstreamExtra != null ? upstreamExtra() : null;
            int n = bakedVerts.Length;
            if (up != null && up.Length != n) up = null;
            // The field handed our verts out byte for byte (Field Mix 0, asleep, ...): the
            // body on screen is this stage's own output, so fin - bakedVerts is exactly zero
            // everywhere and building, sampling and smoothing it was ~0.5 ms for nothing.
            // The skin guard still gets the rendered body (same numbers either way).
            bool finIsOwn = fin != null && finalIsOwnOutput != null && finalIsOwnOutput();
            Vector3[] finExtra = finIsOwn ? null : fin;

            if (finExtra != null || up != null)
            {
                // backing buffers survive pass-through frames (no 460 KB re-allocation when
                // the field wakes up again)
                if (downBuf == null || downBuf.Length != n) downBuf = new Vector3[n];
                downExtra = downBuf;
                if (cage != null && cage.SimVertCount > 0)
                {
                    // everything the cage field does NOT already carry: what the stage before
                    // us added (wobble) plus what the stage after us adds (squish). Only the
                    // cage reads it, and only at the render verts its nodes are bound to
                    // (a few thousand of the body's 64k), so only those are made.
                    int[] need = cage.BindVerts;
                    if (need != null && need.Length > 0 && need.Length * 4 <= n && need[need.Length - 1] < n)
                        ExtraAt(need, finExtra, bakedVerts, up, downExtra);
                    else ExtraAll(n, finExtra, bakedVerts, up, downExtra);

                    if (cageExBuf == null || cageExBuf.Length != cage.SimVertCount)
                        cageExBuf = new Vector3[cage.SimVertCount];
                    cageExtra = cageExBuf;
                    cage.InterpDelta(downExtra, cageExtra);
                    if ((Time.frameCount % 600) == 43 && p5Runs[P5_EXTRA] < 8) ExtraCheck(n, finExtra, up);
                    int exSm = settingsRef != null ? Mathf.Clamp(Mathf.RoundToInt(settingsRef.cloth.follow.folSmooth), 0, 60) : 0;
                    if (exSm > 0) cage.SmoothArray(cageExtra, exSm);
                }
            }
            else { finalVerts = null; downExtra = null; cageExtra = null; }
            guardFin = (fin != null && fin.Length == n) ? fin : null;
            // same numbers as bakedVerts everywhere: the guard sees no skin that moved
            guardPassThrough = finIsOwn && guardFin != null;

            SoftBodySuite.Field.FieldDiag.Mark("clo_extra", CloLap());
            UpdateFollowerLifecycle();
            float bindMs = CloLap();
            if (bindMs > bindMaxMs) bindMaxMs = bindMs;
            SoftBodySuite.Field.FieldDiag.Mark("clo_bind", bindMs);
            cloBake = cloWrap = cloSeam = cloSmooth = cloRigid = cloGuard = cloUpload = cloDiag = 0f;
            cloBake = cloPreBake; cloPreBake = 0f;
            UpdateFollowers();
            if (followers.Count > 0)
            {
                SoftBodySuite.Field.FieldDiag.Mark("clo_bake", cloBake);
                SoftBodySuite.Field.FieldDiag.Mark("clo_wrap", cloWrap);
                SoftBodySuite.Field.FieldDiag.Mark("clo_seam", cloSeam);
                SoftBodySuite.Field.FieldDiag.Mark("clo_smooth", cloSmooth);
                SoftBodySuite.Field.FieldDiag.Mark("clo_rigid", cloRigid);
                SoftBodySuite.Field.FieldDiag.Mark("clo_guard", cloGuard);
                SoftBodySuite.Field.FieldDiag.Mark("clo_upload", cloUpload);
                SoftBodySuite.Field.FieldDiag.Mark("clo_diag", cloDiag);
            }
            if (p5Any) P5Flush();
            if (fit != null) fit.FrameEnd(guardFin != null ? guardFin : bakedVerts, bakedVerts, disp, upDisp, display);
        }

        // The body's extra motion at the render verts idx (ascending, each once), the same
        // numbers the all-verts loops below make there: fin - bv, then + up, with a missing
        // fin counting as zero. Every Vector3 operator result is a float local so Mono rounds
        // where the operators did.
        static void ExtraAt(int[] idx, Vector3[] fin, Vector3[] bv, Vector3[] up, Vector3[] dx)
        {
            for (int t = 0; t < idx.Length; t++)
            {
                int i = idx[t];
                float x, y, z;
                if (fin != null) { Vector3 a = fin[i], b = bv[i]; x = a.x - b.x; y = a.y - b.y; z = a.z - b.z; }
                else { x = 0f; y = 0f; z = 0f; }
                if (up != null) { Vector3 u = up[i]; x = x + u.x; y = y + u.y; z = z + u.z; }
                dx[i] = new Vector3(x, y, z);
            }
        }

        // the same over every vert, split across cores (the way it was made before; still what
        // runs when the cage binds to a large share of the body)
        static void ExtraAll(int n, Vector3[] fin, Vector3[] bv, Vector3[] up, Vector3[] dx)
        {
            if (fin != null) SoftBodySuite.Field.ParallelLoop.For(n, delegate (int lo, int hi)
            {
                for (int i = lo; i < hi; i++) dx[i] = fin[i] - bv[i];
            });
            else System.Array.Clear(dx, 0, n);
            if (up != null) SoftBodySuite.Field.ParallelLoop.For(n, delegate (int lo, int hi)
            {
                for (int i = lo; i < hi; i++) dx[i] += up[i];
            });
        }

        // self-check: the cage's extra field made from the full old arrays must match the one
        // made from the bound verts only, before the smoothing
        Vector3[] ckExAll, ckExCage;
        void ExtraCheck(int n, Vector3[] fin, Vector3[] up)
        {
            if (ckExAll == null || ckExAll.Length != n) ckExAll = new Vector3[n];
            int ns = cageExtra.Length;
            if (ckExCage == null || ckExCage.Length != ns) ckExCage = new Vector3[ns];
            Vector3[] bv = bakedVerts, dx = ckExAll;
            for (int i = 0; i < n; i++)
            {
                Vector3 d = fin != null ? fin[i] - bv[i] : Vector3.zero;
                if (up != null) d += up[i];
                dx[i] = d;
            }
            cage.InterpDelta(ckExAll, ckExCage);
            for (int i = 0; i < ns; i++) P5Vec(P5_EXTRA, cageExtra[i], ckExCage[i]);
        }

        // ---- pass5 self-checks of this part of the clothes pass: same rules as pass2 (the old
        // code runs on the same inputs, every value must match exactly, -0 equals +0, two NaNs
        // count as equal), the first 8 times a session, every 600 frames.
        const int P5_EXTRA = 0, P5_FIND = 1, P5_GUARD = 2, P5_N = 3;
        static readonly string[] P5Names = { "clothes cage extra", "clothes guard find", "clothes guard" };
        static readonly int[] p5Runs = new int[P5_N];
        readonly int[] p5Diff = new int[P5_N], p5All = new int[P5_N];
        readonly float[] p5Big = new float[P5_N];
        bool p5Any;

        void P5Count(int c, bool same, float gap)
        {
            p5All[c]++;
            p5Any = true;
            if (same) return;
            p5Diff[c]++;
            if (gap > p5Big[c]) p5Big[c] = gap;
        }

        void P5Vec(int c, Vector3 a, Vector3 b)
        {
            bool same = P2Same(a.x, b.x) && P2Same(a.y, b.y) && P2Same(a.z, b.z);
            P5Count(c, same, same ? 0f : Mathf.Max(P2Gap(a.x, b.x), Mathf.Max(P2Gap(a.y, b.y), P2Gap(a.z, b.z))));
        }

        void P5Flush()
        {
            p5Any = false;
            for (int c = 0; c < P5_N; c++)
            {
                if (p5All[c] == 0) continue;
                SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check '" + P5Names[c] + "': " + p5Diff[c] + " of " + p5All[c] + " differ (largest "
                    + p5Big[c].ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
                p5Runs[c]++;
                p5Diff[c] = 0; p5All[c] = 0; p5Big[c] = 0f;
            }
        }

        Vector3[] finalVerts, downExtra, cageExtra;
        Vector3[] downBuf, cageExBuf;
        bool framedOnce;

        // ---------- cage followers ----------
        // Called when the clothes pass cannot run at all: this stage switched off, or the
        // follower turned off. Without it the garments keep the last mesh we drove them to
        // and simply freeze in place, because their own renderer is still hidden.
        public void ReleaseFollowers()
        {
            if (folGenActive || followers.Count > 0) DetachFollowers();
        }

        void UpdateFollowerLifecycle()
        {
            bool whole = settingsRef != null && settingsRef.cloth.follow.bindWhole;
            bool want = settingsRef != null && settingsRef.cloth.follow.enabled &&
                        (whole || (cage != null && settingsRef.jello.useRemesh > 0.5f));
            if (!want) { if (folGenActive || followers.Count > 0) DetachFollowers(); return; }
            float range = Mathf.Clamp(settingsRef.cloth.follow.range, 0.005f, FOLLOW_RANGE_MAX);
            // cage rebuilt (cage mode) or bind-mode flipped: detach and return. Requeueing
            // next frame lets the pending-destroy "_JelloFollow" corpses actually die
            if (folGenActive && (folLastWhole != whole || (!whole && folCage != cage))) { DetachFollowers(); return; }
            // bind-affecting knobs: debounce the drag; followers keep running until settled
            int kFilt = settingsRef.cloth.follow.boneFilter ? 1 : 0;
            int kFill = Mathf.RoundToInt(settingsRef.cloth.follow.fillMax);
            int kAnch = Mathf.RoundToInt(settingsRef.cloth.follow.anchorMin);
            Vector3 offNow = new Vector3(settingsRef.cloth.follow.offsetX,
                                         settingsRef.cloth.follow.offsetY,
                                         settingsRef.cloth.follow.offsetZ);
            if (folGenActive && (Mathf.Abs(range - folLastRange) > 0.0005f ||
                (offNow - folLastOffset).sqrMagnitude > 0.0005f * 0.0005f ||
                Mathf.Abs(settingsRef.cloth.follow.floatDist - folLastFloat) > 0.0005f ||
                Mathf.Abs(settingsRef.cloth.follow.guardReach - folLastGuardReach) > 0.0005f ||
                Mathf.Abs(settingsRef.cloth.follow.guardSunk - folLastGuardSunk) > 0.0005f ||
                kFilt != folLastBoneFilter || kFill != folLastFillMax || kAnch != folLastAnchor))
            { folRangeT = 0.5f; folLastRange = range; folLastOffset = offNow; folLastFloat = settingsRef.cloth.follow.floatDist; folLastGuardReach = settingsRef.cloth.follow.guardReach; folLastGuardSunk = settingsRef.cloth.follow.guardSunk; folLastBoneFilter = kFilt; folLastFillMax = kFill; folLastAnchor = kAnch; }
            if (TightKeyChanged() && folGenActive) folRangeT = 0.5f;
            if (folRangeT > 0f)
            {
                folRangeT -= Time.deltaTime;
                if (folRangeT <= 0f) { DetachFollowers(); return; }   // rebind next frame at the settled range
            }
            if (!folGenActive)
            {
                folGenActive = true; folCage = cage; folLastWhole = whole; folLastRange = range; folLastOffset = offNow;
                folLastFloat = settingsRef.cloth.follow.floatDist;
                folLastGuardReach = settingsRef.cloth.follow.guardReach;
                folLastGuardSunk = settingsRef.cloth.follow.guardSunk;
                folLastBoneFilter = settingsRef.cloth.follow.boneFilter ? 1 : 0;
                folLastFillMax = Mathf.RoundToInt(settingsRef.cloth.follow.fillMax);
                folLastAnchor = Mathf.RoundToInt(settingsRef.cloth.follow.anchorMin);
                QueueFollowerCandidates();
            }
            if (folQueue.Count == 0 && folDead.Count > 0 && (folDeadT += Time.deltaTime) > 60f)
            {
                folDeadT = 0f;
                for (int i = 0; i < folDead.Count; i++) if (folDead[i] != null) folFailed.Add(folDead[i]);
                folDead.Clear();
            }
            ApplyNudge();
            if (folParked.Count > 0 && (folParkT += Time.deltaTime) > 1f)
            {
                folParkT = 0f;
                bool back = false;
                for (int i = folParked.Count - 1; i >= 0; i--)
                {
                    SkinnedMeshRenderer pr = folParked[i];
                    if (pr == null || FollowClaimAlive(pr)) { folParked.RemoveAt(i); continue; }   // gone, or another pass follows it now
                    if (!FollowEligible(pr) || folQueue.Contains(pr) || folFailed.Contains(pr) || folDead.Contains(pr)) continue;
                    folParked.RemoveAt(i); folQueue.Add(pr); back = true;
                }
                // the search grid was binned at generation start; rebuild it for the newcomers
                if (back) { bindGrid = null; bindPts = null; bindTris = null; }
            }
            if (folQueue.Count > 0) BindNextFollower(range, whole);   // one mesh per frame spreads the cost
            else if (folFailed.Count > 0)
            {
                // binding is pose-dependent: meshes that failed coverage retry every few
                // seconds (a permanent one-shot latch left garments unbound for the session)
                folRetryT += Time.deltaTime;
                if (folRetryT > 1f)
                {
                    folRetryT = 0f;
                    float now = Time.realtimeSinceStartup;
                    for (int i = folFailed.Count - 1; i >= 0; i--)
                    {
                        SkinnedMeshRenderer fr = folFailed[i];
                        if (fr == null) { folFailed.RemoveAt(i); continue; }
                        float due;
                        if (folNextTry.TryGetValue(fr, out due) && now < due) continue;
                        folQueue.Add(fr); folFailed.RemoveAt(i);
                    }
                    // rebuild the search grid: its cell binning froze at generation start,
                    // and the whole point of the retry is that the pose has moved since:
                    // stale cells either find nothing or mis-bind to the wrong body patch
                    if (folQueue.Count > 0) { bindGrid = null; bindPts = null; bindTris = null; }
                }
            }
        }

        void QueueFollowerCandidates()
        {
            folQueue.Clear();
            if (avatarRef == null || smr == null) return;
            SkinnedMeshRenderer[] rends = avatarRef.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < rends.Length; i++)
            {
                SkinnedMeshRenderer r = rends[i];
                if (r == null || r == smr || r.sharedMesh == null || OwnSim(r)) continue;
                // another mesh's clothes pass follows it: theirs, never parked here, or this
                // pass would take it over the moment theirs lets go for a rebuild
                if (FollowClaimAlive(r)) continue;
                if (FollowEligible(r)) folQueue.Add(r);
                else Park(r);   // switched off, hidden or driven elsewhere for now
            }
        }

        // meshes with their own enabled sim run themselves
        bool OwnSim(SkinnedMeshRenderer r)
        {
            if (configRef != null && configRef.meshes != null)
                for (int m = 0; m < configRef.meshes.Count; m++)
                    if (configRef.meshes[m] != null && configRef.meshes[m].enabled && configRef.meshes[m].mesh == r.name) return true;
            return false;
        }

        bool FollowEligible(SkinnedMeshRenderer r)
        {
            if (r == null || r == smr || r.sharedMesh == null) return false;
            // hidden/disabled/outfit-off meshes stay untouched: a follower copy would
            // RESURRECT them on screen
            if (!r.enabled || !r.gameObject.activeInHierarchy) return false;
            if (r.forceRenderingOff) return false;                 // some proxy already owns its rendering
            if (OtherStudioProxyAlive(r)) return false;            // Wobble/SoftBody/Squish/Jello drive it
            if (OwnSim(r)) return false;
            if (settingsRef != null && settingsRef.hiddenMeshes != null && settingsRef.hiddenMeshes.Contains(r.name)) return false;
            if (!FollowWanted(r.name)) return false;               // the garment list says this one is not followed
            if (FollowClaimAlive(r)) return false;                 // claimed by another proxy (live, not corpse)
            return true;
        }

        // the per-garment choice in the clothes list; no entry means followed
        bool FollowWanted(string meshName)
        {
            return settingsRef == null || ClothRules.Follows(settingsRef.cloth, meshName);
        }

        void Park(SkinnedMeshRenderer r)
        {
            if (r != null && !folParked.Contains(r)) folParked.Add(r);
        }

        Vector3 bindMin, bindMax;
        Vector3 folLastOffset;
        float folLastFloat = -1f;
        // was 0.5 m. Loose or puffy garments sit further off the body than that.
        public const float FOLLOW_RANGE_MAX = 1.5f;

        void ComputeBindBounds()
        {
            bindMin = bindPts[0]; bindMax = bindPts[0];
            for (int i = 1; i < bindPts.Length; i++)
            { bindMin = Vector3.Min(bindMin, bindPts[i]); bindMax = Vector3.Max(bindMax, bindPts[i]); }
        }

        // Build (once per follower generation) a search grid over the current-pose clean
        // surface: rest-space search mis-bound verts and froze pose error into the fit.
        // bindPts stays live: cage mode points at cage.simBaked; whole mode is refreshed
        // in place per bind call (cell membership drifts a vert-cm, well under a cell).
        Vector3 UpDispAt(int i)
        {
            return (upDisp != null && i < upDisp.Length) ? upDisp[i] : Vector3.zero;
        }

        bool EnsureBindGrid(bool whole)
        {
            if (bindGrid != null)
            {
                if (whole && bindPts != null && bakedVerts != null && bindPts.Length == bakedVerts.Length)
                    for (int i = 0; i < bindPts.Length; i++) bindPts[i] = bakedVerts[i] - disp[i] - UpDispAt(i);
                ComputeBindBounds();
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
                // stays live either way: both arrays are rewritten every frame
                bindPts = (cageClean != null && cageClean.Length == cage.SimVertCount &&
                           cageClean[0] != Vector3.zero) ? cageClean : cage.simBaked;
                bindTris = cage.simTris;
            }
            int nt = bindTris.Length / 3;
            Vector3[] tn = new Vector3[nt];
            Vector3[] nsrc = whole ? bakedNormals : cage.simNormals;
            for (int t = 0; t < nt; t++)
            {
                Vector3 s = nsrc[bindTris[t * 3]] + nsrc[bindTris[t * 3 + 1]] + nsrc[bindTris[t * 3 + 2]];
                float m = s.magnitude;
                tn[t] = m > 1e-9f ? s / m : Vector3.up;
            }
            bindGrid = new RemeshCage.TriGrid(bindPts, bindTris, 0.02f);
            bindGrid.triNormals = tn;
            ComputeBindBounds();
            return true;
        }

        // One group's search for BindNextFollower (the body of its loop up to the point where a
        // group is accepted): why it was or was not bound, its distance and its triangle. Reads
        // shared data only and writes the group's own slots, so groups can run side by side.
        // The diagnostic pass never uses it (the plain loop measures rejected groups too).
        void BindSearchGroup(int gg, Vector3[] pts, List<int> gFirst, List<Vector3> gNormSum, Matrix4x4 toSrc,
                             Vector3 offSrc, Vector3 lo, Vector3 hi, float range, RemeshCage.TriGrid grid,
                             bool[] boneOkG, int[] whyG, float[] distG, int[] btG, Vector3[] barG)
        {
            distG[gg] = -1f;
            Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]) - offSrc;
            if (boneOkG != null && !boneOkG[gg]) { whyG[gg] = FD_BONE; return; }
            if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) { whyG[gg] = FD_FAR; return; }
            Vector3 ns = gNormSum[gg];
            Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
            int bt; Vector3 cp, bar; bool viaGate;
            if (!grid.NearestGatedWithin(q, nq, 0.35f, range * 1.25f, out bt, out cp, out bar, out viaGate))
            { whyG[gg] = FD_NOHIT; return; }
            float dist = (q - cp).magnitude;
            distG[gg] = dist;
            if (dist > range) { whyG[gg] = FD_RANGE; return; }
            whyG[gg] = FD_BOUND;
            btG[gg] = bt; barG[gg] = bar;
        }

        // 'follower bind': every 16th group of a garment is searched again the way the plain loop
        // did it (same grid, same arithmetic) and compared with what the split search stored.
        // The first 3 binds of a session.
        static int bindChecks;
        void BindCheck(string name, int nGlobal, Vector3[] pts, List<int> gFirst, List<Vector3> gNormSum, Matrix4x4 toSrc,
                       Vector3 offSrc, Vector3 lo, Vector3 hi, float range, bool[] boneOkG, int[] whyG, float[] distG,
                       int[] btG, Vector3[] barG)
        {
            bindChecks++;
            int n = 0, bad = 0;
            float largest = 0f;
            for (int gg = 0; gg < nGlobal; gg += 16)
            {
                n++;
                int why; float dist = -1f; int bt0 = -1; Vector3 bar0 = Vector3.zero;
                Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]) - offSrc;
                if (boneOkG != null && !boneOkG[gg]) why = FD_BONE;
                else if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) why = FD_FAR;
                else
                {
                    Vector3 ns = gNormSum[gg];
                    Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
                    int bt; Vector3 cp, bar; bool viaGate;
                    if (!bindGrid.NearestGatedWithin(q, nq, 0.35f, range * 1.25f, out bt, out cp, out bar, out viaGate)) why = FD_NOHIT;
                    else
                    {
                        dist = (q - cp).magnitude;
                        if (dist > range) why = FD_RANGE;
                        else { why = FD_BOUND; bt0 = bt; bar0 = bar; }
                    }
                }
                bool same = why == whyG[gg] && dist == distG[gg]
                    && (why != FD_BOUND || (bt0 == btG[gg] && bar0.x == barG[gg].x && bar0.y == barG[gg].y && bar0.z == barG[gg].z));
                if (!same)
                {
                    bad++;
                    float gap = Mathf.Abs(dist - distG[gg]);
                    if (!(gap <= largest)) largest = gap;
                }
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'follower bind': " + bad + " of " + n + " differ (largest "
                + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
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
            long tLap = SoftBodySuite.Field.FieldDiag.Stamp();
            if (!EnsureBindGrid(whole)) { folQueue.Add(r); return; }
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.grid");

            Mesh bk = new Mesh();
            r.BakeMesh(bk);
            Vector3[] pts = bk.vertices;
            Vector3[] nrm = bk.normals;
            // a scaled garment's bake is already world sized when Unity skins it: position and
            // rotation only
            Transform rt = r.transform;
            SkinCheck rSkin = new SkinCheck();
            Matrix4x4 toSrc = go.transform.worldToLocalMatrix
                * (ProxyScale.Scaled(ProxyScale.BakeScale(r, rt.lossyScale, rSkin)) ? ProxyScale.BakeToWorld(rt) : rt.localToWorldMatrix);
            bool haveN = nrm != null && nrm.Length == pts.Length;
            // capture-zone offset, avatar axes -> this proxy's local space
            Vector3 offSrc = Vector3.zero;
            if (settingsRef != null && avatarRef != null)
            {
                ClothFollow cf = settingsRef.cloth.follow;
                Transform at = avatarRef.transform;
                Vector3 w = at.right * cf.offsetX + at.up * cf.offsetY + at.forward * cf.offsetZ;
                offSrc = go.transform.InverseTransformVector(w);
            }

            // ---- weld duplicate render verts (UV/normal seams) into groups ----
            Dictionary<long, int> cellMap = new Dictionary<long, int>();
            int[] gOfGlobal = new int[pts.Length];
            List<int> gFirst = new List<int>();
            List<Vector3> gNormSum = new List<Vector3>();
            for (int i = 0; i < pts.Length; i++)
            {
                Vector3 p = pts[i];
                long key = (((long)Mathf.RoundToInt(p.x * 20000f) & 0x1FFFFF) << 42)
                         | (((long)Mathf.RoundToInt(p.y * 20000f) & 0x1FFFFF) << 21)
                         | ((long)Mathf.RoundToInt(p.z * 20000f) & 0x1FFFFF);
                int gg;
                if (!cellMap.TryGetValue(key, out gg))
                { gg = gFirst.Count; cellMap[key] = gg; gFirst.Add(i); gNormSum.Add(Vector3.zero); }
                gOfGlobal[i] = gg;
                if (haveN) gNormSum[gg] += nrm[i];
            }

            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.bake");
            // ---- bind each group once (shared by all its duplicates, so seams do not tear) ----
            // AABB prefilter keeps far meshes (hair etc.) nearly free. Double-sided cloth:
            // opposing duplicate normals cancel, which leaves an ungated (but range-limited) fallback.
            Vector3 lo = bindMin - Vector3.one * range, hi = bindMax + Vector3.one * range;
            int nGlobal = gFirst.Count;
            int[] localOf = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) localOf[i] = -1;
            List<int> rep = new List<int>(), A = new List<int>(), B = new List<int>(), C = new List<int>();
            List<float> WA = new List<float>(), WB = new List<float>(), WC = new List<float>(), FF = new List<float>();
            // ---- bone filter: only garment verts weighted to the region's bones may bind ----
            // The bones come straight from Squish Studio's vertex-group picker (mirrored per
            // region as srcBones), so selecting the region's bones there selects them here.
            bool[] boneOkG = null;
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
                    if (gw != null && gw.Length == pts.Length)
                    {
                        boneOkG = new bool[nGlobal];
                        for (int i = 0; i < gw.Length; i++)
                        {
                            BoneWeight w4 = gw[i];
                            bool ok = (w4.weight0 > 0.05f && w4.boneIndex0 < pick.Length && pick[w4.boneIndex0])
                                   || (w4.weight1 > 0.05f && w4.boneIndex1 < pick.Length && pick[w4.boneIndex1])
                                   || (w4.weight2 > 0.05f && w4.boneIndex2 < pick.Length && pick[w4.boneIndex2])
                                   || (w4.weight3 > 0.05f && w4.boneIndex3 < pick.Length && pick[w4.boneIndex3]);
                            if (ok) boneOkG[gOfGlobal[i]] = true;   // any member qualifies the group
                        }
                    }
                }
            }

            if (boneOkG != null)
            {
                int okN = 0;
                for (int gg = 0; gg < nGlobal; gg++) if (boneOkG[gg]) okN++;
                if (okN < 8)
                {
                    int added = FleshBoneGate(r, pts, toSrc, gOfGlobal, gFirst, boneOkG);
                    if (followDiag || added > 0)
                        Debug.Log("[FollowDiag] '" + r.name + "': the region bones skin none of it by name ("
                            + okN + " groups); flesh fallback let " + added + " groups through (their bone moves the painted"
                            + " flesh AND the skin under them is painted)");
                }
            }

            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.bones");
            // Diagnose each garment ONCE. Failed binds retry every 5 s, and doing a body
            // search for every rejected vert on every retry froze VNyan (hair alone is
            // 12.5k groups). The first report says everything the retries would.
            bool diagThis = followDiag && diagReported.Add(r.name);
            int[] whyG = new int[nGlobal];      // FD_* reason this group did or did not bind
            float[] distG = new float[nGlobal]; // distance to the nearest body surface (diagnostic, -1 unknown)
            // The search for each group is independent of the others (it only reads the grid and
            // the garment), so it runs split over the loop pool into per-group results, and the
            // lists are then built in group order exactly as the plain loop below builds them.
            // The diagnostic pass keeps the plain loop (it searches further for rejected groups).
            long tBind = SoftBodySuite.Field.FieldDiag.Stamp();
            if (!diagThis)
            {
                int[] btG = new int[nGlobal];
                Vector3[] barG = new Vector3[nGlobal];
                Matrix4x4 toSrcP = toSrc;
                Vector3 offSrcP = offSrc, loP = lo, hiP = hi;
                float rangeP = range;
                RemeshCage.TriGrid gridP = bindGrid;
                SoftBodySuite.Field.ParallelLoop.For(nGlobal, 512, delegate (int g0, int g1)
                {
                    for (int gg = g0; gg < g1; gg++)
                        BindSearchGroup(gg, pts, gFirst, gNormSum, toSrcP, offSrcP, loP, hiP, rangeP, gridP, boneOkG, whyG, distG, btG, barG);
                });
                if (bindChecks < 3) BindCheck(r.name, nGlobal, pts, gFirst, gNormSum, toSrc, offSrc, lo, hi, range, boneOkG, whyG, distG, btG, barG);
                for (int gg = 0; gg < nGlobal; gg++)
                {
                    if (whyG[gg] != FD_BOUND) continue;
                    int bt = btG[gg]; Vector3 bar = barG[gg];
                    float u = Mathf.Clamp01((distG[gg] - range * 0.5f) / (range * 0.5f));
                    float fall = 1f - u * u * (3f - 2f * u);   // 1 inside half-range, smooth to 0 at range
                    localOf[gg] = rep.Count;
                    rep.Add(gFirst[gg]);
                    A.Add(bindTris[bt]); B.Add(bindTris[bt + 1]); C.Add(bindTris[bt + 2]);
                    WA.Add(bar.x); WB.Add(bar.y); WC.Add(bar.z); FF.Add(fall);
                }
            }
            else
            {
                for (int gg = 0; gg < nGlobal; gg++)
                {
                    distG[gg] = -1f;
                    Vector3 qd = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]) - offSrc;
                    if (boneOkG != null && !boneOkG[gg]) { whyG[gg] = FD_BONE; if (diagThis) distG[gg] = DiagDist(qd); continue; }
                    Vector3 q = qd;
                    if (q.x < lo.x || q.y < lo.y || q.z < lo.z || q.x > hi.x || q.y > hi.y || q.z > hi.z) { whyG[gg] = FD_FAR; continue; }
                    Vector3 ns = gNormSum[gg];
                    Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
                    int bt; Vector3 cp, bar; bool viaGate;
                    if (!bindGrid.NearestGatedWithin(q, nq, 0.35f, range * 1.25f, out bt, out cp, out bar, out viaGate))
                    { whyG[gg] = FD_NOHIT; if (diagThis) distG[gg] = DiagDist(q); continue; }
                    float dist = (q - cp).magnitude;
                    distG[gg] = dist;
                    if (dist > range) { whyG[gg] = FD_RANGE; continue; }
                    whyG[gg] = FD_BOUND;
                    float u = Mathf.Clamp01((dist - range * 0.5f) / (range * 0.5f));
                    float fall = 1f - u * u * (3f - 2f * u);   // 1 inside half-range, smooth to 0 at range
                    localOf[gg] = rep.Count;
                    rep.Add(gFirst[gg]);
                    A.Add(bindTris[bt]); B.Add(bindTris[bt + 1]); C.Add(bindTris[bt + 2]);
                    WA.Add(bar.x); WB.Add(bar.y); WC.Add(bar.z); FF.Add(fall);
                }
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.search", tBind);
            tLap = SoftBodySuite.Field.FieldDiag.Stamp();
            if (rep.Count < 8)
            {
                if (diagThis) FollowDiagBind(r, pts, gOfGlobal, gFirst, whyG, distG, null, range, whole, offSrc, null);
                // Not one group passed the bone filter, flesh fallback included (hair, face,
                // shoes): no pose can change that, only a new paint or region bones, and those
                // start a new follower generation anyway. Retrying such meshes every 5 s re-baked
                // ~15 of them (11k-group twin-tails among them) one per frame: a stutter burst.
                // (Pose can matter for the flesh fallback, so a mesh only counts as dead when
                // not one of its verts has a flesh bone at all; dead ones still retry once a
                // minute, and at once after a paint or region-bone rebuild.)
                bool boneDead = false;
                if (boneOkG != null && lastFleshCand == 0)
                {
                    boneDead = true;
                    for (int gg = 0; gg < boneOkG.Length; gg++) if (boneOkG[gg]) { boneDead = false; break; }
                }
                Object.Destroy(bk);
                if (boneDead) folDead.Add(r);
                else
                {
                    folFailed.Add(r);   // not covered (maybe off-pose): retry later
                    int miss; folMisses.TryGetValue(r, out miss); miss++;
                    folMisses[r] = miss;
                    folNextTry[r] = Time.realtimeSinceStartup + Mathf.Min(5f * (1 << Mathf.Min(miss - 1, 4)), 60f);
                }
                return;
            }
            int drivenCount = rep.Count;

            // ---- VALLEY-GAP INFILL ----
            // Where the region has a valley (cleavage), the cloth bridging it often fails to
            // bind (the walls face away from the bridge). Small/medium unbound islands that
            // sit between bound areas get fill groups: no binding of their own, and their motion
            // is diffused from the surrounding bound cloth every frame ("transfer, average
            // and smooth from nearby"). Large unbound sheets (skirts, straps heading away)
            // stay untracked by design.
            List<bool> FILL = new List<bool>();
            for (int i = 0; i < drivenCount; i++) FILL.Add(false);
            {
                List<int>[] adjG = new List<int>[nGlobal];
                for (int i = 0; i < nGlobal; i++) adjG[i] = new List<int>(6);
                int[] tris0 = bk.triangles;
                for (int t = 0; t + 2 < tris0.Length; t += 3)
                {
                    int ga = gOfGlobal[tris0[t]], gb = gOfGlobal[tris0[t + 1]], gc = gOfGlobal[tris0[t + 2]];
                    if (ga != gb && !adjG[ga].Contains(gb)) { adjG[ga].Add(gb); adjG[gb].Add(ga); }
                    if (gb != gc && !adjG[gb].Contains(gc)) { adjG[gb].Add(gc); adjG[gc].Add(gb); }
                    if (ga != gc && !adjG[ga].Contains(gc)) { adjG[ga].Add(gc); adjG[gc].Add(ga); }
                }
                int fillMax = settingsRef != null ? Mathf.Max(0, Mathf.RoundToInt(settingsRef.cloth.follow.fillMax)) : 600;
                int anchorMin = settingsRef != null ? Mathf.Max(1, Mathf.RoundToInt(settingsRef.cloth.follow.anchorMin)) : 150;

                // size the bound areas first: only components at least `anchorMin` big count
                // as anchors: a stray bound speck can't legitimise filling around itself
                int[] drvComp = new int[nGlobal];
                for (int i = 0; i < nGlobal; i++) drvComp[i] = -1;
                List<int> drvSize = new List<int>();
                List<int> stack = new List<int>();
                for (int s0 = 0; s0 < nGlobal; s0++)
                {
                    if (drvComp[s0] >= 0 || localOf[s0] < 0) continue;
                    int id = drvSize.Count; drvSize.Add(0);
                    stack.Clear(); stack.Add(s0); drvComp[s0] = id;
                    while (stack.Count > 0)
                    {
                        int g0 = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                        drvSize[id]++;
                        List<int> nb = adjG[g0];
                        for (int j = 0; j < nb.Count; j++)
                            if (localOf[nb[j]] >= 0 && drvComp[nb[j]] < 0) { drvComp[nb[j]] = id; stack.Add(nb[j]); }
                    }
                }

                bool[] seen = new bool[nGlobal];
                List<int> comp = new List<int>();
                for (int s0 = 0; s0 < nGlobal; s0++)
                {
                    if (seen[s0] || localOf[s0] >= 0) continue;
                    comp.Clear(); stack.Clear(); stack.Add(s0); seen[s0] = true;
                    int anchoredTouch = 0;
                    while (stack.Count > 0)
                    {
                        int g0 = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                        comp.Add(g0);
                        List<int> nb = adjG[g0];
                        for (int j = 0; j < nb.Count; j++)
                        {
                            int b0 = nb[j];
                            if (localOf[b0] >= 0)
                            { if (drvSize[drvComp[b0]] >= anchorMin) anchoredTouch++; continue; }
                            if (!seen[b0]) { seen[b0] = true; stack.Add(b0); }
                        }
                    }
                    // small/medium island, meaningfully surrounded by large tracked areas
                    if (fillMax > 0 && comp.Count <= fillMax && anchoredTouch >= 6 && anchoredTouch * 6 >= comp.Count)
                        for (int j = 0; j < comp.Count; j++)
                        {
                            localOf[comp[j]] = rep.Count;
                            rep.Add(gFirst[comp[j]]);
                            A.Add(0); B.Add(0); C.Add(0);
                            WA.Add(0f); WB.Add(0f); WC.Add(0f); FF.Add(0f);
                            FILL.Add(true);
                        }
                }
            }

            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.fill");
            Follower f = new Follower();
            f.smr = r; f.skinCheck = rSkin; f.baked = bk; f.baked.MarkDynamic();
            f.display = Object.Instantiate(bk); f.display.MarkDynamic();
            f.display.name = r.name + "_jellofollow";
            // positions and normals in streams of their own when that uploads faster
            // (decided once, checked bit for bit, else the legacy setters on a fresh copy)
            SoftBodySuite.Field.VertexStreams.Garment(bk, ref f.display);
            int G = rep.Count;
            f.whole = whole;
            f.gRep = rep.ToArray(); f.gA = A.ToArray(); f.gB = B.ToArray(); f.gC = C.ToArray();
            f.gwA = WA.ToArray(); f.gwB = WB.ToArray(); f.gwC = WC.ToArray(); f.gFall = FF.ToArray();
            f.verts = new Vector3[pts.Length];
            f.gDisp = new Vector3[G]; f.gDisp2 = new Vector3[G];
            f.gNrm = new Vector3[G]; f.gProt = new float[G]; f.gDnRaw = new float[G];
            f.gIsFill = FILL.ToArray();
            f.hasFill = G > drivenCount;
            f.fillStart = drivenCount;   // fill groups were appended after every driven one
            f.nameC = r.name; f.proxyNames = ProxyNames(r.name);
            for (int gg = 0; gg < nGlobal; gg++)
                if (localOf[gg] >= 0 && f.gIsFill[localOf[gg]]) whyG[gg] = FD_FILL;

            // Wrap offsets: each group's rest position expressed in its bound tri's local
            // frame, measured on the clean current-pose surface (bindPts: skinned bra vs
            // skinned body, same frame, sim removed). Per frame the group rides the tri
            // absolutely, so sim, blendshapes and skinning divergence are all tracked 1:1.
            f.gOff = new Vector3[G];
            f.gOffRest = new Vector3[G];
            Vector3[] refN = whole ? bakedNormals : cage.simNormals;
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

            if (followDiag) FollowDiagBind(r, pts, gOfGlobal, gFirst, whyG, distG, f, range, whole, offSrc, bk.triangles, diagThis);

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
            List<int>[] adj = new List<int>[G];
            for (int g2 = 0; g2 < G; g2++) adj[g2] = new List<int>(6);
            bool[] boundary = new bool[G];
            int[] tris = bk.triangles;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int la = localOf[gOfGlobal[tris[t]]], lb = localOf[gOfGlobal[tris[t + 1]]], lc = localOf[gOfGlobal[tris[t + 2]]];
                if (la >= 0 && lb >= 0 && la != lb && !adj[la].Contains(lb)) { adj[la].Add(lb); adj[lb].Add(la); }
                if (lb >= 0 && lc >= 0 && lb != lc && !adj[lb].Contains(lc)) { adj[lb].Add(lc); adj[lc].Add(lb); }
                if (la >= 0 && lc >= 0 && la != lc && !adj[la].Contains(lc)) { adj[la].Add(lc); adj[lc].Add(la); }
                if (la >= 0 && (lb < 0 || lc < 0)) boundary[la] = true;
                if (lb >= 0 && (la < 0 || lc < 0)) boundary[lb] = true;
                if (lc >= 0 && (la < 0 || lb < 0)) boundary[lc] = true;
            }
            f.gAdj = new int[G][];
            for (int g2 = 0; g2 < G; g2++) f.gAdj[g2] = adj[g2].ToArray();
            // the seam and smoothing passes' 1f / n and 0.5f / n, the same expressions they
            // computed every pass (a group with no neighbours gets +inf, never read)
            f.gInv1 = new float[G]; f.gInvH = new float[G];
            for (int g2 = 0; g2 < G; g2++)
            {
                int nAdj = f.gAdj[g2].Length;
                f.gInv1[g2] = 1f / nAdj;
                f.gInvH[g2] = 0.5f / nAdj;
            }
            FindFloatingIslands(f, r.name, OffSkinFlags(f, toSrc, pts));
            f.allRigid = f.islN > 0;
            for (int g2 = 0; g2 < f.gRep.Length && f.allRigid; g2++)
                if (!f.gIsFill[g2] && f.gIsl[g2] < 0) f.allRigid = false;
            BuildSkinGuard(f, r.name, toSrc, pts, gOfGlobal, gFirst, gNormSum, localOf, tris);

            // seam field: multi-source Dijkstra from the driven-area boundary (mirrors the
            // main mesh's painted<->unpainted seam machinery, reusing the same sliders)
            f.gSeam = new float[G];
            for (int g2 = 0; g2 < G; g2++) f.gSeam[g2] = float.MaxValue;
            MinHeap heap = new MinHeap(G);
            for (int g2 = 0; g2 < G; g2++)
                if (boundary[g2] || (!f.gIsFill[g2] && f.gFall[g2] < 0.5f)) { f.gSeam[g2] = 0f; heap.Push(0f, g2); }
            while (heap.Count > 0)
            {
                float d2; int a2; heap.Pop(out d2, out a2);
                if (d2 > f.gSeam[a2] || d2 > SEAM_MAXR) continue;
                Vector3 pa = pts[f.gRep[a2]];
                int[] nb = f.gAdj[a2];
                for (int j = 0; j < nb.Length; j++)
                {
                    int b2 = nb[j];
                    float nd = d2 + (pa - pts[f.gRep[b2]]).magnitude;
                    if (nd < f.gSeam[b2]) { f.gSeam[b2] = nd; if (nd <= SEAM_MAXR) heap.Push(nd, b2); }
                }
            }
            List<int> band = new List<int>();
            for (int g2 = 0; g2 < G; g2++) if (f.gSeam[g2] <= SEAM_MAXR) band.Add(g2);
            f.gBand = band.ToArray();
            float[] gs = f.gSeam;
            System.Array.Sort(f.gBand, delegate(int x, int y) { return gs[x].CompareTo(gs[y]); });
            BuildWrapTris(f, drivenCount);
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.build");
            f.go = new GameObject(r.name + "_JelloFollow");
            f.go.transform.SetParent(r.transform, false);
            f.go.transform.localPosition = Vector3.zero;
            f.go.transform.localRotation = Quaternion.identity;
            f.go.transform.localScale = Vector3.one;
            ProxyScale.Sync(f.go.transform, ProxyScale.BakeScale(r, rt.lossyScale, rSkin));
            f.mf = f.go.AddComponent<MeshFilter>(); f.mf.sharedMesh = f.display;
            f.mr = f.go.AddComponent<MeshRenderer>();
            f.mr.sharedMaterials = r.sharedMaterials;
            f.mr.shadowCastingMode = r.shadowCastingMode;
            f.mr.receiveShadows = r.receiveShadows;
            ProxyScale.CheckBounds("[Jello]", r, bk.bounds, f.go.transform, rSkin);
            r.forceRenderingOff = true;
            followers.Add(f);
            folMisses.Remove(r); folNextTry.Remove(r);   // the back-off counts misses IN A ROW
            SoftBodySuite.Field.FieldDiag.Lap(ref tLap, "m.bind.objects");
            Debug.Log("[Jello] cage follower '" + r.name + "': " + f.gMem.Length + "/" + pts.Length
                + " verts (" + G + " groups) driven, range " + range.ToString("0.000") + " m");
        }

        void UpdateFollowers()
        {
            if (followers.Count == 0 || go == null) return;
            bool cageOk = cage != null && cageOut != null && cageOut.Length == cage.SimVertCount;
            Matrix4x4 srcL2W = go.transform.localToWorldMatrix;
            float fieldMax = 0f;
            if (cageOut != null)
                for (int ci = 0; ci < cageOut.Length; ci++)
                { float m2 = cageOut[ci].sqrMagnitude; if (m2 > fieldMax) fieldMax = m2; }
            float extraMax = 0f;
            if (cageExtra != null)
                for (int ci = 0; ci < cageExtra.Length; ci++)
                { float m3 = cageExtra[ci].sqrMagnitude; if (m3 > extraMax) extraMax = m3; }
            // the ceiling has to cover the downstream contribution too, or the very
            // contact motion this pass exists to carry gets clamped away
            float folMaxMove = Mathf.Max(0.02f, (Mathf.Sqrt(fieldMax) + Mathf.Sqrt(extraMax)) * 2.5f);
            bool rigidFull = settingsRef == null || settingsRef.cloth.follow.rigidFloat >= 0.999f;
            int frameNow = Time.frameCount;
            p2Frame = (frameNow % 600) == 41;   // self-check frame (see P2Flush)
            if (++p3Tick >= 600) { p3Tick = 0; for (int c = 0; c < P3_N; c++) if (p3Runs[c] < 8) p3Due |= 1 << c; }
            if (++p4Tick >= 600) { p4Tick = 0; if (p4Runs < 8) p4Due = true; }
            bool p5Frame = (frameNow % 600) == 43;   // self-check frame of the skin guard's find step
            batchN = 0;
            for (int fi = followers.Count - 1; fi >= 0; fi--)
            {
                Follower f = followers[fi];
                // usually already baked this frame, while jell-o's solve ran (PreBakeFollowers)
                if (f.bakedFrame != frameNow)
                {
                    CloLap();
                    bool alive = BakeFollower(fi, srcL2W);
                    cloBake += CloLap();
                    if (!alive) continue;
                }
                Matrix4x4 M = f.frameM;
                if (!f.whole && !cageOk) continue;   // cage followers wait out a rebuild frame
                float fit = settingsRef != null ? Mathf.Clamp(settingsRef.cloth.follow.fitStrength, 0f, 3f) : 1f;
                float inf = settingsRef != null ? Mathf.Clamp(settingsRef.cloth.follow.inflate, 0f, 0.1f) : 0f;
                float dyn = settingsRef != null ? Mathf.Clamp(settingsRef.cloth.follow.inflateDyn, 0f, 3f) : 0f;
                Vector3[] cb = f.whole ? (finalVerts != null ? finalVerts : bakedVerts) : cage.simBaked;
                // each group reads the shared cage + its own rest offset and writes only its
                // own slots, so the groups split across cores (results are identical).
                // Every 600 frames the old Vector3 version runs too and must match exactly.
                // (the first 8 checks of a session only: each one re-runs the old version)
                bool wrapCheck = (Time.frameCount % 600) == 37 && wrapChecks < 8 * Mathf.Max(1, followers.Count);
                // Each garment's chain is made ready here and all of them then go out as ONE
                // pool job (RunBatch); self-check and diag frames, tiny garments and anything
                // else the one-job form does not cover run it stage by stage, right away
                FollowJob bj = null;
                if (!wrapCheck && !p2Frame && !followDiag)
                    bj = FusedPrep(f, cb, M, fit, inf, dyn, folMaxMove, rigidFull);
                if (bj != null)
                {
                    // pass4 self-check: this garment's inputs are kept before the job and it is
                    // compared with the stage-by-stage chain after (see FollowCheck)
                    bj.ck4 = p4Due && (frameNow & 1) == (p4Runs & 1);
                    if (bj.ck4) FollowCheckKeep(f);
                    BatchAdd(f, bj);
                    continue;
                }
                FollowChain(f, cb, M, fit, inf, dyn, folMaxMove, rigidFull, wrapCheck);
                FollowFinish(f, M, p5Frame);
            }
            if (batchN > 0)
            {
                RunBatch();
                for (int b = 0; b < batchN; b++)
                {
                    FollowJob j = batchJ[b];
                    Follower f = j.f;
                    if (j.ck4) FollowCheck(f, j, j.cb, j.M, j.fit, j.inf, j.dyn, j.folMaxMove, j.rigidFull);
                    FollowFinish(f, j.M, p5Frame);
                    batchJ[b] = null;
                }
                batchN = 0;
            }
            if (p2Any) P2Flush();
            if (p3Ran != 0) P3Flush();
            if (p4Ran) P4Flush();
        }

        // after a garment's chain: the skin guard, then both uploads
        void FollowFinish(Follower f, Matrix4x4 M, bool p5Frame)
        {
            bool found = f.kFound;
            f.kFound = false;
            if (guardFin != null && f.kRep != null && settingsRef != null && settingsRef.cloth.follow.skinGuard)
            {
                // A pass-through frame leaves every watched skin patch exactly where the
                // guard's rest test expects it, so the guard finds nothing to push. Only
                // cloth the model sinks into the skin (kFix) is guarded even then.
                if (!guardPassThrough || f.kAnyFix || followDiag)
                {
                    if (found && p5Frame && p5Runs[P5_FIND] < 8) GuardFindCheck(f, M);
                    if (p2Frame && !found && p5Runs[P5_GUARD] < 8) GuardCheck(f, M);
                    else ApplySkinGuard(f, M, guardFin, found);
                }
                else if (p2Frame && p2Runs[P2_GUARD] < 8) GuardSkipCheck(f, M);
            }
            if (f.tf != null && settingsRef != null && settingsRef.cloth.follow.tightFit) TightFitApply(f, M);
            cloGuard += CloLap();
            if (fit != null && fit.Armed) fit.CaptureFinal(f, f.verts, M.inverse, f.display);
            SoftBodySuite.Field.VertexStreams.Positions(f.display, f.verts);
            cloUpload += CloLap();
            if (followDiag) FollowDiagFrame(f, M);
            cloDiag += CloLap();
            SoftBodySuite.Field.VertexStreams.Normals(f.display, f.haveN ? f.nrm : null);
            if (!f.boundsSet)
            { f.display.bounds = new Bounds(f.display.bounds.center, f.display.bounds.size + Vector3.one * 2f); f.boundsSet = true; }
            cloUpload += CloLap();
        }

        // One garment's chain stage by stage, a pool job per stage: what runs on self-check
        // and diag frames and for tiny garments, and what the chain check compares against.
        void FollowChain(Follower f, Vector3[] cb, Matrix4x4 M, float fit, float inf, float dyn, float folMaxMove, bool rigidFull, bool wrapCheck)
        {
            int G = f.gRep.Length;
            if (wrapCheck) WrapSnapshot(f);
            WrapAllFast(f, cb, M, fit, inf, dyn, folMaxMove);
            if (wrapCheck) WrapVerify(f, cb, M, fit, inf, dyn, folMaxMove);

            cloWrap += CloLap();
            // driven-area seam polish: SAME sliders as the painted<->unpainted seam.
            // Smooths across the boundary band of the garment and cone-clamps the ramp
            // so the driven edge can't crease or pop through (the clamp runs in
            // ClothFixups below, with the anti-clip passes).
            bool doClamp = false; float clampSlope = 0f;
            if (settingsRef != null && f.gBand.Length > 0 && !(f.allRigid && rigidFull))
            {
                int slv = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.seamLevel), 0, 200);
                float srange = Mathf.Min(settingsRef.jello.seamRange, SEAM_MAXR);
                float smax = settingsRef.jello.seamMaxStretch;
                if ((slv > 0 || smax > 0.0001f) && srange > 0.0002f)
                {
                    // the band's length and weights for this range, made again only when the
                    // range changes (SeamCache); 1f / n per group is a bind constant
                    if (f.bwC == null || srange != f.srangeC) SeamCache(f, srange);
                    int active = f.activeC;
                    // each band group reads the previous pass and writes only its own slot:
                    // the pass splits across cores with identical results
                    int[] bandS = f.gBand; float[] bwS = f.bwC, inv1 = f.gInv1; int[][] adjB = f.gAdj;
                    Vector3[] dA = f.gDisp, dB = f.gDisp2;
                    bool ck3Seam = (p3Due & (1 << P3_SEAM)) != 0 && slv > 0;
                    if (ck3Seam) P2Keep(ref f.ck3A, dA, G);
                    // the two buffers take turns (read one, write the other) instead of a
                    // copy-back after every pass; both start equal, and a slot no pass
                    // writes stays equal in both, so every pass reads exactly what it did
                    if (slv > 0) System.Array.Copy(dA, dB, G);
                    Vector3[] sA = dA, sB = dB;   // even passes read sA, odd passes read sB
                    SoftBodySuite.Field.ParallelLoop.ForPasses(slv, active, 256, delegate (int pass, int lo, int hi)
                    {
                        Vector3[] src = (pass & 1) == 0 ? sA : sB, dst = (pass & 1) == 0 ? sB : sA;
                        for (int i = lo; i < hi; i++)
                        {
                            int gg = bandS[i];
                            float bw2 = bwS[i];
                            int[] nb = adjB[gg];
                            if (bw2 <= 0f || nb.Length < 2) { dst[gg] = src[gg]; continue; }
                            float ax = 0f, ay = 0f, az = 0f;
                            for (int j = 0; j < nb.Length; j++) { Vector3 v = src[nb[j]]; ax += v.x; ay += v.y; az += v.z; }
                            float inv = inv1[gg];
                            Vector3 c0 = src[gg];
                            dst[gg] = new Vector3(c0.x + (ax * inv - c0.x) * bw2, c0.y + (ay * inv - c0.y) * bw2, c0.z + (az * inv - c0.z) * bw2);
                        }
                    });
                    if ((slv & 1) == 1) { dA = sB; dB = sA; }
                    f.gDisp = dA; f.gDisp2 = dB;   // the result is in whichever wrote last
                    if (ck3Seam)
                    {
                        if (f.ck3B == null || f.ck3B.Length != G) f.ck3B = new Vector3[G];
                        P3Arr(P3_SEAM, f.gDisp, SeamPassesRef(f, f.ck3A, f.ck3B, slv, srange), G);
                    }
                    if (smax > 0.0001f) { doClamp = true; clampSlope = smax / Mathf.Max(srange, 0.0005f); }
                }
            }

            // ---- CLOTH-SIDE ANTI-CLIP (the body is never touched) ----
            // Each group knows how far it rested OUTSIDE the body (gOff.z) and what the
            // full wrap would have done (gDnRaw). A garment may drift closer to the skin
            // than its rest gap, but never nearer than `minClear`, so the flesh cannot
            // emerge through it, and the fix is applied entirely to the garment.
            bool doOut = settingsRef != null && settingsRef.cloth.follow.clothOutside;
            float minClear = doOut ? Mathf.Clamp(settingsRef.cloth.follow.minClear, 0f, 0.05f) : 0f;

            // anti-clip floor: whatever the seam smoothing/clamps did above, the protected
            // outward component survives: a close-fitting cup can never be pierced.
            // The floor still obeys the seam RAMP law near the driven edge (a boundary
            // group snapping to full amplitude against undriven neighbours is a tear).
            float pSmax = settingsRef != null ? settingsRef.jello.seamMaxStretch : 0f;
            float pSrange = settingsRef != null ? Mathf.Min(settingsRef.jello.seamRange, SEAM_MAXR) : 0f;
            float pSlope = (pSmax > 0.0001f && pSrange > 0.0005f) ? pSmax / pSrange : -1f;
            bool ckFix = p2Frame && p2Runs[P2_FIX] < 8;
            if (ckFix) P2Keep(ref f.ckG, f.gDisp, G);
            ClothFixups(f, doClamp, clampSlope, doOut, minClear, pSlope);
            if (ckFix)
            {
                ClothFixupsRef(f, f.ckG, doClamp, clampSlope, doOut, minClear, pSlope);
                P2Arr(P2_FIX, f.gDisp, f.ckG, G);
            }

            cloSeam += CloLap();
            // CLOTH FIELD SMOOTHING: diffuse the finished per-group motion over the
            // garment itself. This used to be gated behind 'sharpness', so at the
            // default the slider did nothing at all.
            int clothSm = settingsRef != null ? Mathf.Clamp(Mathf.RoundToInt(settingsRef.cloth.follow.folSmooth), 0, 60) : 0;
            // a garment that is one rigid piece (the bow) is overwritten by the rigid fit
            // below, so smoothing it was ~1/3 of this pass for nothing
            if (f.allRigid && rigidFull) clothSm = 0;
            int[] islS = (f.islN > 0 && rigidFull) ? f.gIsl : null;
            if (clothSm > 0)
            {
                // every pass rewrites every slot, so the two buffers simply take turns
                Vector3[] mA = f.gDisp, mB = f.gDisp2;
                int[][] adjS = f.gAdj; float[] invH = f.gInvH;
                bool ck3Sm = (p3Due & (1 << P3_SMOOTH)) != 0;
                if (ck3Sm) P2Keep(ref f.ck3A, mA, G);
                SoftBodySuite.Field.ParallelLoop.ForPasses(clothSm, G, 256, delegate (int pass, int lo, int hi)
                {
                    Vector3[] src = (pass & 1) == 0 ? mA : mB, dst = (pass & 1) == 0 ? mB : mA;
                    for (int g2 = lo; g2 < hi; g2++)
                    {
                        int[] nb = adjS[g2];
                        if (nb.Length < 2 || (islS != null && islS[g2] >= 0)) { dst[g2] = src[g2]; continue; }
                        float ax = 0f, ay = 0f, az = 0f;
                        for (int j = 0; j < nb.Length; j++) { Vector3 v = src[nb[j]]; ax += v.x; ay += v.y; az += v.z; }
                        float inv = invH[g2];
                        Vector3 c0 = src[g2];
                        dst[g2] = new Vector3(c0.x * 0.5f + ax * inv, c0.y * 0.5f + ay * inv, c0.z * 0.5f + az * inv);
                    }
                });
                if ((clothSm & 1) == 1) { f.gDisp = mB; f.gDisp2 = mA; }
                if (ck3Sm)
                {
                    if (f.ck3B == null || f.ck3B.Length != G) f.ck3B = new Vector3[G];
                    P3Arr(P3_SMOOTH, f.gDisp, SmoothPassesRef(f, f.ck3A, f.ck3B, clothSm, islS), G);
                }
            }

            // valley-gap infill: unbound islands between tracked cloth inherit motion by
            // diffusion from their neighbors (warm-started, converges in a few sweeps).
            // Only the fill tail is walked, in the same order, sums per component.
            if (f.hasFill)
            {
                bool ckFill = p2Frame && p2Runs[P2_FILL] < 8;
                if (ckFill) P2Keep(ref f.ckG, f.gDisp, G);
                Vector3[] gd = f.gDisp; int[][] ga = f.gAdj; int fs = f.fillStart;
                for (int pass = 0; pass < 4; pass++)
                    for (int g2 = fs; g2 < G; g2++)
                    {
                        int[] nb = ga[g2];
                        if (nb.Length == 0) continue;
                        float ax = 0f, ay = 0f, az = 0f;
                        for (int j = 0; j < nb.Length; j++) { Vector3 v = gd[nb[j]]; ax = ax + v.x; ay = ay + v.y; az = az + v.z; }
                        float dn = nb.Length;
                        gd[g2] = new Vector3(ax / dn, ay / dn, az / dn);
                    }
                if (ckFill) { FillRef(f, f.ckG); P2Arr(P2_FILL, f.gDisp, f.ckG, G); }
            }

            cloSmooth += CloLap();
            if (f.islN > 0)
            {
                bool ckRigid = p2Frame && p2Runs[P2_RIGID] < 8 && f.islQ != null;
                if (ckRigid) { P2Keep(ref f.ckG, f.gDisp, G); P2KeepQ(f); }
                bool ck3Rigid = (p3Due & (1 << P3_RIGID)) != 0 && f.islQ != null && RigidOn();
                if (ck3Rigid)
                {
                    P2Keep(ref f.ck3A, f.gDisp, G);
                    if (f.ck3Q == null || f.ck3Q.Length != f.islQ.Length) f.ck3Q = new Quaternion[f.islQ.Length];
                    System.Array.Copy(f.islQ, f.ck3Q, f.islQ.Length);
                }
                RigidIslands(f);
                if (ckRigid)
                {
                    RigidIslandsRef(f, f.ckG, f.ckQ);
                    P2Arr(P2_RIGID, f.gDisp, f.ckG, G);
                    for (int k = 0; k < f.islQ.Length; k++) P2Quat(P2_RIGID, f.islQ[k], f.ckQ[k]);
                }
                if (ck3Rigid)
                {
                    RigidIslandsRef(f, f.ck3A, f.ck3Q);
                    P3Arr(P3_RIGID, f.gDisp, f.ck3A, G);
                    for (int k = 0; k < f.islQ.Length; k++) P3Quat(P3_RIGID, f.islQ[k], f.ck3Q[k]);
                }
            }

            {
                bool ckScat = p2Frame && p2Runs[P2_SCATTER] < 8;
                if (ckScat) P2Keep(ref f.ckV, f.verts, f.verts.Length);
                ScatterGroups(f);
                if (ckScat) { ScatterRef(f, f.ckV); P2Arr(P2_SCATTER, f.verts, f.ckV, f.verts.Length); }
            }
            cloRigid += CloLap();
        }

        // ---- the chain as ONE pool job per garment ----
        // FollowChain hands out a pool job per step (wrap, seam passes, fixups, smoothing,
        // rigid, scatter). Here the steps are the passes of a single ForPasses job over the
        // garment's groups: a stage over groups takes its chunk [lo, hi), a stage over
        // triangles, seam band positions or island bins takes the same share of its own list,
        // [lo * m / G, hi * m / G), which still runs every item exactly once. Every stage that
        // reads what another one wrote is a pass of its own, so the barrier between passes
        // makes it see all of it, as separate jobs did. The buffers are fixed up front by the
        // rules of FollowChain's swaps: D0 = gDisp and D1 = gDisp2 at the start, the seam ends
        // in S, the smoothing in F. No stage reads gDisp or gDisp2 except the rigid fit, and
        // those are set to the end state (F) before the job.
        const int FS_TRI = 0, FS_GROUP = 1, FS_SEAM = 2, FS_FIX = 3, FS_SMOOTH = 4, FS_RIGID = 5, FS_SCATTER = 6, FS_GUARD = 7;
        // more work on a stage's own chunk [lo, hi) once it is done: own slots only
        const int FA_COPY = 1, FA_FIX = 2, FA_SCATTER = 4;

        // one garment's job: the stage list and this frame's inputs, written on the main
        // thread before the job, only read while it runs
        class FollowJob
        {
            public Follower f;
            public int[] stK = new int[0], stP = new int[0], stF = new int[0];   // kind, pass, FA_* bits
            public int stN;
            public Vector3[] cb, co, ce, NR;
            public Matrix4x4 M;
            public float fit, inf, dyn, folMaxMove;
            public Vector3[] D0, D1, S, O, F;
            public int active;
            public bool doClamp, doOut;
            public float clampSlope, minClear, pSlope, amt;
            public int[] islS;
            public bool rig, rigidFull, ck4;            // the rigid fit is part of this chain; the settings it ran with; pass4 check due
            public int guardAt;                         // stage index of the skin guard's find step (-1 = none)
        }

        // The garment's chain made ready as a list of pool stages (RunBatch runs them).
        // Returns null, having changed nothing, where FollowChain has to run instead: a garment
        // too small to go wide (its loops stay on one thread there), or a pass3 check due on
        // this garment.
        FollowJob FusedPrep(Follower f, Vector3[] cb, Matrix4x4 M, float fit, float inf, float dyn, float folMaxMove, bool rigidFull)
        {
            int G = f.gRep.Length;
            if (G < 256 * SoftBodySuite.Field.ParallelLoop.MinScale) return null;
            Vector3[] D0 = f.gDisp, D1 = f.gDisp2;
            if (D0 == null || D1 == null || D0 == D1 || D0.Length != G || D1.Length != G) return null;
            // every setting read as FollowChain reads it
            bool seamRuns = false, doClamp = false; int slv = 0; float srange = 0f, clampSlope = 0f;
            if (settingsRef != null && f.gBand.Length > 0 && !(f.allRigid && rigidFull))
            {
                int sl = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.seamLevel), 0, 200);
                float sr = Mathf.Min(settingsRef.jello.seamRange, SEAM_MAXR);
                float smax = settingsRef.jello.seamMaxStretch;
                if ((sl > 0 || smax > 0.0001f) && sr > 0.0002f)
                {
                    seamRuns = true; slv = sl; srange = sr;
                    if (smax > 0.0001f) { doClamp = true; clampSlope = smax / Mathf.Max(sr, 0.0005f); }
                }
            }
            bool doOut = settingsRef != null && settingsRef.cloth.follow.clothOutside;
            float minClear = doOut ? Mathf.Clamp(settingsRef.cloth.follow.minClear, 0f, 0.05f) : 0f;
            float pSmax = settingsRef != null ? settingsRef.jello.seamMaxStretch : 0f;
            float pSrange = settingsRef != null ? Mathf.Min(settingsRef.jello.seamRange, SEAM_MAXR) : 0f;
            float pSlope = (pSmax > 0.0001f && pSrange > 0.0005f) ? pSmax / pSrange : -1f;
            int clothSm = settingsRef != null ? Mathf.Clamp(Mathf.RoundToInt(settingsRef.cloth.follow.folSmooth), 0, 60) : 0;
            if (f.allRigid && rigidFull) clothSm = 0;
            int[] islS = (f.islN > 0 && rigidFull) ? f.gIsl : null;
            float amt = settingsRef != null ? Mathf.Clamp01(settingsRef.cloth.follow.rigidFloat) : 1f;
            bool rig = f.islN > 0 && !(amt <= 0f) && f.islMem != null && f.islMem.Length == f.islN;
            // a pass3 check due on this garment runs in FollowChain, as before
            if (p3Due != 0)
            {
                if (seamRuns && slv > 0 && (p3Due & (1 << P3_SEAM)) != 0) return null;
                if (clothSm > 0 && (p3Due & (1 << P3_SMOOTH)) != 0) return null;
                if (f.islN > 0 && (p3Due & (1 << P3_RIGID)) != 0 && f.islQ != null && RigidOn()) return null;
            }
            if (seamRuns && (f.bwC == null || srange != f.srangeC)) SeamCache(f, srange);

            FollowJob j = f.fj;
            if (j == null)
            {
                FollowJob nj = new FollowJob();
                nj.f = f;
                f.fj = nj; j = nj;
            }
            j.cb = cb; j.co = cageOut; j.ce = cageExtra; j.NR = f.whole ? bakedNormals : cage.simNormals;
            j.M = M; j.fit = fit; j.inf = inf; j.dyn = dyn; j.folMaxMove = folMaxMove;
            // FollowChain's swaps: an odd number of seam passes ends in D1 (also with an empty
            // band, after the copy), an odd number of smoothing passes in the other buffer
            j.D0 = D0; j.D1 = D1;
            j.S = (seamRuns && (slv & 1) == 1) ? D1 : D0;
            j.O = j.S == D0 ? D1 : D0;
            j.F = (clothSm & 1) == 1 ? j.O : j.S;
            j.active = seamRuns ? f.activeC : 0;
            j.doClamp = doClamp; j.clampSlope = clampSlope; j.doOut = doOut; j.minClear = minClear; j.pSlope = pSlope;
            j.islS = islS; j.amt = amt; j.rig = rig; j.rigidFull = rigidFull;

            // the stages, in FollowChain's order
            FjReserve(j, 6 + slv + clothSm);
            j.stN = 0;
            if (f.tA != null) FjAdd(j, FS_TRI, 0);
            int sg = FjAdd(j, FS_GROUP, 0);
            // the seam's copy of every slot (fill and degenerate ones too), also with an empty band
            if (seamRuns && slv > 0) j.stF[sg] |= FA_COPY;
            int last = -1;   // the last stage over [lo, hi) that reads no verts
            if (seamRuns && slv > 0 && j.active > 0)
            {
                for (int p = 0; p < slv; p++) FjAdd(j, FS_SEAM, p);
                last = FjAdd(j, FS_FIX, 0);
            }
            else j.stF[sg] |= FA_FIX;   // no seam pass in between: the same group, the same chunk
            for (int p = 0; p < clothSm; p++) last = FjAdd(j, FS_SMOOTH, p);
            if (!f.hasFill)
            {
                if (rig) FjAdd(j, FS_RIGID, 0);
                if (!rig && last >= 0) j.stF[last] |= FA_SCATTER;
                else FjAdd(j, FS_SCATTER, 0);
            }

            // the skin guard's find step goes last (not with gap infill: it goes after the second job)
            j.guardAt = -1;
            if (!f.hasFill) FjAddGuard(f, j, M);
            return j;
        }

        // The guard looks at the verts after the scatter, so its find step is a pass of its own
        // behind it. Only where the guard will really run this frame (see FollowFinish): the
        // same tests. The stage lists have room for it (FjReserve in FusedPrep).
        void FjAddGuard(Follower f, FollowJob j, Matrix4x4 M)
        {
            j.guardAt = -1;
            if (guardFin == null || f.kRep == null || settingsRef == null || !settingsRef.cloth.follow.skinGuard) return;
            if (guardPassThrough && !f.kAnyFix && !followDiag) return;
            ClothFollow cf = settingsRef.cloth.follow;
            if (Mathf.Clamp01(cf.guardStrength) <= 0f || guardFin.Length != bakedVerts.Length) return;
            f.kFin = guardFin;
            f.kMi = M.inverse;
            f.kGap = Mathf.Clamp(cf.guardGap, 0f, 0.05f);
            j.guardAt = FjAdd(j, FS_GUARD, 0);
        }

        // ---- every garment's chain as ONE pool job ----
        // The garments' stage lists run side by side: pass p of the job is stage p of each
        // garment that has one, over the garments' groups laid end to end, so a chunk [lo, hi)
        // of the job is a chunk of each garment it overlaps. Garments do not read each other's
        // data and every stage may be cut anywhere (see FollowStage), so this is the same work
        // as one job per garment, with one hand-off and one barrier per pass instead of one
        // per pass per garment.
        FollowJob[] batchJ = new FollowJob[8];
        int[] batchOff = new int[8];
        FollowJob[] fillJ; int[] fillOff;
        int batchN;
        System.Action<int, int, int> batchBody;

        void BatchAdd(Follower f, FollowJob j)
        {
            if (batchN == batchJ.Length)
            {
                System.Array.Resize(ref batchJ, batchN * 2);
                System.Array.Resize(ref batchOff, batchN * 2);
            }
            batchJ[batchN++] = j;
            // the buffers FollowChain's swaps would have ended on
            f.gDisp = j.F; f.gDisp2 = j.F == j.D0 ? j.D1 : j.D0;
        }

        // one chunk of the job: the part of each garment [lo, hi) overlaps
        void BatchChunk(int pass, int lo, int hi)
        {
            for (int b = 0; b < batchN; b++)
            {
                int o = batchOff[b];
                FollowJob j = batchJ[b];
                int e0 = o + j.f.gRep.Length;
                int a = lo > o ? lo : o, e = hi < e0 ? hi : e0;
                if (a < e && pass < j.stN) FollowStage(j, pass, a - o, e - o);
            }
        }

        void RunBatch()
        {
            if (batchBody == null) batchBody = BatchChunk;
            int passes = 0, tot = 0, fills = 0;
            for (int b = 0; b < batchN; b++)
            {
                FollowJob j = batchJ[b];
                batchOff[b] = tot; tot += j.f.gRep.Length;
                if (j.stN > passes) passes = j.stN;
                if (j.f.hasFill) fills++;
            }
            SoftBodySuite.Field.ParallelLoop.ForPasses(passes, tot, 256, batchBody);
            cloWrap += CloLap();   // the one-job chain counts as wrap time
            for (int b = 0; b < batchN; b++) if (batchJ[b].guardAt >= 0) batchJ[b].f.kFound = true;
            if (fills == 0) return;
            // Gap infill: the valley groups are diffused on this thread, then the rigid fit, the
            // scatter and the guard's find step run as a second job over the garments that
            // have infill (the others are finished).
            if (fillJ == null || fillJ.Length < batchN) { fillJ = new FollowJob[batchN]; fillOff = new int[batchN]; }
            int m = 0; tot = 0; passes = 0;
            for (int b = 0; b < batchN; b++)
            {
                FollowJob j = batchJ[b];
                if (!j.f.hasFill) continue;
                FillTail(j.f);
                j.stN = 0;
                if (j.rig) FjAdd(j, FS_RIGID, 0);
                FjAdd(j, FS_SCATTER, 0);
                FjAddGuard(j.f, j, j.M);
                fillJ[m] = j; fillOff[m] = tot; tot += j.f.gRep.Length;
                if (j.stN > passes) passes = j.stN;
                m++;
            }
            cloSmooth += CloLap();
            // BatchChunk reads the batch lists: point them at the infill garments for this job
            FollowJob[] mj = batchJ; int[] mo = batchOff; int mn = batchN;
            batchJ = fillJ; batchOff = fillOff; batchN = m;
            try
            {
                SoftBodySuite.Field.ParallelLoop.ForPasses(passes, tot, 256, batchBody);
                for (int b = 0; b < m; b++) if (fillJ[b].guardAt >= 0) fillJ[b].f.kFound = true;
            }
            finally { batchJ = mj; batchOff = mo; batchN = mn; }   // never leave the lists pointing at the infill set
            cloRigid += CloLap();
        }

        static void FjReserve(FollowJob j, int n)
        {
            if (j.stK.Length >= n) return;
            j.stK = new int[n]; j.stP = new int[n]; j.stF = new int[n];
        }

        static int FjAdd(FollowJob j, int kind, int pass)
        {
            int s = j.stN++;
            j.stK[s] = kind; j.stP[s] = pass; j.stF[s] = 0;
            return s;
        }

        // one chunk of one stage (a pool chunk: nothing in here may start a loop of its own)
        void FollowStage(FollowJob j, int st, int lo, int hi)
        {
            switch (j.stK[st])
            {
                case FS_TRI: FjTri(j, lo, hi); break;
                case FS_GROUP: if (j.f.tA != null) FjGroupTri(j, lo, hi); else FjGroup(j, lo, hi); break;
                case FS_SEAM: FjSeam(j, j.stP[st], lo, hi); break;
                case FS_FIX: FjFix(j, lo, hi); break;
                case FS_SMOOTH: FjSmooth(j, j.stP[st], lo, hi); break;
                case FS_RIGID: FjRigid(j, lo, hi); break;
                case FS_SCATTER: FjScatter(j, lo, hi); break;
                case FS_GUARD: FjGuard(j, lo, hi); break;
            }
            int fl = j.stF[st];
            if (fl == 0) return;
            if ((fl & FA_COPY) != 0) System.Array.Copy(j.D0, lo, j.D1, lo, hi - lo);
            if ((fl & FA_FIX) != 0) FjFix(j, lo, hi);
            if ((fl & FA_SCATTER) != 0) FjScatter(j, lo, hi);
        }

        // WrapAllTri's triangle pass, for the triangles of groups [lo, hi)
        static void FjTri(FollowJob j, int lo, int hi)
        {
            Follower f = j.f;
            int G = f.gRep.Length;
            bool whole = f.whole;
            Vector3[] cb = j.cb, co = j.co, ce = j.ce, NR = j.NR;
            Matrix4x4 M = j.M;
            float m00 = M.m00, m01 = M.m01, m02 = M.m02;
            float m10 = M.m10, m11 = M.m11, m12 = M.m12;
            float m20 = M.m20, m21 = M.m21, m22 = M.m22;
            float[] tF = f.tF; bool[] tDeg = f.tDeg;
            int[] tA = f.tA, tB = f.tB, tC = f.tC;
            int T = tA.Length;
            int t0 = (int)((long)lo * T / G), t1 = (int)((long)hi * T / G);
            for (int t = t0; t < t1; t++)
            {
                int ia = tA[t], ib = tB[t], ic = tC[t];
                float ax, ay, az, bx, by, bz, cx, cy, cz;
                if (whole)
                {
                    ax = cb[ia].x; ay = cb[ia].y; az = cb[ia].z;
                    bx = cb[ib].x; by = cb[ib].y; bz = cb[ib].z;
                    cx = cb[ic].x; cy = cb[ic].y; cz = cb[ic].z;
                }
                else if (ce != null)
                {
                    float sx, sy, sz;
                    sx = cb[ia].x + co[ia].x; sy = cb[ia].y + co[ia].y; sz = cb[ia].z + co[ia].z;
                    ax = sx + ce[ia].x; ay = sy + ce[ia].y; az = sz + ce[ia].z;
                    sx = cb[ib].x + co[ib].x; sy = cb[ib].y + co[ib].y; sz = cb[ib].z + co[ib].z;
                    bx = sx + ce[ib].x; by = sy + ce[ib].y; bz = sz + ce[ib].z;
                    sx = cb[ic].x + co[ic].x; sy = cb[ic].y + co[ic].y; sz = cb[ic].z + co[ic].z;
                    cx = sx + ce[ic].x; cy = sy + ce[ic].y; cz = sz + ce[ic].z;
                }
                else
                {
                    ax = cb[ia].x + co[ia].x; ay = cb[ia].y + co[ia].y; az = cb[ia].z + co[ia].z;
                    bx = cb[ib].x + co[ib].x; by = cb[ib].y + co[ib].y; bz = cb[ib].z + co[ib].z;
                    cx = cb[ic].x + co[ic].x; cy = cb[ic].y + co[ic].y; cz = cb[ic].z + co[ic].z;
                }
                // ---- TriFrame
                float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
                float m1 = (float)System.Math.Sqrt(e1x * e1x + e1y * e1y + e1z * e1z);
                float acx = cx - ax, acy = cy - ay, acz = cz - az;
                float nx = e1y * acz - e1z * acy, ny = e1z * acx - e1x * acz, nz = e1x * acy - e1y * acx;
                float mn = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (m1 < 1e-9f || mn < 1e-12f) { tDeg[t] = true; continue; }
                e1x = e1x / m1; e1y = e1y / m1; e1z = e1z / m1;
                nx = nx / mn; ny = ny / mn; nz = nz / mn;
                float e2x = ny * e1z - nz * e1y, e2y = nz * e1x - nx * e1z, e2z = nx * e1y - ny * e1x;
                // ---- canonical side
                float rx = NR[ia].x + NR[ib].x, ry = NR[ia].y + NR[ib].y, rz = NR[ia].z + NR[ib].z;
                rx = rx + NR[ic].x; ry = ry + NR[ic].y; rz = rz + NR[ic].z;
                float side = nx * rx + ny * ry + nz * rz;
                if (side < 0f) { nx = -nx; ny = -ny; nz = -nz; e2x = -e2x; e2y = -e2y; e2z = -e2z; }
                // ---- nl = M.MultiplyVector(n2).normalized
                float mvx = m00 * nx + m01 * ny + m02 * nz;
                float mvy = m10 * nx + m11 * ny + m12 * nz;
                float mvz = m20 * nx + m21 * ny + m22 * nz;
                float mvm = (float)System.Math.Sqrt(mvx * mvx + mvy * mvy + mvz * mvz);
                float nlx, nly, nlz;
                if (mvm > 1E-05f) { nlx = mvx / mvm; nly = mvy / mvm; nlz = mvz / mvm; }
                else { nlx = 0f; nly = 0f; nlz = 0f; }
                int o = t * WT;
                tF[o] = ax; tF[o + 1] = ay; tF[o + 2] = az;
                tF[o + 3] = bx; tF[o + 4] = by; tF[o + 5] = bz;
                tF[o + 6] = cx; tF[o + 7] = cy; tF[o + 8] = cz;
                tF[o + 9] = e1x; tF[o + 10] = e1y; tF[o + 11] = e1z;
                tF[o + 12] = e2x; tF[o + 13] = e2y; tF[o + 14] = e2z;
                tF[o + 15] = nx; tF[o + 16] = ny; tF[o + 17] = nz;
                tF[o + 18] = nlx; tF[o + 19] = nly; tF[o + 20] = nlz;
                tDeg[t] = false;
            }
        }

        // WrapAllTri's group pass over [lo, hi), into D0
        static void FjGroupTri(FollowJob j, int lo, int hi)
        {
            Follower f = j.f;
            Matrix4x4 M = j.M;
            float m00 = M.m00, m01 = M.m01, m02 = M.m02, m03 = M.m03;
            float m10 = M.m10, m11 = M.m11, m12 = M.m12, m13 = M.m13;
            float m20 = M.m20, m21 = M.m21, m22 = M.m22, m23 = M.m23;
            float fit = j.fit, inf = j.inf, dyn = j.dyn, folMaxMove = j.folMaxMove;
            float[] tF = f.tF; bool[] tDeg = f.tDeg;
            int[] gTri = f.gTri, gRep = f.gRep; bool[] gIsFill = f.gIsFill;
            float[] gwA = f.gwA, gwB = f.gwB, gwC = f.gwC, gFall = f.gFall, gTl = f.gTl, gWClip = f.gWClip;
            float[] gProt = f.gProt, gDnRaw = f.gDnRaw;
            Vector3[] gOff = f.gOff, gOffRest = f.gOffRest, gDisp = j.D0, gNrm = f.gNrm, verts = f.verts;
            for (int g2 = lo; g2 < hi; g2++)
            {
                if (gIsFill[g2]) { gProt[g2] = 0f; continue; }
                int tg = gTri[g2];
                if (tDeg[tg]) { gDisp[g2] = Vector3.zero; gNrm[g2] = Vector3.up; gProt[g2] = 0f; continue; }
                int ob = tg * WT;
                float ax = tF[ob], ay = tF[ob + 1], az = tF[ob + 2];
                float bx = tF[ob + 3], by = tF[ob + 4], bz = tF[ob + 5];
                float cx = tF[ob + 6], cy = tF[ob + 7], cz = tF[ob + 8];
                float e1x = tF[ob + 9], e1y = tF[ob + 10], e1z = tF[ob + 11];
                float e2x = tF[ob + 12], e2y = tF[ob + 13], e2z = tF[ob + 14];
                float nx = tF[ob + 15], ny = tF[ob + 16], nz = tF[ob + 17];
                float nlx = tF[ob + 18], nly = tF[ob + 19], nlz = tF[ob + 20];
                // ---- cp2 = A*wA + B*wB + C*wC
                float wa = gwA[g2], wb = gwB[g2], wc = gwC[g2];
                float pax = ax * wa, pay = ay * wa, paz = az * wa;
                float pbx = bx * wb, pby = by * wb, pbz = bz * wb;
                float pcx = cx * wc, pcy = cy * wc, pcz = cz * wc;
                float qx = pax + pbx, qy = pay + pby, qz = paz + pbz;
                float cpx = qx + pcx, cpy = qy + pcy, cpz = qz + pcz;
                // ---- rotated = e1*off.x + e2*off.y + n2*off.z
                Vector3 off = gOff[g2];
                float r1x = e1x * off.x, r1y = e1y * off.x, r1z = e1z * off.x;
                float r2x = e2x * off.y, r2y = e2y * off.y, r2z = e2z * off.y;
                float r3x = nx * off.z, r3y = ny * off.z, r3z = nz * off.z;
                float rsx = r1x + r2x, rsy = r1y + r2y, rsz = r1z + r2z;
                float rotx = rsx + r3x, roty = rsy + r3y, rotz = rsz + r3z;
                Vector3 orr = gOffRest[g2];
                // ---- wrapSrc = cp2 + Lerp(offRest, rotated, wRot)
                float tl = gTl[g2];
                float lx = orr.x + (rotx - orr.x) * tl, ly = orr.y + (roty - orr.y) * tl, lz = orr.z + (rotz - orr.z) * tl;
                float wsx = cpx + lx, wsy = cpy + ly, wsz = cpz + lz;
                // ---- dlRaw = M.MultiplyPoint3x4(wrapSrc) - verts[rep]
                float px = m00 * wsx + m01 * wsy + m02 * wsz + m03;
                float py = m10 * wsx + m11 * wsy + m12 * wsz + m13;
                float pz = m20 * wsx + m21 * wsy + m22 * wsz + m23;
                Vector3 vr = verts[gRep[g2]];
                float dlx = px - vr.x, dly = py - vr.y, dlz = pz - vr.z;
                // ---- anti-clip split (see WrapAllRef for the reasoning)
                float baseW = gFall[g2] * fit;
                float dn = dlx * nlx + dly * nly + dlz * nlz;
                float t1x = nlx * dn, t1y = nly * dn, t1z = nlz * dn;
                float dtx = dlx - t1x, dty = dly - t1y, dtz = dlz - t1z;
                float wClip = gWClip[g2];
                float outW = Mathf.Max(baseW, wClip);
                float prot = 0f;
                float ox = dtx * baseW, oy = dty * baseW, oz = dtz * baseW;
                if (dn > 0f)
                {
                    float s1 = dn * outW;
                    float ux = nlx * s1, uy = nly * s1, uz = nlz * s1;
                    ox = ox + ux; oy = oy + uy; oz = oz + uz;
                    prot = dn * outW;
                    if (dyn > 0f)
                    {
                        float s2 = dn * outW * dyn;
                        float vx = nlx * s2, vy = nly * s2, vz = nlz * s2;
                        ox = ox + vx; oy = oy + vy; oz = oz + vz;
                        prot += dn * outW * dyn;
                    }
                }
                else
                {
                    float s3 = dn * baseW;
                    float ux = nlx * s3, uy = nly * s3, uz = nlz * s3;
                    ox = ox + ux; oy = oy + uy; oz = oz + uz;
                }
                if (inf > 0f)
                {
                    float add = inf * Mathf.Max(gFall[g2], wClip);
                    float ux = nlx * add, uy = nly * add, uz = nlz * add;
                    ox = ox + ux; oy = oy + uy; oz = oz + uz;
                    prot += add;
                }
                float dlM = (float)System.Math.Sqrt(ox * ox + oy * oy + oz * oz);
                if (dlM > folMaxMove)
                {
                    float rr = folMaxMove / dlM;
                    ox = ox * rr; oy = oy * rr; oz = oz * rr;
                    prot = Mathf.Min(prot, folMaxMove);
                }
                gNrm[g2] = new Vector3(nlx, nly, nlz); gProt[g2] = prot; gDnRaw[g2] = dn;
                gDisp[g2] = new Vector3(ox, oy, oz);
            }
        }

        // WrapAllFast's per-group wrap (no triangle list) over [lo, hi), into D0
        static void FjGroup(FollowJob j, int lo, int hi)
        {
            Follower f = j.f;
            bool whole = f.whole;
            Vector3[] cb = j.cb, co = j.co, ce = j.ce, NR = j.NR;
            Matrix4x4 M = j.M;
            float m00 = M.m00, m01 = M.m01, m02 = M.m02, m03 = M.m03;
            float m10 = M.m10, m11 = M.m11, m12 = M.m12, m13 = M.m13;
            float m20 = M.m20, m21 = M.m21, m22 = M.m22, m23 = M.m23;
            float fit = j.fit, inf = j.inf, dyn = j.dyn, folMaxMove = j.folMaxMove;
            Vector3[] gDisp = j.D0;
            for (int g2 = lo; g2 < hi; g2++)
            {
                if (f.gIsFill[g2]) { f.gProt[g2] = 0f; continue; }
                int ia = f.gA[g2], ib = f.gB[g2], ic = f.gC[g2];
                float ax, ay, az, bx, by, bz, cx, cy, cz;
                if (whole)
                {
                    ax = cb[ia].x; ay = cb[ia].y; az = cb[ia].z;
                    bx = cb[ib].x; by = cb[ib].y; bz = cb[ib].z;
                    cx = cb[ic].x; cy = cb[ic].y; cz = cb[ic].z;
                }
                else if (ce != null)
                {
                    float sx, sy, sz;
                    sx = cb[ia].x + co[ia].x; sy = cb[ia].y + co[ia].y; sz = cb[ia].z + co[ia].z;
                    ax = sx + ce[ia].x; ay = sy + ce[ia].y; az = sz + ce[ia].z;
                    sx = cb[ib].x + co[ib].x; sy = cb[ib].y + co[ib].y; sz = cb[ib].z + co[ib].z;
                    bx = sx + ce[ib].x; by = sy + ce[ib].y; bz = sz + ce[ib].z;
                    sx = cb[ic].x + co[ic].x; sy = cb[ic].y + co[ic].y; sz = cb[ic].z + co[ic].z;
                    cx = sx + ce[ic].x; cy = sy + ce[ic].y; cz = sz + ce[ic].z;
                }
                else
                {
                    ax = cb[ia].x + co[ia].x; ay = cb[ia].y + co[ia].y; az = cb[ia].z + co[ia].z;
                    bx = cb[ib].x + co[ib].x; by = cb[ib].y + co[ib].y; bz = cb[ib].z + co[ib].z;
                    cx = cb[ic].x + co[ic].x; cy = cb[ic].y + co[ic].y; cz = cb[ic].z + co[ic].z;
                }
                // ---- TriFrame
                float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
                float m1 = (float)System.Math.Sqrt(e1x * e1x + e1y * e1y + e1z * e1z);
                float acx = cx - ax, acy = cy - ay, acz = cz - az;
                float nx = e1y * acz - e1z * acy, ny = e1z * acx - e1x * acz, nz = e1x * acy - e1y * acx;
                float mn = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (m1 < 1e-9f || mn < 1e-12f)
                { gDisp[g2] = Vector3.zero; f.gNrm[g2] = Vector3.up; f.gProt[g2] = 0f; continue; }
                e1x = e1x / m1; e1y = e1y / m1; e1z = e1z / m1;
                nx = nx / mn; ny = ny / mn; nz = nz / mn;
                float e2x = ny * e1z - nz * e1y, e2y = nz * e1x - nx * e1z, e2z = nx * e1y - ny * e1x;
                // ---- canonical side
                float rx = NR[ia].x + NR[ib].x, ry = NR[ia].y + NR[ib].y, rz = NR[ia].z + NR[ib].z;
                rx = rx + NR[ic].x; ry = ry + NR[ic].y; rz = rz + NR[ic].z;
                float side = nx * rx + ny * ry + nz * rz;
                if (side < 0f) { nx = -nx; ny = -ny; nz = -nz; e2x = -e2x; e2y = -e2y; e2z = -e2z; }
                // ---- cp2 = A*wA + B*wB + C*wC
                float wa = f.gwA[g2], wb = f.gwB[g2], wc = f.gwC[g2];
                float pax = ax * wa, pay = ay * wa, paz = az * wa;
                float pbx = bx * wb, pby = by * wb, pbz = bz * wb;
                float pcx = cx * wc, pcy = cy * wc, pcz = cz * wc;
                float qx = pax + pbx, qy = pay + pby, qz = paz + pbz;
                float cpx = qx + pcx, cpy = qy + pcy, cpz = qz + pcz;
                // ---- rotated = e1*off.x + e2*off.y + n2*off.z
                Vector3 off = f.gOff[g2];
                float r1x = e1x * off.x, r1y = e1y * off.x, r1z = e1z * off.x;
                float r2x = e2x * off.y, r2y = e2y * off.y, r2z = e2z * off.y;
                float r3x = nx * off.z, r3y = ny * off.z, r3z = nz * off.z;
                float rsx = r1x + r2x, rsy = r1y + r2y, rsz = r1z + r2z;
                float rotx = rsx + r3x, roty = rsy + r3y, rotz = rsz + r3z;
                Vector3 orr = f.gOffRest[g2];
                float offLen = (float)System.Math.Sqrt(orr.x * orr.x + orr.y * orr.y + orr.z * orr.z);
                float wRot = 1f - Mathf.Clamp01((offLen - 0.02f) / 0.06f);
                wRot = wRot * wRot * (3f - 2f * wRot);
                // ---- wrapSrc = cp2 + Lerp(offRest, rotated, wRot)
                float tl = Mathf.Clamp01(wRot);
                float lx = orr.x + (rotx - orr.x) * tl, ly = orr.y + (roty - orr.y) * tl, lz = orr.z + (rotz - orr.z) * tl;
                float wsx = cpx + lx, wsy = cpy + ly, wsz = cpz + lz;
                // ---- dlRaw = M.MultiplyPoint3x4(wrapSrc) - verts[rep]
                float px = m00 * wsx + m01 * wsy + m02 * wsz + m03;
                float py = m10 * wsx + m11 * wsy + m12 * wsz + m13;
                float pz = m20 * wsx + m21 * wsy + m22 * wsz + m23;
                Vector3 vr = f.verts[f.gRep[g2]];
                float dlx = px - vr.x, dly = py - vr.y, dlz = pz - vr.z;
                // ---- nl = M.MultiplyVector(n2).normalized
                float mvx = m00 * nx + m01 * ny + m02 * nz;
                float mvy = m10 * nx + m11 * ny + m12 * nz;
                float mvz = m20 * nx + m21 * ny + m22 * nz;
                float mvm = (float)System.Math.Sqrt(mvx * mvx + mvy * mvy + mvz * mvz);
                float nlx, nly, nlz;
                if (mvm > 1E-05f) { nlx = mvx / mvm; nly = mvy / mvm; nlz = mvz / mvm; }
                else { nlx = 0f; nly = 0f; nlz = 0f; }
                // ---- anti-clip split (see WrapAllRef for the reasoning)
                float baseW = f.gFall[g2] * fit;
                float dn = dlx * nlx + dly * nly + dlz * nlz;
                float t1x = nlx * dn, t1y = nly * dn, t1z = nlz * dn;
                float dtx = dlx - t1x, dty = dly - t1y, dtz = dlz - t1z;
                float wClip = 1f - Mathf.Clamp01((Mathf.Abs(off.z) - 0.01f) / 0.02f);
                float ef = Mathf.Clamp01(f.gSeam[g2] / 0.02f);
                wClip *= ef * ef * (3f - 2f * ef);
                float outW = Mathf.Max(baseW, wClip);
                float prot = 0f;
                float ox = dtx * baseW, oy = dty * baseW, oz = dtz * baseW;
                if (dn > 0f)
                {
                    float s1 = dn * outW;
                    float ux = nlx * s1, uy = nly * s1, uz = nlz * s1;
                    ox = ox + ux; oy = oy + uy; oz = oz + uz;
                    prot = dn * outW;
                    if (dyn > 0f)
                    {
                        float s2 = dn * outW * dyn;
                        float vx = nlx * s2, vy = nly * s2, vz = nlz * s2;
                        ox = ox + vx; oy = oy + vy; oz = oz + vz;
                        prot += dn * outW * dyn;
                    }
                }
                else
                {
                    float s3 = dn * baseW;
                    float ux = nlx * s3, uy = nly * s3, uz = nlz * s3;
                    ox = ox + ux; oy = oy + uy; oz = oz + uz;
                }
                if (inf > 0f)
                {
                    float add = inf * Mathf.Max(f.gFall[g2], wClip);
                    float ux = nlx * add, uy = nly * add, uz = nlz * add;
                    ox = ox + ux; oy = oy + uy; oz = oz + uz;
                    prot += add;
                }
                float dlM = (float)System.Math.Sqrt(ox * ox + oy * oy + oz * oz);
                if (dlM > folMaxMove)
                {
                    float rr = folMaxMove / dlM;
                    ox = ox * rr; oy = oy * rr; oz = oz * rr;
                    prot = Mathf.Min(prot, folMaxMove);
                }
                f.gNrm[g2] = new Vector3(nlx, nly, nlz); f.gProt[g2] = prot; f.gDnRaw[g2] = dn;
                gDisp[g2] = new Vector3(ox, oy, oz);
            }
        }

        // one seam pass over band positions [lo * active / G, hi * active / G): even passes
        // read D0 and write D1, odd ones the other way round
        static void FjSeam(FollowJob j, int pass, int lo, int hi)
        {
            Follower f = j.f;
            int G = f.gRep.Length, active = j.active;
            int i0 = (int)((long)lo * active / G), i1 = (int)((long)hi * active / G);
            Vector3[] src = (pass & 1) == 0 ? j.D0 : j.D1, dst = (pass & 1) == 0 ? j.D1 : j.D0;
            int[] bandS = f.gBand; float[] bwS = f.bwC, inv1 = f.gInv1; int[][] adjB = f.gAdj;
            for (int i = i0; i < i1; i++)
            {
                int gg = bandS[i];
                float bw2 = bwS[i];
                int[] nb = adjB[gg];
                if (bw2 <= 0f || nb.Length < 2) { dst[gg] = src[gg]; continue; }
                float ax = 0f, ay = 0f, az = 0f;
                for (int k = 0; k < nb.Length; k++) { Vector3 v = src[nb[k]]; ax += v.x; ay += v.y; az += v.z; }
                float inv = inv1[gg];
                Vector3 c0 = src[gg];
                dst[gg] = new Vector3(c0.x + (ax * inv - c0.x) * bw2, c0.y + (ay * inv - c0.y) * bw2, c0.z + (az * inv - c0.z) * bw2);
            }
        }

        // ClothFixups' sweep over [lo, hi) of S
        static void FjFix(FollowJob j, int lo, int hi)
        {
            Follower f = j.f;
            bool doClamp = j.doClamp, doOut = j.doOut;
            float slope = j.clampSlope, minClear = j.minClear, pSlope = j.pSlope;
            Vector3[] gd = j.S, gn = f.gNrm, gof = f.gOff;
            float[] seam = f.gSeam, gpr = f.gProt, graw = f.gDnRaw;
            bool[] fill = f.gIsFill;
            for (int g2 = lo; g2 < hi; g2++)
            {
                if (doClamp && seam[g2] <= SEAM_MAXR)
                {
                    float allowed = seam[g2] * slope;
                    Vector3 d = gd[g2];
                    float dm = (float)System.Math.Sqrt(d.x * d.x + d.y * d.y + d.z * d.z);
                    if (dm > allowed && dm > 1e-9f)
                    {
                        float s = allowed / dm;
                        gd[g2] = new Vector3(d.x * s, d.y * s, d.z * s);
                    }
                }
                if (doOut && !fill[g2])   // fill: no surface reference to clamp against
                {
                    float allow = Mathf.Max(0f, Mathf.Abs(gof[g2].z) - minClear);
                    float need = graw[g2] - allow;
                    Vector3 d = gd[g2], n = gn[g2];
                    float cur = d.x * n.x + d.y * n.y + d.z * n.z;
                    if (!(cur >= need))
                    {
                        float add = Mathf.Min(need - cur, 0.03f);   // never teleport a vert
                        float tx = n.x * add, ty = n.y * add, tz = n.z * add;
                        gd[g2] = new Vector3(d.x + tx, d.y + ty, d.z + tz);
                    }
                }
                float prot = gpr[g2];
                if (!(prot <= 0f))
                {
                    if (pSlope > 0f) prot = Mathf.Min(prot, seam[g2] * pSlope);
                    Vector3 d = gd[g2], n = gn[g2];
                    float dn2 = d.x * n.x + d.y * n.y + d.z * n.z;
                    if (dn2 < prot)
                    {
                        float s = prot - dn2;
                        float tx = n.x * s, ty = n.y * s, tz = n.z * s;
                        gd[g2] = new Vector3(d.x + tx, d.y + ty, d.z + tz);
                    }
                }
            }
        }

        // one smoothing pass over [lo, hi): even passes read S and write O, odd ones the
        // other way round
        static void FjSmooth(FollowJob j, int pass, int lo, int hi)
        {
            Follower f = j.f;
            Vector3[] src = (pass & 1) == 0 ? j.S : j.O, dst = (pass & 1) == 0 ? j.O : j.S;
            int[][] adjS = f.gAdj; float[] invH = f.gInvH; int[] islS = j.islS;
            for (int g2 = lo; g2 < hi; g2++)
            {
                int[] nb = adjS[g2];
                if (nb.Length < 2 || (islS != null && islS[g2] >= 0)) { dst[g2] = src[g2]; continue; }
                float ax = 0f, ay = 0f, az = 0f;
                for (int k = 0; k < nb.Length; k++) { Vector3 v = src[nb[k]]; ax += v.x; ay += v.y; az += v.z; }
                float inv = invH[g2];
                Vector3 c0 = src[g2];
                dst[g2] = new Vector3(c0.x * 0.5f + ax * inv, c0.y * 0.5f + ay * inv, c0.z * 0.5f + az * inv);
            }
        }

        // RigidIslands' share for [lo, hi): island bins [lo * bins / G, hi * bins / G) (or
        // islands, without bins). The fit reads gDisp, which is F during the job.
        void FjRigid(FollowJob j, int lo, int hi)
        {
            Follower f = j.f;
            int G = f.gRep.Length;
            float amt = j.amt;
            int[][] bins = f.islBin;
            if (bins != null && bins.Length > 0)
            {
                int nb = bins.Length;
                int b0 = (int)((long)lo * nb / G), b1 = (int)((long)hi * nb / G);
                for (int b = b0; b < b1; b++)
                {
                    int[] ks = bins[b];
                    for (int k = 0; k < ks.Length; k++) RigidIsland(f, ks[k], amt);
                }
            }
            else
            {
                int n = f.islN;
                int k0 = (int)((long)lo * n / G), k1 = (int)((long)hi * n / G);
                for (int k = k0; k < k1; k++) RigidIsland(f, k, amt);
            }
        }

        // ScatterGroups over [lo, hi), from F
        static void FjScatter(FollowJob j, int lo, int hi)
        {
            Follower f = j.f;
            Vector3[] V = f.verts, gd = j.F;
            int[] gms = f.gMemStart, gm = f.gMem;
            for (int g2 = lo; g2 < hi; g2++)
            {
                Vector3 dl = gd[g2];
                int e = gms[g2 + 1];
                for (int m = gms[g2]; m < e; m++)
                {
                    int vi = gm[m];
                    Vector3 v = V[vi];
                    V[vi] = new Vector3(v.x + dl.x, v.y + dl.y, v.z + dl.z);
                }
            }
        }

        // FollowChain's valley-gap infill, on gDisp
        static void FillTail(Follower f)
        {
            int G = f.gRep.Length;
            Vector3[] gd = f.gDisp; int[][] ga = f.gAdj; int fs = f.fillStart;
            for (int pass = 0; pass < 4; pass++)
                for (int g2 = fs; g2 < G; g2++)
                {
                    int[] nb = ga[g2];
                    if (nb.Length == 0) continue;
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int k = 0; k < nb.Length; k++) { Vector3 v = gd[nb[k]]; ax = ax + v.x; ay = ay + v.y; az = az + v.z; }
                    float dn = nb.Length;
                    gd[g2] = new Vector3(ax / dn, ay / dn, az / dn);
                }
        }

        // ---- pass4 self-check: the one-job chain against FollowChain. Due once in 600 frames
        // (the first 8 of a session), it runs the next frame the one-job chain runs, on every
        // garment that runs it then, but only on a frame whose parity matches the run count
        // (even, odd, even, ...): with half rate one parity can be a held frame every time.
        // The one-job chain runs first and its results are kept; then its inputs are put back
        // and FollowChain runs for real, so the frame shows FollowChain's result either way.
        // Compared: which buffer ends as gDisp, both buffers, the verts, the per-group normal,
        // floor and raw normal component, and the rigid fits.
        static int p4Runs;
        int p4Tick = 300, p4Diff, p4All;
        float p4Big;
        bool p4Due, p4Ran;

        class FollowCk
        {
            public Vector3[] d0, d1, v, n; public float[] p, r; public Quaternion[] q;      // the inputs
            public Vector3[] e0, e1, ev, en; public float[] ep, er; public Quaternion[] eq; // the one-job results
        }

        static void P4Keep<T>(ref T[] dst, T[] src)
        {
            int n = src.Length;
            if (dst == null || dst.Length != n) dst = new T[n];
            System.Array.Copy(src, dst, n);
        }

        // before the one-job chain: everything it writes (or FollowChain reads back stale)
        void FollowCheckKeep(Follower f)
        {
            if (f.ck4 == null) f.ck4 = new FollowCk();
            FollowCk c = f.ck4;
            P4Keep(ref c.d0, f.gDisp); P4Keep(ref c.d1, f.gDisp2); P4Keep(ref c.v, f.verts);
            P4Keep(ref c.n, f.gNrm); P4Keep(ref c.p, f.gProt); P4Keep(ref c.r, f.gDnRaw);
            if (f.islQ != null) P4Keep(ref c.q, f.islQ);
        }

        void FollowCheck(Follower f, FollowJob j, Vector3[] cb, Matrix4x4 M, float fit, float inf, float dyn, float folMaxMove, bool rigidFull)
        {
            FollowCk c = f.ck4;
            Vector3[] D0 = j.D0, D1 = j.D1, F = f.gDisp;
            P4Keep(ref c.e0, D0); P4Keep(ref c.e1, D1); P4Keep(ref c.ev, f.verts);
            P4Keep(ref c.en, f.gNrm); P4Keep(ref c.ep, f.gProt); P4Keep(ref c.er, f.gDnRaw);
            if (f.islQ != null) P4Keep(ref c.eq, f.islQ);
            // the inputs back, then the chain stage by stage, for real
            System.Array.Copy(c.d0, D0, D0.Length); System.Array.Copy(c.d1, D1, D1.Length);
            System.Array.Copy(c.v, f.verts, f.verts.Length);
            System.Array.Copy(c.n, f.gNrm, f.gNrm.Length); System.Array.Copy(c.p, f.gProt, f.gProt.Length);
            System.Array.Copy(c.r, f.gDnRaw, f.gDnRaw.Length);
            if (f.islQ != null) System.Array.Copy(c.q, f.islQ, f.islQ.Length);
            f.gDisp = D0; f.gDisp2 = D1;
            FollowChain(f, cb, M, fit, inf, dyn, folMaxMove, rigidFull, false);
            P4Count(f.gDisp == F, float.PositiveInfinity);
            P4Arr(D0, c.e0); P4Arr(D1, c.e1); P4Arr(f.verts, c.ev); P4Arr(f.gNrm, c.en);
            P4Arr(f.gProt, c.ep); P4Arr(f.gDnRaw, c.er);
            if (f.islQ != null)
                for (int k = 0; k < f.islQ.Length; k++)
                {
                    Quaternion a = f.islQ[k], b = c.eq[k];
                    bool same = P2Same(a.x, b.x) && P2Same(a.y, b.y) && P2Same(a.z, b.z) && P2Same(a.w, b.w);
                    P4Count(same, same ? 0f : Mathf.Max(Mathf.Max(P2Gap(a.x, b.x), P2Gap(a.y, b.y)), Mathf.Max(P2Gap(a.z, b.z), P2Gap(a.w, b.w))));
                }
            p4Ran = true;
        }

        void P4Count(bool same, float gap)
        {
            p4All++;
            if (same) return;
            p4Diff++;
            if (gap > p4Big) p4Big = gap;
        }

        void P4Arr(Vector3[] a, Vector3[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                Vector3 u = a[i], v = b[i];
                bool same = P2Same(u.x, v.x) && P2Same(u.y, v.y) && P2Same(u.z, v.z);
                P4Count(same, same ? 0f : Mathf.Max(P2Gap(u.x, v.x), Mathf.Max(P2Gap(u.y, v.y), P2Gap(u.z, v.z))));
            }
        }

        void P4Arr(float[] a, float[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                bool same = P2Same(a[i], b[i]);
                P4Count(same, same ? 0f : P2Gap(a[i], b[i]));
            }
        }

        // main thread, end of the clothes pass
        void P4Flush()
        {
            p4Ran = false; p4Due = false;
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass4 check 'clothes chain': " + p4Diff + " of " + p4All + " differ (largest "
                + p4Big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            p4Runs++;
            p4Diff = 0; p4All = 0; p4Big = 0f;
            if (p4Runs >= 8) for (int i = 0; i < followers.Count; i++) followers[i].ck4 = null;
        }

        // The seam clamp, the cloth-outside push and the anti-clip floor in ONE sweep. Each
        // of them reads and writes only its own group's slot, so doing all three for a
        // group before the next equals three full sweeps. The clamp covers the seam band,
        // which is exactly the groups with gSeam <= SEAM_MAXR (that is how gBand is built).
        // Written per component with the same float roundings as the Vector3 version
        // (ClothFixupsRef, checked on self-check frames).
        void ClothFixups(Follower f, bool doClamp, float slope, bool doOut, float minClear, float pSlope)
        {
            int G = f.gRep.Length;
            SoftBodySuite.Field.ParallelLoop.For(G, 2048, delegate (int lo, int hi)
            {
                Vector3[] gd = f.gDisp, gn = f.gNrm, gof = f.gOff;
                float[] seam = f.gSeam, gpr = f.gProt, graw = f.gDnRaw;
                bool[] fill = f.gIsFill;
                for (int g2 = lo; g2 < hi; g2++)
                {
                    if (doClamp && seam[g2] <= SEAM_MAXR)
                    {
                        float allowed = seam[g2] * slope;
                        Vector3 d = gd[g2];
                        float dm = (float)System.Math.Sqrt(d.x * d.x + d.y * d.y + d.z * d.z);
                        if (dm > allowed && dm > 1e-9f)
                        {
                            float s = allowed / dm;
                            gd[g2] = new Vector3(d.x * s, d.y * s, d.z * s);
                        }
                    }
                    if (doOut && !fill[g2])   // fill: no surface reference to clamp against
                    {
                        float allow = Mathf.Max(0f, Mathf.Abs(gof[g2].z) - minClear);
                        float need = graw[g2] - allow;
                        Vector3 d = gd[g2], n = gn[g2];
                        float cur = d.x * n.x + d.y * n.y + d.z * n.z;
                        if (!(cur >= need))
                        {
                            float add = Mathf.Min(need - cur, 0.03f);   // never teleport a vert
                            float tx = n.x * add, ty = n.y * add, tz = n.z * add;
                            gd[g2] = new Vector3(d.x + tx, d.y + ty, d.z + tz);
                        }
                    }
                    float prot = gpr[g2];
                    if (!(prot <= 0f))
                    {
                        if (pSlope > 0f) prot = Mathf.Min(prot, seam[g2] * pSlope);
                        Vector3 d = gd[g2], n = gn[g2];
                        float dn2 = d.x * n.x + d.y * n.y + d.z * n.z;
                        if (dn2 < prot)
                        {
                            float s = prot - dn2;
                            float tx = n.x * s, ty = n.y * s, tz = n.z * s;
                            gd[g2] = new Vector3(d.x + tx, d.y + ty, d.z + tz);
                        }
                    }
                }
            });
        }

        // The seam clamp, cloth-outside and floor loops as they were written (Vector3
        // operators, one sweep each), over `d` in place of gDisp: ClothFixups' reference.
        void ClothFixupsRef(Follower f, Vector3[] d, bool doClamp, float slope, bool doOut, float minClear, float pSlope)
        {
            int G = f.gRep.Length;
            if (doClamp)
            {
                int[] bandS = f.gBand; float[] seamS = f.gSeam;
                for (int i = 0; i < bandS.Length; i++)
                {
                    int gg = bandS[i];
                    float allowed = seamS[gg] * slope;
                    float dm = d[gg].magnitude;
                    if (dm > allowed && dm > 1e-9f) d[gg] *= allowed / dm;
                }
            }
            if (doOut)
                for (int g2 = 0; g2 < G; g2++)
                {
                    if (f.gIsFill[g2]) continue;
                    float allow = Mathf.Max(0f, Mathf.Abs(f.gOff[g2].z) - minClear);
                    float need = f.gDnRaw[g2] - allow;
                    float cur = Vector3.Dot(d[g2], f.gNrm[g2]);
                    if (cur >= need) continue;
                    float add = Mathf.Min(need - cur, 0.03f);
                    d[g2] += f.gNrm[g2] * add;
                }
            for (int g2 = 0; g2 < G; g2++)
            {
                float prot = f.gProt[g2];
                if (prot <= 0f) continue;
                if (pSlope > 0f) prot = Mathf.Min(prot, f.gSeam[g2] * pSlope);
                float dn2 = Vector3.Dot(d[g2], f.gNrm[g2]);
                if (dn2 < prot) d[g2] += f.gNrm[g2] * (prot - dn2);
            }
        }

        // the valley-gap infill as it was written (every group visited, Vector3 sums)
        void FillRef(Follower f, Vector3[] d)
        {
            int G = f.gRep.Length;
            for (int pass = 0; pass < 4; pass++)
                for (int g2 = 0; g2 < G; g2++)
                {
                    if (!f.gIsFill[g2]) continue;
                    int[] nb = f.gAdj[g2];
                    if (nb.Length == 0) continue;
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += d[nb[j]];
                    d[g2] = avg / nb.Length;
                }
        }

        // each group's motion onto its member render verts (members are disjoint)
        void ScatterGroups(Follower f)
        {
            int G = f.gRep.Length;
            SoftBodySuite.Field.ParallelLoop.For(G, 2048, delegate (int lo, int hi)
            {
                Vector3[] V = f.verts, gd = f.gDisp;
                int[] gms = f.gMemStart, gm = f.gMem;
                for (int g2 = lo; g2 < hi; g2++)
                {
                    Vector3 dl = gd[g2];
                    int e = gms[g2 + 1];
                    for (int m = gms[g2]; m < e; m++)
                    {
                        int vi = gm[m];
                        Vector3 v = V[vi];
                        V[vi] = new Vector3(v.x + dl.x, v.y + dl.y, v.z + dl.z);
                    }
                }
            });
        }

        void ScatterRef(Follower f, Vector3[] verts)
        {
            int G = f.gRep.Length;
            for (int g2 = 0; g2 < G; g2++)
            {
                Vector3 dl = f.gDisp[g2];
                int e = f.gMemStart[g2 + 1];
                for (int m = f.gMemStart[g2]; m < e; m++) verts[f.gMem[m]] += dl;
            }
        }

        // The guard skipped on a pass-through frame, run for real on a self-check frame:
        // it must not move a single vert. Its result stays (the same when the check passes).
        void GuardSkipCheck(Follower f, Matrix4x4 M)
        {
            int n = f.verts.Length;
            P2Keep(ref f.ckV, f.verts, n);
            ApplySkinGuard(f, M, guardFin, false);
            P2Arr(P2_GUARD, f.verts, f.ckV, n);
        }

        // ---- self-checks of the faster clothes code. On a check frame (every 600 frames,
        // the first 8 of a session for each check) the old code runs on copies of the same
        // inputs and every value must match exactly: float ==, so -0 equals +0, and two
        // NaNs count as equal. One log line per check frame, summed over the garments.
        const int P2_WRAP = 0, P2_FIX = 1, P2_FILL = 2, P2_RIGID = 3, P2_SCATTER = 4, P2_GUARD = 5, P2_N = 6;
        static readonly string[] P2Names = { "clothes wrap", "clothes fixups", "clothes fill", "clothes rigid", "clothes scatter", "clothes guard skip" };
        static readonly int[] p2Runs = new int[P2_N];
        readonly int[] p2Diff = new int[P2_N], p2All = new int[P2_N];
        readonly float[] p2Big = new float[P2_N];
        bool p2Frame, p2Any;

        static void P2Keep(ref Vector3[] dst, Vector3[] src, int n)
        {
            if (dst == null || dst.Length != n) dst = new Vector3[n];
            System.Array.Copy(src, dst, n);
        }

        static void P2KeepQ(Follower f)
        {
            int n = f.islQ.Length;
            if (f.ckQ == null || f.ckQ.Length != n) f.ckQ = new Quaternion[n];
            System.Array.Copy(f.islQ, f.ckQ, n);
        }

        static bool P2Same(float a, float b) { return a == b || (float.IsNaN(a) && float.IsNaN(b)); }

        static float P2Gap(float a, float b)
        {
            if (P2Same(a, b)) return 0f;
            float d = System.Math.Abs(a - b);
            return float.IsNaN(d) ? float.PositiveInfinity : d;
        }

        void P2Count(int c, bool same, float gap)
        {
            p2All[c]++;
            if (same) return;
            p2Diff[c]++;
            if (gap > p2Big[c]) p2Big[c] = gap;
        }

        void P2Vec(int c, Vector3 a, Vector3 b)
        {
            bool same = P2Same(a.x, b.x) && P2Same(a.y, b.y) && P2Same(a.z, b.z);
            P2Count(c, same, same ? 0f : Mathf.Max(P2Gap(a.x, b.x), Mathf.Max(P2Gap(a.y, b.y), P2Gap(a.z, b.z))));
            p2Any = true;
        }

        void P2Quat(int c, Quaternion a, Quaternion b)
        {
            bool same = P2Same(a.x, b.x) && P2Same(a.y, b.y) && P2Same(a.z, b.z) && P2Same(a.w, b.w);
            P2Count(c, same, same ? 0f : Mathf.Max(Mathf.Max(P2Gap(a.x, b.x), P2Gap(a.y, b.y)), Mathf.Max(P2Gap(a.z, b.z), P2Gap(a.w, b.w))));
            p2Any = true;
        }

        void P2Arr(int c, Vector3[] a, Vector3[] b, int n)
        {
            for (int i = 0; i < n; i++) P2Vec(c, a[i], b[i]);
            p2Any = true;
        }

        // main thread, end of the clothes pass
        void P2Flush()
        {
            p2Any = false;
            for (int c = 0; c < P2_N; c++)
            {
                if (p2All[c] == 0) continue;
                SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check '" + P2Names[c] + "': " + p2Diff[c] + " of " + p2All[c] + " differ (largest "
                    + p2Big[c].ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
                p2Runs[c]++;
                p2Diff[c] = 0; p2All[c] = 0; p2Big[c] = 0f;
            }
        }

        // ---- pass3 self-checks: the seam and smoothing passes with their cached constants,
        // and the rigid fit written per component in its new island order. Same rules as the
        // ones above, but a check falls due every 600 frames (the first 8 of a session) and
        // runs the next frame its code runs, on every garment that runs it that frame. On the
        // frames in between each site tests one bit of p3Due.
        const int P3_SEAM = 0, P3_SMOOTH = 1, P3_RIGID = 2, P3_N = 3;
        static readonly string[] P3Names = { "clothes seam", "clothes smooth", "clothes rigid" };
        static readonly int[] p3Runs = new int[P3_N];
        readonly int[] p3Diff = new int[P3_N], p3All = new int[P3_N];
        readonly float[] p3Big = new float[P3_N];
        int p3Tick, p3Due, p3Ran;   // p3Ran: the checks that ran this frame

        void P3Count(int c, bool same, float gap)
        {
            p3All[c]++;
            if (same) return;
            p3Diff[c]++;
            if (gap > p3Big[c]) p3Big[c] = gap;
        }

        void P3Arr(int c, Vector3[] a, Vector3[] b, int n)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 u = a[i], v = b[i];
                bool same = P2Same(u.x, v.x) && P2Same(u.y, v.y) && P2Same(u.z, v.z);
                P3Count(c, same, same ? 0f : Mathf.Max(P2Gap(u.x, v.x), Mathf.Max(P2Gap(u.y, v.y), P2Gap(u.z, v.z))));
            }
            p3Ran |= 1 << c;
        }

        void P3Quat(int c, Quaternion a, Quaternion b)
        {
            bool same = P2Same(a.x, b.x) && P2Same(a.y, b.y) && P2Same(a.z, b.z) && P2Same(a.w, b.w);
            P3Count(c, same, same ? 0f : Mathf.Max(Mathf.Max(P2Gap(a.x, b.x), P2Gap(a.y, b.y)), Mathf.Max(P2Gap(a.z, b.z), P2Gap(a.w, b.w))));
            p3Ran |= 1 << c;
        }

        // main thread, end of the clothes pass: one line per check that ran this frame
        void P3Flush()
        {
            for (int c = 0; c < P3_N; c++)
            {
                if ((p3Ran & (1 << c)) == 0) continue;
                p3Due &= ~(1 << c);
                if (p3All[c] == 0) continue;
                SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass3 check '" + P3Names[c] + "': " + p3Diff[c] + " of " + p3All[c] + " differ (largest "
                    + p3Big[c].ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
                p3Runs[c]++;
                p3Diff[c] = 0; p3All[c] = 0; p3Big[c] = 0f;
            }
            p3Ran = 0;
        }

        // the rigid fit does anything at all (RigidIslands' own early out)
        bool RigidOn()
        {
            float amt = settingsRef != null ? Mathf.Clamp01(settingsRef.cloth.follow.rigidFloat) : 1f;
            return !(amt <= 0f);
        }

        // The seam band's length and per-band weights for `srange`, by the statements the
        // seam pass ran every frame: the same expressions on the same floats, so the same
        // bits. gSeam and gBand are bind constants, so only a new range makes them again.
        static void SeamCache(Follower f, float srange)
        {
            int[] band = f.gBand; float[] seam = f.gSeam;
            int active = band.Length;
            for (int i = 0; i < band.Length; i++) if (seam[band[i]] > srange) { active = i; break; }
            float invR = 1f / srange;
            if (f.bwC == null || f.bwC.Length != band.Length) f.bwC = new float[band.Length];
            float[] bw = f.bwC;
            for (int i = 0; i < active; i++) bw[i] = 1f - seam[band[i]] * invR;
            f.activeC = active; f.srangeC = srange;
        }

        // The garment seam passes as they were written (band scan, weights and 1/n made on
        // every pass), one pass after the other over `a` (the input) and `b`: the seam
        // self-check's reference. Returns the buffer holding the result.
        static Vector3[] SeamPassesRef(Follower f, Vector3[] a, Vector3[] b, int slv, float srange)
        {
            int G = f.gRep.Length;
            int active = f.gBand.Length;
            for (int i = 0; i < f.gBand.Length; i++) if (f.gSeam[f.gBand[i]] > srange) { active = i; break; }
            float invR = 1f / srange;
            System.Array.Copy(a, b, G);
            for (int pass = 0; pass < slv; pass++)
            {
                Vector3[] src = (pass & 1) == 0 ? a : b, dst = (pass & 1) == 0 ? b : a;
                for (int i = 0; i < active; i++)
                {
                    int gg = f.gBand[i];
                    float bw2 = 1f - f.gSeam[gg] * invR;
                    int[] nb = f.gAdj[gg];
                    if (bw2 <= 0f || nb.Length < 2) { dst[gg] = src[gg]; continue; }
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = 0; j < nb.Length; j++) { Vector3 v = src[nb[j]]; ax += v.x; ay += v.y; az += v.z; }
                    float inv = 1f / nb.Length;
                    Vector3 c0 = src[gg];
                    dst[gg] = new Vector3(c0.x + (ax * inv - c0.x) * bw2, c0.y + (ay * inv - c0.y) * bw2, c0.z + (az * inv - c0.z) * bw2);
                }
            }
            return (slv & 1) == 1 ? b : a;
        }

        // The cloth field smoothing as it was written (0.5f / n made on every pass), one pass
        // after the other over `a` (the input) and `b`: the smoothing self-check's reference.
        static Vector3[] SmoothPassesRef(Follower f, Vector3[] a, Vector3[] b, int passes, int[] islS)
        {
            int G = f.gRep.Length;
            for (int pass = 0; pass < passes; pass++)
            {
                Vector3[] src = (pass & 1) == 0 ? a : b, dst = (pass & 1) == 0 ? b : a;
                for (int g2 = 0; g2 < G; g2++)
                {
                    int[] nb = f.gAdj[g2];
                    if (nb.Length < 2 || (islS != null && islS[g2] >= 0)) { dst[g2] = src[g2]; continue; }
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = 0; j < nb.Length; j++) { Vector3 v = src[nb[j]]; ax += v.x; ay += v.y; az += v.z; }
                    float inv = 0.5f / nb.Length;
                    Vector3 c0 = src[g2];
                    dst[g2] = new Vector3(c0.x * 0.5f + ax * inv, c0.y * 0.5f + ay * inv, c0.z * 0.5f + az * inv);
                }
            }
            return (passes & 1) == 1 ? b : a;
        }

        readonly List<Vector3> folNrmScratch = new List<Vector3>();


        // The wrap written out per component: the SAME operations in the SAME order with the
        // same float32 roundings as the Vector3/Matrix4x4 version (WrapAllRef): every Vector3
        // temporary or float return value is a float local here. Mono does not inline the
        // operators, so this is ~2x faster with the same numbers.
        void WrapAllFast(Follower f, Vector3[] cb, Matrix4x4 M, float fit, float inf, float dyn, float folMaxMove)
        {
            if (f.tA != null) { WrapAllTri(f, cb, M, fit, inf, dyn, folMaxMove); return; }
            int G = f.gRep.Length;
            bool whole = f.whole;
            Vector3[] co = cageOut, ce = cageExtra;
            Vector3[] NR = whole ? bakedNormals : cage.simNormals;
            bool diag = followDiag && f.dCp != null;
            float m00 = M.m00, m01 = M.m01, m02 = M.m02, m03 = M.m03;
            float m10 = M.m10, m11 = M.m11, m12 = M.m12, m13 = M.m13;
            float m20 = M.m20, m21 = M.m21, m22 = M.m22, m23 = M.m23;
            SoftBodySuite.Field.ParallelLoop.For(G, 256, delegate (int lo, int hi)
            {
                for (int g2 = lo; g2 < hi; g2++)
                {
                    if (f.gIsFill[g2]) { f.gProt[g2] = 0f; continue; }
                    int ia = f.gA[g2], ib = f.gB[g2], ic = f.gC[g2];
                    float ax, ay, az, bx, by, bz, cx, cy, cz;
                    if (whole)
                    {
                        ax = cb[ia].x; ay = cb[ia].y; az = cb[ia].z;
                        bx = cb[ib].x; by = cb[ib].y; bz = cb[ib].z;
                        cx = cb[ic].x; cy = cb[ic].y; cz = cb[ic].z;
                    }
                    else if (ce != null)
                    {
                        float sx, sy, sz;
                        sx = cb[ia].x + co[ia].x; sy = cb[ia].y + co[ia].y; sz = cb[ia].z + co[ia].z;
                        ax = sx + ce[ia].x; ay = sy + ce[ia].y; az = sz + ce[ia].z;
                        sx = cb[ib].x + co[ib].x; sy = cb[ib].y + co[ib].y; sz = cb[ib].z + co[ib].z;
                        bx = sx + ce[ib].x; by = sy + ce[ib].y; bz = sz + ce[ib].z;
                        sx = cb[ic].x + co[ic].x; sy = cb[ic].y + co[ic].y; sz = cb[ic].z + co[ic].z;
                        cx = sx + ce[ic].x; cy = sy + ce[ic].y; cz = sz + ce[ic].z;
                    }
                    else
                    {
                        ax = cb[ia].x + co[ia].x; ay = cb[ia].y + co[ia].y; az = cb[ia].z + co[ia].z;
                        bx = cb[ib].x + co[ib].x; by = cb[ib].y + co[ib].y; bz = cb[ib].z + co[ib].z;
                        cx = cb[ic].x + co[ic].x; cy = cb[ic].y + co[ic].y; cz = cb[ic].z + co[ic].z;
                    }
                    // ---- TriFrame
                    float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
                    float m1 = (float)System.Math.Sqrt(e1x * e1x + e1y * e1y + e1z * e1z);
                    float acx = cx - ax, acy = cy - ay, acz = cz - az;
                    float nx = e1y * acz - e1z * acy, ny = e1z * acx - e1x * acz, nz = e1x * acy - e1y * acx;
                    float mn = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (m1 < 1e-9f || mn < 1e-12f)
                    { f.gDisp[g2] = Vector3.zero; f.gNrm[g2] = Vector3.up; f.gProt[g2] = 0f; continue; }
                    e1x = e1x / m1; e1y = e1y / m1; e1z = e1z / m1;
                    nx = nx / mn; ny = ny / mn; nz = nz / mn;
                    float e2x = ny * e1z - nz * e1y, e2y = nz * e1x - nx * e1z, e2z = nx * e1y - ny * e1x;
                    // ---- canonical side
                    float rx = NR[ia].x + NR[ib].x, ry = NR[ia].y + NR[ib].y, rz = NR[ia].z + NR[ib].z;
                    rx = rx + NR[ic].x; ry = ry + NR[ic].y; rz = rz + NR[ic].z;
                    float side = nx * rx + ny * ry + nz * rz;
                    if (side < 0f) { nx = -nx; ny = -ny; nz = -nz; e2x = -e2x; e2y = -e2y; e2z = -e2z; }
                    // ---- cp2 = A*wA + B*wB + C*wC
                    float wa = f.gwA[g2], wb = f.gwB[g2], wc = f.gwC[g2];
                    float pax = ax * wa, pay = ay * wa, paz = az * wa;
                    float pbx = bx * wb, pby = by * wb, pbz = bz * wb;
                    float pcx = cx * wc, pcy = cy * wc, pcz = cz * wc;
                    float qx = pax + pbx, qy = pay + pby, qz = paz + pbz;
                    float cpx = qx + pcx, cpy = qy + pcy, cpz = qz + pcz;
                    if (diag) { f.dCp[g2] = new Vector3(cpx, cpy, cpz); f.dN[g2] = new Vector3(nx, ny, nz); f.dOk[g2] = true; }
                    // ---- rotated = e1*off.x + e2*off.y + n2*off.z
                    Vector3 off = f.gOff[g2];
                    float r1x = e1x * off.x, r1y = e1y * off.x, r1z = e1z * off.x;
                    float r2x = e2x * off.y, r2y = e2y * off.y, r2z = e2z * off.y;
                    float r3x = nx * off.z, r3y = ny * off.z, r3z = nz * off.z;
                    float rsx = r1x + r2x, rsy = r1y + r2y, rsz = r1z + r2z;
                    float rotx = rsx + r3x, roty = rsy + r3y, rotz = rsz + r3z;
                    Vector3 orr = f.gOffRest[g2];
                    float offLen = (float)System.Math.Sqrt(orr.x * orr.x + orr.y * orr.y + orr.z * orr.z);
                    float wRot = 1f - Mathf.Clamp01((offLen - 0.02f) / 0.06f);
                    wRot = wRot * wRot * (3f - 2f * wRot);
                    // ---- wrapSrc = cp2 + Lerp(offRest, rotated, wRot)
                    float tl = Mathf.Clamp01(wRot);
                    float lx = orr.x + (rotx - orr.x) * tl, ly = orr.y + (roty - orr.y) * tl, lz = orr.z + (rotz - orr.z) * tl;
                    float wsx = cpx + lx, wsy = cpy + ly, wsz = cpz + lz;
                    // ---- dlRaw = M.MultiplyPoint3x4(wrapSrc) - verts[rep]
                    float px = m00 * wsx + m01 * wsy + m02 * wsz + m03;
                    float py = m10 * wsx + m11 * wsy + m12 * wsz + m13;
                    float pz = m20 * wsx + m21 * wsy + m22 * wsz + m23;
                    Vector3 vr = f.verts[f.gRep[g2]];
                    float dlx = px - vr.x, dly = py - vr.y, dlz = pz - vr.z;
                    // ---- nl = M.MultiplyVector(n2).normalized
                    float mvx = m00 * nx + m01 * ny + m02 * nz;
                    float mvy = m10 * nx + m11 * ny + m12 * nz;
                    float mvz = m20 * nx + m21 * ny + m22 * nz;
                    float mvm = (float)System.Math.Sqrt(mvx * mvx + mvy * mvy + mvz * mvz);
                    float nlx, nly, nlz;
                    if (mvm > 1E-05f) { nlx = mvx / mvm; nly = mvy / mvm; nlz = mvz / mvm; }
                    else { nlx = 0f; nly = 0f; nlz = 0f; }
                    // ---- anti-clip split (see WrapAllRef for the reasoning)
                    float baseW = f.gFall[g2] * fit;
                    float dn = dlx * nlx + dly * nly + dlz * nlz;
                    float t1x = nlx * dn, t1y = nly * dn, t1z = nlz * dn;
                    float dtx = dlx - t1x, dty = dly - t1y, dtz = dlz - t1z;
                    float wClip = 1f - Mathf.Clamp01((Mathf.Abs(off.z) - 0.01f) / 0.02f);
                    float ef = Mathf.Clamp01(f.gSeam[g2] / 0.02f);
                    wClip *= ef * ef * (3f - 2f * ef);
                    float outW = Mathf.Max(baseW, wClip);
                    float prot = 0f;
                    float ox = dtx * baseW, oy = dty * baseW, oz = dtz * baseW;
                    if (dn > 0f)
                    {
                        float s1 = dn * outW;
                        float ux = nlx * s1, uy = nly * s1, uz = nlz * s1;
                        ox = ox + ux; oy = oy + uy; oz = oz + uz;
                        prot = dn * outW;
                        if (dyn > 0f)
                        {
                            float s2 = dn * outW * dyn;
                            float vx = nlx * s2, vy = nly * s2, vz = nlz * s2;
                            ox = ox + vx; oy = oy + vy; oz = oz + vz;
                            prot += dn * outW * dyn;
                        }
                    }
                    else
                    {
                        float s3 = dn * baseW;
                        float ux = nlx * s3, uy = nly * s3, uz = nlz * s3;
                        ox = ox + ux; oy = oy + uy; oz = oz + uz;
                    }
                    if (inf > 0f)
                    {
                        float add = inf * Mathf.Max(f.gFall[g2], wClip);
                        float ux = nlx * add, uy = nly * add, uz = nlz * add;
                        ox = ox + ux; oy = oy + uy; oz = oz + uz;
                        prot += add;
                    }
                    float dlM = (float)System.Math.Sqrt(ox * ox + oy * oy + oz * oz);
                    if (dlM > folMaxMove)
                    {
                        float rr = folMaxMove / dlM;
                        ox = ox * rr; oy = oy * rr; oz = oz * rr;
                        prot = Mathf.Min(prot, folMaxMove);
                    }
                    f.gNrm[g2] = new Vector3(nlx, nly, nlz); f.gProt[g2] = prot; f.gDnRaw[g2] = dn;
                    f.gDisp[g2] = new Vector3(ox, oy, oz);
                }
            });
        }

        // Floats cached per bound triangle in Follower.tF: corners A, B, C, then e1, e2 and
        // n (after the outward flip), then M * n normalised.
        const int WT = 21;

        // WrapAllFast with each bound triangle's frame built ONCE a frame instead of once per
        // group: in cage mode every cage triangle carries several groups. Pass 0 runs the
        // triangle half of WrapAllFast's statements over the unique triangles, pass 1 the
        // group half. Same statements in the same order, so the same numbers (WrapVerify
        // checks it against WrapAllRef). The rotate and floor weights are bind constants.
        void WrapAllTri(Follower f, Vector3[] cb, Matrix4x4 M, float fit, float inf, float dyn, float folMaxMove)
        {
            int G = f.gRep.Length;
            bool whole = f.whole;
            Vector3[] co = cageOut, ce = cageExtra;
            Vector3[] NR = whole ? bakedNormals : cage.simNormals;
            bool diag = followDiag && f.dCp != null;
            float m00 = M.m00, m01 = M.m01, m02 = M.m02, m03 = M.m03;
            float m10 = M.m10, m11 = M.m11, m12 = M.m12, m13 = M.m13;
            float m20 = M.m20, m21 = M.m21, m22 = M.m22, m23 = M.m23;
            SoftBodySuite.Field.ParallelLoop.ForPasses(2, G, 256, delegate (int pass, int lo, int hi)
            {
                // the follower's arrays as locals, once per chunk (nothing swaps them meanwhile)
                float[] tF = f.tF; bool[] tDeg = f.tDeg;
                if (pass == 0)
                {
                    int[] tA = f.tA, tB = f.tB, tC = f.tC;
                    int T = tA.Length;
                    // this chunk's share of the triangles: the cuts follow the group chunks,
                    // so every triangle is still built exactly once
                    int t0 = (int)((long)lo * T / G), t1 = (int)((long)hi * T / G);
                    for (int t = t0; t < t1; t++)
                    {
                        int ia = tA[t], ib = tB[t], ic = tC[t];
                        float ax, ay, az, bx, by, bz, cx, cy, cz;
                        if (whole)
                        {
                            ax = cb[ia].x; ay = cb[ia].y; az = cb[ia].z;
                            bx = cb[ib].x; by = cb[ib].y; bz = cb[ib].z;
                            cx = cb[ic].x; cy = cb[ic].y; cz = cb[ic].z;
                        }
                        else if (ce != null)
                        {
                            float sx, sy, sz;
                            sx = cb[ia].x + co[ia].x; sy = cb[ia].y + co[ia].y; sz = cb[ia].z + co[ia].z;
                            ax = sx + ce[ia].x; ay = sy + ce[ia].y; az = sz + ce[ia].z;
                            sx = cb[ib].x + co[ib].x; sy = cb[ib].y + co[ib].y; sz = cb[ib].z + co[ib].z;
                            bx = sx + ce[ib].x; by = sy + ce[ib].y; bz = sz + ce[ib].z;
                            sx = cb[ic].x + co[ic].x; sy = cb[ic].y + co[ic].y; sz = cb[ic].z + co[ic].z;
                            cx = sx + ce[ic].x; cy = sy + ce[ic].y; cz = sz + ce[ic].z;
                        }
                        else
                        {
                            ax = cb[ia].x + co[ia].x; ay = cb[ia].y + co[ia].y; az = cb[ia].z + co[ia].z;
                            bx = cb[ib].x + co[ib].x; by = cb[ib].y + co[ib].y; bz = cb[ib].z + co[ib].z;
                            cx = cb[ic].x + co[ic].x; cy = cb[ic].y + co[ic].y; cz = cb[ic].z + co[ic].z;
                        }
                        // ---- TriFrame
                        float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
                        float m1 = (float)System.Math.Sqrt(e1x * e1x + e1y * e1y + e1z * e1z);
                        float acx = cx - ax, acy = cy - ay, acz = cz - az;
                        float nx = e1y * acz - e1z * acy, ny = e1z * acx - e1x * acz, nz = e1x * acy - e1y * acx;
                        float mn = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                        if (m1 < 1e-9f || mn < 1e-12f) { tDeg[t] = true; continue; }
                        e1x = e1x / m1; e1y = e1y / m1; e1z = e1z / m1;
                        nx = nx / mn; ny = ny / mn; nz = nz / mn;
                        float e2x = ny * e1z - nz * e1y, e2y = nz * e1x - nx * e1z, e2z = nx * e1y - ny * e1x;
                        // ---- canonical side
                        float rx = NR[ia].x + NR[ib].x, ry = NR[ia].y + NR[ib].y, rz = NR[ia].z + NR[ib].z;
                        rx = rx + NR[ic].x; ry = ry + NR[ic].y; rz = rz + NR[ic].z;
                        float side = nx * rx + ny * ry + nz * rz;
                        if (side < 0f) { nx = -nx; ny = -ny; nz = -nz; e2x = -e2x; e2y = -e2y; e2z = -e2z; }
                        // ---- nl = M.MultiplyVector(n2).normalized
                        float mvx = m00 * nx + m01 * ny + m02 * nz;
                        float mvy = m10 * nx + m11 * ny + m12 * nz;
                        float mvz = m20 * nx + m21 * ny + m22 * nz;
                        float mvm = (float)System.Math.Sqrt(mvx * mvx + mvy * mvy + mvz * mvz);
                        float nlx, nly, nlz;
                        if (mvm > 1E-05f) { nlx = mvx / mvm; nly = mvy / mvm; nlz = mvz / mvm; }
                        else { nlx = 0f; nly = 0f; nlz = 0f; }
                        int o = t * WT;
                        tF[o] = ax; tF[o + 1] = ay; tF[o + 2] = az;
                        tF[o + 3] = bx; tF[o + 4] = by; tF[o + 5] = bz;
                        tF[o + 6] = cx; tF[o + 7] = cy; tF[o + 8] = cz;
                        tF[o + 9] = e1x; tF[o + 10] = e1y; tF[o + 11] = e1z;
                        tF[o + 12] = e2x; tF[o + 13] = e2y; tF[o + 14] = e2z;
                        tF[o + 15] = nx; tF[o + 16] = ny; tF[o + 17] = nz;
                        tF[o + 18] = nlx; tF[o + 19] = nly; tF[o + 20] = nlz;
                        tDeg[t] = false;
                    }
                    return;
                }
                int[] gTri = f.gTri, gRep = f.gRep; bool[] gIsFill = f.gIsFill;
                float[] gwA = f.gwA, gwB = f.gwB, gwC = f.gwC, gFall = f.gFall, gTl = f.gTl, gWClip = f.gWClip;
                float[] gProt = f.gProt, gDnRaw = f.gDnRaw;
                Vector3[] gOff = f.gOff, gOffRest = f.gOffRest, gDisp = f.gDisp, gNrm = f.gNrm, verts = f.verts;
                Vector3[] dCp = f.dCp, dN = f.dN; bool[] dOk = f.dOk;
                for (int g2 = lo; g2 < hi; g2++)
                {
                    if (gIsFill[g2]) { gProt[g2] = 0f; continue; }
                    int tg = gTri[g2];
                    if (tDeg[tg]) { gDisp[g2] = Vector3.zero; gNrm[g2] = Vector3.up; gProt[g2] = 0f; continue; }
                    int ob = tg * WT;
                    float ax = tF[ob], ay = tF[ob + 1], az = tF[ob + 2];
                    float bx = tF[ob + 3], by = tF[ob + 4], bz = tF[ob + 5];
                    float cx = tF[ob + 6], cy = tF[ob + 7], cz = tF[ob + 8];
                    float e1x = tF[ob + 9], e1y = tF[ob + 10], e1z = tF[ob + 11];
                    float e2x = tF[ob + 12], e2y = tF[ob + 13], e2z = tF[ob + 14];
                    float nx = tF[ob + 15], ny = tF[ob + 16], nz = tF[ob + 17];
                    float nlx = tF[ob + 18], nly = tF[ob + 19], nlz = tF[ob + 20];
                    // ---- cp2 = A*wA + B*wB + C*wC
                    float wa = gwA[g2], wb = gwB[g2], wc = gwC[g2];
                    float pax = ax * wa, pay = ay * wa, paz = az * wa;
                    float pbx = bx * wb, pby = by * wb, pbz = bz * wb;
                    float pcx = cx * wc, pcy = cy * wc, pcz = cz * wc;
                    float qx = pax + pbx, qy = pay + pby, qz = paz + pbz;
                    float cpx = qx + pcx, cpy = qy + pcy, cpz = qz + pcz;
                    if (diag) { dCp[g2] = new Vector3(cpx, cpy, cpz); dN[g2] = new Vector3(nx, ny, nz); dOk[g2] = true; }
                    // ---- rotated = e1*off.x + e2*off.y + n2*off.z
                    Vector3 off = gOff[g2];
                    float r1x = e1x * off.x, r1y = e1y * off.x, r1z = e1z * off.x;
                    float r2x = e2x * off.y, r2y = e2y * off.y, r2z = e2z * off.y;
                    float r3x = nx * off.z, r3y = ny * off.z, r3z = nz * off.z;
                    float rsx = r1x + r2x, rsy = r1y + r2y, rsz = r1z + r2z;
                    float rotx = rsx + r3x, roty = rsy + r3y, rotz = rsz + r3z;
                    Vector3 orr = gOffRest[g2];
                    // ---- wrapSrc = cp2 + Lerp(offRest, rotated, wRot)
                    float tl = gTl[g2];
                    float lx = orr.x + (rotx - orr.x) * tl, ly = orr.y + (roty - orr.y) * tl, lz = orr.z + (rotz - orr.z) * tl;
                    float wsx = cpx + lx, wsy = cpy + ly, wsz = cpz + lz;
                    // ---- dlRaw = M.MultiplyPoint3x4(wrapSrc) - verts[rep]
                    float px = m00 * wsx + m01 * wsy + m02 * wsz + m03;
                    float py = m10 * wsx + m11 * wsy + m12 * wsz + m13;
                    float pz = m20 * wsx + m21 * wsy + m22 * wsz + m23;
                    Vector3 vr = verts[gRep[g2]];
                    float dlx = px - vr.x, dly = py - vr.y, dlz = pz - vr.z;
                    // ---- anti-clip split (see WrapAllRef for the reasoning)
                    float baseW = gFall[g2] * fit;
                    float dn = dlx * nlx + dly * nly + dlz * nlz;
                    float t1x = nlx * dn, t1y = nly * dn, t1z = nlz * dn;
                    float dtx = dlx - t1x, dty = dly - t1y, dtz = dlz - t1z;
                    float wClip = gWClip[g2];
                    float outW = Mathf.Max(baseW, wClip);
                    float prot = 0f;
                    float ox = dtx * baseW, oy = dty * baseW, oz = dtz * baseW;
                    if (dn > 0f)
                    {
                        float s1 = dn * outW;
                        float ux = nlx * s1, uy = nly * s1, uz = nlz * s1;
                        ox = ox + ux; oy = oy + uy; oz = oz + uz;
                        prot = dn * outW;
                        if (dyn > 0f)
                        {
                            float s2 = dn * outW * dyn;
                            float vx = nlx * s2, vy = nly * s2, vz = nlz * s2;
                            ox = ox + vx; oy = oy + vy; oz = oz + vz;
                            prot += dn * outW * dyn;
                        }
                    }
                    else
                    {
                        float s3 = dn * baseW;
                        float ux = nlx * s3, uy = nly * s3, uz = nlz * s3;
                        ox = ox + ux; oy = oy + uy; oz = oz + uz;
                    }
                    if (inf > 0f)
                    {
                        float add = inf * Mathf.Max(gFall[g2], wClip);
                        float ux = nlx * add, uy = nly * add, uz = nlz * add;
                        ox = ox + ux; oy = oy + uy; oz = oz + uz;
                        prot += add;
                    }
                    float dlM = (float)System.Math.Sqrt(ox * ox + oy * oy + oz * oz);
                    if (dlM > folMaxMove)
                    {
                        float rr = folMaxMove / dlM;
                        ox = ox * rr; oy = oy * rr; oz = oz * rr;
                        prot = Mathf.Min(prot, folMaxMove);
                    }
                    gNrm[g2] = new Vector3(nlx, nly, nlz); gProt[g2] = prot; gDnRaw[g2] = dn;
                    gDisp[g2] = new Vector3(ox, oy, oz);
                }
            });
        }

        // Bind: the garment's unique bound triangles for WrapAllTri, and the per-group
        // weights the wrap recomputed every frame from bind-only data (gOffRest, gOff.z,
        // gSeam), by the same statements. A whole-body bind has about one group per render
        // triangle; there the triangle pass would only add work, so it keeps the group loop.
        void BuildWrapTris(Follower f, int driven)
        {
            f.tA = null; f.tB = null; f.tC = null; f.gTri = null; f.tF = null; f.tDeg = null;
            int G = f.gRep.Length;
            float[] tlw = new float[G], wcw = new float[G];
            int nv = 0;
            for (int g = 0; g < G; g++)
            {
                if (f.gIsFill[g]) continue;
                Vector3 orr = f.gOffRest[g];
                float offLen = (float)System.Math.Sqrt(orr.x * orr.x + orr.y * orr.y + orr.z * orr.z);
                float wRot = 1f - Mathf.Clamp01((offLen - 0.02f) / 0.06f);
                wRot = wRot * wRot * (3f - 2f * wRot);
                float tl = Mathf.Clamp01(wRot);
                tlw[g] = tl;
                Vector3 off = f.gOff[g];
                float wClip = 1f - Mathf.Clamp01((Mathf.Abs(off.z) - 0.01f) / 0.02f);
                float ef = Mathf.Clamp01(f.gSeam[g] / 0.02f);
                wClip *= ef * ef * (3f - 2f * ef);
                wcw[g] = wClip;
                nv = Mathf.Max(nv, Mathf.Max(f.gA[g], Mathf.Max(f.gB[g], f.gC[g])) + 1);
            }
            f.gTl = tlw; f.gWClip = wcw;
            if (nv <= 0 || nv > 2000000) return;   // the triangle key below needs nv^3 to fit a long
            Dictionary<long, int> map = new Dictionary<long, int>();
            List<int> ta = new List<int>(), tb = new List<int>(), tc = new List<int>();
            int[] gt = new int[G];
            for (int g = 0; g < G; g++)
            {
                if (f.gIsFill[g]) { gt[g] = -1; continue; }
                int a = f.gA[g], b = f.gB[g], c = f.gC[g];
                long key = ((long)a * nv + b) * nv + c;   // the ordered triple: same corners, same order
                int t;
                if (!map.TryGetValue(key, out t)) { t = ta.Count; map[key] = t; ta.Add(a); tb.Add(b); tc.Add(c); }
                gt[g] = t;
            }
            int T = ta.Count;
            if (T == 0 || T * 2 > driven) return;
            f.tA = ta.ToArray(); f.tB = tb.ToArray(); f.tC = tc.ToArray(); f.gTri = gt;
            f.tF = new float[T * WT]; f.tDeg = new bool[T];
        }

        // ---- the fast wrap's self-check: snapshot, run fast, run the reference, compare ----
        static int wrapChecks, wrapMismatchGroups;
        void WrapSnapshot(Follower f)
        {
            int G = f.gRep.Length;
            if (f.ckD == null || f.ckD.Length != G)
            { f.ckD = new Vector3[G]; f.ckN = new Vector3[G]; f.ckP = new float[G]; f.ckR = new float[G];
              f.ckD2 = new Vector3[G]; f.ckN2 = new Vector3[G]; f.ckP2 = new float[G]; f.ckR2 = new float[G]; }
            System.Array.Copy(f.gDisp, f.ckD, G); System.Array.Copy(f.gNrm, f.ckN, G);
            System.Array.Copy(f.gProt, f.ckP, G); System.Array.Copy(f.gDnRaw, f.ckR, G);
        }

        void WrapVerify(Follower f, Vector3[] cb, Matrix4x4 M, float fit, float inf, float dyn, float folMaxMove)
        {
            int G = f.gRep.Length;
            // keep the fast result, put the inputs back, run the reference over them
            System.Array.Copy(f.gDisp, f.ckD2, G); System.Array.Copy(f.gNrm, f.ckN2, G);
            System.Array.Copy(f.gProt, f.ckP2, G); System.Array.Copy(f.gDnRaw, f.ckR2, G);
            System.Array.Copy(f.ckD, f.gDisp, G); System.Array.Copy(f.ckN, f.gNrm, G);
            System.Array.Copy(f.ckP, f.gProt, G); System.Array.Copy(f.ckR, f.gDnRaw, G);
            WrapAllRef(f, cb, M, fit, inf, dyn, folMaxMove);
            int bad = 0, first = -1;
            for (int g = 0; g < G; g++)
            {
                // exact float compares (Vector3 == is approximate in Unity)
                bool same = f.gDisp[g].x == f.ckD2[g].x && f.gDisp[g].y == f.ckD2[g].y && f.gDisp[g].z == f.ckD2[g].z
                    && f.gNrm[g].x == f.ckN2[g].x && f.gNrm[g].y == f.ckN2[g].y && f.gNrm[g].z == f.ckN2[g].z
                    && f.gProt[g] == f.ckP2[g] && f.gDnRaw[g] == f.ckR2[g];
                if (!same) { bad++; if (first < 0) first = g; }
                // the same compare for the pass2 line (NaN == NaN there)
                Vector3 a1 = f.gDisp[g], b1 = f.ckD2[g], a2 = f.gNrm[g], b2 = f.ckN2[g];
                bool same2 = P2Same(a1.x, b1.x) && P2Same(a1.y, b1.y) && P2Same(a1.z, b1.z)
                    && P2Same(a2.x, b2.x) && P2Same(a2.y, b2.y) && P2Same(a2.z, b2.z)
                    && P2Same(f.gProt[g], f.ckP2[g]) && P2Same(f.gDnRaw[g], f.ckR2[g]);
                float gap2 = 0f;
                if (!same2)
                    gap2 = Mathf.Max(Mathf.Max(Mathf.Max(P2Gap(a1.x, b1.x), P2Gap(a1.y, b1.y)), Mathf.Max(P2Gap(a1.z, b1.z), P2Gap(a2.x, b2.x))),
                        Mathf.Max(Mathf.Max(P2Gap(a2.y, b2.y), P2Gap(a2.z, b2.z)), Mathf.Max(P2Gap(f.gProt[g], f.ckP2[g]), P2Gap(f.gDnRaw[g], f.ckR2[g]))));
                P2Count(P2_WRAP, same2, gap2);
            }
            p2Any = true;
            wrapChecks++;
            if (bad > 0) wrapMismatchGroups += bad;
            if (bad > 0 || !f.ckLogged)
            {
                f.ckLogged = true;
                Debug.Log("[Wrap] self-check '" + (f.smr != null ? f.smr.name : "?") + "': " + G + " groups, "
                    + bad + " differ from the reference" + (first >= 0
                        ? " (first g" + first + ": fast " + f.ckD2[first].ToString("F7") + " ref " + f.gDisp[first].ToString("F7") + ")"
                        : "") + "  [checks " + wrapChecks + ", differing groups so far " + wrapMismatchGroups + "]");
            }
            // the reference result stays in place (identical when the check passes)
        }

        // The wrap exactly as it was written with Vector3 operators: the reference the fast
        // version is checked against (WrapVerify), byte for byte.
        void WrapAllRef(Follower f, Vector3[] cb, Matrix4x4 M, float fit, float inf, float dyn, float folMaxMove)
        {
            int G = f.gRep.Length;
            SoftBodySuite.Field.ParallelLoop.For(G, 256, delegate (int lo, int hi)
            {
                for (int g2 = lo; g2 < hi; g2++)
                {
                    if (f.gIsFill[g2]) { f.gProt[g2] = 0f; continue; }   // diffused later, warm-started
                    // Wrap: rebuild the bound tri's frame on the current surface and re-place
                    // the stored rest offset. whole mode rides Jello's final output verts
                    // (post-lerp, seam-smoothed); cage mode rides skinned interp + sim mirror.
                    int ia = f.gA[g2], ib = f.gB[g2], ic = f.gC[g2];
                    Vector3 A2, B2, C2;
                    if (f.whole) { A2 = cb[ia]; B2 = cb[ib]; C2 = cb[ic]; }
                    else if (cageExtra != null)
                    {
                        A2 = cb[ia] + cageOut[ia] + cageExtra[ia];
                        B2 = cb[ib] + cageOut[ib] + cageExtra[ib];
                        C2 = cb[ic] + cageOut[ic] + cageExtra[ic];
                    }
                    else
                    {
                        A2 = cb[ia] + cageOut[ia];
                        B2 = cb[ib] + cageOut[ib];
                        C2 = cb[ic] + cageOut[ic];
                    }
                    Vector3 e1, e2, n2;
                    if (!TriFrame(A2, B2, C2, out e1, out e2, out n2))
                    { f.gDisp[g2] = Vector3.zero; f.gNrm[g2] = Vector3.up; f.gProt[g2] = 0f; continue; }
                    // same canonicalization as at bind: the floor must push out of the body
                    Vector3 nrf = f.whole
                        ? bakedNormals[ia] + bakedNormals[ib] + bakedNormals[ic]
                        : cage.simNormals[ia] + cage.simNormals[ib] + cage.simNormals[ic];
                    if (Vector3.Dot(n2, nrf) < 0f) { n2 = -n2; e2 = -e2; }
                    Vector3 cp2 = A2 * f.gwA[g2] + B2 * f.gwB[g2] + C2 * f.gwC[g2];
                    if (followDiag && f.dCp != null) { f.dCp[g2] = cp2; f.dN[g2] = n2; f.dOk[g2] = true; }
                    Vector3 off = f.gOff[g2];
                    // A wrap re-orients the stored offset by the bound triangle's frame.
                    // That is exact for cloth on the surface, but for a vert bound far
                    // away the offset is a long lever: a degree of triangle wobble becomes
                    // centimetres of motion, and a frame flip becomes a spike. So rotate
                    // the offset only for close cloth and fade to pure translation as the
                    // rest distance grows.
                    Vector3 rotated = e1 * off.x + e2 * off.y + n2 * off.z;
                    float offLen = f.gOffRest[g2].magnitude;
                    float wRot = 1f - Mathf.Clamp01((offLen - 0.02f) / 0.06f);
                    wRot = wRot * wRot * (3f - 2f * wRot);
                    Vector3 wrapSrc = cp2 + Vector3.Lerp(f.gOffRest[g2], rotated, wRot);
                    Vector3 dlRaw = M.MultiplyPoint3x4(wrapSrc) - f.verts[f.gRep[g2]];
                    Vector3 nl = M.MultiplyVector(n2).normalized;

                    // Anti-clip split: only the tangential part obeys falloff/fit and the seam
                    // machinery below. The OUTWARD-normal part (the component that stops the
                    // breast punching through the cup) gets a protected floor for close-
                    // fitting verts (rest clearance |off.z| under ~1 cm, fading out by 3 cm).
                    float baseW = f.gFall[g2] * fit;
                    float dn = Vector3.Dot(dlRaw, nl);
                    Vector3 dt = dlRaw - nl * dn;
                    float wClip = 1f - Mathf.Clamp01((Mathf.Abs(off.z) - 0.01f) / 0.02f);
                    // the floor fades in over the first ~2 cm from the driven edge: an
                    // unprotectable boundary vert can't guard the cup anyway: an uncapped
                    // floor there only re-creates the seam step the smoothing removed
                    float ef = Mathf.Clamp01(f.gSeam[g2] / 0.02f);
                    wClip *= ef * ef * (3f - 2f * ef);
                    float outW = Mathf.Max(baseW, wClip);
                    float prot = 0f;
                    Vector3 dl = dt * baseW;
                    if (dn > 0f)
                    {
                        dl += nl * (dn * outW); prot = dn * outW;
                        if (dyn > 0f) { dl += nl * (dn * outW * dyn); prot += dn * outW * dyn; }
                    }
                    else dl += nl * (dn * baseW);   // inward (body moving away): soft, clampable
                    if (inf > 0f)
                    {
                        float add = inf * Mathf.Max(f.gFall[g2], wClip);
                        dl += nl * add; prot += add;
                    }
                    float dlM = dl.magnitude;
                    if (dlM > folMaxMove) { dl *= folMaxMove / dlM; prot = Mathf.Min(prot, folMaxMove); }
                    f.gNrm[g2] = nl; f.gProt[g2] = prot; f.gDnRaw[g2] = dn;
                    f.gDisp[g2] = dl;
                }
            });
        }

        // Ownership checks + BakeMesh of one garment, results kept on the follower for this
        // frame. False = the follower was dropped (hidden, taken over, mesh swapped).
        bool BakeFollower(int fi, Matrix4x4 srcL2W)
        {
            Follower f = followers[fi];
            if (f.smr == null || f.go == null) { RemoveFollower(fi); return false; }
            // hidden meanwhile (hide panel sets enabled=false): drop the follower and
            // release forceRenderingOff (enabled=false is what hides it, and leaving
            // our flag set would keep the mesh invisible forever after an un-hide)
            if (!f.smr.enabled || !f.smr.gameObject.activeInHierarchy ||
                (settingsRef != null && settingsRef.hiddenMeshes != null && settingsRef.hiddenMeshes.Contains(f.nameC)))
            { SkinnedMeshRenderer pr = f.smr; RemoveFollower(fi, true); Park(pr); return false; }
            // taken off Follow in the garment list: give the original mesh back right now, and
            // park it so it is picked up again if the choice changes
            if (!FollowWanted(f.nameC))
            { SkinnedMeshRenderer pr = f.smr; RemoveFollower(fi, true); Park(pr); return false; }
            // another studio took ownership: they manage visibility now
            if (OtherStudioProxyAlive(f.smr, f.proxyNames)) { SkinnedMeshRenderer pr = f.smr; RemoveFollower(fi, false); Park(pr); return false; }
            f.smr.forceRenderingOff = true;   // we render this mesh while driving it
            f.smr.BakeMesh(f.baked);
            f.baked.GetVertices(scratch);
            if (scratch.Count != f.verts.Length) { SkinnedMeshRenderer pr = f.smr; RemoveFollower(fi); Park(pr); return false; }   // mesh swapped: bind again
            scratch.CopyTo(f.verts);
            if (fit != null && fit.Armed) fit.CaptureSkin(f, f.smr.name, f.verts);
            if (followDiag)
            {
                if (f.skin == null || f.skin.Length != f.verts.Length) f.skin = new Vector3[f.verts.Length];
                scratch.CopyTo(f.skin);
            }
            f.baked.GetNormals(f.nrm);
            f.haveN = f.nrm.Count == f.verts.Length;
            // the follower draws in the garment's position and rotation frame when it is
            // scaled and skinned (see ProxyScale), and follows a scale change here every frame
            Transform ft = f.smr.transform;
            Vector3 fls = ProxyScale.BakeScale(f.smr, ft.lossyScale, f.skinCheck);
            ProxyScale.Sync(f.go.transform, fls);
            f.frameM = (ProxyScale.Scaled(fls) ? ProxyScale.WorldToBake(ft) : ft.worldToLocalMatrix) * srcL2W;
            f.bakedFrame = Time.frameCount;
            return true;
        }

        // The garments' BakeMesh calls (main thread only) done early, while jell-o's cage
        // solve runs on a worker. Nothing between here and the clothes pass moves a bone,
        // so the garments come out exactly as they would later in the frame.
        void PreBakeFollowers()
        {
            if (followers.Count == 0 || go == null) return;
            Matrix4x4 srcL2W = go.transform.localToWorldMatrix;
            System.Diagnostics.Stopwatch sw = preBakeSw;
            sw.Reset(); sw.Start();
            for (int fi = followers.Count - 1; fi >= 0; fi--) BakeFollower(fi, srcL2W);
            cloPreBake += (float)sw.Elapsed.TotalMilliseconds;
        }
        readonly System.Diagnostics.Stopwatch preBakeSw = new System.Diagnostics.Stopwatch();
        float cloPreBake;

        // ---- jell-o's cage solve on a worker, overlapped with PreBakeFollowers ----
        public static bool overlapSolve = true;
        readonly System.Threading.ManualResetEventSlim solveDone = new System.Threading.ManualResetEventSlim(true);
        System.Threading.WaitCallback solveJob;
        System.Exception solveErr; bool solveBroken;
        int solveSubsteps; float solveSdt, solvePdt; Vector3 solveDown;

        // ---- the same solve kicked off BEFORE the collider update ----
        // The worker first interpolates the cage from the body (InterpBaked, moved off the
        // main thread), then integrates and runs iteration 0's edge, bend and tension passes,
        // none of which read collider data. Its first collision scan waits at collideGate
        // until this thread has updated the clouds and resolved the bone colliders. Nothing
        // on this thread writes the body arrays or the cage while the worker runs, and the
        // collider update makes no pool calls. Same inputs, same operations: the same numbers.
        public static bool kickSolve = true;
        readonly System.Threading.ManualResetEventSlim collideGate = new System.Threading.ManualResetEventSlim(false, 0);
        Vector3[] solveBV, solveBN; bool solveInterp;

        void KickSolve(int substeps, float sdt, float pdt, Vector3 localDown)
        {
            solveSubsteps = substeps; solveSdt = sdt; solvePdt = pdt; solveDown = localDown;
            solveBV = bakedVerts; solveBN = bakedNormals; solveInterp = true;
            solveErr = null;
            if (solveJob == null) solveJob = SolveJob;
            collideGate.Reset();
            cageSim.collideGate = collideGate;
            solveDone.Reset();
            solveQueuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            System.Threading.Volatile.Write(ref solveClaim, 0);   // after the reset: see solveClaim
            try { System.Threading.ThreadPool.QueueUserWorkItem(solveJob); }
            catch
            {
                // not started: nothing may wait on it, and no later step may find the gate set
                System.Threading.Volatile.Write(ref solveClaim, 1);
                cageSim.collideGate = null; solveInterp = false; solveDone.Set();
                throw;
            }
        }

        // after the gate is open: wait for the worker, then put the solve back to its plain form
        void JoinSolve()
        {
            SolveHereIfNotStarted();
            SpinThenWait(solveDone, System.Diagnostics.Stopwatch.Frequency / 2000);
            cageSim.collideGate = null;
            solveInterp = false; solveBV = null; solveBN = null;
        }

        // the cage the worker interpolated against the old code on this thread, after the join
        void KickCheck()
        {
            int n = cage.simBaked.Length;
            if (k4B == null || k4B.Length != n) { k4B = new Vector3[n]; k4N = new Vector3[n]; }
            cage.InterpBakedRef(bakedVerts, bakedNormals, k4B, k4N);
            J4Arr(cage.simBaked, k4B, n);
            J4Arr(cage.simNormals, k4N, n);
            J4Log(J4_KICK);
            if (j4Runs[J4_KICK] >= 8) { k4B = null; k4N = null; }
        }

        // On a busy CPU a queued solve can sit for a long time before a pool thread picks it up,
        // while this thread only waits for it. Whoever gets to it first runs it: the worker
        // (SolveJob) or this thread at the join (SolveHereIfNotStarted). Same code on the same
        // inputs, so the same numbers either way. 0 = queued and nobody has it yet. It is set to
        // 0 only after solveDone was reset and the job's fields were written, so a work item
        // left over from a solve that was run here can only ever pick up a complete job.
        int solveClaim = 1;
        long solveQueuedAt;
        // perf probes (read and reset by the plugin's perf line): solves taken over by the main
        // thread, and the longest wait between queueing a solve and a worker starting it
        public static int solveRanHere;
        public static float solveStartMaxMs;

        void SolveJob(object state)
        {
            if (System.Threading.Interlocked.Exchange(ref solveClaim, 1) != 0) return;   // run here already
            float ms = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - solveQueuedAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            if (ms > solveStartMaxMs) solveStartMaxMs = ms;
            RunSolve();
        }

        void SolveHereIfNotStarted()
        {
            if (System.Threading.Interlocked.Exchange(ref solveClaim, 1) == 0) { solveRanHere++; RunSolve(); }
        }

        void RunSolve()
        {
            try
            {
                if (solveInterp) cage.InterpBaked(solveBV, solveBN);
                for (int s = 0; s < solveSubsteps; s++)
                    cageSim.StepDynamics(cage.simBaked, cage.simNormals, solveSdt, solveDown, null);
                System.Array.Clear(cage.simDisp, 0, cage.simDisp.Length);
                cageSim.FieldAndWrite(cage.simBaked, cage.simNormals, cage.simDisp, solvePdt, SimsAsList(), null);
            }
            catch (System.Exception e) { solveErr = e; }
            finally { solveDone.Set(); }
        }

        // Watch the flag in short spins for up to `ticks` before the event's own Wait. The
        // solve usually ends a few tens of us after the garment bakes, and the event's
        // default spin checks back in ever longer steps (12, 25, 50, 100 us with 32 threads),
        // so it noticed late. IsSet is a volatile read: every write of the solve is visible.
        static void SpinThenWait(System.Threading.ManualResetEventSlim e, long ticks)
        {
            if (e.IsSet) return;
            long until = System.Diagnostics.Stopwatch.GetTimestamp() + ticks;
            while (!e.IsSet && System.Diagnostics.Stopwatch.GetTimestamp() < until) System.Threading.Thread.SpinWait(20);
            if (!e.IsSet) e.Wait();
        }

        // =====================================================================
        // FOLLOW DIAGNOSTICS
        // Written for a second avatar where a bow on the top tears into shards and the
        // top clips with every follow option maxed. Raising the range and shifting the
        // zone forward changed nothing, so range is not what stops those verts binding.
        // At bind: per garment, why each part did or did not bind, its bone, and its
        // distance to the body. Every 2 s: how far the cloth moved, the worst stretched
        // edge (the shard) and how much bound cloth sits inside the body (the clip).
        // A CSV per garment lands next to the configs for offline digging.
        // =====================================================================
        // Off by default: it cost ~5 ms a frame on three garments (measured). The plugin
        // turns it on together with the collider view (F10 / Show colliders).
        public static bool followDiag = false;
        // garments already reported this session; cleared when the follower set is rebuilt
        readonly HashSet<string> diagReported = new HashSet<string>();
        const int FD_FREE = 0, FD_BOUND = 1, FD_FILL = 2, FD_BONE = 3, FD_FAR = 4, FD_NOHIT = 5, FD_RANGE = 6;
        static readonly string[] FD_NAMES = { "free", "bound", "fill", "boneFilter", "outsideBox", "noSurface", "beyondRange" };

        // ---- flesh fallback for the bone filter --------------------------------
        // A garment rigged to the main leg bone while the region was picked from separate
        // thigh flesh helper bones shares no bone with the region by name or by position,
        // so the gate would drop the whole garment. Used
        // only when the name gate would leave a garment unbound: a vert passes if one of its
        // bones really skins the painted flesh (>= 3% of that bone's skin weight lies in the
        // paint) and the body vert right under it (within 8 cm) is painted (>= 20% of that
        // region's strongest paint). The back of a top and a sleeve still fail the second test.
        HashSet<string> shareBones;          // cached per follower generation
        float[] paintW;                      // per body vert: the strongest enabled region's paint
        Dictionary<long, List<int>> paintGrid;
        Vector3[] paintPts;
        BoneWeight[] bodyBW;                 // the body's skin weights, for the shared-bone test
        string[] bodyBoneNames;
        const float PAINT_CELL = 0.04f;

        void EnsureFleshData()
        {
            if (shareBones != null) return;
            shareBones = new HashSet<string>();
            if (smr == null || smr.sharedMesh == null || bakedVerts == null || cfg == null || cfg.regions == null) return;
            int n = bakedVerts.Length;
            paintW = new float[n];
            for (int ri = 0; ri < cfg.regions.Count; ri++)
            {
                SoftBodySuite.SuiteRegion reg = cfg.regions[ri];
                if (reg == null || !reg.enabled) continue;
                // relative to the region's own strongest paint: a region picked from bone
                // weights can top out at 0.19 (thighs often do), and that is still "painted"
                float rmax = 0f;
                for (int k = 0; k < reg.weight.Count; k++) if (reg.weight[k] > rmax) rmax = reg.weight[k];
                if (rmax <= 1e-4f) continue;
                for (int k = 0; k < reg.vertIndex.Count; k++)
                {
                    int vi = reg.vertIndex[k];
                    float w = reg.weight[k] / rmax;
                    if (vi >= 0 && vi < n && w > paintW[vi]) paintW[vi] = w;
                }
            }
            BoneWeight[] bw = null;
            try { bw = smr.sharedMesh.boneWeights; } catch (System.Exception) { bw = null; }
            Transform[] sb = smr.bones;
            bodyBW = (bw != null && bw.Length == n) ? bw : null;
            if (sb != null)
            {
                bodyBoneNames = new string[sb.Length];
                for (int b = 0; b < sb.Length; b++) bodyBoneNames[b] = sb[b] != null ? sb[b].name : null;
            }
            if (bw != null && sb != null && bw.Length == n)
            {
                float[] tot = new float[sb.Length], inP = new float[sb.Length];
                for (int i = 0; i < n; i++)
                {
                    BoneWeight w = bw[i]; float pw = paintW[i];
                    if (w.boneIndex0 < sb.Length) { tot[w.boneIndex0] += w.weight0; inP[w.boneIndex0] += w.weight0 * pw; }
                    if (w.boneIndex1 < sb.Length) { tot[w.boneIndex1] += w.weight1; inP[w.boneIndex1] += w.weight1 * pw; }
                    if (w.boneIndex2 < sb.Length) { tot[w.boneIndex2] += w.weight2; inP[w.boneIndex2] += w.weight2 * pw; }
                    if (w.boneIndex3 < sb.Length) { tot[w.boneIndex3] += w.weight3; inP[w.boneIndex3] += w.weight3 * pw; }
                }
                // a bone counts if a real part of its skin lies in the paint (one rig's main leg
                // bones carry 6% of their weight in the thigh paint, the chest 6% in the breasts;
                // hair and arm bones carry none). The skin-under-the-vert test does the rest.
                for (int b = 0; b < sb.Length; b++)
                    if (sb[b] != null && tot[b] > 1f && (inP[b] >= 0.03f * tot[b] || inP[b] >= 10f)) shareBones.Add(sb[b].name);
                if (followDiag)
                {
                    // the 16 bones carrying the most painted weight, with their share
                    List<int> ord = new List<int>();
                    for (int b = 0; b < sb.Length; b++) if (inP[b] > 0f) ord.Add(b);
                    ord.Sort(delegate (int x, int y) { return inP[y].CompareTo(inP[x]); });
                    System.Text.StringBuilder sbd = new System.Text.StringBuilder();
                    for (int k = 0; k < ord.Count && k < 16; k++)
                    {
                        int b = ord[k];
                        sbd.Append(sb[b] != null ? sb[b].name : "?").Append(' ').Append(inP[b].ToString("0")).Append('/')
                           .Append(tot[b].ToString("0")).Append(" (").Append((inP[b] / Mathf.Max(tot[b], 1e-6f) * 100f).ToString("0")).Append("%), ");
                    }
                    int painted = 0; for (int i = 0; i < n; i++) if (paintW[i] > 0f) painted++;
                    Debug.Log("[FollowDiag] painted body verts " + painted + "; bones by painted weight: " + sbd.ToString());
                }
            }
            // clean current-pose body, hashed for "what skin is under this garment vert"
            paintPts = new Vector3[n];
            paintGrid = new Dictionary<long, List<int>>();
            for (int i = 0; i < n; i++)
            {
                paintPts[i] = bakedVerts[i] - (disp != null && i < disp.Length ? disp[i] : Vector3.zero) - UpDispAt(i);
                long key = HashCell(paintPts[i], PAINT_CELL, 0, 0, 0);
                List<int> l;
                if (!paintGrid.TryGetValue(key, out l)) { l = new List<int>(8); paintGrid[key] = l; }
                l.Add(i);
            }
            if (followDiag)
                Debug.Log("[FollowDiag] flesh bones (>= 3% of their weight in the paint): "
                    + string.Join(", ", new List<string>(shareBones).ToArray()));
        }

        int NearestBodyVert(Vector3 q, float maxD)
        {
            int best = -1; float bd = maxD * maxD;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        List<int> l;
                        if (!paintGrid.TryGetValue(HashCell(q, PAINT_CELL, dx, dy, dz), out l)) continue;
                        for (int j = 0; j < l.Count; j++)
                        {
                            float d2 = (paintPts[l[j]] - q).sqrMagnitude;
                            if (d2 < bd) { bd = d2; best = l[j]; }
                        }
                    }
            return best;
        }

        bool SharesBone(BoneWeight gwv, Transform[] gb, int bodyVert)
        {
            if (bodyBW == null || bodyBoneNames == null) return true;   // cannot tell: do not refuse
            BoneWeight bv = bodyBW[bodyVert];
            return BoneIn(gwv.boneIndex0, gwv.weight0, gb, bv) || BoneIn(gwv.boneIndex1, gwv.weight1, gb, bv)
                || BoneIn(gwv.boneIndex2, gwv.weight2, gb, bv) || BoneIn(gwv.boneIndex3, gwv.weight3, gb, bv);
        }

        bool BoneIn(int gIdx, float gW, Transform[] gb, BoneWeight bv)
        {
            if (gW <= 0.05f || gIdx < 0 || gIdx >= gb.Length || gb[gIdx] == null) return false;
            string nm = gb[gIdx].name;
            return Named(bv.boneIndex0, bv.weight0, nm) || Named(bv.boneIndex1, bv.weight1, nm)
                || Named(bv.boneIndex2, bv.weight2, nm) || Named(bv.boneIndex3, bv.weight3, nm);
        }

        bool Named(int bIdx, float w, string nm)
        {
            return w > 0.02f && bIdx >= 0 && bIdx < bodyBoneNames.Length && bodyBoneNames[bIdx] == nm;
        }

        int FleshBoneGate(SkinnedMeshRenderer r, Vector3[] pts, Matrix4x4 toSrc, int[] gOfGlobal, List<int> gFirst, bool[] boneOkG)
        {
            EnsureFleshData();
            lastFleshCand = 0;
            if (shareBones == null || shareBones.Count == 0 || paintGrid == null) return 0;
            Transform[] gb = r.bones;
            BoneWeight[] gw = r.sharedMesh != null ? r.sharedMesh.boneWeights : null;
            if (gb == null || gw == null || gw.Length != pts.Length) return 0;
            bool[] bOk = new bool[gb.Length];
            for (int b = 0; b < gb.Length; b++) bOk[b] = gb[b] != null && shareBones.Contains(gb[b].name);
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
            for (int gg = 0; gg < boneOkG.Length; gg++) if (cand[gg] && !boneOkG[gg]) lastFleshCand++;
            int added = 0, refused = 0;
            for (int gg = 0; gg < boneOkG.Length; gg++)
            {
                if (boneOkG[gg] || !cand[gg]) continue;
                int nv = NearestBodyVert(toSrc.MultiplyPoint3x4(pts[gFirst[gg]]), 0.08f);
                if (nv < 0 || paintW[nv] < 0.2f) continue;
                // ...and the garment vert and that skin must share a bone. one rig's breasts hang
                // down to her waist, so the skin "under" the skirt's waistband was breast, and
                // the waistband (Hips / Spine) rode the breast jiggle: 92-111 mm. The leg
                // harness (Right Leg) and the thigh skin (Right Leg + Thigh_R) do share one.
                if (!SharesBone(gw[gFirst[gg]], gb, nv)) { refused++; continue; }
                boneOkG[gg] = true; added++;
            }
            if (followDiag && refused > 0)
                Debug.Log("[FollowDiag] '" + r.name + "': flesh fallback refused " + refused
                    + " groups whose painted skin underneath belongs to other bones");
            return added;
        }

        // World positions of this body's bones named in `names` (the regions' picked bones).
        List<Vector3> RegionBonePositions(HashSet<string> names)
        {
            List<Vector3> outP = new List<Vector3>();
            if (smr == null || smr.bones == null) return outP;
            Transform[] bb = smr.bones;
            for (int i = 0; i < bb.Length; i++)
                if (bb[i] != null && names.Contains(bb[i].name)) outP.Add(bb[i].position);
            return outP;
        }

        static bool OnRegionBone(Vector3 p, List<Vector3> regPos)
        {
            for (int i = 0; i < regPos.Count; i++)
                if ((regPos[i] - p).sqrMagnitude < 0.02f * 0.02f) return true;
            return false;
        }

        // nearest body distance for a vert the binder rejected, ignoring range and gate
        float DiagDist(Vector3 q)
        {
            if (bindGrid == null) return -1f;
            int bt; Vector3 cp, bar; bool via;
            if (!bindGrid.NearestGatedWithin(q, Vector3.zero, 0.35f, 0.10f, out bt, out cp, out bar, out via)) return -1f;
            return (q - cp).magnitude;
        }

        void FollowDiagBind(SkinnedMeshRenderer r, Vector3[] pts, int[] gOfGlobal, List<int> gFirst,
                            int[] whyG, float[] distG, Follower f, float range, bool whole,
                            Vector3 offSrc, int[] tris)
        { FollowDiagBind(r, pts, gOfGlobal, gFirst, whyG, distG, f, range, whole, offSrc, tris, true); }

        // `report` false = a re-bind: only set up the runtime arrays, no log line, no CSV
        void FollowDiagBind(SkinnedMeshRenderer r, Vector3[] pts, int[] gOfGlobal, List<int> gFirst,
                            int[] whyG, float[] distG, Follower f, float range, bool whole,
                            Vector3 offSrc, int[] tris, bool report)
        {
            if (!followDiag) return;
            try
            {
                int nG = gFirst.Count;
                if (!report && f == null) return;
                string[] bn = null; int[] vb = new int[pts.Length];
                for (int i = 0; i < vb.Length; i++) vb[i] = -1;
                if (r.sharedMesh != null && r.bones != null)
                {
                    Transform[] bs = r.bones;
                    bn = new string[bs.Length];
                    for (int b = 0; b < bs.Length; b++) bn[b] = bs[b] != null ? bs[b].name : "?";
                    BoneWeight[] bw = r.sharedMesh.boneWeights;
                    if (bw != null && bw.Length == pts.Length)
                        for (int i = 0; i < bw.Length; i++) vb[i] = bw[i].boneIndex0;   // weight0 is the largest
                }
                int[] cnt = new int[7]; int[] near3 = new int[7]; int[] near10 = new int[7];
                Dictionary<string, int>[] bones = new Dictionary<string, int>[7];
                for (int k = 0; k < 7; k++) bones[k] = new Dictionary<string, int>();
                for (int g = 0; g < nG; g++)
                {
                    int w = whyG[g];
                    cnt[w]++;
                    float d = distG[g];
                    if (d >= 0f && d <= 0.03f) near3[w]++;
                    if (d >= 0f && d <= 0.10f) near10[w]++;
                    int b = vb[gFirst[g]];
                    string key = (bn != null && b >= 0 && b < bn.Length) ? bn[b] : "?";
                    int c0; bones[w].TryGetValue(key, out c0); bones[w][key] = c0 + 1;
                }
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("[FollowDiag] BIND '").Append(r.name).Append("' ").Append(whole ? "whole-body" : "cage")
                  .Append(" range=").Append(range.ToString("0.000")).Append("m offset=").Append(offSrc.ToString("F3"))
                  .Append(" groups=").Append(nG).Append(f == null ? "  ** FAILED (<8 bound) **" : "");
                for (int k = 0; k < 7; k++)
                {
                    if (cnt[k] == 0) continue;
                    sb.Append("\n   ").Append(FD_NAMES[k].PadRight(12)).Append(cnt[k].ToString().PadLeft(6))
                      .Append("   within 3cm of body: ").Append(near3[k]).Append("   within 10cm: ").Append(near10[k])
                      .Append("   bones: ").Append(TopBones(bones[k], 5));
                }
                if (report) Debug.Log(sb.ToString());

                System.Globalization.CultureInfo ic = System.Globalization.CultureInfo.InvariantCulture;
                string path = System.IO.Path.Combine(Application.persistentDataPath,
                    "softfleshfield.followdiag_" + Safe(r.name) + ".csv");
                if (report)
                using (System.IO.StreamWriter w = new System.IO.StreamWriter(path, false))
                {
                    w.WriteLine("group,vert,state,bone,dist_m,x,y,z");
                    for (int g = 0; g < nG; g++)
                    {
                        int v = gFirst[g]; Vector3 p = pts[v]; int b = vb[v];
                        w.WriteLine(g + "," + v + "," + FD_NAMES[whyG[g]] + "," +
                            ((bn != null && b >= 0 && b < bn.Length) ? bn[b] : "?") + "," +
                            distG[g].ToString("0.0000", ic) + "," + p.x.ToString("0.0000", ic) + "," +
                            p.y.ToString("0.0000", ic) + "," + p.z.ToString("0.0000", ic));
                    }
                }

                if (f == null) return;
                f.dBoneNames = bn; f.dBone = vb;
                f.dState = new int[pts.Length];
                for (int i = 0; i < pts.Length; i++) f.dState[i] = whyG[gOfGlobal[i]];
                int G = f.gRep.Length;
                f.dCp = new Vector3[G]; f.dN = new Vector3[G]; f.dOk = new bool[G];
                HashSet<long> seen = new HashSet<long>();
                List<int> ea = new List<int>(), eb = new List<int>();
                if (tris != null)
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                        for (int e = 0; e < 3; e++)
                        {
                            int a = gOfGlobal[tris[t + e]], b = gOfGlobal[tris[t + (e + 1) % 3]];
                            if (a == b) continue;
                            long k2 = a < b ? (((long)a << 32) | (uint)b) : (((long)b << 32) | (uint)a);
                            if (!seen.Add(k2)) continue;
                            ea.Add(gFirst[a]); eb.Add(gFirst[b]);
                        }
                f.dEdgeA = ea.ToArray(); f.dEdgeB = eb.ToArray();
                f.dMinClear = float.MaxValue;
            }
            catch (System.Exception ex) { Debug.LogWarning("[FollowDiag] bind report failed: " + ex.Message); }
        }

        void FollowDiagFrame(Follower f, Matrix4x4 M)
        {
            if (f.skin == null || f.dEdgeA == null) return;
            Vector3[] v = f.verts, s0 = f.skin;
            for (int i = 0; i < v.Length; i++)
            {
                float d = (v[i] - s0[i]).magnitude;
                if (d > f.dMaxDisp) f.dMaxDisp = d;
                if (d > 0.02f) f.dOver20++;
            }
            for (int e = 0; e < f.dEdgeA.Length; e++)
            {
                int a = f.dEdgeA[e], b = f.dEdgeB[e];
                float rest = (s0[a] - s0[b]).magnitude;
                if (rest < 1e-5f) continue;
                float len = (v[a] - v[b]).magnitude;
                float ratio = len / rest;
                if (ratio > 2f) f.dStretch2++;
                // ratios explode on 0.1 mm seam edges; this is what a viewer actually sees
                float grow = len - rest;
                if (grow > 0.005f) f.dTear++;
                if (grow > f.dTearMax)
                {
                    f.dTearMax = grow; f.dTearA = a; f.dTearB = b;
                    f.dTearDispA = (v[a] - s0[a]).magnitude; f.dTearDispB = (v[b] - s0[b]).magnitude;
                }
                if (ratio > f.dMaxStretch)
                {
                    f.dMaxStretch = ratio; f.dWorstA = a; f.dWorstB = b;
                    f.dWorstDispA = (v[a] - s0[a]).magnitude; f.dWorstDispB = (v[b] - s0[b]).magnitude;
                }
            }
            if (f.dOk != null)
            {
                Matrix4x4 Mi = M.inverse;
                for (int g = 0; g < f.gRep.Length; g++)
                {
                    if (!f.dOk[g]) continue;
                    // Only cloth that rested outside its body triangle can clip through it.
                    // A sleeve bound to a chest triangle sits behind that plane by design,
                    // and counting it reported a hoodie "34 cm inside the body".
                    if (f.gOff[g].z < 0f) continue;
                    Vector3 pS = Mi.MultiplyPoint3x4(v[f.gRep[g]]);
                    float c = Vector3.Dot(pS - f.dCp[g], f.dN[g]);
                    if (c < 0f) f.dClip++;
                    if (c < f.dMinClear) f.dMinClear = c;
                }
            }
            f.dFrames++;
            f.dT += Time.deltaTime;
            if (f.dT < 2f) return;
            string wa = DiagDescribe(f, f.dWorstA), wb = DiagDescribe(f, f.dWorstB);
            Debug.Log("[FollowDiag] '" + f.smr.name + "' frames=" + f.dFrames
                + "  maxMove=" + (f.dMaxDisp * 1000f).ToString("0.0") + "mm  verts>20mm/frame=" + (f.dOver20 / f.dFrames)
                + "  worstStretch=x" + f.dMaxStretch.ToString("0.00") + "  edges>x2/frame=" + (f.dStretch2 / f.dFrames)
                + "  grown>5mm/frame=" + (f.dTear / f.dFrames) + " maxGrow=" + (f.dTearMax * 1000f).ToString("0.0") + "mm"
                + "  clipped/frame=" + (f.dClip / f.dFrames) + " of " + f.gRep.Length + " groups"
                + "  deepest=" + (f.dMinClear == float.MaxValue ? "-" : (f.dMinClear * 1000f).ToString("0.0") + "mm")
                + (f.kRep != null ? "  | skinGuard pushed/frame=" + (f.dGuardHits / f.dFrames) + " of " + f.kWatched
                    + " max=" + (f.dGuardMax * 1000f).ToString("0.0") + "mm tooDeep/frame=" + (f.dGuardDeep / f.dFrames) : "")
                + "\n   worst edge: [" + wa + " moved " + (f.dWorstDispA * 1000f).ToString("0.0") + "mm]  <->  ["
                + wb + " moved " + (f.dWorstDispB * 1000f).ToString("0.0") + "mm]"
                + "\n   most grown edge: [" + DiagDescribe(f, f.dTearA) + " moved " + (f.dTearDispA * 1000f).ToString("0.0")
                + "mm guard " + GuardAt(f, f.dTearA) + "]  <->  [" + DiagDescribe(f, f.dTearB) + " moved "
                + (f.dTearDispB * 1000f).ToString("0.0") + "mm guard " + GuardAt(f, f.dTearB) + "]");
            f.dT = 0f; f.dFrames = 0; f.dMaxDisp = 0f; f.dOver20 = 0; f.dMaxStretch = 0f; f.dStretch2 = 0;
            f.dClip = 0; f.dMinClear = float.MaxValue; f.dWorstA = -1; f.dWorstB = -1;
            f.dGuardHits = 0; f.dGuardDeep = 0; f.dGuardMax = 0f; f.dTear = 0; f.dTearMax = 0f;
        }

        // =====================================================================
        // SKIN GUARD
        // The follow above rides a smoothed copy of the body: the region cage, with the
        // field's motion interpolated onto it and blurred ("Cloth smoothing"), and then the
        // cloth's own copy is blurred again after the anti-clip floors, which pulls them
        // back in, so some cloth can end up inside the moving body. On top of that, part of a
        // garment may never bind at all (only-region-bones filter), so nothing ever moves
        // it out of the way of the flesh.
        // This pass runs last, on every garment vert near the skin, bound or not, against
        // the body that is actually rendered this frame. Each watched weld group keeps the
        // body render triangle under it at bind plus its rest gap, and is pushed out along
        // that triangle's current normal whenever it comes nearer than
        // min(rest gap, Min cloth gap). Only where the downstream stage really moved the
        // body: elsewhere the rest fit still holds and the cloth is left exactly as before.
        // Rigid accessories (the bow) are skipped; they already move as one piece.
        // =====================================================================
        bool EnsureGuardGrid()
        {
            if (guardGrid != null && Time.time - guardGridT < 2f) return true;
            if (display == null || bakedVerts == null || bakedNormals == null || bakedNormals.Length != bakedVerts.Length)
                return false;
            int n = bakedVerts.Length;
            guardPts = new Vector3[n];
            for (int i = 0; i < n; i++)
                guardPts[i] = bakedVerts[i] - (disp != null && i < disp.Length ? disp[i] : Vector3.zero) - UpDispAt(i);
            guardTris = display.triangles;
            int nt = guardTris.Length / 3;
            Vector3[] tn = new Vector3[nt];
            for (int t = 0; t < nt; t++)
            {
                Vector3 sN = bakedNormals[guardTris[t * 3]] + bakedNormals[guardTris[t * 3 + 1]] + bakedNormals[guardTris[t * 3 + 2]];
                float m = sN.magnitude;
                tn[t] = m > 1e-9f ? sN / m : Vector3.up;
            }
            guardGrid = new RemeshCage.TriGrid(guardPts, guardTris, 0.02f);
            guardGrid.triNormals = tn;
            guardGridT = Time.time;
            return true;
        }

        static int UfFind(int[] par, int x)
        {
            while (par[x] != x) { par[x] = par[par[x]]; x = par[x]; }
            return x;
        }

        // One guard group's search against the skin for BuildSkinGuard: whether it is watched, its
        // skin triangle, barycentric weights, side and rest height. Shared data is only read and
        // the group writes its own slots, so groups can run side by side.
        void GuardSearchGroup(int gg, Vector3[] pts, List<int> gFirst, List<Vector3> gNormSum, Matrix4x4 toSrc,
                              float reach, float sunk, bool[] sWatch, bool[] sFix, int[] sA, int[] sB, int[] sC,
                              float[] sSgn, float[] sH0, Vector3[] sBar)
        {
            Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]);           // true position, no zone offset
            Vector3 ns = gNormSum[gg];
            Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
            int bt; Vector3 cp, bar; bool via;
            bool watch = guardGrid.NearestGatedWithin(q, nq, 0.35f, reach, out bt, out cp, out bar, out via)
                         && (q - cp).sqrMagnitude <= reach * reach;
            int a = -1, b = -1, c = -1; float sgn = 1f, h0 = 0f; bool fix = false;
            if (watch)
            {
                a = guardTris[bt]; b = guardTris[bt + 1]; c = guardTris[bt + 2];
                Vector3 nr = Vector3.Cross(guardPts[b] - guardPts[a], guardPts[c] - guardPts[a]);
                if (nr.sqrMagnitude < 1e-14f) watch = false;
                else
                {
                    sgn = Vector3.Dot(nr, bakedNormals[a] + bakedNormals[b] + bakedNormals[c]) < 0f ? -1f : 1f;
                    nr = nr.normalized * sgn;
                    h0 = Vector3.Dot(q - cp, nr);
                    // Rests INSIDE this skin. Deeper than 1 cm it is usually not a layer over
                    // it at all (a sleeve over the chest), unless the user says the model
                    // itself sinks the cloth in that far: then it is lifted just above it.
                    fix = sunk > 0f && h0 < 0f && h0 >= -sunk;
                    if (h0 < -0.01f && !fix) watch = false;
                }
            }
            if (!watch) { a = -1; b = -1; c = -1; fix = false; h0 = 0f; }
            sWatch[gg] = watch; sFix[gg] = fix; sA[gg] = a; sB[gg] = b; sC[gg] = c;
            sSgn[gg] = sgn; sH0[gg] = h0; sBar[gg] = bar;
        }

        // 'follower guard': a sample of the groups (every 16th root) searched again on this thread
        // and compared with what the split search stored. The first 3 binds of a session. The
        // reference is a second copy of the code, so a slip in either shows.
        static int guardChecks;
        void GuardCheck(string name, int nGlobal, bool[] gRoot, Vector3[] pts, List<int> gFirst, List<Vector3> gNormSum,
                        Matrix4x4 toSrc, float reach, float sunk, bool[] sWatch, bool[] sFix, int[] sA, int[] sB, int[] sC,
                        float[] sSgn, float[] sH0, Vector3[] sBar)
        {
            guardChecks++;
            int n = 0, bad = 0, seen = 0;
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (!gRoot[gg] || (seen++ & 15) != 0) continue;
                n++;
                Vector3 q = toSrc.MultiplyPoint3x4(pts[gFirst[gg]]);
                Vector3 ns = gNormSum[gg];
                Vector3 nq = ns.sqrMagnitude > 1e-6f ? toSrc.MultiplyVector(ns).normalized : Vector3.zero;
                int bt; Vector3 cp, bar; bool via;
                bool watch = guardGrid.NearestGatedWithin(q, nq, 0.35f, reach, out bt, out cp, out bar, out via)
                             && (q - cp).sqrMagnitude <= reach * reach;
                int a = -1, b = -1, c = -1; float sgn = 1f, h0 = 0f; bool fix = false;
                if (watch)
                {
                    a = guardTris[bt]; b = guardTris[bt + 1]; c = guardTris[bt + 2];
                    Vector3 nr = Vector3.Cross(guardPts[b] - guardPts[a], guardPts[c] - guardPts[a]);
                    if (nr.sqrMagnitude < 1e-14f) watch = false;
                    else
                    {
                        sgn = Vector3.Dot(nr, bakedNormals[a] + bakedNormals[b] + bakedNormals[c]) < 0f ? -1f : 1f;
                        nr = nr.normalized * sgn;
                        h0 = Vector3.Dot(q - cp, nr);
                        fix = sunk > 0f && h0 < 0f && h0 >= -sunk;
                        if (h0 < -0.01f && !fix) watch = false;
                    }
                }
                if (!watch) { a = -1; b = -1; c = -1; fix = false; h0 = 0f; }
                bool same = watch == sWatch[gg] && fix == sFix[gg] && a == sA[gg] && b == sB[gg] && c == sC[gg]
                    && sgn == sSgn[gg] && h0 == sH0[gg]
                    && bar.x == sBar[gg].x && bar.y == sBar[gg].y && bar.z == sBar[gg].z;
                if (!same) bad++;
            }
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'follower guard': " + bad + " of " + n + " differ (largest "
                + (bad == 0 ? "0" : "?") + " m)");
        }

        void BuildSkinGuard(Follower f, string meshName, Matrix4x4 toSrc, Vector3[] pts, int[] gOfGlobal,
                            List<int> gFirst, List<Vector3> gNormSum, int[] localOf, int[] tris)
        {
            f.kRep = null;
            if (!EnsureGuardGrid()) return;
            float reach = Mathf.Clamp(settingsRef.cloth.follow.guardReach, 0.005f, 0.3f);
            float sunk = Mathf.Clamp(settingsRef.cloth.follow.guardSunk, 0f, 0.1f);
            int nSunk = 0, nWatch = 0;
            int nGlobal = gFirst.Count;
            // Glue weld groups joined by an edge shorter than GUARD_WELD into one guard group:
            // seams with verts 0.14 mm apart were bound to different skin triangles at a fold,
            // pushed in two directions, and that sliver stretched 85-160x.
            int[] par = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) par[i] = i;
            float w2 = GUARD_WELD * GUARD_WELD;
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int va = tris[t + e], vb = tris[t + (e + 1) % 3];
                    int ga = gOfGlobal[va], gb = gOfGlobal[vb];
                    if (ga == gb) continue;
                    if (toSrc.MultiplyVector(pts[va] - pts[vb]).sqrMagnitude > w2) continue;
                    int ra = UfFind(par, ga), rb = UfFind(par, gb);
                    if (ra != rb) par[ra] = rb;
                }
            int[] kOf = new int[nGlobal];
            for (int i = 0; i < nGlobal; i++) kOf[i] = -1;
            List<int> rp = new List<int>(), ta = new List<int>(), tb = new List<int>(), tc = new List<int>();
            List<Vector3> br = new List<Vector3>();
            List<float> sg = new List<float>(), rs = new List<float>();
            List<bool> fx = new List<bool>();
            // The searches against the skin are independent per group, so they run split over the
            // loop pool into per-group results; the lists are then built in group order as before.
            // (The union-find above compresses paths while it runs, so which groups are roots is
            // settled first, on this thread.)
            long tGuard = SoftBodySuite.Field.FieldDiag.Stamp();
            bool[] gRoot = new bool[nGlobal];
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (UfFind(par, gg) != gg) continue;   // bound once, by its root
                int lg = localOf[gg];
                if (lg >= 0 && f.gIsl != null && f.gIsl[lg] >= 0) continue;   // rigid piece: has its own motion
                gRoot[gg] = true;
            }
            bool[] sWatch = new bool[nGlobal], sFix = new bool[nGlobal];
            int[] sA = new int[nGlobal], sB = new int[nGlobal], sC = new int[nGlobal];
            float[] sSgn = new float[nGlobal], sH0 = new float[nGlobal];
            Vector3[] sBar = new Vector3[nGlobal];
            Matrix4x4 toSrcP = toSrc;
            SoftBodySuite.Field.ParallelLoop.For(nGlobal, 512, delegate (int g0, int g1)
            {
                for (int gg = g0; gg < g1; gg++)
                    if (gRoot[gg])
                        GuardSearchGroup(gg, pts, gFirst, gNormSum, toSrcP, reach, sunk, sWatch, sFix, sA, sB, sC, sSgn, sH0, sBar);
            });
            if (guardChecks < 3) GuardCheck(meshName, nGlobal, gRoot, pts, gFirst, gNormSum, toSrc, reach, sunk, sWatch, sFix, sA, sB, sC, sSgn, sH0, sBar);
            for (int gg = 0; gg < nGlobal; gg++)
            {
                if (!gRoot[gg]) continue;
                bool watch = sWatch[gg], fix = sFix[gg];
                float h0 = sH0[gg];
                if (fix) nSunk++;
                if (watch) nWatch++;
                kOf[gg] = rp.Count;
                rp.Add(gFirst[gg]); ta.Add(sA[gg]); tb.Add(sB[gg]); tc.Add(sC[gg]); br.Add(sBar[gg]); sg.Add(sSgn[gg]);
                rs.Add(fix ? GUARD_LIFT : h0); fx.Add(fix);
            }
            SoftBodySuite.Field.FieldDiag.MarkSince("m.bind.guard", tGuard);
            for (int gg = 0; gg < nGlobal; gg++) kOf[gg] = kOf[UfFind(par, gg)];
            int K = rp.Count;
            if (K == 0 || nWatch == 0) return;
            int[] cnt = new int[K];
            for (int i = 0; i < pts.Length; i++) { int k = kOf[gOfGlobal[i]]; if (k >= 0) cnt[k]++; }
            f.kMemStart = new int[K + 1];
            for (int k = 0; k < K; k++) f.kMemStart[k + 1] = f.kMemStart[k] + cnt[k];
            f.kMem = new int[f.kMemStart[K]];
            int[] cur = new int[K];
            for (int i = 0; i < pts.Length; i++) { int k = kOf[gOfGlobal[i]]; if (k >= 0) f.kMem[f.kMemStart[k] + cur[k]++] = i; }
            List<int>[] adj = new List<int>[K];
            for (int k = 0; k < K; k++) adj[k] = new List<int>(6);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int ka = kOf[gOfGlobal[tris[t]]], kb = kOf[gOfGlobal[tris[t + 1]]], kc = kOf[gOfGlobal[tris[t + 2]]];
                if (ka >= 0 && kb >= 0 && ka != kb && !adj[ka].Contains(kb)) { adj[ka].Add(kb); adj[kb].Add(ka); }
                if (kb >= 0 && kc >= 0 && kb != kc && !adj[kb].Contains(kc)) { adj[kb].Add(kc); adj[kc].Add(kb); }
                if (ka >= 0 && kc >= 0 && ka != kc && !adj[ka].Contains(kc)) { adj[ka].Add(kc); adj[kc].Add(ka); }
            }
            f.kAdj = new int[K][];
            f.kAdjLen = new float[K][];
            for (int k = 0; k < K; k++)
            {
                f.kAdj[k] = adj[k].ToArray();
                f.kAdjLen[k] = new float[f.kAdj[k].Length];
                for (int j = 0; j < f.kAdj[k].Length; j++)   // Source space: the units pushes are measured in
                    f.kAdjLen[k][j] = toSrc.MultiplyVector(pts[rp[k]] - pts[rp[f.kAdj[k][j]]]).magnitude;
            }
            f.kHeap = new MinHeap(256);
            f.kTA = ta.ToArray(); f.kTB = tb.ToArray(); f.kTC = tc.ToArray();
            f.kBar = br.ToArray(); f.kSign = sg.ToArray(); f.kRest = rs.ToArray(); f.kFix = fx.ToArray();
            f.kCorr = new Vector3[K]; f.kCorr2 = new Vector3[K]; f.kNl = new Vector3[K]; f.kNs = new Vector3[K]; f.kNeed = new float[K];
            f.kSeed = new int[K];
            f.kWatched = nWatch;
            f.kAnyFix = nSunk > 0;   // nSunk counts exactly the true entries of kFix
            f.kRep = rp.ToArray();
            if (settingsRef.cloth.follow.tightFit) BuildTightFit(f, toSrc, pts);
            Debug.Log("[FollowDiag] '" + meshName + "' skin guard watches " + nWatch + " groups (+" + (K - nWatch) + " that only carry its falloff) of " + nGlobal
                + " (within " + (reach * 1000f).ToString("0") + "mm of the skin, seams under "
                + (GUARD_WELD * 1000f).ToString("0") + "mm glued"
                + (sunk > 0f ? ", " + nSunk + " sunk up to " + (sunk * 1000f).ToString("0") + "mm will be lifted" : "") + ")");
        }

        // this group's skin normal on the body as rendered, pointing out (zero if degenerate)
        Vector3 GuardNormal(Follower f, int k, Vector3[] fin)
        {
            int a = f.kTA[k], b = f.kTB[k], c = f.kTC[k];
            Vector3 A = fin[a];
            Vector3 nr = Vector3.Cross(fin[b] - A, fin[c] - A);
            float m = nr.magnitude;
            // The skinned normal (no jiggle) is the safety net. A render triangle a few mm
            // wide can fold or flip under the field's displacement, and a flipped normal reads
            // the cloth as deep inside the skin and shoves it the wrong way: the guard was
            // pushing leg-harness straps by its full 120 mm limit while the flesh moved < 80.
            Vector3 sk = bakedNormals[a] + bakedNormals[b] + bakedNormals[c];
            float sm = sk.magnitude;
            if (sm > 1e-9f) sk /= sm;
            if (m < 1e-12f) return sm > 1e-9f ? sk : Vector3.zero;
            nr *= f.kSign[k] / m;
            if (sm > 1e-9f && Vector3.Dot(nr, sk) < 0.5f) return sk;   // tilted past 60 degrees: trust the skin
            return nr;
        }

        // ---- the skin guard, per component ----
        // The find step (the guard's first loop) for the groups [lo, hi), in the same order of
        // operations as GuardFindRef below, which runs the Vector3 operators. Mono does not inline
        // those, so every operator result is a float local here (rounded where the operator
        // rounded) and every Unity method (Cross, Dot, magnitude, ==) is the same single
        // expression it is there. Checked against GuardFindRef on self-check frames.
        void GuardFind(Follower f, Vector3[] fin, Matrix4x4 Mi, float gapMax, int lo, int hi)
        {
            int[] kTA = f.kTA, kTB = f.kTB, kTC = f.kTC, kRep = f.kRep, kSeed = f.kSeed;
            float[] kNeed = f.kNeed, kSign = f.kSign, kRest = f.kRest; bool[] kFix = f.kFix;
            Vector3[] kNs = f.kNs, kBar = f.kBar, V = f.verts, bkv = bakedVerts, bN = bakedNormals;
            float m00 = Mi.m00, m01 = Mi.m01, m02 = Mi.m02, m03 = Mi.m03;
            float m10 = Mi.m10, m11 = Mi.m11, m12 = Mi.m12, m13 = Mi.m13;
            float m20 = Mi.m20, m21 = Mi.m21, m22 = Mi.m22, m23 = Mi.m23;
            for (int k = lo; k < hi; k++)
            {
                kNeed[k] = 0f; kNs[k] = Vector3.zero; kSeed[k] = k;
                int a = kTA[k];
                if (a < 0) continue;   // passive: carries falloff only
                int b = kTB[k], c = kTC[k];
                Vector3 A = fin[a], B = fin[b], C = fin[c];
                // the downstream stage left this patch alone: the rest fit still holds
                // (except cloth the model itself sank into the skin: that is fixed at rest too)
                if (!kFix[k])
                {
                    Vector3 q = bkv[a];
                    float ex = A.x - q.x, ey = A.y - q.y, ez = A.z - q.z;
                    if (ex * ex + ey * ey + ez * ez < 1e-6f)
                    {
                        q = bkv[b];
                        ex = B.x - q.x; ey = B.y - q.y; ez = B.z - q.z;
                        if (ex * ex + ey * ey + ez * ez < 1e-6f)
                        {
                            q = bkv[c];
                            ex = C.x - q.x; ey = C.y - q.y; ez = C.z - q.z;
                            if (ex * ex + ey * ey + ez * ez < 1e-6f) continue;
                        }
                    }
                }
                // GuardNormal
                float e1x = B.x - A.x, e1y = B.y - A.y, e1z = B.z - A.z;
                float e2x = C.x - A.x, e2y = C.y - A.y, e2z = C.z - A.z;
                float nx = e1y * e2z - e1z * e2y, ny = e1z * e2x - e1x * e2z, nz = e1x * e2y - e1y * e2x;
                float m = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                Vector3 na = bN[a], nb = bN[b], nc = bN[c];
                float skx = na.x + nb.x, sky = na.y + nb.y, skz = na.z + nb.z;
                skx = skx + nc.x; sky = sky + nc.y; skz = skz + nc.z;
                float sm = (float)System.Math.Sqrt(skx * skx + sky * sky + skz * skz);
                if (sm > 1e-9f) { skx = skx / sm; sky = sky / sm; skz = skz / sm; }
                float rx, ry, rz;
                if (m < 1e-12f)
                {
                    if (sm > 1e-9f) { rx = skx; ry = sky; rz = skz; } else { rx = 0f; ry = 0f; rz = 0f; }
                }
                else
                {
                    float sg = kSign[k] / m;
                    nx = nx * sg; ny = ny * sg; nz = nz * sg;
                    if (sm > 1e-9f && nx * skx + ny * sky + nz * skz < 0.5f) { rx = skx; ry = sky; rz = skz; }   // tilted past 60 degrees: trust the skin
                    else { rx = nx; ry = ny; rz = nz; }
                }
                if (rx * rx + ry * ry + rz * rz < 9.99999944E-11f) continue;   // == Vector3.zero
                kNs[k] = new Vector3(rx, ry, rz);
                Vector3 bw = kBar[k];
                float c0x = A.x * bw.x, c0y = A.y * bw.x, c0z = A.z * bw.x;
                float c1x = B.x * bw.y, c1y = B.y * bw.y, c1z = B.z * bw.y;
                float c2x = C.x * bw.z, c2y = C.y * bw.z, c2z = C.z * bw.z;
                float sx = c0x + c1x, sy = c0y + c1y, sz = c0z + c1z;
                float cpx = sx + c2x, cpy = sy + c2y, cpz = sz + c2z;
                Vector3 vr = V[kRep[k]];
                float px = m00 * vr.x + m01 * vr.y + m02 * vr.z + m03;
                float py = m10 * vr.x + m11 * vr.y + m12 * vr.z + m13;
                float pz = m20 * vr.x + m21 * vr.y + m22 * vr.z + m23;
                float dpx = px - cpx, dpy = py - cpy, dpz = pz - cpz;
                float gap = dpx * rx + dpy * ry + dpz * rz;
                float rest = kRest[k];
                float target = rest < gapMax ? rest : gapMax;   // Mathf.Min
                if (gap >= target) continue;
                float push = target - gap;
                kNeed[k] = push > GUARD_DEEP ? -1f : push;
            }
        }

        // the find step as a stage of the pool job: guard groups [lo * K / G, hi * K / G)
        void FjGuard(FollowJob j, int lo, int hi)
        {
            Follower f = j.f;
            int G = f.gRep.Length, K = f.kRep.Length;
            GuardFind(f, f.kFin, f.kMi, f.kGap, (int)((long)lo * K / G), (int)((long)hi * K / G));
        }

        // the guard's rounding passes over the push field: pass p reads one of kCorr / kCorr2
        // and writes the other, each group its own slot (it was one pool job per pass)
        void GuardSpread(Follower f, int pass, int lo, int hi)
        {
            Vector3[] src = (pass & 1) == 0 ? f.kCorr : f.kCorr2, dst = (pass & 1) == 0 ? f.kCorr2 : f.kCorr;
            int[][] kAdj = f.kAdj; float[] kNeed = f.kNeed;
            for (int k = lo; k < hi; k++)
            {
                int[] nb = kAdj[k];
                if (nb.Length == 0 || kNeed[k] <= 0f) { dst[k] = src[k]; continue; }
                float ax = 0f, ay = 0f, az = 0f;
                for (int j = 0; j < nb.Length; j++) { Vector3 v = src[nb[j]]; ax = ax + v.x; ay = ay + v.y; az = az + v.z; }
                float dn = nb.Length;
                float mx = ax / dn, my = ay / dn, mz = az / dn;
                Vector3 s = src[k];
                // Vector3.Lerp(s, mean, 0.5f)
                dst[k] = new Vector3(s.x + (mx - s.x) * 0.5f, s.y + (my - s.y) * 0.5f, s.z + (mz - s.z) * 0.5f);
            }
        }

        // GuardNormal per component (same operations in the same order, see GuardFind)
        Vector3 GuardNormalC(Follower f, int k, Vector3[] fin)
        {
            int a = f.kTA[k], b = f.kTB[k], c = f.kTC[k];
            Vector3 A = fin[a], B = fin[b], C = fin[c];
            float e1x = B.x - A.x, e1y = B.y - A.y, e1z = B.z - A.z;
            float e2x = C.x - A.x, e2y = C.y - A.y, e2z = C.z - A.z;
            float nx = e1y * e2z - e1z * e2y, ny = e1z * e2x - e1x * e2z, nz = e1x * e2y - e1y * e2x;
            float m = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
            Vector3 na = bakedNormals[a], nb = bakedNormals[b], nc = bakedNormals[c];
            float skx = na.x + nb.x, sky = na.y + nb.y, skz = na.z + nb.z;
            skx = skx + nc.x; sky = sky + nc.y; skz = skz + nc.z;
            float sm = (float)System.Math.Sqrt(skx * skx + sky * sky + skz * skz);
            if (sm > 1e-9f) { skx = skx / sm; sky = sky / sm; skz = skz / sm; }
            if (m < 1e-12f) return sm > 1e-9f ? new Vector3(skx, sky, skz) : Vector3.zero;
            float sg = f.kSign[k] / m;
            nx = nx * sg; ny = ny * sg; nz = nz * sg;
            if (sm > 1e-9f && nx * skx + ny * sky + nz * skz < 0.5f) return new Vector3(skx, sky, skz);
            return new Vector3(nx, ny, nz);
        }

        // The guard's loop bodies, one pair per garment. Their own method, so the closure is made
        // once here and not on every call of ApplySkinGuard (a captured parameter is allocated
        // at the top of its method).
        void MakeGuardBodies(Follower f)
        {
            f.kFind = delegate (int lo, int hi) { GuardFind(f, f.kFin, f.kMi, f.kGap, lo, hi); };
            f.kSpread = delegate (int pass, int lo, int hi) { GuardSpread(f, pass, lo, hi); };
        }

        // found: the find step already ran in the pool job (FjGuard) on these same inputs
        void ApplySkinGuard(Follower f, Matrix4x4 M, Vector3[] fin, bool found)
        {
            int K = f.kRep.Length;
            if (fin.Length != bakedVerts.Length) return;
            ClothFollow cf = settingsRef.cloth.follow;
            float gapMax = Mathf.Clamp(cf.guardGap, 0f, 0.05f);
            float slope = 1f / Mathf.Max(cf.guardSoft, 0.05f);
            float str = Mathf.Clamp01(cf.guardStrength);
            if (str <= 0f) return;
            if (f.kSpread == null) MakeGuardBodies(f);
            // every group is independent here and writes only its own slots: all cores.
            // "Too deep" is marked -1 and counted afterwards, single-threaded.
            if (!found)
            {
                f.kFin = fin; f.kMi = M.inverse; f.kGap = gapMax;
                SoftBodySuite.Field.ParallelLoop.For(K, 512, f.kFind);
            }
            float[] kNeed = f.kNeed;
            int hits = 0;
            for (int k = 0; k < K; k++)
            {
                float nk = kNeed[k];
                if (nk == 0f) continue;
                if (nk < 0f) { kNeed[k] = 0f; if (followDiag) f.dGuardDeep++; continue; }
                hits++;
                if (followDiag && nk > f.dGuardMax) f.dGuardMax = nk;
            }
            if (followDiag) f.dGuardHits += hits;
            if (followDiag)
            {
                if (f.dGuardV == null || f.dGuardV.Length != f.verts.Length) f.dGuardV = new float[f.verts.Length];
                else System.Array.Clear(f.dGuardV, 0, f.dGuardV.Length);
            }
            if (hits == 0) return;
            // CONE SPREAD on the push SIZE: every pushed group lifts its neighbours by its own
            // push minus slope x the cloth distance between them (largest-first sweep). Each
            // group then moves along ITS OWN skin normal: inheriting the pusher's direction
            // carried sideways shoves across the cleavage and round the back.
            MinHeap hp = f.kHeap;
            hp.Count = 0;
            for (int k = 0; k < K; k++) if (kNeed[k] > 0f) hp.Push(-kNeed[k], k);
            while (hp.Count > 0)
            {
                float key; int k;
                hp.Pop(out key, out k);
                float nk = -key;
                if (nk + 1e-7f < kNeed[k]) continue;   // superseded by a bigger push
                int[] nb = f.kAdj[k]; float[] ln = f.kAdjLen[k];
                for (int j = 0; j < nb.Length; j++)
                {
                    float cand = nk - slope * ln[j];
                    int q = nb[j];
                    if (cand <= kNeed[q] + 1e-6f) continue;
                    kNeed[q] = cand;
                    f.kSeed[q] = f.kSeed[k];
                    hp.Push(-cand, q);
                }
            }
            float n00 = M.m00, n01 = M.m01, n02 = M.m02;
            float n10 = M.m10, n11 = M.m11, n12 = M.m12;
            float n20 = M.m20, n21 = M.m21, n22 = M.m22;
            Vector3[] kNs = f.kNs, kCorr = f.kCorr, kNl = f.kNl;
            for (int k = 0; k < K; k++)
            {
                float vx = 0f, vy = 0f, vz = 0f;
                float nd = kNeed[k];
                if (nd > 0f)
                {
                    // lifted by a neighbour: its own skin normal if it has a skin triangle,
                    // else (passive cloth off the skin) the direction of the push it carries
                    Vector3 ns = kNs[k];
                    if (ns.x * ns.x + ns.y * ns.y + ns.z * ns.z < 9.99999944E-11f)   // == Vector3.zero
                    {
                        ns = f.kTA[k] >= 0 ? GuardNormalC(f, k, fin) : kNs[f.kSeed[k]];
                        kNs[k] = ns;
                    }
                    float tx = ns.x * nd, ty = ns.y * nd, tz = ns.z * nd;
                    vx = n00 * tx + n01 * ty + n02 * tz;
                    vy = n10 * tx + n11 * ty + n12 * tz;
                    vz = n20 * tx + n21 * ty + n22 * tz;
                }
                kCorr[k] = new Vector3(vx, vy, vz); kNl[k] = new Vector3(vx, vy, vz);   // kNl keeps the floor for after the rounding
            }
            // round the cone's tip off, then lift every group back to its floor: the flesh
            // makes a soft bulge in the cloth, never a tent or a hole
            SoftBodySuite.Field.ParallelLoop.ForPasses(GUARD_SPREAD, K, 1024, f.kSpread);
            // an odd number of passes ends in the other buffer: swap the names, as the passes did
            if ((GUARD_SPREAD & 1) == 1) { Vector3[] sw = f.kCorr; f.kCorr = f.kCorr2; f.kCorr2 = sw; }
            kCorr = f.kCorr;
            Vector3[] verts = f.verts;
            int[] kMemStart = f.kMemStart, kMem = f.kMem;
            for (int k = 0; k < K; k++)
            {
                if (kNeed[k] <= 0f) continue;
                Vector3 fl = kNl[k];
                float flm = (float)System.Math.Sqrt(fl.x * fl.x + fl.y * fl.y + fl.z * fl.z);
                Vector3 cc = kCorr[k];
                float cx = cc.x, cy = cc.y, cz = cc.z;
                if (flm > 1e-9f)
                {
                    float dx = fl.x / flm, dy = fl.y / flm, dz = fl.z / flm;
                    float have = cx * dx + cy * dy + cz * dz;
                    if (have < flm)
                    {
                        float sc = flm - have;
                        float ux = dx * sc, uy = dy * sc, uz = dz * sc;
                        cx = cx + ux; cy = cy + uy; cz = cz + uz;
                        kCorr[k] = new Vector3(cx, cy, cz);
                    }
                }
                float ddx = cx * str, ddy = cy * str, ddz = cz * str;
                int e = kMemStart[k + 1];
                for (int mm = kMemStart[k]; mm < e; mm++)
                {
                    int vi = kMem[mm];
                    Vector3 vv = verts[vi];
                    verts[vi] = new Vector3(vv.x + ddx, vv.y + ddy, vv.z + ddz);
                }
                if (followDiag && f.dGuardV != null)
                {
                    float dm = (float)System.Math.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz);
                    for (int mm = kMemStart[k]; mm < e; mm++) f.dGuardV[kMem[mm]] = dm;
                }
            }
        }

        // The find step as it was written (Vector3 operators): GuardFind's reference. Serial,
        // over every group, into the follower's k arrays.
        void GuardFindRef(Follower f, Vector3[] fin, Matrix4x4 Mi, float gapMax)
        {
            Vector3[] bkv = bakedVerts;
            int K = f.kRep.Length;
            for (int k = 0; k < K; k++)
            {
                f.kNeed[k] = 0f; f.kNs[k] = Vector3.zero; f.kSeed[k] = k;
                int a = f.kTA[k], b = f.kTB[k], c = f.kTC[k];
                if (a < 0) continue;   // passive: carries falloff only
                Vector3 A = fin[a], B = fin[b], C = fin[c];
                if (!f.kFix[k] && (A - bkv[a]).sqrMagnitude < 1e-6f && (B - bkv[b]).sqrMagnitude < 1e-6f
                    && (C - bkv[c]).sqrMagnitude < 1e-6f) continue;
                Vector3 nr = GuardNormal(f, k, fin);
                if (nr == Vector3.zero) continue;
                f.kNs[k] = nr;
                Vector3 bw = f.kBar[k];
                Vector3 cp = A * bw.x + B * bw.y + C * bw.z;
                Vector3 p = Mi.MultiplyPoint3x4(f.verts[f.kRep[k]]);
                float gap = Vector3.Dot(p - cp, nr);
                float target = Mathf.Min(f.kRest[k], gapMax);
                if (gap >= target) continue;
                float push = target - gap;
                f.kNeed[k] = push > GUARD_DEEP ? -1f : push;
            }
        }

        // self-check: the pool job's find step against GuardFindRef over the same inputs. The
        // job's results are kept, the reference then runs in place (and stays, equal if it passes).
        float[] p5Need; Vector3[] p5Ns; int[] p5Seed; Vector3[] p5Tmp;
        void GuardFindCheck(Follower f, Matrix4x4 M)
        {
            int K = f.kRep.Length;
            if (p5Need == null || p5Need.Length != K) { p5Need = new float[K]; p5Ns = new Vector3[K]; p5Seed = new int[K]; }
            System.Array.Copy(f.kNeed, p5Need, K); System.Array.Copy(f.kNs, p5Ns, K); System.Array.Copy(f.kSeed, p5Seed, K);
            float gapMax = Mathf.Clamp(settingsRef.cloth.follow.guardGap, 0f, 0.05f);
            GuardFindRef(f, guardFin, M.inverse, gapMax);
            for (int k = 0; k < K; k++)
            {
                bool sameN = P2Same(p5Need[k], f.kNeed[k]);
                P5Count(P5_FIND, sameN && p5Seed[k] == f.kSeed[k], sameN ? (p5Seed[k] == f.kSeed[k] ? 0f : float.PositiveInfinity) : P2Gap(p5Need[k], f.kNeed[k]));
                P5Vec(P5_FIND, p5Ns[k], f.kNs[k]);
            }
        }

        // self-check: the whole guard against ApplySkinGuardRef on the same verts
        void GuardCheck(Follower f, Matrix4x4 M)
        {
            int n = f.verts.Length;
            P2Keep(ref f.ckV, f.verts, n);
            ApplySkinGuard(f, M, guardFin, false);
            P2Keep(ref p5Tmp, f.verts, n);
            System.Array.Copy(f.ckV, f.verts, n);
            ApplySkinGuardRef(f, M, guardFin);
            for (int i = 0; i < n; i++) P5Vec(P5_GUARD, p5Tmp[i], f.verts[i]);
        }

        // the whole guard as it was written (Vector3 operators, a pool job per step): the
        // reference ApplySkinGuard is checked against
        void ApplySkinGuardRef(Follower f, Matrix4x4 M, Vector3[] fin)
        {
            int K = f.kRep.Length;
            if (fin.Length != bakedVerts.Length) return;
            ClothFollow cf = settingsRef.cloth.follow;
            float gapMax = Mathf.Clamp(cf.guardGap, 0f, 0.05f);
            float slope = 1f / Mathf.Max(cf.guardSoft, 0.05f);
            float str = Mathf.Clamp01(cf.guardStrength);
            if (str <= 0f) return;
            Matrix4x4 Mi = M.inverse;
            Vector3[] bkv = bakedVerts;
            // every group is independent here and writes only its own slots: all cores.
            // "Too deep" is marked -1 and counted afterwards, single-threaded.
            SoftBodySuite.Field.ParallelLoop.For(K, 512, delegate (int lo, int hi)
            {
                for (int k = lo; k < hi; k++)
                {
                    f.kNeed[k] = 0f; f.kNs[k] = Vector3.zero; f.kSeed[k] = k;
                    int a = f.kTA[k], b = f.kTB[k], c = f.kTC[k];
                    if (a < 0) continue;   // passive: carries falloff only
                    Vector3 A = fin[a], B = fin[b], C = fin[c];
                    // the downstream stage left this patch alone: the rest fit still holds
                    // (except cloth the model itself sank into the skin: that is fixed at rest too)
                    if (!f.kFix[k] && (A - bkv[a]).sqrMagnitude < 1e-6f && (B - bkv[b]).sqrMagnitude < 1e-6f
                        && (C - bkv[c]).sqrMagnitude < 1e-6f) continue;
                    Vector3 nr = GuardNormal(f, k, fin);
                    if (nr == Vector3.zero) continue;
                    f.kNs[k] = nr;
                    Vector3 bw = f.kBar[k];
                    Vector3 cp = A * bw.x + B * bw.y + C * bw.z;
                    Vector3 p = Mi.MultiplyPoint3x4(f.verts[f.kRep[k]]);
                    float gap = Vector3.Dot(p - cp, nr);
                    float target = Mathf.Min(f.kRest[k], gapMax);
                    if (gap >= target) continue;
                    float push = target - gap;
                    f.kNeed[k] = push > GUARD_DEEP ? -1f : push;
                }
            });
            int hits = 0;
            for (int k = 0; k < K; k++)
            {
                float nk = f.kNeed[k];
                if (nk == 0f) continue;
                if (nk < 0f) { f.kNeed[k] = 0f; if (followDiag) f.dGuardDeep++; continue; }
                hits++;
                if (followDiag && nk > f.dGuardMax) f.dGuardMax = nk;
            }
            if (followDiag) f.dGuardHits += hits;
            if (followDiag)
            {
                if (f.dGuardV == null || f.dGuardV.Length != f.verts.Length) f.dGuardV = new float[f.verts.Length];
                else System.Array.Clear(f.dGuardV, 0, f.dGuardV.Length);
            }
            if (hits == 0) return;
            // Cone spread on the push size: every pushed group lifts its neighbours by its own
            // push minus slope x the cloth distance between them (largest-first sweep). Each
            // group then moves along its own skin normal: inheriting the pusher's direction
            // carried sideways shoves across the cleavage and round the back.
            MinHeap hp = f.kHeap;
            hp.Count = 0;
            for (int k = 0; k < K; k++) if (f.kNeed[k] > 0f) hp.Push(-f.kNeed[k], k);
            while (hp.Count > 0)
            {
                float key; int k;
                hp.Pop(out key, out k);
                float nk = -key;
                if (nk + 1e-7f < f.kNeed[k]) continue;   // superseded by a bigger push
                int[] nb = f.kAdj[k]; float[] ln = f.kAdjLen[k];
                for (int j = 0; j < nb.Length; j++)
                {
                    float cand = nk - slope * ln[j];
                    int q = nb[j];
                    if (cand <= f.kNeed[q] + 1e-6f) continue;
                    f.kNeed[q] = cand;
                    f.kSeed[q] = f.kSeed[k];
                    hp.Push(-cand, q);
                }
            }
            for (int k = 0; k < K; k++)
            {
                Vector3 v = Vector3.zero;
                if (f.kNeed[k] > 0f)
                {
                    // lifted by a neighbour: its own skin normal if it has a skin triangle,
                    // else (passive cloth off the skin) the direction of the push it carries
                    if (f.kNs[k] == Vector3.zero)
                        f.kNs[k] = f.kTA[k] >= 0 ? GuardNormal(f, k, fin) : f.kNs[f.kSeed[k]];
                    v = M.MultiplyVector(f.kNs[k] * f.kNeed[k]);
                }
                f.kCorr[k] = v; f.kNl[k] = v;   // kNl keeps the floor for after the rounding
            }
            // round the cone's tip off, then lift every group back to its floor: the flesh
            // makes a soft bulge in the cloth, never a tent or a hole
            for (int pass = 0; pass < GUARD_SPREAD; pass++)
            {
                Vector3[] src = f.kCorr, dst = f.kCorr2;
                SoftBodySuite.Field.ParallelLoop.For(K, 1024, delegate (int lo, int hi)
                {
                    for (int k = lo; k < hi; k++)
                    {
                        int[] nb = f.kAdj[k];
                        if (nb.Length == 0 || f.kNeed[k] <= 0f) { dst[k] = src[k]; continue; }
                        Vector3 avg = Vector3.zero;
                        for (int j = 0; j < nb.Length; j++) avg += src[nb[j]];
                        dst[k] = Vector3.Lerp(src[k], avg / nb.Length, 0.5f);
                    }
                });
                f.kCorr = dst; f.kCorr2 = src;
            }
            for (int k = 0; k < K; k++)
            {
                if (f.kNeed[k] <= 0f) continue;
                Vector3 fl = f.kNl[k];
                float flm = fl.magnitude;
                if (flm > 1e-9f)
                {
                    Vector3 dir = fl / flm;
                    float have = Vector3.Dot(f.kCorr[k], dir);
                    if (have < flm) f.kCorr[k] += dir * (flm - have);
                }
                Vector3 d = f.kCorr[k] * str;
                int e = f.kMemStart[k + 1];
                for (int mm = f.kMemStart[k]; mm < e; mm++) f.verts[f.kMem[mm]] += d;
                if (followDiag && f.dGuardV != null)
                    for (int mm = f.kMemStart[k]; mm < e; mm++) f.dGuardV[f.kMem[mm]] = d.magnitude;
            }
        }

        // ---- floating islands -------------------------------------------------
        // Which groups sit further than floatDist from the real skin (the whole body render
        // mesh, clean pose), not from the bound triangle. The first version measured the
        // bound triangle, and in cage mode that is the painted region only, so a top
        // lying right on the ribcage read as "100% off-body" and was frozen solid along
        // with the bow. Nearest body vert, via a hash grid of cell = floatDist: within
        // half an edge of the true surface distance, which is plenty against 20 mm.
        bool[] OffSkinFlags(Follower f, Matrix4x4 toSrc, Vector3[] pts)
        {
            int G = f.gRep.Length;
            bool[] far = new bool[G];
            if (bakedVerts == null || settingsRef == null) return far;
            float cell = Mathf.Max(0.004f, settingsRef.cloth.follow.floatDist);
            float c2 = cell * cell;
            Dictionary<long, List<int>> grid = new Dictionary<long, List<int>>();
            Vector3[] body = new Vector3[bakedVerts.Length];
            for (int i = 0; i < bakedVerts.Length; i++)
            {
                body[i] = bakedVerts[i] - (disp != null && i < disp.Length ? disp[i] : Vector3.zero) - UpDispAt(i);
                long k = HashCell(body[i], cell, 0, 0, 0);
                List<int> l;
                if (!grid.TryGetValue(k, out l)) { l = new List<int>(8); grid[k] = l; }
                l.Add(i);
            }
            for (int g = 0; g < G; g++)
            {
                Vector3 q = toSrc.MultiplyPoint3x4(pts[f.gRep[g]]);
                bool near = false;
                for (int dx = -1; dx <= 1 && !near; dx++)
                    for (int dy = -1; dy <= 1 && !near; dy++)
                        for (int dz = -1; dz <= 1 && !near; dz++)
                        {
                            List<int> l;
                            if (!grid.TryGetValue(HashCell(q, cell, dx, dy, dz), out l)) continue;
                            for (int j = 0; j < l.Count; j++)
                                if ((body[l[j]] - q).sqrMagnitude <= c2) { near = true; break; }
                        }
                far[g] = !near;
            }
            return far;
        }

        static long HashCell(Vector3 p, float cell, int dx, int dy, int dz)
        {
            long x = Mathf.FloorToInt(p.x / cell) + dx, y = Mathf.FloorToInt(p.y / cell) + dy, z = Mathf.FloorToInt(p.z / cell) + dz;
            return ((x & 0x1FFFFF) << 42) | ((y & 0x1FFFFF) << 21) | (z & 0x1FFFFF);
        }

        void FindFloatingIslands(Follower f, string meshName, bool[] offSkin)
        {
            f.gIsl = null; f.islN = 0; f.islQ = null; f.islMem = null; f.islBin = null;
            if (settingsRef == null) return;
            float floatD = Mathf.Max(0.001f, settingsRef.cloth.follow.floatDist);
            int G = f.gRep.Length;
            int[] isl = new int[G];
            for (int g = 0; g < G; g++) isl[g] = -1;
            List<int> stack = new List<int>(), members = new List<int>();
            int id = 0; int rigidGroups = 0;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int[] tmp = new int[G];
            for (int g = 0; g < G; g++) tmp[g] = -2;
            for (int s0 = 0; s0 < G; s0++)
            {
                if (tmp[s0] != -2) continue;
                members.Clear(); stack.Clear(); stack.Add(s0); tmp[s0] = -3;
                while (stack.Count > 0)
                {
                    int a = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                    members.Add(a);
                    int[] nb = f.gAdj[a];
                    for (int j = 0; j < nb.Length; j++) if (tmp[nb[j]] == -2) { tmp[nb[j]] = -3; stack.Add(nb[j]); }
                }
                int far = 0, real = 0;
                for (int j = 0; j < members.Count; j++)
                {
                    int g = members[j];
                    if (f.gIsFill[g]) continue;
                    real++;
                    if (offSkin != null ? offSkin[g] : f.gOffRest[g].magnitude > floatD) far++;
                }
                // floating = most of the piece hangs off the body, and big enough to fit
                bool floating = real >= 8 && far * 10 >= real * 6;
                for (int j = 0; j < members.Count; j++) tmp[members[j]] = -1;
                if (!floating) continue;
                for (int j = 0; j < members.Count; j++) isl[members[j]] = id;
                rigidGroups += members.Count;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(members.Count).Append(" groups (").Append(far * 100 / Mathf.Max(1, real)).Append("% off-body)");
                id++;
            }
            if (id == 0) return;
            f.gIsl = isl; f.islN = id;
            // each island's groups in ascending order: the fit used to scan every group of
            // the garment once per island (3 sweeps each); same order = same sums
            int[] cnt = new int[id];
            for (int g = 0; g < G; g++) if (isl[g] >= 0) cnt[isl[g]]++;
            f.islMem = new int[id][];
            for (int k = 0; k < id; k++) f.islMem[k] = new int[cnt[k]];
            for (int k = 0; k < id; k++) cnt[k] = 0;
            for (int g = 0; g < G; g++) if (isl[g] >= 0) f.islMem[isl[g]][cnt[isl[g]]++] = g;
            f.islBin = IslandBins(f.islMem);
            f.islQ = new Quaternion[id];
            for (int i = 0; i < id; i++) f.islQ[i] = Quaternion.identity;
            Debug.Log("[FollowDiag] '" + meshName + "' " + id + " floating piece(s) will move rigidly (beyond "
                + (floatD * 1000f).ToString("0") + "mm): " + sb.ToString());
        }

        // Replace each floating island's per-group motion with ONE best-fit rigid motion:
        // the rotation + shift that best carries the island's cloth from where skinning put
        // it this frame to where the per-point follow wanted it. Horn's quaternion method,
        // because a flat ribbon makes the 3x3 covariance rank-deficient and an SVD-free
        // polar iteration would blow up on it; the 4x4 dominant eigenvector does not.
        Vector3[] islP, islQv; float[] islW;
        void RigidIslands(Follower f)
        {
            float amt = settingsRef != null ? Mathf.Clamp01(settingsRef.cloth.follow.rigidFloat) : 1f;
            if (amt <= 0f) return;
            int G = f.gRep.Length;
            if (f.islMem == null || f.islMem.Length != f.islN) return;
            // islands own disjoint groups (and their own islQ slot): fit them side by side.
            // The bins hand the biggest islands out first (see IslandBins)
            int[][] bins = f.islBin;
            if (bins != null && bins.Length > 0)
                SoftBodySuite.Field.ParallelLoop.For(bins.Length, 2, delegate (int blo, int bhi)
                {
                    for (int b = blo; b < bhi; b++)
                    {
                        int[] ks = bins[b];
                        for (int j = 0; j < ks.Length; j++) RigidIsland(f, ks[j], amt);
                    }
                });
            else
                SoftBodySuite.Field.ParallelLoop.For(f.islN, 2, delegate (int klo, int khi)
                {
                    for (int k = klo; k < khi; k++) RigidIsland(f, k, amt);
                });
        }

        // The islands in at most 16 bins of about the same number of groups: biggest island
        // first, each into the lightest bin so far (ties to the first), bins handed out
        // heaviest first, so no thread picks up a big island at the end of the job. Every
        // island is in exactly one bin, and an island reads and writes only its own groups
        // and its own islQ slot, so the order changes no value.
        static int[][] IslandBins(int[][] mem)
        {
            int n = mem.Length;
            if (n == 0) return null;
            int[] ids = new int[n];
            for (int k = 0; k < n; k++) ids[k] = k;
            System.Array.Sort(ids, delegate (int x, int y)
            {
                int c = mem[y].Length.CompareTo(mem[x].Length);
                return c != 0 ? c : x.CompareTo(y);
            });
            int nb = Mathf.Min(n, 16);
            List<int>[] bin = new List<int>[nb];
            long[] load = new long[nb];
            for (int b = 0; b < nb; b++) bin[b] = new List<int>();
            for (int i = 0; i < n; i++)
            {
                int lb = 0;
                for (int b = 1; b < nb; b++) if (load[b] < load[lb]) lb = b;
                bin[lb].Add(ids[i]); load[lb] += mem[ids[i]].Length;
            }
            int[] ord = new int[nb];
            for (int b = 0; b < nb; b++) ord[b] = b;
            System.Array.Sort(ord, delegate (int x, int y)
            {
                int c = load[y].CompareTo(load[x]);
                return c != 0 ? c : x.CompareTo(y);
            });
            int[][] res = new int[nb][];
            for (int b = 0; b < nb; b++) res[b] = bin[ord[b]].ToArray();
            return res;
        }

        // Written per component: every Vector3 operator result, Mathf.Max, Vector3.Lerp and
        // Quaternion * Vector3 value of the Vector3 version (RigidIslandRef) is a float local
        // here, made by the same expression in the same order. Mono does not inline those
        // operators. Checked against RigidIslandsRef on self-check frames.
        void RigidIsland(Follower f, int k, float amt)
        {
            int[] mem = f.islMem[k];
            bool[] fill = f.gIsFill; float[] fall = f.gFall; int[] rep = f.gRep;
            Vector3[] V = f.verts, gd = f.gDisp;
            {
                // centroids, weighted by the per-point bind confidence (fill groups have none)
                float pcx = 0f, pcy = 0f, pcz = 0f, qcx = 0f, qcy = 0f, qcz = 0f, ws = 0f;
                for (int mi = 0; mi < mem.Length; mi++)
                {
                    int g = mem[mi];
                    if (fill[g]) continue;
                    float fg = fall[g];
                    float w = 0.05f > fg ? 0.05f : fg;   // Mathf.Max(0.05f, fg)
                    Vector3 p = V[rep[g]];
                    float tx = p.x * w, ty = p.y * w, tz = p.z * w;
                    pcx = pcx + tx; pcy = pcy + ty; pcz = pcz + tz;
                    Vector3 d = gd[g];
                    float sx = p.x + d.x, sy = p.y + d.y, sz = p.z + d.z;
                    float ux = sx * w, uy = sy * w, uz = sz * w;
                    qcx = qcx + ux; qcy = qcy + uy; qcz = qcz + uz;
                    ws += w;
                }
                if (ws <= 1e-6f) return;
                pcx = pcx / ws; pcy = pcy / ws; pcz = pcz / ws;
                qcx = qcx / ws; qcy = qcy / ws; qcz = qcz / ws;
                double sxx = 0, sxy = 0, sxz = 0, syx = 0, syy = 0, syz = 0, szx = 0, szy = 0, szz = 0;
                for (int mi = 0; mi < mem.Length; mi++)
                {
                    int g = mem[mi];
                    if (fill[g]) continue;
                    float fg = fall[g];
                    float w = 0.05f > fg ? 0.05f : fg;
                    Vector3 v = V[rep[g]];
                    float px = v.x - pcx, py = v.y - pcy, pz = v.z - pcz;
                    Vector3 d = gd[g];
                    float hx = v.x + d.x, hy = v.y + d.y, hz = v.z + d.z;
                    float ex = hx - qcx, ey = hy - qcy, ez = hz - qcz;
                    sxx += w * px * ex; sxy += w * px * ey; sxz += w * px * ez;
                    syx += w * py * ex; syy += w * py * ey; syz += w * py * ez;
                    szx += w * pz * ex; szy += w * pz * ey; szz += w * pz * ez;
                }
                // Horn's symmetric 4x4 matrix as ten doubles (it was a new double[4,4] per
                // island per frame); the same values, sums and products in the same order
                double n00 = sxx + syy + szz, n01 = syz - szy, n02 = szx - sxz, n03 = sxy - syx;
                double n11 = sxx - syy - szz, n12 = sxy + syx, n13 = szx + sxz;
                double n22 = -sxx + syy - szz, n23 = syz + szy;
                double n33 = -sxx - syy + szz;
                double shift = 0;   // all 16 entries, row by row, the mirrored ones included
                shift += System.Math.Abs(n00); shift += System.Math.Abs(n01); shift += System.Math.Abs(n02); shift += System.Math.Abs(n03);
                shift += System.Math.Abs(n01); shift += System.Math.Abs(n11); shift += System.Math.Abs(n12); shift += System.Math.Abs(n13);
                shift += System.Math.Abs(n02); shift += System.Math.Abs(n12); shift += System.Math.Abs(n22); shift += System.Math.Abs(n23);
                shift += System.Math.Abs(n03); shift += System.Math.Abs(n13); shift += System.Math.Abs(n23); shift += System.Math.Abs(n33);
                Quaternion q0 = f.islQ[k];
                double qw = q0.w, qx = q0.x, qy = q0.y, qz = q0.z;
                for (int it = 0; it < 24; it++)
                {
                    double nw = (n00 + shift) * qw + n01 * qx + n02 * qy + n03 * qz;
                    double nx = n01 * qw + (n11 + shift) * qx + n12 * qy + n13 * qz;
                    double ny = n02 * qw + n12 * qx + (n22 + shift) * qy + n23 * qz;
                    double nz = n03 * qw + n13 * qx + n23 * qy + (n33 + shift) * qz;
                    double len = System.Math.Sqrt(nw * nw + nx * nx + ny * ny + nz * nz);
                    if (len < 1e-12) break;
                    qw = nw / len; qx = nx / len; qy = ny / len; qz = nz / len;
                }
                Quaternion R = new Quaternion((float)qx, (float)qy, (float)qz, (float)qw);
                if (float.IsNaN(R.x)) R = Quaternion.identity;
                f.islQ[k] = R;
                // R * v as Quaternion * Vector3 computes it: its twelve products depend on R
                // only, so they are made once per island here
                float x2 = R.x * 2F, y2 = R.y * 2F, z2 = R.z * 2F;
                float xx = R.x * x2, yy = R.y * y2, zz = R.z * z2;
                float xy = R.x * y2, xz = R.x * z2, yz = R.y * z2;
                float wx = R.w * x2, wy = R.w * y2, wz = R.w * z2;
                float t = Mathf.Clamp01(amt);   // Vector3.Lerp's own clamp
                for (int mi = 0; mi < mem.Length; mi++)
                {
                    int g = mem[mi];
                    Vector3 p = V[rep[g]];
                    // rigid = R * (p - pc) + qc - p
                    float ax = p.x - pcx, ay = p.y - pcy, az = p.z - pcz;
                    float rx = (1F - (yy + zz)) * ax + (xy - wz) * ay + (xz + wy) * az;
                    float ry = (xy + wz) * ax + (1F - (xx + zz)) * ay + (yz - wx) * az;
                    float rz = (xz - wy) * ax + (yz + wx) * ay + (1F - (xx + yy)) * az;
                    float bx = rx + qcx, by = ry + qcy, bz = rz + qcz;
                    float cx = bx - p.x, cy = by - p.y, cz = bz - p.z;
                    // gDisp = Vector3.Lerp(gDisp, rigid, amt)
                    Vector3 a = gd[g];
                    gd[g] = new Vector3(a.x + (cx - a.x) * t, a.y + (cy - a.y) * t, a.z + (cz - a.z) * t);
                }
            }
        }

        // RigidIslands as it was written (double[4,4] per island), one island after the
        // other, over `gd` and `iq` in place of gDisp and islQ: the self-check's reference
        void RigidIslandsRef(Follower f, Vector3[] gd, Quaternion[] iq)
        {
            float amt = settingsRef != null ? Mathf.Clamp01(settingsRef.cloth.follow.rigidFloat) : 1f;
            if (amt <= 0f) return;
            if (f.islMem == null || f.islMem.Length != f.islN) return;
            for (int k = 0; k < f.islN; k++) RigidIslandRef(f, k, amt, gd, iq);
        }

        void RigidIslandRef(Follower f, int k, float amt, Vector3[] gd, Quaternion[] iq)
        {
            int[] mem = f.islMem[k];
            {
                Vector3 pc = Vector3.zero, qc = Vector3.zero; float ws = 0f;
                for (int mi = 0; mi < mem.Length; mi++)
                {
                    int g = mem[mi];
                    if (f.gIsFill[g]) continue;
                    float w = Mathf.Max(0.05f, f.gFall[g]);
                    Vector3 p = f.verts[f.gRep[g]];
                    pc += p * w; qc += (p + gd[g]) * w; ws += w;
                }
                if (ws <= 1e-6f) return;
                pc /= ws; qc /= ws;
                double sxx = 0, sxy = 0, sxz = 0, syx = 0, syy = 0, syz = 0, szx = 0, szy = 0, szz = 0;
                for (int mi = 0; mi < mem.Length; mi++)
                {
                    int g = mem[mi];
                    if (f.gIsFill[g]) continue;
                    float w = Mathf.Max(0.05f, f.gFall[g]);
                    Vector3 p = f.verts[f.gRep[g]] - pc;
                    Vector3 q = f.verts[f.gRep[g]] + gd[g] - qc;
                    sxx += w * p.x * q.x; sxy += w * p.x * q.y; sxz += w * p.x * q.z;
                    syx += w * p.y * q.x; syy += w * p.y * q.y; syz += w * p.y * q.z;
                    szx += w * p.z * q.x; szy += w * p.z * q.y; szz += w * p.z * q.z;
                }
                double[,] N = new double[4, 4];
                N[0, 0] = sxx + syy + szz; N[0, 1] = syz - szy;      N[0, 2] = szx - sxz;       N[0, 3] = sxy - syx;
                N[1, 0] = N[0, 1];         N[1, 1] = sxx - syy - szz; N[1, 2] = sxy + syx;      N[1, 3] = szx + sxz;
                N[2, 0] = N[0, 2];         N[2, 1] = N[1, 2];         N[2, 2] = -sxx + syy - szz; N[2, 3] = syz + szy;
                N[3, 0] = N[0, 3];         N[3, 1] = N[1, 3];         N[3, 2] = N[2, 3];        N[3, 3] = -sxx - syy + szz;
                double shift = 0;
                for (int a = 0; a < 4; a++) for (int b = 0; b < 4; b++) shift += System.Math.Abs(N[a, b]);
                Quaternion q0 = iq[k];
                double qw = q0.w, qx = q0.x, qy = q0.y, qz = q0.z;
                for (int it = 0; it < 24; it++)
                {
                    double nw = (N[0, 0] + shift) * qw + N[0, 1] * qx + N[0, 2] * qy + N[0, 3] * qz;
                    double nx = N[1, 0] * qw + (N[1, 1] + shift) * qx + N[1, 2] * qy + N[1, 3] * qz;
                    double ny = N[2, 0] * qw + N[2, 1] * qx + (N[2, 2] + shift) * qy + N[2, 3] * qz;
                    double nz = N[3, 0] * qw + N[3, 1] * qx + N[3, 2] * qy + (N[3, 3] + shift) * qz;
                    double len = System.Math.Sqrt(nw * nw + nx * nx + ny * ny + nz * nz);
                    if (len < 1e-12) break;
                    qw = nw / len; qx = nx / len; qy = ny / len; qz = nz / len;
                }
                Quaternion R = new Quaternion((float)qx, (float)qy, (float)qz, (float)qw);
                if (float.IsNaN(R.x)) R = Quaternion.identity;
                iq[k] = R;
                for (int mi = 0; mi < mem.Length; mi++)
                {
                    int g = mem[mi];
                    Vector3 p = f.verts[f.gRep[g]];
                    Vector3 rigid = R * (p - pc) + qc - p;
                    gd[g] = Vector3.Lerp(gd[g], rigid, amt);
                }
            }
        }

        static string GuardAt(Follower f, int v)
        {
            if (f.dGuardV == null || v < 0 || v >= f.dGuardV.Length) return "-";
            return (f.dGuardV[v] * 1000f).ToString("0.0") + "mm";
        }

        static string DiagDescribe(Follower f, int v)
        {
            if (v < 0 || f.dState == null || v >= f.dState.Length) return "-";
            int b = f.dBone != null ? f.dBone[v] : -1;
            string bone = (f.dBoneNames != null && b >= 0 && b < f.dBoneNames.Length) ? f.dBoneNames[b] : "?";
            return "v" + v + " " + FD_NAMES[f.dState[v]] + " bone=" + bone;
        }

        static string TopBones(Dictionary<string, int> d, int n)
        {
            List<KeyValuePair<string, int>> l = new List<KeyValuePair<string, int>>(d);
            l.Sort((x, y) => y.Value.CompareTo(x.Value));
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < l.Count && i < n; i++)
            { if (i > 0) sb.Append(", "); sb.Append(l[i].Key).Append('(').Append(l[i].Value).Append(')'); }
            return sb.ToString();
        }

        static string Safe(string s)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }

        void RemoveFollower(int i) { RemoveFollower(i, true); }

        void RemoveFollower(int i, bool restoreVisibility)
        {
            Follower f = followers[i];
            // never un-hide a mesh some other proxy is currently driving/hiding
            if (f.smr != null && restoreVisibility && !OtherStudioProxyAlive(f.smr))
                f.smr.forceRenderingOff = false;
            if (f.go != null) { f.go.SetActive(false); Object.Destroy(f.go); }
            if (f.baked != null) Object.Destroy(f.baked);
            if (f.display != null) Object.Destroy(f.display);
            followers.RemoveAt(i);
        }

        public void DetachFollowers()
        {
            for (int i = followers.Count - 1; i >= 0; i--) RemoveFollower(i);
            folQueue.Clear(); folFailed.Clear(); folDead.Clear(); folDeadT = 0f;
            folMisses.Clear(); folNextTry.Clear();
            folParked.Clear(); folParkT = 0f;
            diagReported.Clear();   // a fresh bind (new range / offset) gets a fresh report
            folRetryT = 0f; folRangeT = 0f;
            folCage = null; folGenActive = false;
            bindGrid = null; bindPts = null; bindTris = null;
            shareBones = null; paintW = null; paintGrid = null; paintPts = null; bodyBW = null; bodyBoneNames = null;   // paint may have changed
            guardGrid = null; guardPts = null; guardTris = null; guardFin = null;
            // drop the timing mirrors: a rebuilt cage has a different vert count, and a
            // held frame would otherwise feed followers a stale wrong-length field
            cageOut = null; cageHeld = null; cagePrev = null; cageHeldValid = false;
        }

        public void Detach()
        {
            if (fit != null) { fit.Dispose(); fit = null; }
            UseOwnNormals();   // OutNormals must not keep pointing at another stage's array
            UseOwnVerts();     // ...and nor must OutVerts
            DetachFollowers();
            if (wobbleMR != null) wobbleMR.enabled = true;   // hand rendering back to Wobble
            wobbleSrc = null; wobbleMR = null;
            // keep the original hidden if any other plugin's proxy still drives this mesh
            if (smr != null)
                smr.forceRenderingOff = ProxyAlive("_WobbleProxy") || ProxyAlive("_SoftBodyProxy") || ProxyAlive("_SquishProxy");
            if (go != null) { go.SetActive(false); Object.Destroy(go); }        // hide now (Destroy is end-of-frame)
            if (overlayGO != null) { overlayGO.SetActive(false); Object.Destroy(overlayGO); }
            SetSharp(false);
            if (baked != null) Object.Destroy(baked);
            if (display != null) Object.Destroy(display);
            if (colBakeScratch != null) Object.Destroy(colBakeScratch);
            go = null; overlayGO = null; baked = null; display = null; smr = null; colBakeScratch = null;
            sims.Clear(); colMeshSmr.Clear(); colMeshCloud.Clear();
            framedOnce = false; finalVerts = null; downExtra = null; cageExtra = null;
            cage = null; cageSim = null; cageSrc = null; cageSrcs = null; cageRegs = null; DestroyCageViz();
            restShape = null; cageShapeScale = 1f;
            cageToken++; cageBuilding = null;
            if (cageMesh != null) { Object.Destroy(cageMesh); cageMesh = null; }
            for (int i = 0; i < dbgPool.Count; i++) if (dbgPool[i] != null) Object.Destroy(dbgPool[i].gameObject);
            dbgPool.Clear();
        }

        bool ProxyAlive(string suffix)
        {
            if (smr == null) return false;
            Transform t = smr.transform.Find(smr.name + suffix);
            return t != null && t.gameObject.activeSelf;   // pending-destroy corpses are inactive
        }

        // upstream source, best-first: SoftBody's output (order 20500, runs before us at
        // 20600), else Wobble's. Squish Studio is downstream (20700, final): never a source.
        // The suite hands verts over directly, so looking for an upstream proxy
        // GameObject is not just unnecessary: it is wrong. A stage that is switched
        // off keeps its last mesh, and reading it would freeze the body.
        public static bool directChain;

        Transform FindChainSource()
        {
            if (directChain) return null;
            if (smr == null) return null;
            Transform t = smr.transform.Find(smr.name + "_SoftBodyProxy");
            if (t != null && t.gameObject.activeSelf) return t;
            t = smr.transform.Find(smr.name + "_WobbleProxy");
            return (t != null && t.gameObject.activeSelf) ? t : null;
        }

        void FindWobbleProxy()
        {
            wobbleSrc = null; wobbleMR = null;
            Transform t = FindChainSource();
            if (t == null) return;
            MeshFilter mfW = t.GetComponent<MeshFilter>();
            if (mfW == null || mfW.sharedMesh == null || mfW.sharedMesh.vertexCount != ownVerts.Length) return;
            wobbleSrc = mfW;
            wobbleMR = t.GetComponent<MeshRenderer>();
            if (wobbleMR != null) wobbleMR.enabled = false;   // we render the final result
            // Squish is downstream-only now: this plugin always runs its own collision
            for (int i = 0; i < sims.Count; i++) sims[i].skipCollision = false;
            Debug.Log("[Jello] chaining (source: " + t.name + ") on '" + smr.name + "'");
        }

        // ---------- troubleshooting: F10 toggles collider draw + perf log ----------
        public static bool debugDraw;
        List<Transform> dbgPool = new List<Transform>();
        static Material dbgMat;
        float msBake, msSim, dbgLogT;
        bool dispBoundsSet;
        public static bool halfRate;                 // set by the plugin from settings
        public static bool halfRateLerp;
        bool frameFlip; Vector3[] heldDisp, heldPrev; bool heldValid;
        System.Diagnostics.Stopwatch swDbg = new System.Diagnostics.Stopwatch();
        // sub-pass timer inside jel_run, so the probe can say which part of the 5 ms it is
        readonly System.Diagnostics.Stopwatch swJel = new System.Diagnostics.Stopwatch();
        float JelLap() { if (!SoftBodySuite.Field.FieldDiag.verbose) return 0f; float ms = (float)swJel.Elapsed.TotalMilliseconds; swJel.Reset(); swJel.Start(); return ms; }

        public void Frame(float dt, int substeps, Vector3 worldDown, bool simEnabled)
        {
            if (!Alive) { return; }
            PollCageBuild();
            swDbg.Restart();
            // self-checks fall due once in 600 frames (see JcTake)
            if (++jcTick >= 600) { jcTick = 0; for (int c = 0; c < JC_N; c++) if (jcRuns[c] < 8) jcDue |= 1 << c; }
            if (++j3Tick >= 600) { j3Tick = 0; for (int c = 0; c < J3_N; c++) if (j3Runs[c] < 8) j3Due |= 1 << c; }
            if (++j4Tick >= 600) { j4Tick = 0; for (int c = 0; c < J4_N; c++) if (j4Runs[c] < 8) j4Due |= 1 << c; }
            // lines queued by the cage's own self-checks, which may run on the field's thread
            { string lg; while ((lg = RemeshCage.TakeCheckLog()) != null) SoftBodySuite.Field.FieldDiag.Check(lg); }

            // upstream appearing/disappearing: cheap re-check 1x/second for upgrades, but
            // re-chain instantly while unchained or the source died (fake-null after a
            // rebind destroys it): waiting a whole second flashed two bodies per tweak

            // handed to us directly by the stage before this one
            if (upVerts != null && upVerts.Length == ownVerts.Length)
            {
                if (wobbleSrc != null) { wobbleSrc = null; wobbleMR = null; }
                // Read in place too, instead of a 460 KB copy: everything here only reads it,
                // and the body pass writes this stage's result into ownVerts. With the sim off
                // there is no body pass and the array is handed on as it came.
                bakedVerts = upVerts;
                // with half rate the due frame can be a held one every time (600 is even), so
                // every other check waits for a frame that runs the sim (RunSim flips frameFlip
                // and holds when it was true)
                j3UpDue = (j3Due & (1 << J3_HAND)) != 0 && (!(frameFlip && (halfRate || halfRateLerp)) || (j3Runs[J3_HAND] & 1) == 1)
                    && J3Take(J3_HAND);
                if (j3UpDue) JcKeep(ref j3Up, upVerts, upVerts.Length);
                // The normals are read in place instead of copied: nothing in this stage or
                // after it writes them, and the stage before us rewrites them only at the
                // start of its next frame, after every reader of this one.
                if (upNormals != null && upNormals.Length == ownNormals.Length)
                {
                    bakedNormals = upNormals;
                    if ((jcDue & (1 << JC_NORMALS)) != 0 && JcTake(JC_NORMALS)) { JcKeep(ref jcNrm, upNormals, upNormals.Length); jcNrmDue = true; }
                }
                else UseOwnNormals();
                RunSim(dt, substeps, worldDown, simEnabled);
                return;
            }
            UseOwnNormals();
            UseOwnVerts();
            j3UpDue = false;
            if (wobbleSrc == null) FindWobbleProxy();
            if (++chainCheck >= 60)
            {
                chainCheck = 0;
                Transform best = FindChainSource();
                if (best == null) { if (wobbleSrc != null) { wobbleSrc = null; wobbleMR = null; } }
                else if (wobbleSrc == null || wobbleSrc.transform != best) FindWobbleProxy();
                smr.forceRenderingOff = true;   // upstream detach re-shows the original; we own the final image
            }

            if (wobbleSrc != null)
            {
                if (wobbleMR != null && wobbleMR.enabled) wobbleMR.enabled = false;
                wobbleSrc.sharedMesh.GetVertices(scratch);   // base = the previous deformer's output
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
                Debug.LogWarning("[Jello] '" + smr.name + "' vertex count changed ("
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

        void RunSim(float dt, int substeps, Vector3 worldDown, bool simEnabled)
        {
            msBake = Mathf.Lerp(msBake, (float)swDbg.Elapsed.TotalMilliseconds, 0.08f);
            SoftBodySuite.Field.FieldDiag.Mark("jel_bake", (float)swDbg.Elapsed.TotalMilliseconds);
            swDbg.Restart();
            if (SoftBodySuite.Field.FieldDiag.verbose) { swJel.Reset(); swJel.Start(); }
            ClearDisp();
            seamRan = false;    // set by ApplySeamSmoothing when its job runs this frame
            bool cageFresh = false;   // this frame ran the cage sim (disp: Project + seam only)

            // Stage switched off: it adds nothing, but the cloth pass still hangs off this
            // stage, so the cage surface has to keep tracking the body. Without this the
            // garments stay bound to a frozen shape and the body pokes straight through.
            if (!simEnabled && cage != null && cageSim != null)
            {
                cage.InterpBaked(bakedVerts, bakedNormals);
                // The clothes read this field every frame and skip updating entirely when it
                // does not exist. It was only ever created by the sim, so with this stage off
                // (and every toggle building a fresh proxy) it stayed null: the garments were
                // bound once, their own renderers hidden, and the bind-time snapshot was left
                // on screen forever. Make sure it exists, and hold it at zero.
                int nc = cage.SimVertCount;
                if (cageOut == null || cageOut.Length != nc)
                {
                    cageOut = new Vector3[nc];
                    cageHeld = new Vector3[nc];
                    cagePrev = new Vector3[nc];
                }
                else
                {
                    System.Array.Clear(cageOut, 0, nc);
                    System.Array.Clear(cageHeld, 0, nc);
                }
                cageHeldValid = false;
            }

            frameFlip = !frameFlip;
            bool hrAny = halfRate || halfRateLerp;
            bool holdInTail = false;   // the body pass below copies disp into heldDisp
            bool heldFrame = false;    // the tail check waits for a frame that ran the sim
            int tailMode = 0;          // 0 the separate calls, 1 the fused job, 2 both (see TailPlan)
            int[] heldT = null;        // held frame: the slots disp (and the body pass) can be non-zero at
            if (simEnabled && hrAny && !frameFlip && heldValid && heldDisp != null && heldDisp.Length == disp.Length)
            {
                heldFrame = true;
                // HELD frame: reuse last computed displacement (fresh skinning still flows
                // through, only the offset field is one frame old)
                // disp is +0 everywhere here (ClearDisp), and heldDisp is +0 outside heldNZ, so
                // copying those slots alone gives the same array as the whole copy
                int[] hz = heldNZ;
                float jsH = SoftBodySuite.JiggleGlobal.strength;
                if (hz != null && heldNZArr == heldDisp && (jsH == 1f || (!float.IsNaN(jsH) && !float.IsInfinity(jsH))))
                {
                    Vector3[] hdC = heldDisp, dC = disp;
                    for (int k = 0; k < hz.Length; k++) { int hi = hz[k]; dC[hi] = hdC[hi]; }
                    heldT = hz;
                    if ((j3Due & (1 << J3_HELD)) != 0 && J3Take(J3_HELD)) { J3Arr(disp, heldDisp, disp.Length); J3Log(J3_HELD); }
                }
                else System.Array.Copy(heldDisp, disp, disp.Length);
                if (cageHeld != null && cageOut != null && cageHeld.Length == cageOut.Length)
                    System.Array.Copy(cageHeld, cageOut, cageOut.Length);   // followers hold too
                // keep simBaked fresh on held frames: followers rebuild their wrap frames
                // from it every frame against a fresh garment bake; a stale interp made the
                // garment lag the body by a frame at half rate
                if (cage != null && cageSim != null) cage.InterpBaked(bakedVerts, bakedNormals);
            }
            else if (simEnabled)
            {
                float pdt = hrAny ? Mathf.Min(dt * 2f, 0.05f) : dt;   // physics dt spans the held frame
                SoftBodySuite.Field.FieldDiag.Mark("jel.clear", JelLap());
                bool onCage = cage != null && cageSim != null;   // disp then holds only Project's writes
                // the cage solve on a worker, overlapped with the garments' bakes. Decided up
                // front: the collider update below changes none of it.
                bool overlap = onCage && overlapSolve && !solveBroken && followers.Count > 0 && settingsRef != null
                    && settingsRef.cloth.enabled && settingsRef.cloth.follow.enabled;
                // kicked: the worker starts before the collider update and waits for it at its
                // first collision scan (see KickSolve); otherwise the colliders come first
                bool kick = overlap && kickSolve;
                if (!kick)
                {
                    UpdateColliderClouds();
                    SoftBodySuite.Field.FieldDiag.Mark("jel.colliders", JelLap());
                }
                Vector3 localDown = go.transform.InverseTransformDirection(worldDown);
                float sdt = pdt / Mathf.Max(1, substeps);
                // dynamics substepped; collision field + output written ONCE per frame
                cageFresh = onCage;
                if (onCage)
                {
                    // physics on the uniform cage, result projected back onto the mesh.
                    // live-sync the tuning sliders onto the cage's cloned region first
                    if (cageSrc != null)
                    {
                        SyncSolverParams(cageSim.cfg, cageSrc);
                        if ((jcDue & (1 << JC_SYNC)) != 0 && JcTake(JC_SYNC)) SyncCheck(cageSim.cfg, cageSrc);
                        if (cageRegs != null)
                            for (int k = 1; k < cageRegs.Length; k++) SyncSolverParams(cageRegs[k], cageSrcs[k]);
                    }
                    if (!kick)
                    {
                        cage.InterpBaked(bakedVerts, bakedNormals);
                        SoftBodySuite.Field.FieldDiag.Mark("jel.interpbaked", JelLap());
                    }
                    if (kick)
                    {
                        // the worker takes the cage's shape from the body itself and starts the
                        // solve; this thread updates the colliders meanwhile, opens the gate the
                        // solve waits at, then does the garments' BakeMesh calls
                        KickSolve(substeps, sdt, pdt, localDown);
                        try
                        {
                            try { UpdateColliderClouds(); cageSim.PrepareStep(go.transform); }
                            finally { collideGate.Set(); }
                            SoftBodySuite.Field.FieldDiag.Mark("jel.colliders", JelLap());
                            PreBakeFollowers();
                        }
                        finally { JoinSolve(); }   // never leave the solve running unjoined
                        { string lg = SquishSim.TakeLog(); if (lg != null) SoftBodySuite.Field.FieldDiag.Check(lg); }
                        SoftBodySuite.Field.FieldDiag.Mark("jel.solve+garmentbake", JelLap());
                        if (solveErr != null)
                        {
                            solveBroken = true;
                            Debug.LogWarning("[Jello] cage solve on a worker failed, back to the main thread: " + solveErr);
                        }
                        else if ((j4Due & (1 << J4_KICK)) != 0 && J4Take(J4_KICK)) KickCheck();
                    }
                    else if (overlap)
                    {
                        // the solve is plain array maths: run it on a worker while this thread
                        // does the garments' BakeMesh calls, which only the main thread can do
                        cageSim.PrepareStep(go.transform);
                        solveSubsteps = substeps; solveSdt = sdt; solvePdt = pdt; solveDown = localDown;
                        solveErr = null;
                        if (solveJob == null) solveJob = SolveJob;
                        solveDone.Reset();
                        solveQueuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                        System.Threading.Volatile.Write(ref solveClaim, 0);
                        // if it cannot be queued, the join below simply runs it on this thread
                        try { System.Threading.ThreadPool.QueueUserWorkItem(solveJob); }
                        catch (System.Exception) { }
                        try { PreBakeFollowers(); }
                        finally
                        {
                            SolveHereIfNotStarted();
                            SpinThenWait(solveDone, System.Diagnostics.Stopwatch.Frequency / 2000);   // never leave the solve running unjoined
                        }
                        { string lg = SquishSim.TakeLog(); if (lg != null) SoftBodySuite.Field.FieldDiag.Check(lg); }
                        SoftBodySuite.Field.FieldDiag.Mark("jel.solve+garmentbake", JelLap());
                        if (solveErr != null)
                        {
                            solveBroken = true;
                            Debug.LogWarning("[Jello] cage solve on a worker failed, back to the main thread: " + solveErr);
                        }
                    }
                    else
                    {
                        for (int s = 0; s < substeps; s++)
                            cageSim.StepDynamics(cage.simBaked, cage.simNormals, sdt, localDown, go.transform);
                        SoftBodySuite.Field.FieldDiag.Mark("jel.dynamics", JelLap());
                        { string lg = SquishSim.TakeLog(); if (lg != null) SoftBodySuite.Field.FieldDiag.Check(lg); }
                        System.Array.Clear(cage.simDisp, 0, cage.simDisp.Length);
                        cageSim.FieldAndWrite(cage.simBaked, cage.simNormals, cage.simDisp, pdt, SimsAsList(), go.transform);
                        SoftBodySuite.Field.FieldDiag.Mark("jel.fieldwrite", JelLap());
                    }
                    // the rest of the frame's cage path as one pool job, when it can be (see TailPlan)
                    tailMode = TailPlan();
                    if (tailMode == 1)
                    {
                        FusedTail();
                        SoftBodySuite.Field.FieldDiag.Mark("jel.tailjob", JelLap());
                    }
                }
                // (The raw/sharpened CLOTH copy of this field that used to be built here,
                // with its own smoothing and a held/lerp mirror, was dead work: further
                // down, cage.InterpDelta(disp, cageOut) overwrites cageOut every sim frame
                // before any garment reads it, so the clothes ride exactly the body's
                // field. Removing it changes no output and saved ~0.5 ms a frame.)
                if (onCage && tailMode != 1)
                {
                    if (settingsRef != null)
                    {
                        int ts = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.proxySmooth), 0, 400);
                        int av = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.projAvg), 0, 400);
                        if (ts > 0 || av > 0) cage.SmoothDisp(ts, av);
                        SoftBodySuite.Field.FieldDiag.Mark("jel.smoothdisp", JelLap());
                    }
                    // the garments read cageOut; it is filled from the finished disp below
                    if (cageOut == null || cageOut.Length != cage.simDisp.Length)
                    {
                        cageOut = new Vector3[cage.simDisp.Length];
                        cageHeld = new Vector3[cage.simDisp.Length];
                        cagePrev = new Vector3[cage.simDisp.Length];
                        cageHeldValid = false;
                    }

                    SoftBodySuite.Field.FieldDiag.Mark("jel.folsrc", JelLap());
                    cage.Project(disp);
                    SoftBodySuite.Field.FieldDiag.Mark("jel.project", JelLap());
                }
                else if (!onCage)
                {
                    for (int s = 0; s < substeps; s++)
                        for (int r = 0; r < sims.Count; r++)
                            if (sims[r].cfg.enabled)
                                sims[r].StepDynamics(bakedVerts, bakedNormals, sdt, localDown, go.transform);
                    for (int r = 0; r < sims.Count; r++)
                        if (sims[r].cfg.enabled)
                            sims[r].FieldAndWrite(bakedVerts, bakedNormals, disp, pdt, SimsAsList(), go.transform);
                }

                // (on a fused frame the job already ran the seam, the hold or lerp and the tail)
                // boundary seam smoothing: final polish on the painted<->unpainted edge
                if (settingsRef != null && tailMode != 1)
                {
                    int slv = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.seamLevel), 0, 200);
                    if ((slv > 0 || settingsRef.jello.seamMaxStretch > 0.0001f) && settingsRef.jello.seamRange > 0.0002f)
                        ApplySeamSmoothing(disp, slv, settingsRef.jello.seamRange, settingsRef.jello.seamMaxStretch, onCage);
                }
                SoftBodySuite.Field.FieldDiag.Mark("jel.seam", JelLap());
                if (heldDisp == null || heldDisp.Length != disp.Length) { heldDisp = new Vector3[disp.Length]; heldPrev = new Vector3[disp.Length]; }
                if (heldPrev == null || heldPrev.Length != disp.Length) heldPrev = new Vector3[disp.Length];
                if (halfRateLerp && heldValid && tailMode != 1)
                {
                    // Lerp mode: show the midpoint between the previous and the new tick:
                    // smoother than holding, at half a physics tick of extra latency
                    heldNZ = null;   // heldDisp is rewritten whole
                    System.Array.Copy(heldDisp, heldPrev, disp.Length);
                    System.Array.Copy(disp, heldDisp, disp.Length);
                    for (int li = 0; li < disp.Length; li++) disp[li] = (heldPrev[li] + heldDisp[li]) * 0.5f;
                }
                // the plain hold copy rides along in the body pass below (disp does not change
                // until then), instead of a separate pass over the whole body
                else if (tailMode != 1) holdInTail = true;
                heldValid = true;
            }

            // The clothes must ride exactly the jell-o movement the body got. They used to get
            // their own separately filtered copy of it: no seam smoothing, no edge clamp. With
            // wobble feeding in, jell-o's field grows wobble-sized and mostly pulls against the
            // wobble, so that unclamped copy cancelled more of the wobble than the body did, and
            // the body poked through the clothes. This is the single point every branch (off,
            // held, blended, fresh) passes through, so the two can never drift apart again.
            // (stage off: disp is all zeros and cageOut was zeroed above, so nothing to carry)
            SoftBodySuite.Field.FieldDiag.Mark("jel.hold", JelLap());
            if (tailMode != 1)
            {
                // overall jiggle strength, applied to what is SHOWN (held/lerp state stays raw),
                // before the clothes take their copy so they ride exactly the scaled body
                float js = SoftBodySuite.JiggleGlobal.strength;
                bool scale = simEnabled && js != 1f;
                // The cage side first, in one pass: what the clothes ride (disp scaled on the fly,
                // the same numbers as scaling disp first) and the clean surface (bakedVerts here
                // is still skin + wobble; take the wobble back out). Nothing may write disp or
                // bakedVerts between this and the body pass below, which scales and adds them.
                Vector3[] outC = (simEnabled && cage != null && cageOut != null && cageOut.Length == cage.SimVertCount) ? cageOut : null;
                Vector3[] cleanC = null;
                if (cage != null && cage.SimVertCount > 0 && cage.simBaked != null)
                {
                    int nc = cage.SimVertCount;
                    if (cageClean == null || cageClean.Length != nc) cageClean = new Vector3[nc];
                    if (upDisp != null && upDisp.Length == bakedVerts.Length) cleanC = cageClean;
                    else System.Array.Copy(cage.simBaked, cageClean, nc);
                }
                bool ckTail = (jcDue & (1 << JC_TAIL)) != 0 && !heldFrame && JcTake(JC_TAIL);
                if (ckTail) TailSnapshot();
                if (outC != null || cleanC != null)
                {
                    if (heldFrame)
                    {
                        // a held frame is small work: the cage's few hundred nodes on this thread
                        // (every node writes its own slot, so the same numbers as the pool's)
                        Vector3[] oaH, caH;
                        if (cage.InterpShownTargets(disp, outC, bakedVerts, upDisp, cleanC, out oaH, out caH))
                            cage.InterpShownRange(disp, scale, js, oaH, bakedVerts, upDisp, caH, 0, cage.simBaked.Length);
                    }
                    else cage.InterpShownAndClean(disp, scale, js, outC, bakedVerts, upDisp, cleanC);
                }
                SoftBodySuite.Field.FieldDiag.Mark("jel.interpdelta", JelLap());
                SoftBodySuite.Field.FieldDiag.Mark("jel.clean", JelLap());

                // the body pass: hold copy (raw), jiggle scale, add, one pass instead of three
                if (simEnabled) BodyStage(cageFresh, holdInTail, scale, js, !heldFrame, heldT);
                else { dispNZ = NoIdx; dispNZArr = disp; }   // nothing wrote disp after the clear
                if (ckTail) TailVerify(simEnabled, js, holdInTail, outC, cleanC);
                // the fused job ran on copies first: everything it wrote must match
                if (tailMode == 2) TailCompare();
            }
            SoftBodySuite.Field.FieldDiag.Mark("jel.add", JelLap());
            framedOnce = true;
            // Upload only what someone can see. With the field or squish on screen this mesh
            // is hidden, and pushing all 38k verts + normals to it every frame was pure cost.
            if ((mr != null && mr.enabled) || overlayGO != null)
            {
                display.SetVertices(bakedVerts);
                display.SetNormals(bakedNormals);
            }
            // fixed expanded bounds once: per-frame RecalculateBounds is a full-mesh scan
            if (!dispBoundsSet) { display.bounds = new Bounds(display.bounds.center, display.bounds.size + Vector3.one * 2f); dispBoundsSet = true; }
            if (jcNrmDue) NormalsCheck();
            if (j3UpDue) HandOffCheck();

            msSim = Mathf.Lerp(msSim, (float)swDbg.Elapsed.TotalMilliseconds, 0.08f);
            SoftBodySuite.Field.FieldDiag.Mark("jel_run", (float)swDbg.Elapsed.TotalMilliseconds);
            if (showCage || cageVizGo != null) CageVizTick();
            DrawDebug();
            if (debugDraw && (dbgLogT += dt) > 2f)
            {
                dbgLogT = 0f;
                int act = 0; foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud) act += kv.Value.nd;
                float srcMax = 0f;
                if (cageOut != null) for (int i = 0; i < cageOut.Length; i++)
                { float m2 = cageOut[i].sqrMagnitude; if (m2 > srcMax) srcMax = m2; }
                srcMax = Mathf.Sqrt(srcMax);
                Debug.Log("[Jello] perf '" + (smr != null ? smr.name : "?") + "': bake+chain=" + msBake.ToString("0.00")
                    + "ms sim+write=" + msSim.ToString("0.00") + "ms activeCapsules=" + act
                    + " followers=" + followers.Count + " fieldMax=" + (srcMax * 1000f).ToString("0.0") + "mm");
                // per-garment: is the cloth actually being moved, and by how much?
                for (int fi = 0; fi < followers.Count; fi++)
                {
                    Follower f = followers[fi];
                    if (f.gRep == null || f.gRep.Length == 0) continue;
                    float mx = 0f, sum = 0f, clr = 0f; int prot = 0;
                    for (int g2 = 0; g2 < f.gRep.Length; g2++)
                    {
                        float m3 = f.gDisp[g2].magnitude;
                        sum += m3; if (m3 > mx) mx = m3;
                        clr += Mathf.Abs(f.gOff[g2].z);
                        if (f.gProt[g2] > 0f) prot++;
                    }
                    Debug.Log("[Jello] FOL '" + (f.smr != null ? f.smr.name : "?") + "' " + (f.whole ? "WHOLE" : "CAGE")
                        + " groups=" + f.gRep.Length
                        + " move avg=" + (sum / f.gRep.Length * 1000f).ToString("0.0")
                        + "mm max=" + (mx * 1000f).ToString("0.0")
                        + "mm restClear=" + (clr / f.gRep.Length * 1000f).ToString("0.0") + "mm protected=" + prot);
                }
            }
        }

        // Back on this stage's own normals buffer after reading the stage before us in place.
        // It takes that array's contents first: the same numbers the old per-frame copy left
        // in it, so a frame without fresh normals still shows the last ones, as before.
        void UseOwnNormals()
        {
            if (bakedNormals == ownNormals) return;
            if (bakedNormals != null && ownNormals != null && bakedNormals.Length == ownNormals.Length)
                System.Array.Copy(bakedNormals, ownNormals, ownNormals.Length);
            bakedNormals = ownNormals;
        }

        // The same for the verts: the stage before us's array (a sim-off frame hands it on as
        // it came) is copied into ownVerts first, so a detached or unchained stage still has
        // the last verts it showed, never that stage's later frames.
        void UseOwnVerts()
        {
            if (bakedVerts == ownVerts) return;
            if (bakedVerts != null && ownVerts != null && bakedVerts.Length == ownVerts.Length)
                System.Array.Copy(bakedVerts, ownVerts, ownVerts.Length);
            bakedVerts = ownVerts;
        }

        // ---- the body pass over the slots disp can be non-zero at ----
        // On the cage path disp is cleared, then written only by cage.Project (its projected
        // verts) and the seam job (the members of its active band and of the groups its clamp
        // walks, kept below as this frame's seam footprint). bodyIdx is that union, ascending,
        // and the same array for as long as its inputs stay the same. Anything new that writes
        // disp on that path must add its slots here, or the body pass would miss them.
        bool seamRan, fpWhole; int[] fpBand, fpExtra, fpSt, fpIx; int fpActive;
        int[] bodyIdx; bool[] bodyMark;
        int[] biProj, biBand, biExtra, biSt, biIx; int biActive = -1; bool biSeam; Vector3[] biDisp;
        // disp / heldDisp are +0 at every slot but these (null = not known), valid while the
        // array is the one named next to it
        int[] dispNZ, heldNZ; Vector3[] dispNZArr, heldNZArr;
        static readonly int[] NoIdx = new int[0];

        int[] BodyIdx()
        {
            int[] pv = cage != null ? cage.ProjVerts : null;
            if (pv == null || disp == null) return null;
            if (seamRan && fpWhole) return null;   // the clamp walked the whole band
            int[] band = seamRan ? fpBand : null, ex = seamRan ? fpExtra : null;
            int[] st = seamRan ? fpSt : null, ix = seamRan ? fpIx : null;
            int act = seamRan ? fpActive : 0;
            if (bodyIdx != null && pv == biProj && seamRan == biSeam && band == biBand && act == biActive
                && ex == biExtra && st == biSt && ix == biIx && disp == biDisp)
                return bodyIdx;
            int n = disp.Length;
            if (bodyMark == null || bodyMark.Length != n) bodyMark = new bool[n];
            bool[] mark = bodyMark;
            for (int k = 0; k < pv.Length; k++) mark[pv[k]] = true;
            if (band != null)
            {
                for (int i = 0; i < act; i++)
                {
                    int g = band[i], e = st[g + 1];
                    for (int m = st[g]; m < e; m++) mark[ix[m]] = true;
                }
                if (ex != null)
                    for (int i = 0; i < ex.Length; i++)
                    {
                        int g = ex[i], e = st[g + 1];
                        for (int m = st[g]; m < e; m++) mark[ix[m]] = true;
                    }
            }
            int cnt = 0;
            for (int i = 0; i < n; i++) if (mark[i]) cnt++;
            int[] T = new int[cnt];
            cnt = 0;
            for (int i = 0; i < n; i++) if (mark[i]) { T[cnt++] = i; mark[i] = false; }
            bodyIdx = T;
            biProj = pv; biSeam = seamRan; biBand = band; biActive = act; biExtra = ex; biSt = st; biIx = ix; biDisp = disp;
            return T;
        }

        // +0 * js stays +0 (not for js -0, negative, +inf or NaN)
        static bool KeepsPlusZero(float js) { return (js > 0f && js < float.PositiveInfinity) || (js == 0f && 1f / js > 0f); }

        // The body pass of a frame that ran the sim. It reads bakedVerts (the stage before
        // us's array when chained) and writes the result into ownVerts, which is what this
        // stage hands on from here. cageFresh: this frame ran the cage sim, so disp is non-zero
        // only at bodyIdx; with heldDisp known +0 everywhere else too, the pass visits just
        // those slots (see BodyPass). fresh: not a held frame.
        // heldT != null: a held frame that copied only those slots into disp (see RunSim): the pass
        // visits just them, on this thread, and hands the same set on for the next ClearDisp.
        void BodyStage(bool cageFresh, bool holdInTail, bool scale, float js, bool fresh, int[] heldT)
        {
            int[] T = heldT != null ? heldT : (cageFresh ? BodyIdx() : null);
            // +0 * js is +0 outside T only for a finite js (NaN or inf makes NaN there)
            bool sparse = heldT != null || (T != null && holdInTail && heldNZ == T && heldNZArr == heldDisp
                && (!scale || (!float.IsNaN(js) && !float.IsInfinity(js))));
            Vector3[] src = bakedVerts, dst = ownVerts, hd = holdInTail ? heldDisp : null;
            if (holdInTail) heldNZ = null;   // known again once the pass is done
            // a held frame never goes sparse, and with half rate the due frame can be a held one
            // every time (600 is even): every other check waits for a frame that ran the sim
            bool ck3 = (j3Due & (1 << J3_BODY)) != 0 && (fresh || (j3Runs[J3_BODY] & 1) == 1) && J3Take(J3_BODY);
            if (ck3) { JcKeep(ref j3D, disp, disp.Length); JcKeep(ref j3Bv, src, src.Length); }
            if (heldT != null) BodyRange(src, dst, disp, null, scale, js, heldT, 0, dst.Length);
            else BodyPass(src, dst, disp, hd, scale, js, sparse ? T : null);
            bakedVerts = dst;
            if (ck3) BodyCheck(hd != null, scale, js);
            if (heldT != null) { dispNZ = heldT; dispNZArr = disp; }
            // where disp and heldDisp can be non-zero now (ClearDisp and the next pass)
            if (T != null && holdInTail)
            {
                heldNZ = T; heldNZArr = heldDisp;
                if (sparse || !scale || KeepsPlusZero(js)) { dispNZ = T; dispNZArr = disp; }
            }
        }

        // disp back to +0: only the slots the last frame can have left non-zero when they are
        // known, else the whole array
        void ClearDisp()
        {
            int[] nz = dispNZ;
            dispNZ = null;   // set again at the end of this frame
            if (nz == null || dispNZArr != disp) { System.Array.Clear(disp, 0, disp.Length); return; }
            Vector3[] d = disp;
            Vector3 z = new Vector3();
            for (int k = 0; k < nz.Length; k++) d[nz[k]] = z;
            if ((j3Due & (1 << J3_CLEAR)) != 0 && J3Take(J3_CLEAR)) ClearCheck();
        }

        // ---- the rest of a fresh cage frame as ONE pool job ----
        // The cage smoothing, Project, the seam, the lerp (half rate lerp), the cage interp and
        // the body pass were up to six jobs, each with its own hand-off and tail wait. Here they
        // are the passes of one ForPasses job: each pass maps the job's chunks onto its own
        // count, and pass p + 1 starts only when every chunk of pass p is done, so every step
        // reads exactly what the separate calls left it (each writes only its own slots, or the
        // other buffer). The per-slot code is the separate calls' own (SmoothRange,
        // ProjectRange, SeamPass, InterpShownRange, BodyRange). Used only when nothing else runs
        // between those steps and none of their self-checks is
        // due this frame; every other frame makes the separate calls.
        public static bool fuseTail = true;
        int tuPs, tuTp, tuNc, tuNProj, tuSeam0, tuLerp, tuInterp, tuBody, tuPasses, tuNAll, tuNs, tuNBody;
        bool tuSmooth, tuHold, tuSparse, tuScale, tuCleanCopy; float tuJs; int[] tuT, tuIdx;
        Vector3[] tuA, tuB, tuSd, tuDisp, tuGA, tuGB, tuHeld, tuPrev, tuOa, tuCa, tuSrc, tuDst, tuUd, tuHd;
        bool tuLerpSp;   // the lerp pass visits the slots of tuT only
        System.Action<int, int, int> tuPass;

        // Right after the solve of a fresh cage frame. 0: make the separate calls. 1: run the
        // job (FusedTail). 2: the pass4 check is due: the job has just run on copies, and the
        // separate calls now run for real (TailCompare). Up to the decision nothing changes but
        // allocations and caches the separate calls make the same way, so a 0 changes nothing.
        int TailPlan()
        {
            if (!fuseTail || settingsRef == null || disp == null || ownVerts == null) return 0;
            // self-checks the separate calls run this frame when due (both on every sim frame)
            if ((jcDue & (1 << JC_TAIL)) != 0 || (j3Due & (1 << J3_BODY)) != 0) return 0;
            int[] pv = cage.ProjVerts;
            if (pv == null || cage.simDisp == null || cage.simBaked == null) return 0;
            int ts = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.proxySmooth), 0, 400);
            int av = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.projAvg), 0, 400);
            int P = (ts > 0 || av > 0) ? ts + av : 0;
            Vector3[] A = cage.simDisp, B = null;
            if (P > 0 && !cage.SmoothBuffers(out A, out B)) P = 0;   // SmoothDisp would do nothing
            if (cage.TailCheckDue(P > 0)) return 0;
            bool seam = false;
            int slv = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.seamLevel), 0, 200);
            if ((slv > 0 || settingsRef.jello.seamMaxStretch > 0.0001f) && settingsRef.jello.seamRange > 0.0002f
                && SeamSetup(slv, settingsRef.jello.seamRange, settingsRef.jello.seamMaxStretch, true))
            {
                if ((jcDue & (1 << JC_SEAM)) != 0 || (sjSkip && (j3Due & (1 << J3_SEAM)) != 0)) return 0;
                seam = true;
            }
            // allocations the separate calls make on the way (the same arrays either way)
            if (cageOut == null || cageOut.Length != cage.simDisp.Length)
            {
                cageOut = new Vector3[cage.simDisp.Length];
                cageHeld = new Vector3[cage.simDisp.Length];
                cagePrev = new Vector3[cage.simDisp.Length];
                cageHeldValid = false;
            }
            if (heldDisp == null || heldDisp.Length != disp.Length) { heldDisp = new Vector3[disp.Length]; heldPrev = new Vector3[disp.Length]; }
            if (heldPrev == null || heldPrev.Length != disp.Length) heldPrev = new Vector3[disp.Length];
            Vector3[] cleanArr = null; bool cleanCopy = false;
            if (cage.SimVertCount > 0)
            {
                int nc = cage.SimVertCount;
                if (cageClean == null || cageClean.Length != nc) cageClean = new Vector3[nc];
                if (upDisp != null && upDisp.Length == bakedVerts.Length) cleanArr = cageClean;
                else cleanCopy = true;
            }
            // what the tail would take: the lerp or the hold, the jiggle scale, the cage outputs
            bool lerp = halfRateLerp && heldValid;
            float js = SoftBodySuite.JiggleGlobal.strength;
            bool scale = js != 1f;
            Vector3[] outC = cageOut.Length == cage.SimVertCount ? cageOut : null;
            Vector3[] oa, ca;
            bool interp = cage.InterpShownTargets(disp, outC, bakedVerts, upDisp, cleanArr, out oa, out ca);
            // the seam's footprint (what the separate call sets too) and the body pass's slots
            if (seam) SeamFootprint();
            int[] T = BodyIdx();
            bool hold = !lerp;
            // heldDisp is +0 outside T (known from the frame before): the hold copy and the lerp can
            // visit T alone, and with the lerp's other input (disp) +0 there too, so is its result
            bool heldAtT = T != null && heldNZ == T && heldNZArr == heldDisp;
            bool sparse = heldAtT && (!scale || (!float.IsNaN(js) && !float.IsInfinity(js)));
            tuLerpSp = lerp && heldAtT;
            // the passes: smoothing, Project, the seam's, the lerp, the cage interp, the body
            tuTp = ts; tuPs = P; tuSmooth = P > 0;
            tuA = A; tuB = B; tuSd = (P & 1) == 1 ? B : A; tuNc = A.Length;
            tuNProj = pv.Length;
            int p = P + 1;
            tuSeam0 = -1; if (seam) { tuSeam0 = p; p += sjPasses + 2; }
            tuLerp = -1; if (lerp) tuLerp = p++;
            tuInterp = -1; if (interp) tuInterp = p++;
            tuBody = p++;
            tuPasses = p;
            tuNs = cage.simBaked.Length; tuNBody = ownVerts.Length;
            int nAll = Mathf.Max(tuNProj, tuNBody);
            if (P > 0) nAll = Mathf.Max(nAll, tuNc);
            if (seam) nAll = Mathf.Max(nAll, sjNAll);
            if (lerp) nAll = Mathf.Max(nAll, disp.Length);
            if (interp) nAll = Mathf.Max(nAll, tuNs);
            tuNAll = nAll;
            tuDisp = disp; tuGA = seam ? sjA : null; tuGB = seam ? sjB : null; tuHeld = heldDisp; tuPrev = heldPrev;
            tuOa = oa; tuCa = ca; tuSrc = bakedVerts; tuDst = ownVerts; tuUd = upDisp;
            tuHd = hold ? heldDisp : null; tuIdx = sparse ? T : null; tuScale = scale; tuJs = js;
            tuT = T; tuHold = hold; tuSparse = sparse; tuCleanCopy = cleanCopy;
            if ((j4Due & (1 << J4_TAIL)) != 0 && J4Take(J4_TAIL)) { TailOnCopies(); return 2; }
            return 1;
        }

        // the job for real, and what the separate calls leave besides
        void FusedTail()
        {
            cage.TailCheckSkip(tuSmooth);
            heldNZ = null;   // the job rewrites heldDisp (whole, or at T)
            if (tuCleanCopy) System.Array.Copy(cage.simBaked, cageClean, cage.SimVertCount);
            RunTail();
            cage.SmoothDone(tuPs);
            bakedVerts = tuDst;
            // where disp and heldDisp can be non-zero now (as BodyStage keeps it)
            // (the lerp leaves heldDisp as the raw field, +0 outside T, and disp the midpoint, +0 there too)
            if (tuT != null && (tuHold || tuLerp >= 0))
            {
                heldNZ = tuT; heldNZArr = heldDisp;
                // (a lerp that was not sparse blended in whatever heldDisp held outside T: disp is not known then)
                if ((tuHold || tuLerpSp) && (tuSparse || !tuScale || KeepsPlusZero(tuJs))) { dispNZ = tuT; dispNZArr = disp; }
            }
        }

        void RunTail()
        {
            if (tuPass == null) tuPass = TailPass;
            SoftBodySuite.Field.ParallelLoop.ForPasses(tuPasses, tuNAll, 512, tuPass);
        }

        // one pass of the job: its chunk [lo, hi) of [0, tuNAll) mapped onto the pass's count
        void TailPass(int pass, int lo, int hi)
        {
            int nAll = tuNAll;
            if (pass < tuPs)
            {
                int n = tuNc;
                cage.SmoothRange(tuA, tuB, tuTp, pass, (int)((long)n * lo / nAll), (int)((long)n * hi / nAll));
            }
            else if (pass == tuPs)
            {
                int n = tuNProj;
                cage.ProjectRange(tuDisp, tuSd, (int)((long)n * lo / nAll), (int)((long)n * hi / nAll));
            }
            else if (pass == tuBody)
            {
                int n = tuNBody;
                BodyRange(tuSrc, tuDst, tuDisp, tuHd, tuScale, tuJs, tuIdx, (int)((long)n * lo / nAll), (int)((long)n * hi / nAll));
            }
            else if (pass == tuInterp)
            {
                int n = tuNs;
                cage.InterpShownRange(tuDisp, tuScale, tuJs, tuOa, tuSrc, tuUd, tuCa, (int)((long)n * lo / nAll), (int)((long)n * hi / nAll));
            }
            else if (pass == tuLerp)
            {
                // the lerp per slot: both copies, then the midpoint of what they now hold
                Vector3[] d = tuDisp, hd = tuHeld, hp = tuPrev;
                if (tuLerpSp)
                {
                    // everything outside T is +0 in all three arrays, and (0 + 0) * 0.5 is +0
                    int[] T = tuT;
                    int n2 = T.Length;
                    int a2 = (int)((long)n2 * lo / nAll), b2 = (int)((long)n2 * hi / nAll);
                    for (int k = a2; k < b2; k++)
                    {
                        int li = T[k];
                        hp[li] = hd[li];
                        hd[li] = d[li];
                        d[li] = (hp[li] + hd[li]) * 0.5f;
                    }
                    return;
                }
                int n = d.Length;
                int a = (int)((long)n * lo / nAll), b = (int)((long)n * hi / nAll);
                for (int li = a; li < b; li++)
                {
                    hp[li] = hd[li];
                    hd[li] = d[li];
                    d[li] = (hp[li] + hd[li]) * 0.5f;
                }
            }
            else if (tuSeam0 >= 0 && pass >= tuSeam0) SeamPass(pass - tuSeam0, lo, hi, nAll, tuDisp, tuGA, tuGB);
        }

        // the pass4 check: copies of everything the job writes, the job on them, all before
        // the separate calls run for real
        Vector3[] t4A, t4B, t4Disp, t4GA, t4GB, t4Held, t4Prev, t4Out, t4Clean, t4Dst;
        void TailOnCopies()
        {
            bool inPlace = bakedVerts == ownVerts;
            JcKeep(ref t4A, tuA, tuA.Length);
            if (tuB != null) JcKeep(ref t4B, tuB, tuB.Length);
            JcKeep(ref t4Disp, disp, disp.Length);
            if (tuSeam0 >= 0) { JcKeep(ref t4GA, sjA, sjA.Length); JcKeep(ref t4GB, sjB, sjB.Length); }
            JcKeep(ref t4Held, heldDisp, heldDisp.Length);
            JcKeep(ref t4Prev, heldPrev, heldPrev.Length);
            if (tuOa != null) JcKeep(ref t4Out, tuOa, tuOa.Length);
            if (cageClean != null) JcKeep(ref t4Clean, cageClean, cageClean.Length);
            JcKeep(ref t4Dst, ownVerts, ownVerts.Length);
            tuA = t4A; tuB = tuB != null ? t4B : null; tuSd = (tuPs & 1) == 1 ? tuB : tuA;
            tuDisp = t4Disp; tuGA = t4GA; tuGB = t4GB; tuHeld = t4Held; tuPrev = t4Prev;
            if (tuOa != null) tuOa = t4Out;
            if (tuCa != null) tuCa = t4Clean;
            tuDst = t4Dst; tuSrc = inPlace ? t4Dst : bakedVerts;
            tuHd = tuHold ? t4Held : null;
            if (tuCleanCopy) System.Array.Copy(cage.simBaked, t4Clean, cage.SimVertCount);
            RunTail();
        }

        // after the separate calls: every array the job wrote on the copies must match
        void TailCompare()
        {
            Vector3[] fin = (tuPs & 1) == 1 ? t4B : t4A;   // the buffer the copies' smoothing ended in
            J4Arr(cage.simDisp, fin, fin.Length);
            J4Arr(disp, t4Disp, disp.Length);
            if (tuSeam0 >= 0) { J4Arr(sjA, t4GA, t4GA.Length); J4Arr(sjB, t4GB, t4GB.Length); }
            J4Arr(heldDisp, t4Held, t4Held.Length);
            if (tuLerpSp)
            {
                // the sparse lerp leaves heldPrev alone outside T, where nothing reads it
                for (int k = 0; k < tuT.Length; k++) { int i = tuT[k]; J4Arr1(heldPrev[i], t4Prev[i]); }
            }
            else J4Arr(heldPrev, t4Prev, t4Prev.Length);
            if (tuOa != null) J4Arr(cageOut, t4Out, t4Out.Length);
            if (cageClean != null) J4Arr(cageClean, t4Clean, t4Clean.Length);
            J4Arr(bakedVerts, t4Dst, t4Dst.Length);
            J4Log(J4_TAIL);
            if (j4Runs[J4_TAIL] >= 8) { t4A = null; t4B = null; t4Disp = null; t4GA = null; t4GB = null; t4Held = null; t4Prev = null; t4Out = null; t4Clean = null; t4Dst = null; }
        }

        // The body pass, per component: every Vector3 operator result of BodyPassRef is a
        // float local here, in the same order, so the same numbers. src may be the stage
        // before us's array (read only) and dst this stage's own; src == dst is the old in-place
        // pass. idx != null: disp and heldDisp are +0 at every other slot, where the old pass
        // stored +0 into hd and dp and added +0, so only idx is visited and the rest of dst is
        // src copied (a -0 coordinate there stays -0 where the old add made it +0: equal, and
        // the same point on screen).
        void BodyPass(Vector3[] src, Vector3[] dst, Vector3[] dp, Vector3[] hd, bool sc, float jsv, int[] idx)
        {
            SoftBodySuite.Field.ParallelLoop.For(dst.Length, delegate (int lo, int hi)
            {
                BodyRange(src, dst, dp, hd, sc, jsv, idx, lo, hi);
            });
        }

        // BodyPass's loop over the slots [lo, hi) of dst (the fused tail runs it as a pass too)
        static void BodyRange(Vector3[] src, Vector3[] dst, Vector3[] dp, Vector3[] hd, bool sc, float jsv, int[] idx, int lo, int hi)
        {
            if (idx == null)
            {
                for (int i = lo; i < hi; i++)
                {
                    Vector3 d = dp[i];
                    if (hd != null) hd[i] = d;
                    float dx = d.x, dy = d.y, dz = d.z;
                    if (sc) { dx = dx * jsv; dy = dy * jsv; dz = dz * jsv; dp[i] = new Vector3(dx, dy, dz); }
                    Vector3 b = src[i];
                    dst[i] = new Vector3(b.x + dx, b.y + dy, b.z + dz);
                }
                return;
            }
            if (src != dst) System.Array.Copy(src, lo, dst, lo, hi - lo);
            for (int k = FirstAtOrAbove(idx, lo); k < idx.Length; k++)
            {
                int i = idx[k];
                if (i >= hi) break;
                Vector3 d = dp[i];
                if (hd != null) hd[i] = d;
                float dx = d.x, dy = d.y, dz = d.z;
                if (sc) { dx = dx * jsv; dy = dy * jsv; dz = dz * jsv; dp[i] = new Vector3(dx, dy, dz); }
                Vector3 b = src[i];
                dst[i] = new Vector3(b.x + dx, b.y + dy, b.z + dz);
            }
        }

        // first position in the ascending a holding a value >= v (a.Length when none)
        static int FirstAtOrAbove(int[] a, int v)
        {
            int lo = 0, hi = a.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (a[mid] < v) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        // the old body pass, serial and in place: bv holds this stage's input, as the old
        // per-frame copy of the stage before us's array did
        static void BodyPassRef(Vector3[] d, Vector3[] bv, Vector3[] held, bool sc, float js)
        {
            for (int i = 0; i < bv.Length; i++)
            {
                Vector3 v = d[i];
                if (held != null) held[i] = v;
                if (sc) { v = v * js; d[i] = v; }
                bv[i] = bv[i] + v;
            }
        }

        // ---- pass3 self-checks: the same scheme as the jc checks below (due once in 600
        // frames, here 300 frames after those, run the next time their code does, the first 8
        // of a session for each). Every one runs on the main thread and logs its own line. ----
        const int J3_CLEAR = 0, J3_BODY = 1, J3_SEAM = 2, J3_BOUNDS = 3, J3_HAND = 4, J3_HELD = 5, J3_N = 6;
        static readonly string[] J3Names = { "jello disp clear", "jello body pass", "jello seam skip", "jello bounds copy", "jello hand-off", "jello held copy" };
        static readonly int[] j3Runs = new int[J3_N];
        int j3Tick = 300, j3Due;
        int j3Diff, j3All; float j3Big;
        Vector3[] j3D, j3Bv, j3H, j3sD, j3sA, j3sB, j3Up; bool j3UpDue;

        // call as `(j3Due & (1 << c)) != 0 && J3Take(c)`
        bool J3Take(int c)
        {
            j3Due &= ~(1 << c);
            return j3Runs[c] < 8;
        }

        void J3Count(bool same, float gap)
        {
            j3All++;
            if (same) return;
            j3Diff++;
            if (gap > j3Big) j3Big = gap;
        }

        void J3Arr(Vector3[] a, Vector3[] b, int n)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 p = a[i], q = b[i];
                bool same = JcSame(p.x, q.x) && JcSame(p.y, q.y) && JcSame(p.z, q.z);
                J3Count(same, same ? 0f : Mathf.Max(JcGap(p.x, q.x), Mathf.Max(JcGap(p.y, q.y), JcGap(p.z, q.z))));
            }
        }

        void J3Log(int c)
        {
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass3 check '" + J3Names[c] + "': " + j3Diff + " of " + j3All + " differ (largest "
                + j3Big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            j3Runs[c]++;
            j3Diff = 0; j3All = 0; j3Big = 0f;
        }

        // after the indexed clear the whole of disp must be what Array.Clear leaves: zeros
        void ClearCheck()
        {
            Vector3[] d = disp;
            for (int i = 0; i < d.Length; i++)
            {
                Vector3 p = d[i];
                bool same = JcSame(p.x, 0f) && JcSame(p.y, 0f) && JcSame(p.z, 0f);
                J3Count(same, same ? 0f : Mathf.Max(JcGap(p.x, 0f), Mathf.Max(JcGap(p.y, 0f), JcGap(p.z, 0f))));
            }
            J3Log(J3_CLEAR);
        }

        // BodyPassRef on the copies taken before the pass (j3D = disp, j3Bv = its input), and
        // disp, the verts handed on and heldDisp compared with what the pass wrote
        void BodyCheck(bool hold, bool sc, float js)
        {
            int n = j3D.Length;
            if (hold && (j3H == null || j3H.Length != n)) j3H = new Vector3[n];
            BodyPassRef(j3D, j3Bv, hold ? j3H : null, sc, js);
            J3Arr(disp, j3D, n);
            J3Arr(bakedVerts, j3Bv, j3Bv.Length);
            if (hold) J3Arr(heldDisp, j3H, n);
            J3Log(J3_BODY);
            if (j3Runs[J3_BODY] >= 8) { j3D = null; j3Bv = null; j3H = null; }
        }

        // the stage before us's array, read in place, must leave this stage exactly as it came
        // in (the old code worked on a copy, so nothing here could reach it); with the sim off
        // it is also what this stage handed on
        void HandOffCheck()
        {
            j3UpDue = false;
            if (upVerts != null && j3Up != null && upVerts.Length == j3Up.Length) J3Arr(upVerts, j3Up, j3Up.Length);
            else J3Count(false, float.PositiveInfinity);
            J3Log(J3_HAND);
            if (j3Runs[J3_HAND] >= 8) j3Up = null;
        }

        // ---- self-checks of the faster jell-o body code. Every 600th frame each check falls
        // due and runs the next time its code does (the first 8 of a session for each): the
        // old code runs on copies of the same inputs and every value must match exactly:
        // float ==, so -0 equals +0, and two NaNs count as equal. All of these run on the main
        // thread, so each logs its own line. (Due, not "on the 600th frame": with half rate
        // on, 600 being even, that frame could be a held one every time, and the checks of
        // the sim frame would never run.)
        const int JC_SEAM = 0, JC_TAIL = 1, JC_BOUNDS = 2, JC_SYNC = 3, JC_NORMALS = 4, JC_N = 5;
        static readonly string[] JcNames = { "jello seam", "jello tail", "jello bounds", "jello sync", "jello normals" };
        static readonly int[] jcRuns = new int[JC_N];
        int jcTick, jcDue;   // jcDue: one bit per check that is due
        int jcDiff, jcAll; float jcBig;
        Vector3[] jcNrm; bool jcNrmDue;
        Vector3[] jcD, jcBv, jcUd, jcHeld, jcOut, jcClean, jcCs;   // the tail check's copies

        // call as `(jcDue & (1 << c)) != 0 && JcTake(c)`: one int test on the frames in between
        bool JcTake(int c)
        {
            jcDue &= ~(1 << c);
            return jcRuns[c] < 8;
        }

        static void JcKeep(ref Vector3[] dst, Vector3[] src, int n)
        {
            if (dst == null || dst.Length != n) dst = new Vector3[n];
            System.Array.Copy(src, dst, n);
        }

        static bool JcSame(float a, float b) { return a == b || (float.IsNaN(a) && float.IsNaN(b)); }

        static float JcGap(float a, float b)
        {
            if (JcSame(a, b)) return 0f;
            float d = System.Math.Abs(a - b);
            return float.IsNaN(d) ? float.PositiveInfinity : d;
        }

        void JcCount(bool same, float gap)
        {
            jcAll++;
            if (same) return;
            jcDiff++;
            if (gap > jcBig) jcBig = gap;
        }

        void JcArr(Vector3[] a, Vector3[] b, int n)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 p = a[i], q = b[i];
                bool same = JcSame(p.x, q.x) && JcSame(p.y, q.y) && JcSame(p.z, q.z);
                JcCount(same, same ? 0f : Mathf.Max(JcGap(p.x, q.x), Mathf.Max(JcGap(p.y, q.y), JcGap(p.z, q.z))));
            }
        }

        void JcLog(int c)
        {
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check '" + JcNames[c] + "': " + jcDiff + " of " + jcAll + " differ (largest "
                + jcBig.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            jcRuns[c]++;
            jcDiff = 0; jcAll = 0; jcBig = 0f;
        }

        // the tail's inputs, taken before the cage pass and the body pass
        void TailSnapshot()
        {
            JcKeep(ref jcD, disp, disp.Length);
            JcKeep(ref jcBv, bakedVerts, bakedVerts.Length);
            if (upDisp != null && upDisp.Length == bakedVerts.Length) JcKeep(ref jcUd, upDisp, upDisp.Length);
        }

        // The old tail, serial, on the given buffers: the hold copy, disp scaled in place, the
        // clothes' InterpDelta, a whole-body bv - ud pass and InterpDelta for the clean
        // surface, then the add. held / outArr / cleanArr null = that step did not run.
        void TailRef(Vector3[] d, Vector3[] bv, Vector3[] ud, Vector3[] cs, Vector3[] held,
                     Vector3[] outArr, Vector3[] cleanArr, bool simEnabled, float js)
        {
            if (held != null) System.Array.Copy(d, held, d.Length);
            if (simEnabled && js != 1f)
                for (int i = 0; i < d.Length; i++) d[i] *= js;
            if (outArr != null) cage.InterpDelta(d, outArr);
            if (cleanArr != null)
            {
                for (int i = 0; i < bv.Length; i++) cs[i] = bv[i] - ud[i];
                cage.InterpDelta(cs, cleanArr);
            }
            if (simEnabled)
                for (int i = 0; i < bv.Length; i++) bv[i] += d[i];
        }

        // TailRef on the copies, and every output compared with what the new tail wrote
        void TailVerify(bool simEnabled, float js, bool hold, Vector3[] outC, Vector3[] cleanC)
        {
            Vector3[] d = jcD, bv = jcBv;
            int n = d.Length;
            if (hold && (jcHeld == null || jcHeld.Length != n)) jcHeld = new Vector3[n];
            if (outC != null && (jcOut == null || jcOut.Length != outC.Length)) jcOut = new Vector3[outC.Length];
            if (cleanC != null)
            {
                if (jcCs == null || jcCs.Length != bv.Length) jcCs = new Vector3[bv.Length];
                if (jcClean == null || jcClean.Length != cleanC.Length) jcClean = new Vector3[cleanC.Length];
            }
            TailRef(d, bv, jcUd, jcCs, hold ? jcHeld : null, outC != null ? jcOut : null, cleanC != null ? jcClean : null, simEnabled, js);
            JcArr(disp, d, n);
            JcArr(bakedVerts, bv, bv.Length);
            if (outC != null) JcArr(outC, jcOut, outC.Length);
            if (cleanC != null) JcArr(cleanC, jcClean, cleanC.Length);
            if (hold) JcArr(heldDisp, jcHeld, n);
            JcLog(JC_TAIL);
            if (jcRuns[JC_TAIL] >= 8) { jcD = null; jcBv = null; jcUd = null; jcHeld = null; jcOut = null; jcClean = null; jcCs = null; }
        }

        // the normals read in place: nothing in this stage changed them (the old copy kept
        // exactly what the stage before us handed over)
        void NormalsCheck()
        {
            jcNrmDue = false;
            if (jcNrm != null && bakedNormals != null && bakedNormals.Length == jcNrm.Length) JcArr(bakedNormals, jcNrm, jcNrm.Length);
            JcLog(JC_NORMALS);
            if (jcRuns[JC_NORMALS] >= 8) jcNrm = null;
        }

        // ---- pass4 self-checks: the cage solve kicked before the collider update (its cage
        // interpolation against the old code on this thread) and the fused post-solve job
        // (against the separate calls, see TailPlan). The jc scheme: due once in 600 frames
        // (150 frames after those), run the next time their code does, the first 8 of a
        // session each. Their code only runs on frames that run the sim, so a due check
        // simply waits for one. Main thread only, each logs its own line.
        const int J4_KICK = 0, J4_TAIL = 1, J4_N = 2;
        static readonly string[] J4Names = { "jello cage kick", "jello fused tail" };
        static readonly int[] j4Runs = new int[J4_N];
        int j4Tick = 150, j4Due;
        int j4Diff, j4All; float j4Big;
        Vector3[] k4B, k4N;   // the kick check's interpolation

        // call as `(j4Due & (1 << c)) != 0 && J4Take(c)`
        bool J4Take(int c)
        {
            j4Due &= ~(1 << c);
            return j4Runs[c] < 8;
        }

        void J4Arr(Vector3[] a, Vector3[] b, int n)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 p = a[i], q = b[i];
                j4All++;
                if (JcSame(p.x, q.x) && JcSame(p.y, q.y) && JcSame(p.z, q.z)) continue;
                j4Diff++;
                float gap = Mathf.Max(JcGap(p.x, q.x), Mathf.Max(JcGap(p.y, q.y), JcGap(p.z, q.z)));
                if (gap > j4Big) j4Big = gap;
            }
        }

        void J4Arr1(Vector3 p, Vector3 q)
        {
            j4All++;
            if (JcSame(p.x, q.x) && JcSame(p.y, q.y) && JcSame(p.z, q.z)) return;
            j4Diff++;
            float gap = Mathf.Max(JcGap(p.x, q.x), Mathf.Max(JcGap(p.y, q.y), JcGap(p.z, q.z)));
            if (gap > j4Big) j4Big = gap;
        }

        void J4Log(int c)
        {
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass4 check '" + J4Names[c] + "': " + j4Diff + " of " + j4All + " differ (largest "
                + j4Big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
            j4Runs[c]++;
            j4Diff = 0; j4All = 0; j4Big = 0f;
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

        public void SetRendererVisible(bool vis)
        {
            if (mr != null) mr.enabled = vis;
        }

        // ---------- sharpness overlay: acute points/edges red, smooth curves blue ----------
        void BuildSharpAdjacency()
        {
            sharpTris = display.triangles;
            int nf = sharpTris.Length / 3;
            faceNorm = new Vector3[nf];
            int n = bakedVerts.Length;
            int[] cnt = new int[n];
            for (int t = 0; t < sharpTris.Length; t++) cnt[sharpTris[t]]++;
            vFaceOff = new int[n + 1];
            for (int v = 0; v < n; v++) vFaceOff[v + 1] = vFaceOff[v] + cnt[v];
            vFaceIdx = new int[sharpTris.Length];
            int[] cur = new int[n];
            for (int f = 0; f < nf; f++)
                for (int e = 0; e < 3; e++)
                {
                    int v = sharpTris[f * 3 + e];
                    vFaceIdx[vFaceOff[v] + cur[v]++] = f;
                }
            sharpVal = new float[n];
        }

        public void RefreshSharpColors() { RefreshSharpColors(bakedVerts, display); }

        void RefreshSharpColors(Vector3[] pv, Mesh target)
        {
            if (!Alive || pv == null || pv.Length != bakedVerts.Length) return;
            if (sharpTris == null) BuildSharpAdjacency();
            int nf = sharpTris.Length / 3;
            for (int f = 0; f < nf; f++)
            {
                Vector3 a = pv[sharpTris[f * 3]];
                Vector3 nrm = Vector3.Cross(pv[sharpTris[f * 3 + 1]] - a, pv[sharpTris[f * 3 + 2]] - a);
                float m = nrm.magnitude;
                faceNorm[f] = m > 1e-12f ? nrm / m : Vector3.up;
            }
            int n = pv.Length;
            if (overlayColors == null || overlayColors.Length != n) overlayColors = new Color32[n];
            for (int v = 0; v < n; v++)
            {
                int s0 = vFaceOff[v], e0 = vFaceOff[v + 1];
                float worst = 0f;
                if (e0 > s0)
                {
                    Vector3 avg = Vector3.zero;
                    for (int k = s0; k < e0; k++) avg += faceNorm[vFaceIdx[k]];
                    float am = avg.magnitude;
                    if (am > 1e-9f)
                    {
                        avg /= am;
                        for (int k = s0; k < e0; k++)
                        {
                            float d = 1f - Vector3.Dot(faceNorm[vFaceIdx[k]], avg);
                            if (d > worst) worst = d;
                        }
                    }
                }
                sharpVal[v] = worst;
                overlayColors[v] = Ramp(Mathf.Clamp01(worst / 0.5f));   // 0 = blue, 60deg+ = red
            }
            target.colors32 = overlayColors;
        }

        // ---------- sharpness view (Performance and native bones) ----------
        // A see-through copy of the FINISHED body (the last stage's output, passed in by the
        // plugin every frame), coloured by how sharply the surface turns: blue smooth, red
        // jagged. It floats 1 mm above the skin so it never fights the textured mesh, and it
        // is a mesh of its own so the body's own colours stay untouched.
        GameObject sharpGO; Mesh sharpMesh; Material sharpMat; Vector3[] sharpPos;
        public bool SharpOn { get { return sharpGO != null; } }

        public void SetSharp(bool on)
        {
            if (!on)
            {
                if (sharpGO != null) { sharpGO.SetActive(false); Object.Destroy(sharpGO); }
                if (sharpMesh != null) Object.Destroy(sharpMesh);
                if (sharpMat != null) Object.Destroy(sharpMat);
                sharpGO = null; sharpMesh = null; sharpMat = null; sharpPos = null;
                return;
            }
            if (!Alive || sharpGO != null) return;
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null) return;
            sharpMesh = Object.Instantiate(display);
            sharpMesh.name = smr.name + "_sharp";
            sharpMesh.bounds = new Bounds(display.bounds.center, display.bounds.size + Vector3.one * 2f);
            sharpGO = new GameObject(smr.name + "_JelloSharp");
            sharpGO.transform.SetParent(go.transform, false);
            sharpGO.AddComponent<MeshFilter>().sharedMesh = sharpMesh;
            MeshRenderer r = sharpGO.AddComponent<MeshRenderer>();
            sharpMat = new Material(sh);
            sharpMat.color = new Color(1f, 1f, 1f, 0.7f);
            r.sharedMaterial = sharpMat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
        }

        public void SharpFrame(Vector3[] fin, Vector3[] nrm)
        {
            if (sharpGO == null || sharpMesh == null || fin == null || nrm == null) return;
            if (fin.Length != sharpMesh.vertexCount || nrm.Length != fin.Length) return;
            if (sharpPos == null || sharpPos.Length != fin.Length) sharpPos = new Vector3[fin.Length];
            for (int i = 0; i < fin.Length; i++) sharpPos[i] = fin[i] + nrm[i] * 0.001f;
            sharpMesh.vertices = sharpPos;
            RefreshSharpColors(fin, sharpMesh);
        }

        public void LogColliderInfo()
        {
            foreach (KeyValuePair<string, MeshColliderCloud> kv in colMeshCloud)
                Debug.Log("[Jello] colliders from '" + kv.Key + "': " + kv.Value.buildInfo);
        }

        // F11: dump displaced mesh + rest mesh + per-node solver fields for offline analysis
        public void DumpDebug()
        {
            if (!Alive) return;
            try
            {
                string dir = System.IO.Path.Combine(Application.persistentDataPath, "jellodebug");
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
                Debug.Log("[Jello] debug dump written to " + dir);
            }
            catch (System.Exception e) { Debug.LogWarning("[Jello] dump failed: " + e.Message); }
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
                overlayGO = new GameObject(smr.name + "_JelloOverlay");
                overlayGO.transform.SetParent(go.transform, false);
                MeshFilter omf = overlayGO.AddComponent<MeshFilter>();
                omf.sharedMesh = display;                     // same live mesh
                overlayMR = overlayGO.AddComponent<MeshRenderer>();
                if (overlayMatOverride != null) overlayMat = new Material(overlayMatOverride);
                else
                {
                    Shader sh = Shader.Find("Sprites/Default");
                    if (sh == null) sh = Shader.Find("Unlit/Color");
                    overlayMat = new Material(sh);
                }
                overlayMat.color = new Color(1f, 1f, 1f, overlayOpacity);
                overlayMR.sharedMaterial = overlayMat;
            }
            // Blender-style: the heatmap replaces the textured surface while painting.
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

        // Static variant usable on any SkinnedMeshRenderer (no proxy needed): lets the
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
        // transfers stay fast even on high-poly meshes. Both meshes are baked in the same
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
            if (!Alive || cfg == null) return;
            BuildSims(avatar, anim);
            ResolveColliderMeshes(avatar);
            // paint / region bones changed: "dead" garments get another chance right away,
            // and the ones backing off start over
            for (int i = 0; i < folDead.Count; i++) if (folDead[i] != null) folFailed.Add(folDead[i]);
            folDead.Clear();
            folMisses.Clear(); folNextTry.Clear();
            shareBones = null;   // flesh-bone data is rebuilt from the new paint
        }

        // In cage mode the solver runs on a clone of the source region, so live slider
        // edits (which land on the source) never reach it. Copy every value-type field
        // (all the solver scalars) from source -> clone each frame; reference-type fields
        // (vertIndex/weight/colliders/name) are left alone, keeping the cage's geometry.
        static readonly System.Reflection.FieldInfo[] regionValueFields =
            System.Array.FindAll(typeof(SquishRegion).GetFields(), f => f.FieldType.IsValueType);
        // The same copy compiled once into plain field loads and stores (the reflection loop
        // boxed every value twice, ~50 fields every frame). Fields an assignment expression
        // cannot write (static, readonly, const) stay on reflection, and so does everything
        // if building or running the compiled copy fails.
        static System.Action<SquishRegion, SquishRegion> regionCopy;
        static System.Reflection.FieldInfo[] regionCopyRest;
        static bool regionCopyTried;

        static void SyncSolverParams(SquishRegion dst, SquishRegion src)
        {
            if (dst == null || src == null) return;
            if (!regionCopyTried)
            {
                regionCopyTried = true;
                try { regionCopy = BuildRegionCopy(out regionCopyRest); regionCopy(dst, src); }
                catch (System.Exception) { regionCopy = null; regionCopyRest = null; }
            }
            if (regionCopy == null) { SyncSolverParamsRef(dst, src); return; }
            regionCopy(dst, src);
            for (int i = 0; i < regionCopyRest.Length; i++)
                regionCopyRest[i].SetValue(dst, regionCopyRest[i].GetValue(src));
        }

        static void SyncSolverParamsRef(SquishRegion dst, SquishRegion src)
        {
            for (int i = 0; i < regionValueFields.Length; i++)
                regionValueFields[i].SetValue(dst, regionValueFields[i].GetValue(src));
        }

        // its own method, so a missing expression compiler fails at the call, inside the try
        static System.Action<SquishRegion, SquishRegion> BuildRegionCopy(out System.Reflection.FieldInfo[] rest)
        {
            System.Linq.Expressions.ParameterExpression d = System.Linq.Expressions.Expression.Parameter(typeof(SquishRegion), "d");
            System.Linq.Expressions.ParameterExpression s = System.Linq.Expressions.Expression.Parameter(typeof(SquishRegion), "s");
            List<System.Linq.Expressions.Expression> body = new List<System.Linq.Expressions.Expression>();
            List<System.Reflection.FieldInfo> slow = new List<System.Reflection.FieldInfo>();
            for (int i = 0; i < regionValueFields.Length; i++)
            {
                System.Reflection.FieldInfo f = regionValueFields[i];
                if (f.IsStatic || f.IsInitOnly || f.IsLiteral) { slow.Add(f); continue; }
                body.Add(System.Linq.Expressions.Expression.Assign(
                    System.Linq.Expressions.Expression.Field(d, f), System.Linq.Expressions.Expression.Field(s, f)));
            }
            rest = slow.ToArray();
            if (body.Count == 0) body.Add(System.Linq.Expressions.Expression.Empty());
            return System.Linq.Expressions.Expression.Lambda<System.Action<SquishRegion, SquishRegion>>(
                System.Linq.Expressions.Expression.Block(body), d, s).Compile();
        }

        // the reflection loop run into a spare region: every value field must match the clone
        SquishRegion jcReg;
        void SyncCheck(SquishRegion dst, SquishRegion src)
        {
            if (jcReg == null) jcReg = new SquishRegion();
            SyncSolverParamsRef(jcReg, src);
            for (int i = 0; i < regionValueFields.Length; i++)
            {
                System.Reflection.FieldInfo f = regionValueFields[i];
                object a = f.GetValue(dst), b = f.GetValue(jcReg);
                bool same = object.Equals(a, b);
                float gap = 0f;
                if (!same) gap = (a is float && b is float) ? JcGap((float)a, (float)b) : float.PositiveInfinity;
                JcCount(same, gap);
            }
            JcLog(JC_SYNC);
            if (jcRuns[JC_SYNC] >= 8) jcReg = null;
        }

        // one sim per region, or, in cage mode, ONE sim on a uniform remeshed
        // duplicate of all regions (bad topology never reaches the solver)
        void BuildSims(GameObject avatar, Animator anim)
        {
            seamDirty = true;
            sims.Clear(); cage = null; cageSim = null; cageSrcs = null; cageRegs = null;
            DestroyCageViz();
            avatarRef = avatar; animRef = anim;
            cageToken++; cageBuilding = null;                    // abandon any in-flight build
            if (settingsRef != null && settingsRef.jello.useRemesh > 0.5f && StartCageBuild()) return;
            BuildRegionSims();
        }

        void BuildRegionSims()
        {
            sims.Clear();
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishSim s = new SquishSim();
                s.Build(cfg.regions[r].jello, display, weldOf, weldMembers);
                ResolveRegionRefs(s, avatarRef, animRef);
                sims.Add(s);
            }
        }

        // kick the remesh off on a background thread; physics for this mesh pauses
        // (zero displacement) until the cage arrives, VNyan itself stays responsive
        // The model's own mesh as imported: no blendshapes, no bone sizing. A cage build reads
        // the CURRENT shape, and with size blendshapes from Pose Studio turned up that surface
        // can be several times bigger, so the same edge length gave a cage four times denser
        // and cost a lot of fps (and the startup build depended on how far those had loaded).
        // Every build scales the edge by the painted surface's growth over this shape, so the
        // cage has the density the original model would get, whatever size it is shown at.
        Vector3[] restShape;
        float cageShapeScale = 1f;

        Vector3[] RestShape(int count)
        {
            if (restShape != null && restShape.Length == count) return restShape;
            restShape = null;
            if (smr == null || smr.sharedMesh == null) return null;
            Vector3[] v = smr.sharedMesh.vertices;
            if (v.Length != count) return null;
            // the bake carries the renderer's scale on a scaled, skinned renderer (ProxyScale)
            Vector3 k = ProxyScale.BakeScale(smr, smr.transform.lossyScale, skin);
            if (k != Vector3.one)
                for (int i = 0; i < v.Length; i++) v[i] = Vector3.Scale(v[i], k);
            restShape = v;
            return restShape;
        }

        static float PaintedArea(Vector3[] v, int[] tris, int[] weldOf, float[] wRep)
        {
            double a = 0.0;
            for (int t = 0; t < tris.Length; t += 3)
            {
                int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                if (wRep[weldOf[i0]] <= 0f && wRep[weldOf[i1]] <= 0f && wRep[weldOf[i2]] <= 0f) continue;
                a += Vector3.Cross(v[i1] - v[i0], v[i2] - v[i0]).magnitude * 0.5f;
            }
            return (float)a;
        }

        bool StartCageBuild()
        {
            SquishRegion src = null;
            for (int r = 0; r < cfg.regions.Count; r++)
                if (cfg.regions[r].jello.enabled && cfg.regions[r].jello.vertIndex.Count > 0) { src = cfg.regions[r].jello; break; }
            if (src == null) return false;
            float[] wRep = RemeshCage.UnionWeights(display.vertexCount, cfg.regions, weldOf);
            if (wRep == null) return false;
            RemeshCage c = new RemeshCage();
            c.logTag = "[Jello]";
            c.keepPieces = settingsRef.jello.cagePieces;
            float L = Mathf.Clamp(settingsRef.jello.remeshSize, 0.002f, 0.15f);
            int passes = Mathf.Clamp(Mathf.RoundToInt(settingsRef.jello.remeshPasses), 5, 20);
            Vector3[] mvp = display.vertices;
            Vector3[] mnrm = display.normals;                    // rest normals for the valley gate
            int[] tris = display.triangles;
            cageShapeScale = 1f;
            Vector3[] rest = RestShape(mvp.Length);
            if (rest != null)
            {
                float a0 = PaintedArea(rest, tris, weldOf, wRep), a1 = PaintedArea(mvp, tris, weldOf, wRep);
                if (a0 > 1e-8f && a1 > 1e-8f)
                {
                    float g = Mathf.Sqrt(a1 / a0);
                    if (Mathf.Abs(g - 1f) > 0.02f) { cageShapeScale = g; L = Mathf.Clamp(L * g, 0.002f, 0.15f); }
                }
            }
            int[] wo = weldOf; List<int>[] wm = weldMembers;
            cageBuilding = c;
            cageSw = System.Diagnostics.Stopwatch.StartNew();
            Debug.Log(c.logTag + " cage build started (edge " + L.ToString("0.0000") + " m, " + passes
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

        string cageLastStage;
        void PollCageBuild()
        {
            RemeshCage c = cageBuilding;
            if (c == null) return;
            if (c.stage != cageLastStage)
            {
                cageLastStage = c.stage;
                Debug.Log(c.logTag + " cage stage: " + c.stage + " (" + (cageSw != null ? cageSw.ElapsedMilliseconds : 0) + " ms)");
            }
            if (!c.buildDone)
            {
                if (cageSw != null && cageSw.ElapsedMilliseconds > 30000)
                {
                    Debug.LogWarning("[Jello] cage build timed out: falling back to per-region sims");
                    cageToken++; cageBuilding = null;
                    BuildRegionSims(); ResolveColliderMeshes(avatarRef);
                }
                return;
            }
            cageBuilding = null;
            if (c.note.Length > 0) Debug.LogWarning(c.logTag + " cage note: " + c.note);
            if (c.stats.Length > 0) Debug.Log(c.logTag + " cage build: " + c.stats);
            if (!c.buildOk)
            {
                Debug.LogWarning("[Jello] cage remesh failed (stage: " + c.stage + "): falling back to per-region sims");
                BuildRegionSims(); ResolveColliderMeshes(avatarRef);
                return;
            }
            FinishCage(c);
        }

        void FinishCage(RemeshCage c)
        {
            SquishRegion src = null;
            for (int r = 0; r < cfg.regions.Count; r++)
                if (cfg.regions[r].jello.enabled && cfg.regions[r].jello.vertIndex.Count > 0) { src = cfg.regions[r].jello; break; }
            if (src == null) { BuildRegionSims(); ResolveColliderMeshes(avatarRef); return; }
            // synthetic region: solver params cloned from the first enabled region,
            // vertices are the cage's, colliders merged from every enabled region
            SquishRegion reg = Newtonsoft.Json.JsonConvert.DeserializeObject<SquishRegion>(
                Newtonsoft.Json.JsonConvert.SerializeObject(src));
            reg.name = "(cage) " + src.name;
            reg.enabled = true;
            reg.vertIndex = new List<int>(); reg.weight = new List<float>();
            for (int i = 0; i < c.SimVertCount; i++) { reg.vertIndex.Add(i); reg.weight.Add(c.simWeight[i]); }
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                if (!cfg.regions[r].jello.enabled || cfg.regions[r].jello == src) continue;
                for (int cc = 0; cc < cfg.regions[r].jello.colliders.Count; cc++)
                {
                    SquishCollider col = cfg.regions[r].jello.colliders[cc];
                    bool dup = false;
                    for (int k = 0; k < reg.colliders.Count; k++)
                        if (reg.colliders[k].bone == col.bone && reg.colliders[k].mesh == col.mesh) { dup = true; break; }
                    if (!dup) reg.colliders.Add(Newtonsoft.Json.JsonConvert.DeserializeObject<SquishCollider>(
                        Newtonsoft.Json.JsonConvert.SerializeObject(col)));
                }
            }
            if (cageMesh != null) Object.Destroy(cageMesh);
            cageMesh = new Mesh();
            if (c.SimVertCount > 65000) cageMesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            cageMesh.vertices = c.simRest; cageMesh.triangles = c.simTris; cageMesh.RecalculateNormals();
            int[] idWeld = new int[c.SimVertCount];
            List<int>[] idMem = new List<int>[c.SimVertCount];
            for (int i = 0; i < c.SimVertCount; i++) { idWeld[i] = i; idMem[i] = new List<int>(1); idMem[i].Add(i); }
            SquishSim sim = new SquishSim();
            sim.repPiece = c.simPiece;
            SquishRegion[] srcs = null, regs = null; int[] vReg = null;
            if (perRegionCage) CageRegions(c, src, reg, out srcs, out regs, out vReg);
            sim.regCfg = regs; sim.repRegion = vReg;
            sim.origShape = c.PointsOn(RestShape(display.vertexCount));
            sim.Build(reg, cageMesh, idWeld, idMem);
            ResolveRegionRefs(sim, avatarRef, animRef);
            sims.Clear();
            cage = c; cageSim = sim; cageSrc = src; cageSrcs = srcs; cageRegs = regs; sims.Add(sim);
            cageHeldValid = false;   // fresh cage: don't lerp followers from the old field
            ResolveColliderMeshes(avatarRef);
            Debug.Log("[Jello] remesh cage LIVE: " + c.SimVertCount + " verts, edge=" + c.usedEdge.ToString("0.0000")
                + " m, built in " + (cageSw != null ? cageSw.ElapsedMilliseconds : 0) + " ms (union of all regions); valley gate: "
                + c.gateUsed + " gated / " + c.gateFallback + " fallback"
                + (c.pieceCount > 1 ? "; " + c.pieceCount + " separate pieces" + (c.keepPieces ? " kept apart" : " NOT kept apart") : "")
                + (c.seamJoins > 0 ? "; " + c.seamJoins + " joined across unwelded seams" : "")
                + (regs != null ? "; per-region sliders: " + sim.RegionSummary() : "")
                + (cageShapeScale != 1f ? "; painted surface is " + cageShapeScale.ToString("0.00")
                    + "x the original model's size, edge scaled to keep the original density" : ""));
        }

        // Several enabled regions: srcs[0] / regs[0] are the master (src / reg), the rest the
        // other regions' live blocks and copies of them. vReg: per cage vert, the region whose
        // paint binds it most strongly. All null with one region.
        void CageRegions(RemeshCage c, SquishRegion src, SquishRegion reg,
                         out SquishRegion[] srcs, out SquishRegion[] regs, out int[] vReg)
        {
            srcs = null; regs = null; vReg = null;
            List<SquishRegion> l = new List<SquishRegion>();
            l.Add(src);
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishRegion j = cfg.regions[r].jello;
                if (j == src || !j.enabled || j.vertIndex.Count == 0) continue;
                l.Add(j);
            }
            if (l.Count < 2) return;
            int mv = display.vertexCount;
            float[][] gw = new float[l.Count][];
            for (int k = 0; k < l.Count; k++)
            {
                float[] a = new float[mv]; SquishRegion j = l[k];
                for (int i = 0; i < j.vertIndex.Count; i++)
                {
                    int vi = j.vertIndex[i];
                    if (vi < 0 || vi >= mv || j.weight[i] <= 0f) continue;
                    // cage binds hold the group's representative RENDER vertex (RemeshCage.Local)
                    int rp = weldOf[vi];
                    List<int> wmem = weldMembers[rp];
                    int rv = (wmem != null && wmem.Count > 0) ? wmem[0] : rp;
                    if (j.weight[i] > a[rv]) a[rv] = j.weight[i];
                }
                gw[k] = a;
            }
            vReg = c.LabelVerts(gw);
            srcs = l.ToArray();
            regs = new SquishRegion[l.Count];
            regs[0] = reg;
            for (int k = 1; k < l.Count; k++)
            {
                regs[k] = new SquishRegion();
                SyncSolverParams(regs[k], srcs[k]);
                regs[k].name = srcs[k].name;
            }
        }

        // Keeps the cage view in step with showCage once a frame. Off with nothing built it is
        // two field reads. The points ride this stage's finished output, so a frame that skips
        // the solve (stage off, held half-rate frame) still moves them with the body.
        void CageVizTick()
        {
            if (!showCage || cage == null || go == null || smr == null)
            {
                if (cageVizGo != null) DestroyCageViz();
                return;
            }
            if (cageVizGo == null || cageVizCage != cage)
            {
                DestroyCageViz();
                Material[] mats = RemeshCage.MakeVizMaterials();
                if (mats == null) { showCage = false; Debug.LogWarning("[Jello] cage view: no usable shader in this build"); return; }
                cageVizMesh = cage.MakeVizMesh(new Color(0.15f, 0.3f, 1f), new Color(1f, 0.25f, 0.15f));
                cageVizGo = new GameObject(smr.name + "_CageViz");
                cageVizGo.transform.SetParent(go.transform, false);
                MeshFilter f = cageVizGo.AddComponent<MeshFilter>(); f.sharedMesh = cageVizMesh;
                MeshRenderer r2 = cageVizGo.AddComponent<MeshRenderer>();
                r2.sharedMaterials = mats;
                r2.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r2.receiveShadows = false;
                cageVizMats = mats; cageVizCage = cage;
            }
            cage.UpdateViz(cageVizMesh, OutVerts, OutNormals, CAGE_VIZ_LIFT);
        }

        void DestroyCageViz()
        {
            if (cageVizGo != null) { cageVizGo.SetActive(false); Object.Destroy(cageVizGo); cageVizGo = null; }
            if (cageVizMesh != null) { Object.Destroy(cageVizMesh); cageVizMesh = null; }
            if (cageVizMats != null)
            {
                for (int i = 0; i < cageVizMats.Length; i++) if (cageVizMats[i] != null) Object.Destroy(cageVizMats[i]);
                cageVizMats = null;
            }
            cageVizCage = null;
        }

        // ---------- vertex welding (dupes along UV seams / hard edges) ----------
        // Game meshes duplicate vertices wherever UVs or normals split; simulating the
        // copies independently tears the surface. Weld by position so the sim runs one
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

        // ---------- boundary seam smoothing ----------
        // Work in weld space so coincident UV-seam duplicates always move together
        // (per-render smoothing would tear the surface). seamDist = metric distance of
        // each weld group to the painted<->unpainted boundary (multi-source Dijkstra,
        // capped); the live range slider just reweights this cached field.
        int[][] wAdj; int[] grpRep; float[] seamDist; int[] seamBand;
        Vector3[] grpDisp, grpDisp2; bool seamDirty = true;
        const float SEAM_MAXR = 0.25f;   // cache distances out to here; slider range clamps under it

        void EnsureWeldAdj()
        {
            if (wAdj != null || display == null) return;
            int g = weldMembers.Length;
            grpRep = new int[g];
            for (int i = 0; i < g; i++) grpRep[i] = weldMembers[i].Count > 0 ? weldMembers[i][0] : 0;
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
            wAdj = new int[g][];
            for (int i = 0; i < g; i++) wAdj[i] = adj[i].ToArray();
            grpDisp = new Vector3[g]; grpDisp2 = new Vector3[g];
        }

        void BuildSeamField()
        {
            seamDirty = false;
            EnsureWeldAdj();
            int g = weldMembers.Length;
            Vector3[] vp = display.vertices;
            // union paint weight per weld group
            float[] wG = new float[g];
            for (int r = 0; r < cfg.regions.Count; r++)
            {
                SquishRegion reg = cfg.regions[r].jello;
                if (!reg.enabled) continue;
                for (int i = 0; i < reg.vertIndex.Count; i++)
                {
                    int vi = reg.vertIndex[i];
                    if (vi < 0 || vi >= weldOf.Length) continue;
                    int gg = weldOf[vi];
                    if (reg.weight[i] > wG[gg]) wG[gg] = reg.weight[i];
                }
            }
            bool[] inside = new bool[g];
            for (int i = 0; i < g; i++) inside[i] = wG[i] > 0.05f;
            seamDist = new float[g];
            for (int i = 0; i < g; i++) seamDist[i] = float.MaxValue;
            // multi-source Dijkstra with lazy deletion: boundary groups (an edge crossing
            // the inside/outside line) start at distance 0
            MinHeap heap = new MinHeap(g);
            for (int a = 0; a < g; a++)
            {
                int[] nb = wAdj[a];
                for (int j = 0; j < nb.Length; j++)
                    if (inside[a] != inside[nb[j]]) { if (seamDist[a] != 0f) { seamDist[a] = 0f; heap.Push(0f, a); } break; }
            }
            while (heap.Count > 0)
            {
                float d; int a; heap.Pop(out d, out a);
                if (d > seamDist[a]) continue;
                if (d > SEAM_MAXR) continue;
                Vector3 pa = vp[grpRep[a]];
                int[] nb = wAdj[a];
                for (int j = 0; j < nb.Length; j++)
                {
                    int b = nb[j];
                    float nd = d + (pa - vp[grpRep[b]]).magnitude;
                    if (nd < seamDist[b]) { seamDist[b] = nd; if (nd <= SEAM_MAXR) heap.Push(nd, b); }
                }
            }
            List<int> band = new List<int>();
            for (int i = 0; i < g; i++) if (seamDist[i] <= SEAM_MAXR) band.Add(i);
            seamBand = band.ToArray();
            // sort by distance-to-seam so the active band (verts within `range`, the only
            // ones the smoothing touches) is a prefix: ApplySeamSmoothing then iterates
            // only that prefix instead of the whole 0.25 m cache every frame (the lag).
            System.Array.Sort(seamBand, delegate(int x, int y) { return seamDist[x].CompareTo(seamDist[y]); });
        }

        // ---- seam caches, rebuilt only when one of their inputs changes ----
        // the active prefix for one range, each active slot's blend weight, and the slots the
        // passes read (the active groups and their 1-ring, each once)
        float seamCRange = -1f; int[] seamCBand; float[] seamCDist; int[][] seamCAdj; int seamCActive;
        float[] seamBw; int[] seamGather; bool[] seamMark;
        // the groups past the active prefix the clamp can find non-zero on the cage path:
        // those with a member the cage projects onto (disp is still +0 everywhere else)
        int[] seamExtra; RemeshCage seamXCage; int[] seamXProj, seamXBand, seamXWeld; int seamXActive = -1;
        // weldMembers flattened: group g's verts are seamMemIdx[seamMemStart[g] .. seamMemStart[g + 1])
        int[] seamMemStart, seamMemIdx; List<int>[] seamMemOf;

        int SeamActive(float range, float invR)
        {
            if (range == seamCRange && seamBand == seamCBand && seamDist == seamCDist && wAdj == seamCAdj) return seamCActive;
            int[] band = seamBand;
            int active = band.Length;
            for (int i = 0; i < band.Length; i++) if (seamDist[band[i]] > range) { active = i; break; }
            if (seamBw == null || seamBw.Length < active) seamBw = new float[active];
            for (int i = 0; i < active; i++) seamBw[i] = 1f - seamDist[band[i]] * invR;   // 1 at the seam, 0 at the band edge
            int g = wAdj.Length;
            if (seamMark == null || seamMark.Length != g) seamMark = new bool[g];
            bool[] mark = seamMark;
            List<int> gl = new List<int>();
            for (int i = 0; i < active; i++)
            {
                int gg = band[i];
                if (!mark[gg]) { mark[gg] = true; gl.Add(gg); }
                int[] nb = wAdj[gg];
                for (int j = 0; j < nb.Length; j++) if (!mark[nb[j]]) { mark[nb[j]] = true; gl.Add(nb[j]); }
            }
            for (int k = 0; k < gl.Count; k++) mark[gl[k]] = false;
            seamGather = gl.ToArray();
            seamCRange = range; seamCBand = band; seamCDist = seamDist; seamCAdj = wAdj; seamCActive = active;
            return active;
        }

        // -1 = no projection table (the clamp then walks the whole band)
        int SeamExtra(int active)
        {
            int[] pv = cage != null ? cage.ProjVerts : null;
            if (pv == null) return -1;
            if (cage == seamXCage && pv == seamXProj && seamBand == seamXBand && weldOf == seamXWeld && active == seamXActive)
                return seamExtra.Length;
            int g = wAdj.Length;
            if (seamMark == null || seamMark.Length != g) seamMark = new bool[g];
            bool[] mark = seamMark;
            for (int k = 0; k < pv.Length; k++) mark[weldOf[pv[k]]] = true;
            List<int> ex = new List<int>();
            for (int i = active; i < seamBand.Length; i++) if (mark[seamBand[i]]) ex.Add(seamBand[i]);
            for (int k = 0; k < pv.Length; k++) mark[weldOf[pv[k]]] = false;
            ex.Sort();   // memory order
            seamExtra = ex.ToArray();
            seamXCage = cage; seamXProj = pv; seamXBand = seamBand; seamXWeld = weldOf; seamXActive = active;
            return seamExtra.Length;
        }

        void SeamMembers()
        {
            if (seamMemOf == weldMembers && seamMemStart != null) return;
            List<int>[] wm = weldMembers;
            int g = wm.Length;
            int[] st = new int[g + 1];
            int tot = 0;
            for (int i = 0; i < g; i++) { st[i] = tot; tot += wm[i].Count; }
            st[g] = tot;
            int[] ix = new int[tot];
            for (int i = 0; i < g; i++) { List<int> m = wm[i]; for (int k = 0; k < m.Count; k++) ix[st[i] + k] = m[k]; }
            seamMemStart = st; seamMemIdx = ix; seamMemOf = wm;
        }

        // onCage: the cage branch ran this frame, so before this point disp was cleared and
        // written only by cage.Project. Anything new that writes disp before the seam on that
        // path must mark its groups in SeamExtra, or pass false here.
        void ApplySeamSmoothing(Vector3[] disp, int passes, float range, float maxStretch, bool onCage)
        {
            if (!SeamSetup(passes, range, maxStretch, onCage)) return;
            bool ck = (jcDue & (1 << JC_SEAM)) != 0 && JcTake(JC_SEAM);
            if (ck) { JcKeep(ref jsD, disp, disp.Length); JcKeep(ref jsA, grpDisp, grpDisp.Length); JcKeep(ref jsB, grpDisp2, grpDisp2.Length); }
            SeamFootprint();
            bool ck3 = sjSkip && (j3Due & (1 << J3_SEAM)) != 0 && J3Take(J3_SEAM);
            if (ck3) { JcKeep(ref j3sD, disp, disp.Length); JcKeep(ref j3sA, grpDisp, grpDisp.Length); JcKeep(ref j3sB, grpDisp2, grpDisp2.Length); }
            // All of it is ONE pool job: the gather, the smoothing passes, then the scatter and
            // clamp, with a barrier between passes (see SeamPass)
            Vector3[] bA = sjA, bB = sjB;   // even passes read bA, odd passes read bB
            int nAll = sjNAll;
            SoftBodySuite.Field.ParallelLoop.ForPasses(passes + 2, nAll, 512, delegate (int pass, int lo, int hi)
            {
                SeamPass(pass, lo, hi, nAll, disp, bA, bB);
            });
            if (ck) SeamCheck(disp, passes, range, maxStretch);
            if (ck3)
            {
                SeamSmoothRef(j3sD, j3sA, j3sB, passes, range, maxStretch);
                J3Arr(disp, j3sD, disp.Length);
                J3Log(J3_SEAM);
                if (j3Runs[J3_SEAM] >= 8) { j3sD = null; j3sA = null; j3sB = null; }
            }
        }

        // ---- one frame's seam job, resolved before it runs ----
        // ApplySeamSmoothing runs it as a job of its own, the fused tail as some of the passes
        // of its job. sj*: what the passes read.
        int sjPasses, sjActive, sjNLast, sjNReach, sjNAll; bool sjClamp, sjSkip; float sjSlope;
        int[] sjBand, sjExtra, sjLstG, sjRc, sjGat, sjRep, sjMSt, sjMIx; float[] sjLstBw, sjDist; int[][] sjAdj;

        // False: the seam leaves disp alone this frame. Only the seam caches change here (the
        // same ones whoever asks first), so asking ahead of the call changes nothing.
        bool SeamSetup(int passes, float range, float maxStretch, bool onCage)
        {
            if (seamDirty || seamDist == null) BuildSeamField();
            if (seamBand == null || seamBand.Length == 0) return false;
            range = Mathf.Min(range, SEAM_MAXR);
            float invR = 1f / range;
            // seamBand is sorted by distance to the seam, so the ACTIVE band (seamDist <= range,
            // the only verts the smoothing/limiter affect) is a prefix. Iterate ONLY that;
            // scanning the whole 0.25 m cache every frame was the lag. (Cached per range.)
            int active = SeamActive(range, invR);
            if (active == 0) return false;
            // SEAM MAX STRETCH: displacement RAMP limit ("cone clamp"). F11 evidence: the
            // whole 0 to full transition packs into the smoothing band (avg +214% edge stretch),
            // pinned between the still body and the moving interior; edge clamps inside the
            // band can only shuffle that, never remove it. Instead cap the displacement
            // MAGNITUDE by surface distance to the boundary: |disp| <= seamDist * slope with
            // slope = maxStretch / range ("one range out, at most maxStretch of motion"),
            // over the ENTIRE cached field (0.25 m), spreading the transition deep into the
            // region. One pass, no neighbour loops. 0 = off.
            bool clamp = maxStretch > 0.0001f;
            float slope = clamp ? maxStretch / Mathf.Max(range, 0.0005f) : 0f;
            // the scatter covers the active prefix; the clamp then goes on past it, over
            // either the cage-written groups only or the rest of the band
            int[] band = seamBand;
            int[] extra = null;
            int nLast = active;
            if (clamp)
            {
                int ne = onCage ? SeamExtra(active) : -1;
                if (ne >= 0) { extra = seamExtra; nLast = active + ne; }
                else nLast = band.Length;
            }
            SeamMembers();
            // cage path: the smoothing passes visit only the groups a non-zero value can have
            // reached by then (SeamSkip); lst* is the band (and its weights) in that order
            bool skip = onCage && SeamSkip(active);
            sjPasses = passes; sjActive = active; sjClamp = clamp; sjSlope = slope;
            sjBand = band; sjExtra = extra; sjNLast = nLast; sjSkip = skip;
            sjLstG = skip ? skPermG : band; sjLstBw = skip ? skPermBw : seamBw;
            sjRc = skip ? skRCount : null; sjNReach = skip ? skReached : active;
            sjDist = seamDist; sjAdj = wAdj;
            sjGat = seamGather; sjRep = grpRep; sjMSt = seamMemStart; sjMIx = seamMemIdx;
            sjNAll = Mathf.Max(sjGat.Length, nLast);
            SeamLocal();
            return true;
        }

        // ---- the seam passes on a compact copy of the groups they touch ----
        // The passes read and write only the active groups and their 1-ring (a few thousand of
        // the body's 60k weld groups), but the group buffers were indexed by group number, so
        // every read landed somewhere in a 770 KB array. Here the touched groups get local
        // numbers instead: the groups the smoothing passes visit first (in the order they
        // visit them), then the rest of the gather set. The buffers, and each visited
        // group's neighbour list, are in those numbers, so a pass walks them in order. The same
        // numbers are added in the same order as before.
        int[] sjLocG, sjNbS, sjNbI, sjBandLoc; int sjNLoc, sjNList; Vector3[] sjA, sjB;
        int[] lyGat, lyLst, lyBand; int[][] lyAdj; int lyActive = -1, lyList = -1;
        int[] seamLocOf;

        // the local number of group g, giving it the next free one the first time
        static int LocalOf(int g, int[] loc, ref int[] locG, ref int next)
        {
            int l = loc[g];
            if (l >= 0) return l;
            if (next == locG.Length) System.Array.Resize(ref locG, next * 2 + 16);
            loc[g] = next; locG[next] = g;
            return next++;
        }

        void SeamLocal()
        {
            int nList = sjSkip ? sjNReach : sjActive;
            int[] gat = sjGat, lst = sjLstG;
            if (sjA != null && lyLst == lst && lyGat == gat && lyAdj == sjAdj && lyBand == sjBand && lyActive == sjActive && lyList == nList)
                return;
            int G = sjAdj.Length;
            if (seamLocOf == null || seamLocOf.Length != G)
            {
                seamLocOf = new int[G];
                for (int g = 0; g < G; g++) seamLocOf[g] = -1;
            }
            int[] loc = seamLocOf;
            int[] locG = new int[gat.Length + nList];
            for (int i = 0; i < nList; i++) { int g = lst[i]; loc[g] = i; locG[i] = g; }
            int next = nList;
            for (int k = 0; k < gat.Length; k++) LocalOf(gat[k], loc, ref locG, ref next);
            int[][] adj = sjAdj;
            int tot = 0;
            for (int i = 0; i < nList; i++) tot += adj[lst[i]].Length;
            int[] ns = new int[nList + 1], ni = new int[tot];
            int pp = 0;
            for (int i = 0; i < nList; i++)
            {
                ns[i] = pp;
                int[] nb = adj[lst[i]];
                for (int j = 0; j < nb.Length; j++) ni[pp++] = LocalOf(nb[j], loc, ref locG, ref next);   // (all of them are in the gather set already)
            }
            ns[nList] = pp;
            int[] bl = null;
            if (sjSkip)
            {
                bl = new int[sjActive];
                for (int i = 0; i < sjActive; i++) bl[i] = LocalOf(sjBand[i], loc, ref locG, ref next);
            }
            for (int l = 0; l < next; l++) loc[locG[l]] = -1;
            sjLocG = locG; sjNLoc = next; sjNList = nList; sjNbS = ns; sjNbI = ni; sjBandLoc = bl;
            if (sjA == null || sjA.Length != next) { sjA = new Vector3[next]; sjB = new Vector3[next]; }
            lyLst = lst; lyGat = gat; lyAdj = sjAdj; lyBand = sjBand; lyActive = sjActive; lyList = nList;
        }

        // this frame's footprint: every disp slot the seam job can write (see BodyIdx)
        void SeamFootprint()
        {
            seamRan = true; fpBand = sjBand; fpActive = sjActive; fpExtra = sjExtra;
            fpWhole = sjClamp && sjExtra == null; fpSt = sjMSt; fpIx = sjMIx;
        }

        // Pass `pass` of the seam job: 0 gathers, 1 .. passes smooth, passes + 1 scatters and
        // clamps. Each pass maps the job's chunk [lo, hi) of [0, nAll) onto its own count, and
        // in every pass each slot is written by one index only (unique gather list, unique
        // band groups, disjoint weld members), so it is the serial result. The two group
        // buffers take turns instead of a copy-back after every pass.
        void SeamPass(int pass, int lo, int hi, int nAll, Vector3[] disp, Vector3[] bA, Vector3[] bB)
        {
            int passes = sjPasses, active = sjActive;
            if (pass == 0)
            {
                // gather the current per-group displacement (active groups + their 1-ring)
                int[] locG = sjLocG, rep = sjRep;
                int nLoc = sjNLoc;
                int a = (int)((long)nLoc * lo / nAll), b = (int)((long)nLoc * hi / nAll);
                for (int k = a; k < b; k++)
                {
                    Vector3 v = disp[rep[locG[k]]];
                    bA[k] = v; bB[k] = v;
                }
            }
            else if (pass < passes + 1)
            {
                // smoothing, written out per component (SeamSmoothRef has the Vector3 version)
                int q = pass - 1;
                int[] nS = sjNbS, nI = sjNbI, rc = sjRc; float[] lstBw = sjLstBw;
                Vector3[] src = (q & 1) == 0 ? bA : bB, dst = (q & 1) == 0 ? bB : bA;
                // with the skip table: the groups within q + 1 rings of a non-zero one
                int cq = rc == null ? active : (q + 1 < rc.Length ? rc[q + 1] : sjNReach);
                int a = (int)((long)cq * lo / nAll), b = (int)((long)cq * hi / nAll);
                for (int i = a; i < b; i++)
                {
                    float bw = lstBw[i];
                    if (bw <= 0f) { dst[i] = src[i]; continue; }
                    int j0 = nS[i], j1 = nS[i + 1];
                    if (j1 - j0 < 2) { dst[i] = src[i]; continue; }
                    float ax = 0f, ay = 0f, az = 0f;
                    if (j1 - j0 == 6)
                    {
                        // the usual six neighbours, written out (same adds in the same order)
                        Vector3 v0 = src[nI[j0]], v1 = src[nI[j0 + 1]], v2 = src[nI[j0 + 2]], v3 = src[nI[j0 + 3]], v4 = src[nI[j0 + 4]], v5 = src[nI[j0 + 5]];
                        ax = ax + v0.x; ay = ay + v0.y; az = az + v0.z;
                        ax = ax + v1.x; ay = ay + v1.y; az = az + v1.z;
                        ax = ax + v2.x; ay = ay + v2.y; az = az + v2.z;
                        ax = ax + v3.x; ay = ay + v3.y; az = az + v3.z;
                        ax = ax + v4.x; ay = ay + v4.y; az = az + v4.z;
                        ax = ax + v5.x; ay = ay + v5.y; az = az + v5.z;
                    }
                    else
                        for (int j = j0; j < j1; j++) { Vector3 v = src[nI[j]]; ax = ax + v.x; ay = ay + v.y; az = az + v.z; }
                    float dn = j1 - j0;
                    ax = ax / dn; ay = ay / dn; az = az / dn;
                    float t = bw > 1f ? 1f : bw;   // Mathf.Clamp01 (bw is above 0 here)
                    Vector3 c = src[i];
                    dst[i] = new Vector3(c.x + (ax - c.x) * t, c.y + (ay - c.y) * t, c.z + (az - c.z) * t);
                }
            }
            else
            {
                // scatter the smoothed groups to every render member, clamped on the way
                // (the old clamp read back exactly the value the scatter had just written)
                Vector3[] gF = (passes & 1) == 0 ? bA : bB;
                int[] band = sjBand, extra = sjExtra, mSt = sjMSt, mIx = sjMIx, bLoc = sjBandLoc; float[] sDist = sjDist;
                bool clamp = sjClamp; float slope = sjSlope; int nLast = sjNLast;
                int a = (int)((long)nLast * lo / nAll), b = (int)((long)nLast * hi / nAll);
                for (int i = a; i < b; i++)
                {
                    if (i < active)
                    {
                        int gg = band[i];
                        Vector3 d = gF[bLoc != null ? bLoc[i] : i];   // without the skip table the list is the band itself, so slot i
                        if (clamp)
                        {
                            float allowed = sDist[gg] * slope;
                            // well under the limit: the root below could not change the answer
                            float sq = d.x * d.x + d.y * d.y + d.z * d.z;
                            if (!(sq < allowed * allowed * 0.998f))
                            {
                                float dm = d.magnitude;
                                if (!(dm <= allowed || dm < 1e-9f)) d *= allowed / dm;
                            }
                        }
                        int e = mSt[gg + 1];
                        for (int m = mSt[gg]; m < e; m++) disp[mIx[m]] = d;
                    }
                    else
                    {
                        int gg = extra != null ? extra[i - active] : band[i];
                        int s0 = mSt[gg], e = mSt[gg + 1];
                        if (s0 == e) continue;
                        float allowed = sDist[gg] * slope;
                        Vector3 d = disp[mIx[s0]];
                        float sq = d.x * d.x + d.y * d.y + d.z * d.z;
                        if (sq < allowed * allowed * 0.998f) continue;   // well under the limit (see above)
                        float dm = d.magnitude;
                        if (dm <= allowed || dm < 1e-9f) continue;
                        d *= allowed / dm;
                        for (int m = s0; m < e; m++) disp[mIx[m]] = d;
                    }
                }
            }
        }

        // ---- seam smoothing on the cage path: skip the groups still +0 ----
        // There disp is +0 everywhere but the cage's projected verts when the seam starts, so a
        // gathered group whose representative is not one of them gathers +0 into both buffers,
        // and each smoothing pass carries a non-zero value at most one ring further. skPermG
        // is the reached part of the active band ordered by ring distance r from the gathered
        // groups that can be non-zero (moving through active groups only), skPermBw its blend
        // weights, skRCount[h] how many have r <= h. Pass q needs only those with r <= q + 1:
        // the others would store c + (avg - c) * t = +0 (or copy +0) over the +0 both buffers
        // already hold, and groups no ring reaches stay +0 throughout.
        int[] skPermG; float[] skPermBw; int[] skRCount; int skReached;
        RemeshCage skCage; int[] skProj, skBand, skGather, skRep; float[] skDist, skBw; int[][] skAdj;
        float skRange = -1f; int skActive = -1;
        bool[] skInPV; int[] skPos, skHop, skQueue;   // build scratch, reused

        bool SeamSkip(int active)
        {
            int[] pv = cage != null ? cage.ProjVerts : null;
            if (pv == null || grpRep == null || wAdj == null || seamGather == null || seamBw == null || weldOf == null) return false;
            if (skPermG != null && cage == skCage && pv == skProj && seamBand == skBand && seamDist == skDist
                && active == skActive && seamCRange == skRange && seamGather == skGather && grpRep == skRep
                && wAdj == skAdj && seamBw == skBw)
                return true;
            int nr = weldOf.Length, G = wAdj.Length;
            int[] band = seamBand, gat = seamGather;
            if (skInPV == null || skInPV.Length != nr) skInPV = new bool[nr];
            else System.Array.Clear(skInPV, 0, nr);
            if (skPos == null || skPos.Length != G) { skPos = new int[G]; skHop = new int[G]; skQueue = new int[G]; }
            bool[] inPV = skInPV;
            for (int k = 0; k < pv.Length; k++) { int v = pv[k]; if (v >= 0 && v < nr) inPV[v] = true; }
            int[] pos = skPos, dist = skHop, queue = skQueue;
            for (int g = 0; g < G; g++) { pos[g] = -1; dist[g] = -1; }
            for (int i = 0; i < active; i++) pos[band[i]] = i;
            // breadth-first from the sources, entering active groups only
            int qh = 0, qt = 0;
            for (int k = 0; k < gat.Length; k++)
            {
                int g = gat[k];
                if (dist[g] < 0 && inPV[grpRep[g]]) { dist[g] = 0; queue[qt++] = g; }
            }
            while (qh < qt)
            {
                int g = queue[qh++];
                int[] nb = wAdj[g];
                for (int j = 0; j < nb.Length; j++)
                {
                    int h = nb[j];
                    if (pos[h] < 0 || dist[h] >= 0) continue;
                    dist[h] = dist[g] + 1;
                    queue[qt++] = h;
                }
            }
            // the reached active slots by r, band order within each r
            int maxR = 0, reached = 0;
            for (int i = 0; i < active; i++) { int r = dist[band[i]]; if (r < 0) continue; reached++; if (r > maxR) maxR = r; }
            int[] rc = new int[maxR + 1];
            for (int i = 0; i < active; i++) { int r = dist[band[i]]; if (r >= 0) rc[r]++; }
            int[] at = new int[maxR + 1];
            int run = 0;
            for (int r = 0; r <= maxR; r++) { at[r] = run; run += rc[r]; rc[r] = run; }
            int[] pg = new int[reached]; float[] pb = new float[reached];
            for (int i = 0; i < active; i++)
            {
                int r = dist[band[i]];
                if (r < 0) continue;
                int k = at[r]++;
                pg[k] = band[i]; pb[k] = seamBw[i];
            }
            skPermG = pg; skPermBw = pb; skRCount = rc; skReached = reached;
            skCage = cage; skProj = pv; skBand = band; skDist = seamDist; skActive = active; skRange = seamCRange;
            skGather = gat; skRep = grpRep; skAdj = wAdj; skBw = seamBw;
            return true;
        }

        // the old seam pass (below) on copies of this frame's inputs: the whole disp must match
        Vector3[] jsD, jsA, jsB;
        void SeamCheck(Vector3[] disp, int passes, float range, float maxStretch)
        {
            SeamSmoothRef(jsD, jsA, jsB, passes, range, maxStretch);
            JcArr(disp, jsD, disp.Length);
            JcLog(JC_SEAM);
            if (jcRuns[JC_SEAM] >= 8) { jsD = null; jsA = null; jsB = null; }
        }

        // The seam pass as it was, serial (every loop writes only its own slots, so the
        // same numbers), on the given disp and group buffers.
        void SeamSmoothRef(Vector3[] disp, Vector3[] grpDisp, Vector3[] grpDisp2, int passes, float range, float maxStretch)
        {
            if (seamBand == null || seamBand.Length == 0) return;
            range = Mathf.Min(range, SEAM_MAXR);
            float invR = 1f / range;
            int active = seamBand.Length;
            for (int i = 0; i < seamBand.Length; i++) if (seamDist[seamBand[i]] > range) { active = i; break; }
            if (active == 0) return;
            // gather current per-group displacement (active verts + their 1-ring)
            for (int i = 0; i < active; i++)
            {
                int gg = seamBand[i];
                grpDisp[gg] = grpDisp2[gg] = disp[grpRep[gg]];
                int[] nb = wAdj[gg];
                for (int j = 0; j < nb.Length; j++) grpDisp[nb[j]] = grpDisp2[nb[j]] = disp[grpRep[nb[j]]];
            }
            int[] band = seamBand; float[] sDist = seamDist; int[][] adj = wAdj;
            for (int pass = 0; pass < passes; pass++)
            {
                Vector3[] src = (pass & 1) == 0 ? grpDisp : grpDisp2, dst = (pass & 1) == 0 ? grpDisp2 : grpDisp;
                for (int i = 0; i < active; i++)
                {
                    int gg = band[i];
                    float bw = 1f - sDist[gg] * invR;      // 1 at the seam, 0 at the band edge
                    if (bw <= 0f) { dst[gg] = src[gg]; continue; }
                    int[] nb = adj[gg];
                    if (nb.Length < 2) { dst[gg] = src[gg]; continue; }
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += src[nb[j]];
                    avg /= nb.Length;
                    dst[gg] = Vector3.Lerp(src[gg], avg, bw);
                }
            }
            Vector3[] gA = (passes & 1) == 0 ? grpDisp : grpDisp2;
            // scatter smoothed group displacement back to every render member (active band)
            List<int>[] members = weldMembers;
            for (int i = 0; i < active; i++)
            {
                int gg = band[i];
                List<int> mem = members[gg];
                Vector3 d = gA[gg];
                for (int m = 0; m < mem.Count; m++) disp[mem[m]] = d;
            }
            if (maxStretch > 0.0001f)
            {
                float slope = maxStretch / Mathf.Max(range, 0.0005f);
                for (int i = 0; i < band.Length; i++)
                {
                    int gg = band[i];
                    float allowed = sDist[gg] * slope;
                    List<int> mem = members[gg];
                    if (mem.Count == 0) continue;
                    Vector3 d = disp[mem[0]];
                    float dm = d.magnitude;
                    if (dm <= allowed || dm < 1e-9f) continue;
                    d *= allowed / dm;
                    for (int m = 0; m < mem.Count; m++) disp[mem[m]] = d;
                }
            }
        }

        // tiny binary min-heap (float key, int value) with lazy deletion for Dijkstra
        class MinHeap
        {
            float[] k; int[] v; public int Count;
            public MinHeap(int cap) { cap = cap < 16 ? 16 : cap; k = new float[cap]; v = new int[cap]; Count = 0; }
            public void Push(float key, int val)
            {
                if (Count == k.Length) { System.Array.Resize(ref k, k.Length * 2); System.Array.Resize(ref v, v.Length * 2); }
                int i = Count++; k[i] = key; v[i] = val;
                while (i > 0) { int p = (i - 1) >> 1; if (k[p] <= k[i]) break; Swap(p, i); i = p; }
            }
            public void Pop(out float key, out int val)
            {
                key = k[0]; val = v[0];
                Count--; k[0] = k[Count]; v[0] = v[Count];
                int i = 0;
                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, m = i;
                    if (l < Count && k[l] < k[m]) m = l;
                    if (r < Count && k[r] < k[m]) m = r;
                    if (m == i) break; Swap(m, i); i = m;
                }
            }
            void Swap(int a, int b) { float tk = k[a]; k[a] = k[b]; k[b] = tk; int tv = v[a]; v[a] = v[b]; v[b] = tv; }
        }

        // One smoothing pass: each affected vertex moves toward the average of its
        // neighbours' weights. The region expands into the one-ring around it so the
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
