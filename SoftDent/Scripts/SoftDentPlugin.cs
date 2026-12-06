using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

[assembly: System.Reflection.AssemblyInformationalVersion(SoftDent.SoftDentPlugin.VERSION)]

namespace SoftDent
{
    public partial class SoftDentConfig
    {
        public bool enabled = true;
        public float soft = 0.015f;        // soft wall around a finger's footprint (m); widens with depth
        public float bulge = 0.35f;        // ring height per metre of press depth
        public float reach = 0.5f;         // ring width, in capsule radii
        public float normalStep = 0.002f;  // normal sample step (m)
        public float blend = 0.004f;       // not used by the current dent, kept for old configs
        public float maxPress = 0.03f;     // deepest press looked for (m); anything deeper belongs to the other side of the body
        public bool selfMask = true;       // hands and forearms never dent their own skin (from the bone weights)
        public bool handoff = true;        // ask the Soft Body Suite to leave the hands out of its colliders
        public float clapWave = 1f;        // the suite's clap flesh wave drawn again in the shader (0 = off)

        public bool handsOn = true;        // finger, thumb and palm capsules on both hands
        public float fingerRadius = 0f;    // > 0 forces the finger radius (m); 0 = measured from the hand mesh
        public float palmRadius = 0f;      // same for the palm
        public float fitScale = 0.9f;      // measured radius is scaled by this, so the capsule sits just inside the skin
        public int measureEvery = 2;       // measure how deep the hands press every N frames

        public bool probeOn = false;       // a test ball pushing in and out of the body
        public string probeBone = "Chest";
        public float probeUp = 0f;         // move the aim point up/down (m, avatar up)
        public float probeSide = 0f;       // move the aim point sideways (m, avatar right)
        public string probeDir = "forward"; // which way the aim ray runs from the bone: forward, right, left, back
        public string probePick = "last";  // last = outermost surface on the ray, first = where the ray leaves the body
        public float probeRadius = 0.05f;
        public float probeDepth = 0.035f;  // deepest press (m)
        public float probePeriod = 3f;     // seconds per in-and-out
        public float probeHold = -1f;      // >= 0 freezes the press at this depth (m)
        public bool probeShowBall = true;

        public string bodyMesh = "";       // mesh the press is measured on; empty = the biggest one with the dent
    }

    // Presses the avatar's fingers, thumbs and palms into the body. The dent itself happens in
    // the vertex shader (Material Studio builds the hook into the locked Poiyomi shaders of the
    // materials ticked "Soft dent"); this plugin feeds it the hand shapes every frame through
    // shader globals, and measures how deep each one presses (that drives the raised ring).
    [DefaultExecutionOrder(20000)]   // after other poses (Pose Studio), before the soft-body stages bake the body
    public partial class SoftDentPlugin : MonoBehaviour, VNyanInterface.IButtonClickedHandler
    {
        public const string VERSION = "v3.3.0";
        public const string REPO = "alienware377/VNyan-SoftBody-Suite";
        const string Tag = "[SoftDent] ";
        const int Max = 40;   // must match SOFTDENT_MAX in the shader hook
        SoftDentConfig cfg = new SoftDentConfig();
        string cfgPath;
        DateTime cfgStamp;

        GameObject avatar;
        Animator anim;
        Transform probeBoneT;
        Vector3 probeLocalPoint, probeLocalNormal;
        bool probeOk;
        bool probeIgnoresHands;   // a pose test moving only the capsules: hands found on the probe ray are not in the way
        GameObject ball;
        float nextScan, nextCfg;
        readonly Vector4[] capA = new Vector4[Max];   // xyz start, w radius
        readonly Vector4[] capB = new Vector4[Max];   // xyz end, w press depth (drives the ring)
        readonly Seg[] slotSeg = new Seg[Max];
        readonly float[] pen = new float[Max];
        readonly Vector3[] la = new Vector3[Max], lb = new Vector3[Max];
        readonly float[] lr = new float[Max];
        int sid_A, sid_B, sid_P, sid_Q, sid_Self, sid_SelfCount, sid_Cull, sid_G, sid_GE;
        readonly Vector4[] cullG = new Vector4[SoftDentCull.MaxGroups];   // hook v3: sphere of each capsule group
        readonly int[] cullEnds = new int[SoftDentCull.MaxGroups];
        bool loggedErr, loggedErrLate, loggedErrEnd;

        // test tools, compiled only into development builds (SoftDentDev.cs)
        partial void DevConfigPath(ref string path);
        partial void DevTick(float now);
        partial void DevBeforeCaps(float now);
        partial void DevAfterCaps(int n, float ballDepth);
        partial void DevEndOfFrame();
        partial void DevAfterMeasure();
        partial void DevMeasureBefore();
        partial void DevMeasureLegacyRead(ref bool legacy);
        partial void DevMeasurePath(bool inPlace);
        partial void DevMeasureAfter(Matrix4x4 l2w);
        partial void DevMeasureSync(ref bool syncOnly);
        partial void DevMeasureApplied();
        partial void DevOnBind();
        partial void DevStop();

        void Awake()
        {
            cfgPath = Path.Combine(Application.persistentDataPath, "softdent.json");
            DevConfigPath(ref cfgPath);
            LoadConfig(true);
            nudgeOnBind = cfg.enabled;
            sid_A = Shader.PropertyToID("_SoftDentA");
            sid_B = Shader.PropertyToID("_SoftDentB");
            sid_P = Shader.PropertyToID("_SoftDentP");
            sid_Q = Shader.PropertyToID("_SoftDentQ");
            sid_Self = Shader.PropertyToID("_SoftDentSelf");
            sid_SelfCount = Shader.PropertyToID("_SoftDentSelfCount");
            sid_Cull = Shader.PropertyToID("_SoftDentCull");
            sid_G = Shader.PropertyToID("_SoftDentG");
            sid_GE = Shader.PropertyToID("_SoftDentGE");
            dummyBuf = new ComputeBuffer(1, 4);
            dummyBuf.SetData(new float[1]);
            Shader.SetGlobalBuffer(sid_Self, dummyBuf);
            Shader.SetGlobalFloat(sid_SelfCount, 0f);
            Shader.SetGlobalVectorArray(sid_A, capA);
            Shader.SetGlobalVectorArray(sid_B, capB);
            Shader.SetGlobalVector(sid_P, Vector4.zero);
            Shader.SetGlobalVectorArray(sid_G, cullG);   // fixes the array at 4 entries
            Shader.SetGlobalVector(sid_GE, Vector4.zero);
            Shader.SetGlobalVector(sid_Cull, Vector4.zero);
            WaveStart();
            try { VNyanInterface.VNyanInterface.VNyanUI.registerPluginButton("Soft Dent", this); } catch (Exception e) { Debug.Log(Tag + "button: " + e.Message); }
        }

        void Start() { StartCoroutine(Loop()); StartCoroutine(EndLoop()); }

        public void pluginButtonClicked()
        {
            try { ToggleWindow(); }
            catch (Exception e) { Debug.LogWarning(Tag + "window: " + e); }
        }

        void Update()
        {
            try { WindowTick(); }
            catch (Exception e) { if (!loggedErr) { loggedErr = true; Debug.Log(Tag + "window error: " + e); } }
        }

        void LoadConfig(bool first)
        {
            try
            {
                if (File.Exists(cfgPath))
                {
                    cfgStamp = File.GetLastWriteTimeUtc(cfgPath);
                    SoftDentConfig c = JsonConvert.DeserializeObject<SoftDentConfig>(File.ReadAllText(cfgPath),
                        new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace });
                    if (c != null) cfg = c;
                    if (!first) { probeOk = false; avatar = null; }
                    PushToUI();
                }
                else if (first) SaveConfig();
            }
            catch (Exception e) { Debug.Log(Tag + "config read failed: " + e.Message); }
        }

