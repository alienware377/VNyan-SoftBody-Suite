using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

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
        public const string VERSION = "v3.2.0";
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
        int sid_A, sid_B, sid_P, sid_Q, sid_Self, sid_SelfCount;
        bool loggedErr, loggedErrLate, loggedErrEnd;

        // test tools, compiled only into development builds (SoftDentDev.cs)
        partial void DevConfigPath(ref string path);
        partial void DevTick(float now);
        partial void DevBeforeCaps(float now);
        partial void DevAfterCaps(int n, float ballDepth);
        partial void DevEndOfFrame();
        partial void DevAfterMeasure();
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
            dummyBuf = new ComputeBuffer(1, 4);
            dummyBuf.SetData(new float[1]);
            Shader.SetGlobalBuffer(sid_Self, dummyBuf);
            Shader.SetGlobalFloat(sid_SelfCount, 0f);
            Shader.SetGlobalVectorArray(sid_A, capA);
            Shader.SetGlobalVectorArray(sid_B, capB);
            Shader.SetGlobalVector(sid_P, Vector4.zero);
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
                if (av != avatar) { avatar = av; Bind(); }
                else if (anim != null && rigs.Count > 0) CheckRescale();
                CountHooks();
                // Material Studio may put the dent on after binding, and outfits get switched:
                // measure on the visible mesh that has it
                if (anim != null && bodySmr != null && (!Usable(bodySmr) || (hookMats > 0 && string.IsNullOrEmpty(cfg.bodyMesh) && !HasHook(bodySmr))))
                {
                    SkinnedMeshRenderer nb = FindBody();
                    if (nb != bodySmr)
                    {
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
            Shader.SetGlobalVectorArray(sid_A, capA);
            Shader.SetGlobalVectorArray(sid_B, capB);
            Shader.SetGlobalVector(sid_P, new Vector4(cfg.soft, cfg.bulge, 1f, n));
            Shader.SetGlobalVector(sid_Q, new Vector4(cfg.reach, cfg.normalStep, cfg.blend, cfg.maxPress));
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
        SkinnedMeshRenderer FindBody()
        {
            SkinnedMeshRenderer[] all = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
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

        static bool HasHook(Renderer r)
        {
            foreach (Material m in r.sharedMaterials)
                if (m != null && m.HasProperty("_SoftDentAmount")) return true;
            return false;
        }

        // Reads the body surface that is actually drawn (a soft-body proxy if one replaced the
        // skinned mesh) into vbuf/nbuf, in the space of l2w.
        bool ReadBody(out Matrix4x4 l2w, out string source)
        {
            l2w = Matrix4x4.identity;
            source = "";
            if (bodySmr == null) bodySmr = FindBody();
            if (bodySmr == null) return false;
            if (bodyProxy == null || !bodyProxy.gameObject.activeInHierarchy) bodyProxy = null;
            if (bodyProxy == null && (bodySmr.forceRenderingOff || !bodySmr.enabled))
                foreach (MeshFilter mf in bodySmr.GetComponentsInChildren<MeshFilter>(false))
                {
                    var pr = mf.GetComponent<MeshRenderer>();
                    if (pr != null && pr.enabled && mf.sharedMesh != null && mf.sharedMesh.vertexCount > 0) { bodyProxy = mf; break; }
                }
            if (bodyProxy != null && (bodySmr.forceRenderingOff || !bodySmr.enabled))
            {
                bodyProxy.sharedMesh.GetVertices(vbuf);
                bodyProxy.sharedMesh.GetNormals(nbuf);
                l2w = bodyProxy.transform.localToWorldMatrix;
                source = bodyProxy.name;
            }
            else
            {
                if (bakeMesh == null) bakeMesh = new Mesh();
                // l2w has no scale in it, so a scaled body is baked with its scale left in the
                // vertices (BakeMesh(m, false)). BakeMesh(m, true) divides the scale out and only
                // lines up with the full localToWorldMatrix. At scale 1 the two agree, and that
                // case stays on BakeMesh(m, true).
                Vector3 ls = bodySmr.transform.lossyScale;
                bool scaled = IsScaled(ls);
                if (scaled) bodySmr.BakeMesh(bakeMesh, false);
                else bodySmr.BakeMesh(bakeMesh, true);
                bakeMesh.GetVertices(vbuf);
                bakeMesh.GetNormals(nbuf);
                l2w = Matrix4x4.TRS(bodySmr.transform.position, bodySmr.transform.rotation, Vector3.one);
                source = scaled ? bodySmr.name + " (baked, scale " + ls.ToString("F4") + ")" : bodySmr.name + " (baked)";
            }
            return vbuf.Count > 0 && nbuf.Count == vbuf.Count;
        }

        // True when some axis has a real scale other than 1. Zero and mirrored scales count as
        // unscaled and stay on BakeMesh(m, true).
        static bool IsScaled(Vector3 s)
        {
            if (s.x <= 0f || s.y <= 0f || s.z <= 0f) return false;
            return Mathf.Abs(s.x - 1f) > 1e-4f || Mathf.Abs(s.y - 1f) > 1e-4f || Mathf.Abs(s.z - 1f) > 1e-4f;
        }

        // Measures each capsule's radius from the hand's own skin: the distance from the bone
        // line to the vertices around it that face away from it.
        void FitRadii()
        {
            fitPending = false;
            if (rigs.Count == 0) return;
            Matrix4x4 w;
            string source;
            if (!ReadBody(out w, out source)) return;
            int nv = vbuf.Count;
            var wp = new Vector3[nv];
            var wn = new Vector3[nv];
            for (int i = 0; i < nv; i++) { wp[i] = w.MultiplyPoint3x4(vbuf[i]); wn[i] = w.MultiplyVector(nbuf[i]).normalized; }
            var sb = new StringBuilder();
            var near = new List<int>();
            var ds = new List<float>();
            foreach (HandRig h in rigs)
            {
                Transform mid = h.fingers[2][0] ?? h.fingers[1][0];
                Vector3 hc = Vector3.Lerp(h.hand.position, mid.position, 0.8f);
                float hr = h.handLen * 2.2f, maxR = h.handLen * 0.3f;
                near.Clear();
                for (int i = 0; i < nv; i++) if ((wp[i] - hc).sqrMagnitude < hr * hr) near.Add(i);
                sb.Append(" | " + h.name + " (hand " + (h.handLen * 100f).ToString("0.0") + " cm):");
                foreach (Seg s in h.segs)
                {
                    float guess = s.palm ? h.handLen * 0.16f : h.handLen * 0.09f;
                    s.r = guess;
                    Vector3 a, b;
                    SegEnds(h, s, out a, out b);
                    Vector3 ab = b - a;
                    float l2 = ab.sqrMagnitude;
                    ds.Clear();
                    foreach (int i in near)
                    {
                        float t = l2 > 1e-12f ? Vector3.Dot(wp[i] - a, ab) / l2 : 0f;
                        if (t < 0.2f || t > 0.8f) continue;
                        Vector3 d = wp[i] - (a + ab * t);
                        float dist = d.magnitude;
                        if (dist > maxR || dist < 1e-5f) continue;
                        if (Vector3.Dot(d / dist, wn[i]) < 0.6f) continue;   // own skin faces away from the bone
                        ds.Add(dist);
                    }
                    s.measured = ds.Count >= 8;
                    if (s.measured) { ds.Sort(); s.r = ds[(int)(ds.Count * 0.3f)] * cfg.fitScale; }
                    if (s.palm && cfg.palmRadius > 0f) s.r = cfg.palmRadius;
                    if (!s.palm && cfg.fingerRadius > 0f) s.r = cfg.fingerRadius;
                    sb.Append(" " + (s.r * 1000f).ToString("0.0") + (s.measured ? "" : "?"));
                }
            }
            radiiText = sb.ToString();
        }

        string radiiText = "";
        float measureMs, readMs;
        int measureFrame, measureVerts;
        static readonly System.Reflection.FieldInfo listItems =
            typeof(List<Vector3>).GetField("_items", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        readonly Vector3[] lab = new Vector3[Max];
        readonly float[] ll2 = new float[Max];
        readonly int[] penVert = new int[Max];
        readonly float[] cb = new float[Max * 12];   // per capsule: box min xyz, box max xyz, start xyz, axis xyz

        static Vector3[] Raw(List<Vector3> l)
        {
            var a = listItems != null ? listItems.GetValue(l) as Vector3[] : null;
            return a ?? l.ToArray();
        }

        // How deep each hand capsule sits in the (un-dented) body: drives the ring around it.
        void MeasurePress()
        {
            bool any = false;
            foreach (HandRig h in rigs) if (h.count > 0) any = true;
            if (!any) return;
            if (++measureFrame < Mathf.Max(1, cfg.measureEvery)) return;
            measureFrame = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Matrix4x4 l2w;
            string src;
            if (!ReadBody(out l2w, out src)) return;
            readMs = Mathf.Lerp(readMs, (float)sw.Elapsed.TotalMilliseconds, 0.2f);
            Matrix4x4 w2l = l2w.inverse;
            float sc = Mathf.Max(1e-6f, l2w.lossyScale.x);
            int hn = rigs.Count;
            float mpL = Mathf.Max(0.001f, cfg.maxPress) / sc;
            var mn = new Vector3[hn];
            var mx = new Vector3[hn];
            for (int k = 0; k < hn; k++)
            {
                HandRig h = rigs[k];
                mn[k] = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                mx[k] = -mn[k];
                for (int i = h.first; i < h.first + h.count; i++)
                {
                    la[i] = w2l.MultiplyPoint3x4(capA[i]);
                    lb[i] = w2l.MultiplyPoint3x4(capB[i]);
                    lr[i] = capA[i].w / sc;
                    lab[i] = lb[i] - la[i];
                    ll2[i] = lab[i].sqrMagnitude;
                    pen[i] = 0f;
                    penVert[i] = -1;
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
            Vector3[] vs = Raw(vbuf), ns = Raw(nbuf);
            int nv = vbuf.Count;
            measureVerts = nv;
            float[] mask = bodyMask != null && bodyMask.Length == nv ? bodyMask : null;
            for (int v = 0; v < nv; v++)
            {
                float px = vs[v].x, py = vs[v].y, pz = vs[v].z;
                if (mask != null && mask[v] > 0.5f) continue;   // the hand's own skin
                for (int k = 0; k < hn; k++)
                {
                    if (px < mn[k].x || px > mx[k].x || py < mn[k].y || py > mx[k].y || pz < mn[k].z || pz > mx[k].z) continue;
                    Vector3 nn = ns[v];
                    float nl = nn.magnitude;
                    if (nl < 1e-8f) continue;
                    float nx = nn.x / nl, ny = nn.y / nl, nz = nn.z / nl;
                    HandRig h = rigs[k];
                    int iEnd = h.first + h.count;
                    for (int i = h.first; i < iEnd; i++)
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
                        if (depth <= pen[i]) continue;
                        pen[i] = depth;
                        penVert[i] = v;
                    }
                }
            }
            for (int k = 0; k < hn; k++)
            {
                HandRig h = rigs[k];
                h.pen = 0f;
                for (int i = h.first; i < h.first + h.count; i++)
                {
                    Seg s = slotSeg[i];
                    if (s == null) continue;
                    s.pd = Mathf.Lerp(s.pd, pen[i] * sc, 0.5f);
                    h.pen = Mathf.Max(h.pen, pen[i] * sc);
                    if (penVert[i] >= 0 && pen[i] * sc >= h.pen)
                    {
                        h.penPos = l2w.MultiplyPoint3x4(vs[penVert[i]]);
                        h.penNrm = l2w.MultiplyVector(ns[penVert[i]]).normalized;
                    }
                }
            }
            DevAfterMeasure();
            measureMs = Mathf.Lerp(measureMs, (float)sw.Elapsed.TotalMilliseconds, 0.2f);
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
            string source;
            if (!ReadBody(out w, out source)) { probeNote = "no body mesh"; return; }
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

        void OnDestroy()
        {
            try { DevStop(); } catch { }
            try { Shader.SetGlobalVector(sid_P, Vector4.zero); } catch { }
            FreeMasks();
            WaveStop();
            if (dummyBuf != null) { dummyBuf.Release(); dummyBuf = null; }
        }

        // ---------------------------------------------------------------- own-skin masks

        class SelfMask { public SkinnedMeshRenderer smr; public ComputeBuffer buf; public int count, kids, lastKid; }
        readonly List<SelfMask> masks = new List<SelfMask>();
        GameObject masksFor;   // the avatar the masks were built for
        float[] bodyMask;
        ComputeBuffer dummyBuf;
        MaterialPropertyBlock mpb;

        // Per vertex: how much it belongs to a forearm or hand (from its bone weights). The
        // shader leaves those vertices alone, so a hand never dents its own skin or sleeve.
        void BuildMasks()
        {
            FreeMasks();
            masksFor = avatar;
            var roots = new List<Transform>();
            foreach (string b in new[] { "LeftLowerArm", "RightLowerArm" }) { Transform t = Bone(b); if (t != null) roots.Add(t); }
            if (roots.Count == 0) return;
            foreach (SkinnedMeshRenderer smr in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                Mesh m = smr.sharedMesh;
                if (m == null) continue;
                Transform[] bones = smr.bones;
                var isArm = new bool[bones.Length];
                bool anyArm = false;
                for (int i = 0; i < bones.Length; i++)
                {
                    if (bones[i] == null) continue;
                    foreach (Transform r in roots) if (bones[i] == r || bones[i].IsChildOf(r)) { isArm[i] = true; anyArm = true; break; }
                }
                if (!anyArm) continue;
                BoneWeight[] bw = m.isReadable ? m.boneWeights : null;
                if (bw == null || bw.Length != m.vertexCount)
                {
                    // the weights cannot be read: rather no dents on this mesh than hands crushing themselves
                    if (m.vertexCount == 0) continue;
                    var all = new float[m.vertexCount];
                    for (int v = 0; v < all.Length; v++) all[v] = 1f;
                    var allBuf = new ComputeBuffer(all.Length, 4);
                    allBuf.SetData(all);
                    masks.Add(new SelfMask { smr = smr, buf = allBuf, count = all.Length });
                    Debug.Log(Tag + smr.name + " is not readable (Read/Write is off), so nothing dents on it.");
                    continue;
                }
                var w = new float[bw.Length];
                int marked = 0;
                for (int v = 0; v < bw.Length; v++)
                {
                    BoneWeight b = bw[v];
                    float a = 0f;
                    if (b.boneIndex0 < isArm.Length && isArm[b.boneIndex0]) a += b.weight0;
                    if (b.boneIndex1 < isArm.Length && isArm[b.boneIndex1]) a += b.weight1;
                    if (b.boneIndex2 < isArm.Length && isArm[b.boneIndex2]) a += b.weight2;
                    if (b.boneIndex3 < isArm.Length && isArm[b.boneIndex3]) a += b.weight3;
                    w[v] = Mathf.Clamp01((a - 0.3f) / 0.4f);   // fades in between 30% and 70% arm weight
                    if (w[v] > 0.5f) marked++;
                }
                if (marked == 0) continue;
                var buf = new ComputeBuffer(w.Length, 4);
                buf.SetData(w);
                masks.Add(new SelfMask { smr = smr, buf = buf, count = w.Length });
                if (smr == bodySmr) bodyMask = w;
            }
            ApplyMasks();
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
                foreach (MeshFilter mf in sm.smr.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.sharedMesh == null || mf.sharedMesh.vertexCount != sm.count) continue;
                    Renderer r = mf.GetComponent<MeshRenderer>();
                    if (r != null) SetMask(r, sm);
                }
            }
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
                        foreach (MeshFilter mf in sm.smr.GetComponentsInChildren<MeshFilter>(true))
                        {
                            Renderer r = mf.GetComponent<MeshRenderer>();
                            if (r != null) ClearMask(r);
                        }
                }
                catch { }
                if (sm.buf != null) sm.buf.Release();
            }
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