        void SaveConfig()
        {
            try
            {
                string tmp = cfgPath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(cfg, Formatting.Indented));
                if (File.Exists(cfgPath)) File.Delete(cfgPath);
                File.Move(tmp, cfgPath);
                cfgStamp = File.GetLastWriteTimeUtc(cfgPath);
            }
            catch (Exception e) { Debug.Log(Tag + "config save failed: " + e.Message); }
        }

        // ---------------------------------------------------------------- frame phases

        IEnumerator Loop()
        {
            while (true)
            {
                yield return null;   // VNyan's pose is final here
                try { Tick(); }
                catch (Exception e) { if (!loggedErr) { loggedErr = true; Debug.Log(Tag + "error: " + e); } }
            }
        }

        // Writes the capsules. Runs after Pose Studio and before the soft-body stages, which
        // bake the body from these bones.
        void LateUpdate()
        {
            MeasureSync();   // the last measure's results are read below
            if (!cfg.enabled || avatar == null || anim == null) return;
            try { Build(Time.unscaledTime); }
            catch (Exception e) { if (!loggedErrLate) { loggedErrLate = true; Debug.Log(Tag + "late error: " + e); } }
        }

        // Blendshapes and soft-body proxies are only final at the end of the frame.
        IEnumerator EndLoop()
        {
            var eof = new WaitForEndOfFrame();
            while (true)
            {
                yield return eof;
                if (!cfg.enabled || avatar == null || anim == null) continue;
                try
                {
                    // nothing to measure for until a material has the dent
                    if (fitPending && hookMats > 0) FitRadii();
                    if (cfg.handsOn && hookMats > 0) MeasurePress();
                    if (wantSurface) { wantSurface = false; FindProbeSurface(); }
                    DevEndOfFrame();
                }
                catch (Exception e) { if (!loggedErrEnd) { loggedErrEnd = true; Debug.Log(Tag + "end-of-frame error: " + e); } }
            }
        }

        bool wantSurface, fitPending, wasProbe;

        void Tick()
        {
            float now = Time.unscaledTime;
            if (now >= nextCfg)
            {
                nextCfg = now + 1f;
                if (File.Exists(cfgPath) && File.GetLastWriteTimeUtc(cfgPath) != cfgStamp) LoadConfig(false);
            }

            if (!cfg.enabled)
            {
                MeasureSync();
                DevStop();
                Shader.SetGlobalVector(sid_P, Vector4.zero);
                if (ball != null) ball.SetActive(false);
                handoffState = "";
                return;
            }

            if (now >= nextScan)
            {
                nextScan = now + 2f;
                GameObject av = null;
                try { av = (GameObject)VNyanInterface.VNyanInterface.VNyanAvatar.getAvatarObject(); } catch { }
                if (av != avatar) { MeasureSync(); avatar = av; Bind(); }
                else if (anim != null && rigs.Count > 0) CheckRescale();
                CountHooks();
                MsLogTick();
                // Material Studio may put the dent on after binding, and outfits get switched:
                // measure on the visible mesh that has it
                if (anim != null && bodySmr != null && (!Usable(bodySmr) || (hookMats > 0 && string.IsNullOrEmpty(cfg.bodyMesh) && !HasHook(bodySmr))))
                {
                    SkinnedMeshRenderer nb = FindBody();
                    if (nb != bodySmr)
                    {
                        MeasureSync();
                        bodySmr = nb;
                        bodyProxy = null;
                        masksFor = null;
                        fitPending = true;
                    }
                }
                if (anim != null && cfg.selfMask) { if (masksFor != avatar) BuildMasks(); else ApplyMasks(); }
                else if (masksFor != null) FreeMasks();
                if (anim != null && cfg.probeOn && !probeOk) wantSurface = true;
            }
            if (cfg.probeOn && !wasProbe) wantSurface = true;   // aim again each time the ball is switched on
            wasProbe = cfg.probeOn;
            if (MasksMoved()) ApplyMasks();
            HandoffTick();
            WaveTick();
            NudgeTick();
            if (avatar == null || anim == null)
            {
                Shader.SetGlobalVector(sid_P, Vector4.zero);
                if (ball != null) ball.SetActive(false);
                return;
            }
            DevTick(now);
        }

        float boundAt;
        Vector3 boundScale;

        void Build(float now)
        {
            DevBeforeCaps(now);

            int n = 0;
            float depth;
            Vector3 c;
            if (ProbeCenter(now, out c, out depth))
            {
                capA[n] = new Vector4(c.x, c.y, c.z, cfg.probeRadius);
                capB[n] = new Vector4(c.x, c.y, c.z, depth);
                slotSeg[n] = null;
                n++;
                if (cfg.probeShowBall) ShowBall(c, cfg.probeRadius * 0.96f); else if (ball != null) ball.SetActive(false);
            }
            else if (ball != null) ball.SetActive(false);

            foreach (HandRig h in rigs) { h.first = n; h.count = 0; }
            if (cfg.handsOn) foreach (HandRig h in rigs) n = AddHand(h, n);
            for (int i = n; i < Max; i++) { capA[i] = Vector4.zero; capB[i] = Vector4.zero; slotSeg[i] = null; }
            DevAfterCaps(n, depth);
            // hook v3 skips vertices outside every hand's sphere; the spheres come from the same
            // capsules and numbers sent below, so they always match what is drawn
            Vector4 ge;
            int ng = CullEnds(n);
            bool cullOk = SoftDentCull.Groups(capA, capB, cullEnds, ng, cfg.soft, cfg.bulge, cfg.reach, cfg.maxPress, cfg.normalStep, cullG, out ge);
            Shader.SetGlobalVectorArray(sid_G, cullG);
            Shader.SetGlobalVector(sid_GE, ge);
            Shader.SetGlobalVector(sid_Cull, new Vector4(cullOk ? 1f : 0f, ng, 0f, 0f));
            Shader.SetGlobalVectorArray(sid_A, capA);
            Shader.SetGlobalVectorArray(sid_B, capB);
            Shader.SetGlobalVector(sid_P, new Vector4(cfg.soft, cfg.bulge, 1f, n));
            Shader.SetGlobalVector(sid_Q, new Vector4(cfg.reach, cfg.normalStep, cfg.blend, cfg.maxPress));
        }

        // End slot of each capsule group for the hook's cull: the probe ball, then each hand, then
        // anything a test tool added. A fifth group or later folds into the fourth.
        int CullEnds(int n)
        {
            int ng = 0, at = 0;
            for (int k = -1; k <= rigs.Count; k++)
            {
                int e = n;
                if (k < 0) e = rigs.Count > 0 ? rigs[0].first : n;
                else if (k < rigs.Count) e = rigs[k].first + rigs[k].count;
                e = Mathf.Clamp(e, at, n);
                if (k == rigs.Count && e == at) break;   // no slots left over
                if (ng < SoftDentCull.MaxGroups) ng++;
                cullEnds[ng - 1] = e;
                at = e;
            }
            return ng;
        }

        // ---------------------------------------------------------------- hands

        class Seg
        {
            public int kind;          // 0 bone to bone, 1 fingertip, 2 palm bar
            public Transform t0, t1, prev;
            public float f;           // palm bar: how far from the wrist toward the knuckles
            public bool palm, measured;
            public float r, pd;
        }

        class HandRig
        {
            public bool right;
            public string name;
            public Transform upper, lower, hand;
            public Transform[][] fingers = new Transform[5][];   // thumb..little, proximal/intermediate/distal
            public readonly List<Seg> segs = new List<Seg>();
            public Seg padSeg;        // middle finger, for the pose test
            public float handLen;
            public int first, count;
            public float pen;
            public Vector3 penPos, penNrm;
        }

        static readonly string[] FingerNames = { "Thumb", "Index", "Middle", "Ring", "Little" };
        static readonly string[] JointNames = { "Proximal", "Intermediate", "Distal" };
        readonly List<HandRig> rigs = new List<HandRig>();

        Transform Bone(string name)
        {
            try { return anim.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), name)); }
            catch { return null; }
        }

        HandRig BindHand(bool right)
        {
            string s = right ? "Right" : "Left";
            var h = new HandRig { right = right, name = s };
            h.hand = Bone(s + "Hand");
            h.lower = Bone(s + "LowerArm");
            h.upper = Bone(s + "UpperArm");
            if (h.hand == null) return null;
            for (int f = 0; f < 5; f++)
            {
                h.fingers[f] = new Transform[3];
                for (int j = 0; j < 3; j++) h.fingers[f][j] = Bone(s + FingerNames[f] + JointNames[j]);
            }
            Transform mid = h.fingers[2][0] ?? h.fingers[1][0];
            if (mid == null) return null;
            h.handLen = Vector3.Distance(h.hand.position, mid.position);
            // palm: bars across the knuckles, the middle of the palm and the heel
            Transform k0 = h.fingers[1][0] ?? mid, k1 = h.fingers[4][0] ?? h.fingers[3][0] ?? mid;
            foreach (float f in new[] { 1f, 0.6f, 0.25f })
                h.segs.Add(new Seg { kind = 2, t0 = k0, t1 = k1, f = f, palm = true, r = h.handLen * 0.16f });
            for (int f = 0; f < 5; f++)
            {
                var chain = new List<Transform>();
                foreach (Transform t in h.fingers[f]) if (t != null) chain.Add(t);
                if (chain.Count == 0) continue;
                for (int j = 0; j + 1 < chain.Count; j++)
                {
                    var sg = new Seg { kind = 0, t0 = chain[j], t1 = chain[j + 1], r = h.handLen * 0.09f };
                    h.segs.Add(sg);
                    if (f == 2 && j == 1) h.padSeg = sg;
                }
                Transform last = chain[chain.Count - 1], prev = chain.Count > 1 ? chain[chain.Count - 2] : h.hand;
                h.segs.Add(new Seg { kind = 1, t0 = last, t1 = TipBone(last, prev), prev = prev, r = h.handLen * 0.09f });
            }
            return h;
        }

        // the bone past the last finger joint, if the rig has one at a sensible distance
        static Transform TipBone(Transform distal, Transform prev)
        {
            float seg = Vector3.Distance(distal.position, prev.position);
            for (int i = 0; i < distal.childCount; i++)
            {
                Transform c = distal.GetChild(i);
                float d = Vector3.Distance(c.position, distal.position);
                if (d > seg * 0.3f && d < seg * 2f) return c;
            }
            return null;
        }

        static void SegEnds(HandRig h, Seg s, out Vector3 a, out Vector3 b)
        {
            if (s.kind == 2)
            {
                a = Vector3.Lerp(h.hand.position, s.t0.position, s.f);
                b = Vector3.Lerp(h.hand.position, s.t1.position, s.f);
                return;
            }
            a = s.t0.position;
            if (s.kind == 0) { b = s.t1.position; return; }
            Vector3 tip = s.t1 != null ? s.t1.position : a + (a - s.prev.position) * 0.8f;
            Vector3 d = tip - a;
            float len = d.magnitude;
            b = len > 1e-5f ? a + d * (Mathf.Max(len - s.r, 0f) / len) : a;   // the round end stops at the fingertip
        }

        int AddHand(HandRig h, int n)
        {
            h.first = n;
            foreach (Seg s in h.segs)
            {
                if (n >= Max) break;
                Vector3 a, b;
                SegEnds(h, s, out a, out b);
                capA[n] = new Vector4(a.x, a.y, a.z, s.r);
                capB[n] = new Vector4(b.x, b.y, b.z, s.pd);
                slotSeg[n] = s;
                n++;
                h.count++;
            }
            return n;
        }

        static float SegDist(Vector3 p, Vector3 a, Vector3 b, out Vector3 d)
        {
            Vector3 ab = b - a;
            float l2 = ab.sqrMagnitude;
            float t = l2 > 1e-12f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / l2) : 0f;
            d = p - (a + ab * t);
            return d.magnitude;
        }

        // ---------------------------------------------------------------- body mesh

        SkinnedMeshRenderer bodySmr;
        MeshFilter bodyProxy;
        Mesh bakeMesh;
        readonly List<Vector3> vbuf = new List<Vector3>(), nbuf = new List<Vector3>();

        // The mesh the press is measured on: the one named in the config, else the biggest one
        // with a dent material, else the biggest one.
        readonly List<SkinnedMeshRenderer> findBuf = new List<SkinnedMeshRenderer>();

        SkinnedMeshRenderer FindBody()
        {
            List<SkinnedMeshRenderer> all = findBuf;
            avatar.GetComponentsInChildren(true, all);
            SkinnedMeshRenderer found = FindBodyIn(all);
            all.Clear();
            return found;
        }

        SkinnedMeshRenderer FindBodyIn(List<SkinnedMeshRenderer> all)
        {
            if (!string.IsNullOrEmpty(cfg.bodyMesh))
                foreach (SkinnedMeshRenderer smr in all)
                    if (smr.name == cfg.bodyMesh) return smr;
            // a switched-off outfit is never what the hands touch; only if nothing is visible
            for (int pass = 0; pass < 2; pass++)
            {
                SkinnedMeshRenderer withDent = null, any = null;
                int bestDent = -1, best = -1;
                foreach (SkinnedMeshRenderer smr in all)
                {
                    if (smr.sharedMesh == null || (pass == 0 && !Usable(smr))) continue;
                    int vc = smr.sharedMesh.vertexCount;
                    if (vc > best) { best = vc; any = smr; }
                    if (vc > bestDent && HasHook(smr)) { bestDent = vc; withDent = smr; }
                }
                if (withDent != null || any != null) return withDent ?? any;
            }
            return null;
        }

        // drawn, or replaced by a soft-body proxy (which keeps the renderer on but hidden)
        static bool Usable(SkinnedMeshRenderer r)
        {
            return r != null && r.enabled && r.gameObject.activeInHierarchy;
        }

        bool HasHook(Renderer r)
        {
            EnsureShaderIds();
            r.GetSharedMaterials(hookMatBuf);
            bool has = false;
            for (int i = 0; i < hookMatBuf.Count && !has; i++)
                if (hookMatBuf[i] != null && hookMatBuf[i].HasProperty(idDentAmount)) has = true;
            hookMatBuf.Clear();
            return has;
        }

        // The mesh the press is measured on: the surface that is actually drawn (a soft-body proxy
        // if one replaced the skinned mesh, else the body baked into bakeInto), and its space.
        // Null when there is none. Makes no strings. baked tells which of the two it is.
        Mesh PickBodyMesh(out Matrix4x4 l2w, out bool baked, Mesh bakeInto)
        {
            l2w = Matrix4x4.identity;
            baked = false;
            if (bodySmr == null) bodySmr = FindBody();
            if (bodySmr == null) return null;
            if (bodyProxy == null || !bodyProxy.gameObject.activeInHierarchy) bodyProxy = null;
            if (bodyProxy == null && (bodySmr.forceRenderingOff || !bodySmr.enabled))
                foreach (MeshFilter mf in bodySmr.GetComponentsInChildren<MeshFilter>(false))
                {
                    var pr = mf.GetComponent<MeshRenderer>();
                    if (pr != null && pr.enabled && mf.sharedMesh != null && mf.sharedMesh.vertexCount > 0) { bodyProxy = mf; break; }
                }
            if (bodyProxy != null && (bodySmr.forceRenderingOff || !bodySmr.enabled))
            {
                l2w = bodyProxy.transform.localToWorldMatrix;
                return bodyProxy.sharedMesh;
            }
            // l2w has no scale in it, so a scaled body is baked with its scale left in the
            // vertices (BakeMesh(m, false)). BakeMesh(m, true) divides the scale out and only
            // lines up with the full localToWorldMatrix. At scale 1 the two agree, and that
            // case stays on BakeMesh(m, true).
            bool scaled = IsScaled(bodySmr.transform.lossyScale);
            if (scaled) bodySmr.BakeMesh(bakeInto, false);
            else bodySmr.BakeMesh(bakeInto, true);
            l2w = Matrix4x4.TRS(bodySmr.transform.position, bodySmr.transform.rotation, Vector3.one);
            baked = true;
            return bakeInto;
        }

        // Copies the positions and normals of m into vbuf/nbuf.
        bool ReadMesh(Mesh m)
        {
            m.GetVertices(vbuf);
            m.GetNormals(nbuf);
            return vbuf.Count > 0 && nbuf.Count == vbuf.Count;
        }

        // Reads the body surface that is actually drawn into vbuf/nbuf, in the space of l2w.
        bool ReadBody(out Matrix4x4 l2w)
        {
            if (bakeMesh == null) bakeMesh = new Mesh();
            bool baked;
            Mesh m = PickBodyMesh(out l2w, out baked, bakeMesh);
            return m != null && ReadMesh(m);
        }


        // True when some axis has a real scale other than 1. Zero and mirrored scales count as
        // unscaled and stay on BakeMesh(m, true).
        static bool IsScaled(Vector3 s)
        {
            if (s.x <= 0f || s.y <= 0f || s.z <= 0f) return false;
            return Mathf.Abs(s.x - 1f) > 1e-4f || Mathf.Abs(s.y - 1f) > 1e-4f || Mathf.Abs(s.z - 1f) > 1e-4f;
        }

        // Reused per-rig vertex lists for FitRadii: the vertices inside each hand's sphere, as world
        // position and unit normal, in ascending vertex order. Only these are transformed and
        // normalised, so nothing the size of the body is allocated per fit.
        readonly List<List<Vector3>> fitNearP = new List<List<Vector3>>(), fitNearN = new List<List<Vector3>>();
        Vector3[] fitHc = new Vector3[2];
        float[] fitHr2 = new float[2];
        readonly List<float> fitDs = new List<float>();
        readonly StringBuilder fitSb = new StringBuilder();

        // Measures each capsule's radius from the hand's own skin: the distance from the bone
        // line to the vertices around it that face away from it.
        void FitRadii()
        {
            fitPending = false;
            int rc = rigs.Count;
            if (rc == 0) return;
            Matrix4x4 w;
            if (!ReadBody(out w)) return;
            int nv = vbuf.Count;
            if (fitHc.Length < rc) { fitHc = new Vector3[rc]; fitHr2 = new float[rc]; }
            while (fitNearP.Count < rc) { fitNearP.Add(new List<Vector3>()); fitNearN.Add(new List<Vector3>()); }
            // a hand whose bones are gone fails here; the hands before it are still refitted and the
            // error comes after them, in the same order as when each hand was done on its own
            int ok = rc;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo fitErr = null;
            for (int k = 0; k < rc; k++)
            {
                fitNearP[k].Clear();
                fitNearN[k].Clear();
                try
                {
                    HandRig h = rigs[k];
                    Transform mid = h.fingers[2][0] ?? h.fingers[1][0];
                    fitHc[k] = Vector3.Lerp(h.hand.position, mid.position, 0.8f);
                    float hr = h.handLen * 2.2f;
                    fitHr2[k] = hr * hr;
                }
                catch (Exception e) { fitErr = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); ok = k; break; }
            }
            rc = ok;
            for (int i = 0; i < nv; i++)
            {
                Vector3 p = w.MultiplyPoint3x4(vbuf[i]);
                bool haveN = false;
                Vector3 n = default(Vector3);
                for (int k = 0; k < rc; k++)
                {
                    if ((p - fitHc[k]).sqrMagnitude < fitHr2[k])
                    {
                        if (!haveN) { n = w.MultiplyVector(nbuf[i]).normalized; haveN = true; }
                        fitNearP[k].Add(p);
                        fitNearN[k].Add(n);
                    }
                }
            }
            StringBuilder sb = fitSb;
            sb.Length = 0;
            List<float> ds = fitDs;
            for (int k = 0; k < rc; k++)
            {
                HandRig h = rigs[k];
                List<Vector3> nearP = fitNearP[k], nearN = fitNearN[k];
                int nn = nearP.Count;
                float maxR = h.handLen * 0.3f;
                sb.Append(" | ").Append(h.name).Append(" (hand ").Append((h.handLen * 100f).ToString("0.0")).Append(" cm):");
                foreach (Seg s in h.segs)
                {
                    float guess = s.palm ? h.handLen * 0.16f : h.handLen * 0.09f;
                    s.r = guess;
                    Vector3 a, b;
                    SegEnds(h, s, out a, out b);
                    Vector3 ab = b - a;
                    float l2 = ab.sqrMagnitude;
                    ds.Clear();
                    for (int j = 0; j < nn; j++)
                    {
                        Vector3 p = nearP[j];
                        float t = l2 > 1e-12f ? Vector3.Dot(p - a, ab) / l2 : 0f;
                        if (t < 0.2f || t > 0.8f) continue;
                        Vector3 d = p - (a + ab * t);
                        float dist = d.magnitude;
                        if (dist > maxR || dist < 1e-5f) continue;
                        if (Vector3.Dot(d / dist, nearN[j]) < 0.6f) continue;   // own skin faces away from the bone
                        ds.Add(dist);
                    }
                    s.measured = ds.Count >= 8;
                    if (s.measured) { ds.Sort(); s.r = ds[(int)(ds.Count * 0.3f)] * cfg.fitScale; }
                    if (s.palm && cfg.palmRadius > 0f) s.r = cfg.palmRadius;
                    if (!s.palm && cfg.fingerRadius > 0f) s.r = cfg.fingerRadius;
                    sb.Append(' ').Append((s.r * 1000f).ToString("0.0"));
                    if (!s.measured) sb.Append('?');
                }
            }
            if (fitErr != null) fitErr.Throw();
            radiiText = sb.ToString();
        }

        string radiiText = "";
        float measureMs, readMs, scanMs;
        int measureFrame, measureVerts;
        static readonly System.Reflection.FieldInfo listItems =
            typeof(List<Vector3>).GetField("_items", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        static bool loggedNoItems;
        readonly Vector3[] lab = new Vector3[Max];
        readonly float[] ll2 = new float[Max];
        readonly int[] penVert = new int[Max];
        readonly float[] cb = new float[Max * 12];   // per capsule: box min xyz, box max xyz, start xyz, axis xyz
        Vector3[] boxMin = new Vector3[2], boxMax = new Vector3[2];   // per hand, in body space

        static Vector3[] Raw(List<Vector3> l)
        {
            var a = listItems != null ? listItems.GetValue(l) as Vector3[] : null;
            if (a == null && !loggedNoItems)
            {
                loggedNoItems = true;
                Debug.Log(Tag + "List<Vector3> has no _items here, so the body is copied on every read");
            }
            return a ?? l.ToArray();
        }

        // Float32 x3 position and normal, wherever they sit in the vertex streams: where the first
        // of each is, and the distance between vertices. False when the mesh has anything else.
        static unsafe bool MeshPointers(Mesh.MeshData md, out byte* pp, out int pst, out byte* np, out int nst)
        {
            pp = null; np = null; pst = 0; nst = 0;
            int n = md.vertexCount;
            if (n <= 0) return false;
            if (!md.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Position) || !md.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Normal)) return false;
            if (md.GetVertexAttributeFormat(UnityEngine.Rendering.VertexAttribute.Position) != UnityEngine.Rendering.VertexAttributeFormat.Float32
                || md.GetVertexAttributeDimension(UnityEngine.Rendering.VertexAttribute.Position) != 3) return false;
            if (md.GetVertexAttributeFormat(UnityEngine.Rendering.VertexAttribute.Normal) != UnityEngine.Rendering.VertexAttributeFormat.Float32
                || md.GetVertexAttributeDimension(UnityEngine.Rendering.VertexAttribute.Normal) != 3) return false;
            int ps = md.GetVertexAttributeStream(UnityEngine.Rendering.VertexAttribute.Position);
            int po = md.GetVertexAttributeOffset(UnityEngine.Rendering.VertexAttribute.Position);
            int ns = md.GetVertexAttributeStream(UnityEngine.Rendering.VertexAttribute.Normal);
            int no = md.GetVertexAttributeOffset(UnityEngine.Rendering.VertexAttribute.Normal);
            pst = md.GetVertexBufferStride(ps);
            nst = md.GetVertexBufferStride(ns);
            Unity.Collections.NativeArray<byte> pd = md.GetVertexData<byte>(ps), nd = md.GetVertexData<byte>(ns);
            if (pst < 12 || nst < 12 || po < 0 || no < 0) return false;
            if ((long)(n - 1) * pst + po + 12 > pd.Length || (long)(n - 1) * nst + no + 12 > nd.Length) return false;
            pp = (byte*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(pd) + po;
            np = (byte*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(nd) + no;
            return true;
        }

        static unsafe Vector3 VecAt(byte* b, int stride, int v)
        {
            float* f = (float*)(b + (long)v * stride);
            return new Vector3(f[0], f[1], f[2]);
        }

        // ---- the measure job
        // The scan over the body's vertices is the expensive part. When the body is the baked
        // skinned mesh it runs on a worker thread while the frame goes on, and every reader of
        // the results calls MeasureSync() first, which waits for it and then applies the results
        // exactly as if the scan had run at the end of the frame. A soft-body proxy is scanned on
        // the main thread as before (the suite rewrites it later in the same frame).
        // Nothing the job reads (the capsule arrays, the mesh data, the mask) is written while
        // it runs: the next measure, Bind and the other writers all call MeasureSync() first.
        readonly Mesh[] measureMeshes = new Mesh[2];   // the baked body, one per measure in turn
        int measureMeshIx;
        System.Threading.Thread measureThread;
        System.Threading.AutoResetEvent measureGo, measureDone;
        volatile bool measureQuit;
        bool measurePending, measureOnThread, jobHaveMda, applyThreaded;
        Mesh.MeshDataArray jobMda;
        unsafe byte* jobPp;
        unsafe byte* jobNp;
        int jobPst, jobNst, jobNv, jobHn;
        float[] jobMask;
        float jobMpL, jobSc, jobScanMs;
        Matrix4x4 jobL2W;
        Exception jobError;
        int[] jobFirst = new int[2], jobCount = new int[2];
        readonly float[] wPen = new float[Max];                 // the job's results
        readonly int[] wVert = new int[Max];
        readonly Vector3[] wRawP = new Vector3[Max], wRawN = new Vector3[Max];   // position and normal of each slot's deepest vertex

        // Waits for a running measure job and applies its results. Cheap when there is none.
        void MeasureSync()
        {
            if (!measurePending) return;
            bool onThread = measureOnThread;
            if (onThread) measureDone.WaitOne();
            measurePending = false;
            measureOnThread = false;
            if (jobHaveMda) { jobMda.Dispose(); jobMda = default(Mesh.MeshDataArray); jobHaveMda = false; }
            Exception err = jobError;
            jobError = null;
            if (err != null)
            {
                // logged once; the results stay as they were
                if (!loggedErrEnd) { loggedErrEnd = true; Debug.Log(Tag + "end-of-frame error: " + err); }
                return;
            }
            scanMs = Mathf.Lerp(scanMs, jobScanMs, 0.2f);
            applyThreaded = onThread;
            ApplyMeasure();
        }

        void MeasureStop()
        {
            try { MeasureSync(); } catch { }
            if (measureThread != null)
            {
                measureQuit = true;
                measureGo.Set();
                if (measureThread.IsAlive) measureThread.Join(500);
                measureThread = null;
            }
        }

        void MeasureWorker()
        {
            while (true)
            {
                measureGo.WaitOne();
                if (measureQuit) return;
                try
                {
                    long t = System.Diagnostics.Stopwatch.GetTimestamp();
                    ScanJob();
                    jobScanMs = MsSince(t);
                }
                catch (Exception e) { jobError = e; }
                measureDone.Set();
            }
        }

        // How deep each hand capsule sits in the (un-dented) body: drives the ring around it.
        // Reads the mesh in place (no copy) when it is Float32 x3; else from vbuf/nbuf.
        unsafe void MeasurePress()
        {
            bool any = false;
            foreach (HandRig h in rigs) if (h.count > 0) any = true;
            if (!any) return;
            if (++measureFrame < Mathf.Max(1, cfg.measureEvery)) return;
            measureFrame = 0;
            MeasureSync();
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            DevMeasureBefore();
            Matrix4x4 l2w;
            Mesh target = measureMeshes[measureMeshIx];
            if (target == null) target = measureMeshes[measureMeshIx] = new Mesh();
            bool baked;
            Mesh mesh = PickBodyMesh(out l2w, out baked, target);
            if (mesh == null) return;
            if (baked) measureMeshIx = 1 - measureMeshIx;

            bool legacyRead = false, syncOnly = false;
            DevMeasureLegacyRead(ref legacyRead);
            DevMeasureSync(ref syncOnly);
            Mesh.MeshDataArray mda = default(Mesh.MeshDataArray);
            bool haveMda = false, ran = false;
            byte* pp = null, np = null;
            int pst = 0, nst = 0, nv = 0;
            try
            {
                if (!legacyRead && mesh.isReadable && mesh.vertexCount > 0)
                {
                    mda = Mesh.AcquireReadOnlyMeshData(mesh);
                    haveMda = true;
                    if (MeshPointers(mda[0], out pp, out pst, out np, out nst)) nv = mda[0].vertexCount;
                    else { mda.Dispose(); haveMda = false; }
                }
                if (haveMda)
                {
                    DevMeasurePath(true);
                    PrepMeasure(l2w, pp, pst, np, nst, nv, t0);
                    if (baked && !syncOnly)
                    {
                        // the worker reads the baked mesh until MeasureSync() disposes the data
                        if (measureThread == null)
                        {
                            measureGo = new System.Threading.AutoResetEvent(false);
                            measureDone = new System.Threading.AutoResetEvent(false);
                            measureQuit = false;
                            // started first and only then kept: a thread that could not start must never be waited for
                            var th = new System.Threading.Thread(MeasureWorker) { IsBackground = true, Name = "SoftDentMeasure" };
                            th.Start();
                            measureThread = th;
                        }
                        jobMda = mda;
                        jobHaveMda = true;
                        haveMda = false;
                        measurePending = true;
                        measureOnThread = true;
                        jobError = null;
                        measureGo.Set();
                    }
                    else
                    {
                        ScanJob();
                        applyThreaded = false;
                        ApplyMeasure();
                    }
                    ran = true;
                }
                else
                {
                    if (!ReadMesh(mesh)) return;
                    DevMeasurePath(false);
                    Vector3[] vs = Raw(vbuf), ns = Raw(nbuf);
                    fixed (Vector3* pv = vs)
                    fixed (Vector3* pn = ns)
                    {
                        PrepMeasure(l2w, (byte*)pv, 12, (byte*)pn, 12, vbuf.Count, t0);
                        ScanJob();
                        applyThreaded = false;
                        ApplyMeasure();
                        ran = true;
                    }
                }
            }
            finally { if (haveMda) mda.Dispose(); }
            if (ran) DevMeasureAfter(l2w);
            measureMs = Mathf.Lerp(measureMs, MsSince(t0), 0.2f);
        }

        // The capsules in body space and their boxes; the job's inputs.
        unsafe void PrepMeasure(Matrix4x4 l2w, byte* pp, int pst, byte* np, int nst, int nv, long t0)
        {
            readMs = Mathf.Lerp(readMs, MsSince(t0), 0.2f);
            Matrix4x4 w2l = l2w.inverse;
            float sc = Mathf.Max(1e-6f, l2w.lossyScale.x);
            int hn = rigs.Count;
            float mpL = Mathf.Max(0.001f, cfg.maxPress) / sc;
            if (boxMin.Length < hn) { boxMin = new Vector3[hn]; boxMax = new Vector3[hn]; }
            if (jobFirst.Length < hn) { jobFirst = new int[hn]; jobCount = new int[hn]; }
            Vector3[] mn = boxMin, mx = boxMax;
            for (int k = 0; k < hn; k++)
            {
                HandRig h = rigs[k];
                jobFirst[k] = h.first;
                jobCount[k] = h.count;
                mn[k] = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                mx[k] = -mn[k];
                for (int i = h.first; i < h.first + h.count; i++)
                {
                    la[i] = w2l.MultiplyPoint3x4(capA[i]);
                    lb[i] = w2l.MultiplyPoint3x4(capB[i]);
                    lr[i] = capA[i].w / sc;
                    lab[i] = lb[i] - la[i];
                    ll2[i] = lab[i].sqrMagnitude;
                    wPen[i] = 0f;
                    wVert[i] = -1;
                    float ex = lr[i] + mpL;
                    Vector3 rr = new Vector3(ex, ex, ex);
                    Vector3 cmn = Vector3.Min(la[i], lb[i]) - rr, cmx = Vector3.Max(la[i], lb[i]) + rr;
                    mn[k] = Vector3.Min(mn[k], cmn);
                    mx[k] = Vector3.Max(mx[k], cmx);
                    int o = i * 12;
                    cb[o] = cmn.x; cb[o + 1] = cmn.y; cb[o + 2] = cmn.z;
                    cb[o + 3] = cmx.x; cb[o + 4] = cmx.y; cb[o + 5] = cmx.z;
                    cb[o + 6] = la[i].x; cb[o + 7] = la[i].y; cb[o + 8] = la[i].z;
                    cb[o + 9] = lab[i].x; cb[o + 10] = lab[i].y; cb[o + 11] = lab[i].z;
                }
            }
            measureVerts = nv;
            jobPp = pp; jobPst = pst; jobNp = np; jobNst = nst; jobNv = nv; jobHn = hn;
            jobMask = bodyMask != null && bodyMask.Length == nv ? bodyMask : null;
            jobMpL = mpL; jobSc = sc; jobL2W = l2w;
        }

        // The scan: for each slot the deepest vertex and its depth, into wPen/wVert, and that
        // vertex's position and normal into wRawP/wRawN. Runs on the worker or the main thread,
        // and touches nothing else that Unity owns.
        unsafe void ScanJob()
        {
            byte* pp = jobPp, np = jobNp;
            int pst = jobPst, nst = jobNst, nv = jobNv, hn = jobHn;
            float[] mask = jobMask;
            float mpL = jobMpL;
            Vector3[] mn = boxMin, mx = boxMax;
            if (hn == 2)
            {
                // the common case: both hands, their boxes in locals
                int f0 = jobFirst[0], c0 = jobCount[0], f1 = jobFirst[1], c1 = jobCount[1];
                float a0x = mn[0].x, a0y = mn[0].y, a0z = mn[0].z, b0x = mx[0].x, b0y = mx[0].y, b0z = mx[0].z;
                float a1x = mn[1].x, a1y = mn[1].y, a1z = mn[1].z, b1x = mx[1].x, b1y = mx[1].y, b1z = mx[1].z;
                for (int v = 0; v < nv; v++)
                {
                    float* p = (float*)(pp + (long)v * pst);
                    float px = p[0], py = p[1], pz = p[2];
                    bool in0 = !(px < a0x || px > b0x || py < a0y || py > b0y || pz < a0z || pz > b0z);
                    bool in1 = !(px < a1x || px > b1x || py < a1y || py > b1y || pz < a1z || pz > b1z);
                    if (!in0 && !in1) continue;
                    if (mask != null && mask[v] > 0.5f) continue;   // the hand's own skin
                    float* q = (float*)(np + (long)v * nst);
                    Vector3 nn = new Vector3(q[0], q[1], q[2]);
                    float nl = nn.magnitude;
                    if (nl < 1e-8f) continue;
                    float nx = nn.x / nl, ny = nn.y / nl, nz = nn.z / nl;
                    if (in0) PressVsCaps(f0, c0, v, px, py, pz, nx, ny, nz, mpL);
                    if (in1) PressVsCaps(f1, c1, v, px, py, pz, nx, ny, nz, mpL);
                }
            }
            else
            {
                for (int v = 0; v < nv; v++)
                {
                    float* p = (float*)(pp + (long)v * pst);
                    float px = p[0], py = p[1], pz = p[2];
                    if (mask != null && mask[v] > 0.5f) continue;   // the hand's own skin
                    for (int k = 0; k < hn; k++)
                    {
                        if (px < mn[k].x || px > mx[k].x || py < mn[k].y || py > mx[k].y || pz < mn[k].z || pz > mx[k].z) continue;
                        float* q = (float*)(np + (long)v * nst);
                        Vector3 nn = new Vector3(q[0], q[1], q[2]);
                        float nl = nn.magnitude;
                        if (nl < 1e-8f) continue;
                        float nx = nn.x / nl, ny = nn.y / nl, nz = nn.z / nl;
                        PressVsCaps(jobFirst[k], jobCount[k], v, px, py, pz, nx, ny, nz, mpL);
                    }
                }
            }
            for (int k = 0; k < hn; k++)
                for (int i = jobFirst[k]; i < jobFirst[k] + jobCount[k]; i++)
                    if (wVert[i] >= 0) { wRawP[i] = VecAt(pp, pst, wVert[i]); wRawN[i] = VecAt(np, nst, wVert[i]); }
        }

        // Applies the scan's results to the slots and the hands.
        void ApplyMeasure()
        {
            Matrix4x4 l2w = jobL2W;
            float sc = jobSc;
            int hn = jobHn;
            for (int k = 0; k < hn; k++)
            {
                HandRig h = rigs[k];
                h.pen = 0f;
                for (int i = jobFirst[k]; i < jobFirst[k] + jobCount[k]; i++)
                {
                    pen[i] = wPen[i];
                    penVert[i] = wVert[i];
                    Seg s = slotSeg[i];
                    if (s == null) continue;
                    s.pd = Mathf.Lerp(s.pd, pen[i] * sc, 0.5f);
                    h.pen = Mathf.Max(h.pen, pen[i] * sc);
                    if (penVert[i] >= 0 && pen[i] * sc >= h.pen)
                    {
                        h.penPos = l2w.MultiplyPoint3x4(wRawP[i]);
                        h.penNrm = l2w.MultiplyVector(wRawN[i]).normalized;
                    }
                }
            }
            DevAfterMeasure();
            DevMeasureApplied();
        }

        static float MsSince(long t0)
        {
            return (float)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }

        // One vertex (position p, unit normal n) against one hand's capsules (slots first..first+count).
        void PressVsCaps(int first, int count, int v, float px, float py, float pz, float nx, float ny, float nz, float mpL)
        {
            int iEnd = first + count;
            for (int i = first; i < iEnd; i++)
            {
                int o = i * 12;
                if (px < cb[o] || py < cb[o + 1] || pz < cb[o + 2] || px > cb[o + 3] || py > cb[o + 4] || pz > cb[o + 5]) continue;
                // same as the shader: the point's normal line against the capsule's bone line
                float wx = px - cb[o + 6], wy = py - cb[o + 7], wz = pz - cb[o + 8];
                float ux = cb[o + 9], uy = cb[o + 10], uz = cb[o + 11];
                float uB = nx * ux + ny * uy + nz * uz, uD = nx * wx + ny * wy + nz * wz, uE = ux * wx + uy * wy + uz * wz;
                float den = ll2[i] - uB * uB;
                float t = den > 1e-12f ? (uE - uB * uD) / den : 0f;
                if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
                float sH = t * uB - uD;
                float r = lr[i];
                if (sH < -(r + mpL)) continue;
                float qx = ux * t - wx - nx * sH, qy = uy * t - wy - ny * sH, qz = uz * t - wz - nz * sH;
                float dl2 = qx * qx + qy * qy + qz * qz;
                if (dl2 >= r * r) continue;
                float depth = -(sH - Mathf.Sqrt(r * r - dl2));
                if (depth <= wPen[i]) continue;
                wPen[i] = depth;
                wVert[i] = v;
            }
        }

        // ---------------------------------------------------------------- test ball

        bool ProbeCenter(float now, out Vector3 c, out float depth)
        {
            c = Vector3.zero; depth = 0f;
            if (!cfg.probeOn || !probeOk || probeBoneT == null) return false;
            depth = cfg.probeHold >= 0f ? cfg.probeHold
                : cfg.probeDepth * (0.5f - 0.5f * Mathf.Cos(2f * Mathf.PI * now / Mathf.Max(0.2f, cfg.probePeriod)));
            Vector3 s = probeBoneT.TransformPoint(probeLocalPoint);
            Vector3 nrm = probeBoneT.TransformDirection(probeLocalNormal).normalized;
            c = s + nrm * (cfg.probeRadius - depth);
            return true;
        }

        bool NearHand(Vector3 p, float margin)
        {
            foreach (HandRig h in rigs)
                for (int i = h.first; i < h.first + h.count; i++)
                {
                    Vector3 d;
                    if (SegDist(p, capA[i], capB[i], out d) < capA[i].w + margin) return true;
                }
            return false;
        }

        // Finds where a ray from the probe bone meets the body surface; the ball presses in there.
        void FindProbeSurface()
        {
            HumanBodyBones hb;
            try { hb = (HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), cfg.probeBone, true); }
            catch { probeNote = "unknown bone " + cfg.probeBone; return; }
            probeBoneT = anim.GetBoneTransform(hb);
            if (probeBoneT == null) { probeNote = "the avatar has no " + cfg.probeBone + " bone"; return; }
            Matrix4x4 w;
            if (!ReadBody(out w)) { probeNote = "no body mesh"; return; }
            Transform root = anim.transform;
            Vector3 up = root.up, right = root.right;
            Vector3 fwd = cfg.probeDir == "right" ? root.right : cfg.probeDir == "left" ? -root.right : cfg.probeDir == "back" ? -root.forward : root.forward;
            Vector3 o = probeBoneT.position + up * cfg.probeUp + right * cfg.probeSide;
            float bestT = float.NegativeInfinity;
            Vector3 bestP = Vector3.zero, sumN = Vector3.zero;
            int hits = 0;
            int nv = vbuf.Count;
            for (int i = 0; i < nv; i++)
            {
                Vector3 p = w.MultiplyPoint3x4(vbuf[i]);
                Vector3 d = p - o;
                float t = Vector3.Dot(d, fwd);
                if (t <= 0f || t > 0.4f) continue;
                if ((d - fwd * t).sqrMagnitude > 0.015f * 0.015f) continue;
                if (!probeIgnoresHands && NearHand(p, 0.015f)) continue;   // a hand resting there is not the body
                if (cfg.probePick == "first")
                {
                    // where the ray leaves the body: the nearest surface that faces along the ray
                    if (Vector3.Dot(w.MultiplyVector(nbuf[i]), fwd) < 0.2f) continue;
                    hits++;
                    if (bestT == float.NegativeInfinity || t < bestT) { bestT = t; bestP = p; }
                    continue;
                }
                hits++;
                if (t > bestT) { bestT = t; bestP = p; }
            }
            if (hits == 0) { probeNote = "nothing of the body in front of the " + cfg.probeBone + " there; move the aim"; return; }
            for (int i = 0; i < nv; i++)
            {
                Vector3 p = w.MultiplyPoint3x4(vbuf[i]);
                if ((p - bestP).sqrMagnitude < 0.02f * 0.02f && !NearHand(p, 0.005f)) sumN += w.MultiplyVector(nbuf[i]);
            }
            Vector3 n = sumN.sqrMagnitude > 1e-8f ? sumN.normalized : fwd;
            probeLocalPoint = probeBoneT.InverseTransformPoint(bestP);
            probeLocalNormal = probeBoneT.InverseTransformDirection(n);
            probeOk = true;
            probeNote = "";
        }

        string probeNote = "";

        void ShowBall(Vector3 c, float r)
        {
            if (ball == null)
            {
                ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                ball.name = "SoftDentTestBall";
                Collider col = ball.GetComponent<Collider>();
                if (col != null) Destroy(col);
                Renderer rr = ball.GetComponent<Renderer>();
                rr.material.color = new Color(1f, 0.55f, 0.75f, 1f);
                rr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            if (avatar != null) ball.layer = avatar.layer;
            ball.SetActive(true);
            ball.transform.position = c;
            ball.transform.localScale = Vector3.one * (2f * r);
        }

        // ---------------------------------------------------------------- binding

        void Bind()
        {
            MeasureSync();   // the job still refers to the old hands
            probeOk = false;
            DevStop();
            anim = null;
            rigs.Clear();
            bodySmr = null;
            bodyProxy = null;
            radiiText = "";
            FreeMasks();
            ClearWaveBuffer();
            if (avatar == null) return;
            anim = avatar.GetComponentInChildren<Animator>();
            if (anim == null || !anim.isHuman) { Debug.Log(Tag + "no humanoid animator on " + avatar.name); anim = null; return; }
            foreach (bool right in new[] { false, true })
            {
                HandRig h = BindHand(right);
                if (h != null) rigs.Add(h);
            }
            boundAt = Time.unscaledTime;
            boundScale = anim.transform.lossyScale;
            CountHooks();
            bodySmr = FindBody();
            Debug.Log(Tag + "bound to " + avatar.name + ": " + rigs.Count + " hand(s), " + hookMats + " dent material(s)");
            if (cfg.selfMask) BuildMasks();
            if (cfg.probeOn) wantSurface = true;
            fitPending = true;
            DevOnBind();
        }

        // Hand lengths and capsule radii are measured at the size the avatar had when it was
        // bound. If something rescales it later, measure them again at the new size. The probe
        // spot is kept on its bone, so it scales by itself.
        void CheckRescale()
        {
            Vector3 s = anim.transform.lossyScale;
            if ((s - boundScale).sqrMagnitude <= 1e-8f) return;
            boundScale = s;
            foreach (HandRig h in rigs)
            {
                Transform mid = h.fingers[2][0] ?? h.fingers[1][0];
                if (h.hand != null && mid != null) h.handLen = Vector3.Distance(h.hand.position, mid.position);
            }
            fitPending = true;
        }

        void OnApplicationQuit() { try { DevStop(); } catch { } }

        void OnDisable() { try { MeasureSync(); } catch { } }

        void OnDestroy()
        {
            MeasureStop();
            try { DevStop(); } catch { }
            try { Shader.SetGlobalVector(sid_P, Vector4.zero); } catch { }
            FreeMasks();
            WaveStop();
            if (dummyBuf != null) { dummyBuf.Release(); dummyBuf = null; }
            for (int i = 0; i < measureMeshes.Length; i++) if (measureMeshes[i] != null) { Destroy(measureMeshes[i]); measureMeshes[i] = null; }
            if (bakeMesh != null) { Destroy(bakeMesh); bakeMesh = null; }
            if (measureGo != null && (measureThread == null || !measureThread.IsAlive)) { measureGo.Close(); measureGo = null; }
            if (measureDone != null && (measureThread == null || !measureThread.IsAlive)) { measureDone.Close(); measureDone = null; }
        }

        // ---------------------------------------------------------------- own-skin masks

        class SelfMask { public SkinnedMeshRenderer smr; public ComputeBuffer buf; public int count, kids, lastKid; }
        readonly List<SelfMask> masks = new List<SelfMask>();
        GameObject masksFor;   // the avatar the masks were built for
        float[] bodyMask;
        ComputeBuffer dummyBuf;
        MaterialPropertyBlock mpb;
        float[] maskScratch;   // per-mesh weights, reused (the body gets its own array, it becomes bodyMask)
        bool[] armScratch;
        readonly List<BoneWeight> bwScratch = new List<BoneWeight>();
        readonly List<SkinnedMeshRenderer> smrScratch = new List<SkinnedMeshRenderer>();
        readonly List<MeshFilter> mfScratch = new List<MeshFilter>();

        // Per vertex: how much it belongs to a forearm or hand (from its bone weights). The
        // shader leaves those vertices alone, so a hand never dents its own skin or sleeve.
        void BuildMasks()
        {
            FreeMasks();
            masksFor = avatar;
            var roots = new List<Transform>();
            foreach (string b in new[] { "LeftLowerArm", "RightLowerArm" }) { Transform t = Bone(b); if (t != null) roots.Add(t); }
            if (roots.Count == 0) return;
            avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true, smrScratch);
            for (int si = 0; si < smrScratch.Count; si++)
            {
                SkinnedMeshRenderer smr = smrScratch[si];
                Mesh m = smr.sharedMesh;
                if (m == null) continue;
                Transform[] bones = smr.bones;
                int nb = bones.Length;
                if (armScratch == null || armScratch.Length < nb) armScratch = new bool[nb];
                else Array.Clear(armScratch, 0, nb);
                bool[] isArm = armScratch;
                bool anyArm = false;
                for (int i = 0; i < nb; i++)
                {
                    if (bones[i] == null) continue;
                    foreach (Transform r in roots) if (bones[i] == r || bones[i].IsChildOf(r)) { isArm[i] = true; anyArm = true; break; }
                }
                if (!anyArm) continue;
                int nv = m.vertexCount;
                // same values as m.boneWeights (also with more than 4 weights per vertex), read into a reused list
                bool got = false;
                if (m.isReadable) { bwScratch.Clear(); m.GetBoneWeights(bwScratch); got = bwScratch.Count == nv; }
                if (!got)
                {
                    // the weights cannot be read: rather no dents on this mesh than hands crushing themselves
                    if (nv == 0) continue;
                    float[] all = MaskScratch(nv);
                    for (int v = 0; v < nv; v++) all[v] = 1f;
                    var allBuf = new ComputeBuffer(nv, 4);
                    allBuf.SetData(all, 0, 0, nv);
                    masks.Add(new SelfMask { smr = smr, buf = allBuf, count = nv });
                    Debug.Log(Tag + smr.name + " is not readable (Read/Write is off), so nothing dents on it.");
                    continue;
                }
                bool isBody = smr == bodySmr;
                float[] w = isBody ? new float[nv] : MaskScratch(nv);
                int marked = 0;
                for (int v = 0; v < nv; v++)
                {
                    BoneWeight b = bwScratch[v];
                    float a = 0f;
                    if (b.boneIndex0 < nb && isArm[b.boneIndex0]) a += b.weight0;
                    if (b.boneIndex1 < nb && isArm[b.boneIndex1]) a += b.weight1;
                    if (b.boneIndex2 < nb && isArm[b.boneIndex2]) a += b.weight2;
                    if (b.boneIndex3 < nb && isArm[b.boneIndex3]) a += b.weight3;
                    float x = Mathf.Clamp01((a - 0.3f) / 0.4f);   // fades in between 30% and 70% arm weight
                    w[v] = x;
                    if (x > 0.5f) marked++;
                }
                if (marked == 0) continue;
                var buf = new ComputeBuffer(nv, 4);
                buf.SetData(w, 0, 0, nv);
                masks.Add(new SelfMask { smr = smr, buf = buf, count = nv });
                if (isBody) bodyMask = w;
            }
            smrScratch.Clear();
            // the scratch is only needed while building; do not keep megabytes of it around
            bwScratch.Clear(); bwScratch.Capacity = 0; maskScratch = null; armScratch = null;
            ApplyMasks();
        }

        float[] MaskScratch(int n)
        {
            if (maskScratch == null || maskScratch.Length < n) maskScratch = new float[n];
            return maskScratch;
        }

        /// <summary>Something was added under a masked mesh since last time (the suite builds new proxies when it rebinds).</summary>
        bool MasksMoved()
        {
            bool moved = false;
            foreach (SelfMask sm in masks)
            {
                if (sm.smr == null) continue;
                Transform t = sm.smr.transform;
                int n = t.childCount, last = n > 0 ? t.GetChild(n - 1).GetInstanceID() : 0;
                if (n == sm.kids && last == sm.lastKid) continue;
                sm.kids = n;
                sm.lastKid = last;
                moved = true;
            }
            return moved;
        }

        void ApplyMasks()
        {
            if (masks.Count == 0) return;
            if (mpb == null) mpb = new MaterialPropertyBlock();
            foreach (SelfMask sm in masks)
            {
                if (sm.smr == null) continue;
                SetMask(sm.smr, sm);
                // a soft-body proxy draws the same vertices in the same order
                sm.smr.GetComponentsInChildren<MeshFilter>(true, mfScratch);
                for (int i = 0; i < mfScratch.Count; i++)
                {
                    MeshFilter mf = mfScratch[i];
                    if (mf.sharedMesh == null || mf.sharedMesh.vertexCount != sm.count) continue;
                    Renderer r = mf.GetComponent<MeshRenderer>();
                    if (r != null) SetMask(r, sm);
                }
            }
            mfScratch.Clear();
        }

        void SetMask(Renderer r, SelfMask sm)
        {
            r.GetPropertyBlock(mpb);
            mpb.SetBuffer(sid_Self, sm.buf);
            mpb.SetFloat(sid_SelfCount, sm.count);
            r.SetPropertyBlock(mpb);
        }

        void FreeMasks()
        {
            foreach (SelfMask sm in masks)
            {
                try
                {
                    if (sm.smr != null) ClearMask(sm.smr);
                    if (sm.smr != null)
                    {
                        sm.smr.GetComponentsInChildren<MeshFilter>(true, mfScratch);
                        for (int i = 0; i < mfScratch.Count; i++)
                        {
                            Renderer r = mfScratch[i].GetComponent<MeshRenderer>();
                            if (r != null) ClearMask(r);
                        }
                    }
                }
                catch { }
                if (sm.buf != null) sm.buf.Release();
            }
            mfScratch.Clear();
            masks.Clear();
            bodyMask = null;
            masksFor = null;
        }

        void ClearMask(Renderer r)
        {
            if (mpb == null) mpb = new MaterialPropertyBlock();
            r.GetPropertyBlock(mpb);
            mpb.SetBuffer(sid_Self, dummyBuf);
            mpb.SetFloat(sid_SelfCount, 0f);
            r.SetPropertyBlock(mpb);
        }
    }
}
