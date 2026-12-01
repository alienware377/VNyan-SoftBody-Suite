using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SoftBodySuite
{
    // The three stages live in their own sub-namespaces so their internals could stay
    // untouched; these names are how the rest of this file talks to them.
    using WobbleProxy = SoftBodySuite.Wobble.MeshProxy;
    using JelloProxy = SoftBodySuite.Jello.MeshProxy;
    using MeshProxy = SoftBodySuite.Squish.MeshProxy;
    using FieldProxy = SoftBodySuite.Field.FieldProxy;
    using SquishSim = SoftBodySuite.Squish.SquishSim;
    using SquishMesh = SoftBodySuite.SuiteMesh;
    using SquishConfig = SoftBodySuite.SuiteConfig;
    using SquishSettings = SoftBodySuite.SuiteSettings;

    // Soft Body Studio: wobble, jell-o and squish in one plugin, with the clothes
    // fitted once at the very end instead of twice in the middle.
    // Runs LAST in LateUpdate (order 20000) so the bake sees the final pose of the
    // frame: tracking, Pose Studio, bone physics and everything else.
    [DefaultExecutionOrder(20700)]   // FINAL stage: runs after SoftBody (20500) and Jello (20600)
    public partial class SquishPlugin : MonoBehaviour, VNyanInterface.IButtonClickedHandler
    {
        const string BUTTON_NAME = "Soft Body Suite";
        // Every file path the plugin uses, in one place. ConfigMigrate is passed these
        // rather than repeating the literals. The classic suite (v2) had the write
        // path and the read path hardcoded separately in two files.
        public const string CONFIG_FILE       = "softfleshfield.json";
        public const string PRESET_FILE       = "softfleshfield.presets.json";
        public const string MIGRATE_LOG       = "softfleshfield.migration.log";
        public const string UPSTREAM_CONFIG   = "softbodysuite.json";
        public const string UPSTREAM_PRESETS  = "softbodysuite.presets.json";
        // 1 = the three old studio plugins, 2 = the merged suite, 3 = Soft Body Suite 3 (adds the
        // per-region `field` block and the `field` stage settings). SuiteSettings.version
        // has been written since v2; ConfigMigrate stamps this on every config it upgrades.
        public const int    CONFIG_VERSION    = 3;
        // The release this build is, and where its releases live: the update check compares
        // the two and shows an "Update vX" button in the window header when GitHub has newer.
        public const string VERSION           = "v3.2.0";
        public const string REPO              = "alienware377/VNyan-SoftBody-Suite";

        public GameObject windowPrefab;
        // GPU probe: assigned by SuiteBuild, so it travels inside the .vnobj as a
        // dependency of this prefab. If it arrives non-null and runs, the field can move
        // to the GPU; if not, it cannot, and nothing else in the suite changes.
        public ComputeShader gpuProbe;

        GameObject window;
        Text statusLabel;
        readonly Dictionary<string, Slider> sliders = new Dictionary<string, Slider>();
        readonly Dictionary<string, InputField> valueInputs = new Dictionary<string, InputField>();
        Dropdown meshDropdown, regionDropdown, groupDropdown, colliderDropdown, refBoneDropdown, colMeshDropdown, colBoneDropdown;
        InputField regionNameInput, refBoneInput, colBoneInput, colRadiusInput;
        List<string> refBoneOptions = new List<string>();
        Toggle enabledToggle, regionEnabledToggle, paintToggle, overlayToggle, gravityPoseToggle;
        Toggle clipGuardToggle;
        bool suppress;

        SquishConfig config = new SquishConfig();
        string savePath, configPath;

        GameObject boundAvatar;
        Animator boundAnimator;
        readonly List<MeshProxy> proxies = new List<MeshProxy>();

        MeshProxy selProxy;
        SquishMesh selMesh;
        SuiteRegion selRegion;

        bool paintMode;
        int paintBrushMode;          // 0 add, 1 subtract
        float brushRadius = 0.05f, brushStrength = 0.35f;
        float overlayOpacityVal = 0.75f;   // what the Overlay opacity slider shows; new proxies are given it
        bool loadFailed;                   // the last config read hit an unreadable file
        bool groupChildren = true;   // vertex-group select includes descendant bones
        bool stroking;               // LMB stroke in progress (one undo step per stroke)

        // ----- undo/redo (weight edits: strokes, group select, blur, clear) -----
        class WeightSnapshot
        {
            public SuiteRegion region;
            public int[] idx; public float[] w;
            public static WeightSnapshot Of(SuiteRegion r)
            {
                WeightSnapshot s = new WeightSnapshot();
                s.region = r; s.idx = r.vertIndex.ToArray(); s.w = r.weight.ToArray();
                return s;
            }
            public void Restore()
            {
                region.vertIndex.Clear(); region.vertIndex.AddRange(idx);
                region.weight.Clear(); region.weight.AddRange(w);
            }
        }
        readonly List<WeightSnapshot> undoStack = new List<WeightSnapshot>();
        readonly List<WeightSnapshot> redoStack = new List<WeightSnapshot>();
        const int UNDO_CAP = 40;

        float lastWeightEditT;

        void PushUndo(SuiteRegion r)
        {
            if (r == null) return;
            lastWeightEditT = Time.realtimeSinceStartup;
            undoStack.Add(WeightSnapshot.Of(r));
            if (undoStack.Count > UNDO_CAP) undoStack.RemoveAt(0);
            redoStack.Clear();
        }

        // a snapshot is only valid while its region object is still in the live config
        bool RegionLive(SuiteRegion r)
        {
            if (r == null || config == null || config.meshes == null) return false;
            for (int m = 0; m < config.meshes.Count; m++)
                if (config.meshes[m].regions != null && config.meshes[m].regions.Contains(r)) return true;
            return false;
        }


        // ----- parameter undo (slider / toggle edits) -----
        // Weight history alone left the buttons useless in the studios that don't paint,
        // so every parameter edit is recorded too. Repeated changes to the SAME control
        // within a moment coalesce into one step, so dragging a slider is one undo.
        class ParamSnap
        {
            public SuiteRegion region;
            public Dictionary<string, float> regF = new Dictionary<string, float>();
            public Dictionary<string, bool> regB = new Dictionary<string, bool>();
            public Dictionary<string, object> deep = new Dictionary<string, object>();   // every settings value, by path (cloth.follow.range ...)
            public List<ClothGarment> garments;                                          // the garment list choices
            public string key; public float time;
            public string blocks;   // the region's four stage blocks (JSON): GrabFields only saw its top level
        }
        readonly List<ParamSnap> pUndo = new List<ParamSnap>();
        readonly List<ParamSnap> pRedo = new List<ParamSnap>();

        static void GrabFields(object o, Dictionary<string, float> fs, Dictionary<string, bool> bs)
        {
            if (o == null) return;
            System.Reflection.FieldInfo[] fi = o.GetType().GetFields();
            for (int i = 0; i < fi.Length; i++)
            {
                if (fi[i].FieldType == typeof(float)) fs[fi[i].Name] = (float)fi[i].GetValue(o);
                else if (fi[i].FieldType == typeof(bool)) bs[fi[i].Name] = (bool)fi[i].GetValue(o);
            }
        }
        static void PutFields(object o, Dictionary<string, float> fs, Dictionary<string, bool> bs)
        {
            if (o == null) return;
            System.Reflection.FieldInfo[] fi = o.GetType().GetFields();
            for (int i = 0; i < fi.Length; i++)
            {
                float fv; bool bv;
                if (fi[i].FieldType == typeof(float) && fs.TryGetValue(fi[i].Name, out fv)) fi[i].SetValue(o, fv);
                else if (fi[i].FieldType == typeof(bool) && bs.TryGetValue(fi[i].Name, out bv)) fi[i].SetValue(o, bv);
            }
        }

        // every plain value in the settings tree, keyed by its path. The old snapshot only saw the
        // top level, so a Clothes or Jell-o slider left nothing to go back to.
        static void GrabDeep(object o, string path, Dictionary<string, object> into)
        {
            if (o == null) return;
            System.Reflection.FieldInfo[] fi = o.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            for (int i = 0; i < fi.Length; i++)
            {
                Type ft = fi[i].FieldType;
                string p = path.Length == 0 ? fi[i].Name : path + "." + fi[i].Name;
                if (ft == typeof(float) || ft == typeof(bool) || ft == typeof(int) || ft.IsEnum) into[p] = fi[i].GetValue(o);
                else if (ft.IsClass && ft != typeof(string) && !ft.IsGenericType && !ft.IsArray) GrabDeep(fi[i].GetValue(o), p, into);
            }
        }

        // writes the snapshot back; `changed` lists the paths whose value was different
        static void PutDeep(object o, string path, Dictionary<string, object> from, List<string> changed)
        {
            if (o == null) return;
            System.Reflection.FieldInfo[] fi = o.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            for (int i = 0; i < fi.Length; i++)
            {
                Type ft = fi[i].FieldType;
                string p = path.Length == 0 ? fi[i].Name : path + "." + fi[i].Name;
                object v;
                if (ft == typeof(float) || ft == typeof(bool) || ft == typeof(int) || ft.IsEnum)
                {
                    if (from.TryGetValue(p, out v) && !object.Equals(v, fi[i].GetValue(o))) { fi[i].SetValue(o, v); changed.Add(p); }
                }
                else if (ft.IsClass && ft != typeof(string) && !ft.IsGenericType && !ft.IsArray) PutDeep(fi[i].GetValue(o), p, from, changed);
            }
        }

        static List<ClothGarment> CopyGarments(List<ClothGarment> src)
        {
            List<ClothGarment> l = new List<ClothGarment>();
            if (src != null)
                for (int i = 0; i < src.Count; i++)
                    if (src[i] != null) { ClothGarment g = new ClothGarment(); g.mesh = src[i].mesh; g.mode = src[i].mode; l.Add(g); }
            return l;
        }

        ParamSnap CaptureParams(string key)
        {
            ParamSnap s = new ParamSnap();
            s.key = key; s.time = Time.realtimeSinceStartup; s.region = selRegion;
            GrabFields(selRegion, s.regF, s.regB);
            GrabDeep(config != null ? config.settings : null, "", s.deep);
            if (config != null && config.settings != null) s.garments = CopyGarments(config.settings.cloth.garments);
            s.blocks = BlocksJson(selRegion);
            return s;
        }

        public void PushParamUndo(string key)
        {
            if (suppress || config == null) return;
            // same control, still mid-interaction -> keep the FIRST value of the drag
            if (pUndo.Count > 0)
            {
                ParamSnap top = pUndo[pUndo.Count - 1];
                if (top.key == key && top.region == selRegion &&
                    Time.realtimeSinceStartup - top.time < 0.7f)
                { top.time = Time.realtimeSinceStartup; return; }
            }
            pUndo.Add(CaptureParams(key));
            if (pUndo.Count > UNDO_CAP) pUndo.RemoveAt(0);
            pRedo.Clear();
        }

        void ApplyParams(ParamSnap s)
        {
            // Rebind only when something read at bind time changed: rebinding rebuilds every cage,
            // which leaves the field inert for seconds, and most sliders never need it.
            SuiteSettings cur = config != null ? config.settings : null;
            List<string> changed = new List<string>();
            PutDeep(cur, "", s.deep, changed);
            bool rebind = false, fieldCage = false;
            for (int i = 0; i < changed.Count; i++)
            {
                string p = changed[i];
                if (p == "jiggleStrength" || p == "jiggleSettle") continue;   // read every frame
                if (p.IndexOf('.') < 0 || p == "jello.useRemesh" || p == "jello.cagePieces" || p == "field.cagePieces") rebind = true;
                else if (p == "field.remeshSize" || p == "field.remeshPasses") fieldCage = true;
            }
            if (cur != null && s.garments != null)
            {
                cur.cloth.garments = CopyGarments(s.garments);
                JelloProxy.NudgeFollow(null);
            }
            if (s.region != null && RegionLive(s.region))
            {
                PutFields(s.region, s.regF, s.regB);
                if (!string.IsNullOrEmpty(s.blocks)) RestoreBlocks(s.region, s.blocks);
                s.region.Sync();
            }
            PushRegionToUI();
            PushSettingsToUI();
            RefreshSectionTicks();
            if (rebind) Rebind();
            else if (fieldCage) QueueFieldCageRebuild();
            SaveConfig();
        }

        void DoUndo()
        {
            // drop snapshots orphaned by a config reload (their regions no longer exist)
            while (undoStack.Count > 0 && !RegionLive(undoStack[undoStack.Count - 1].region))
                undoStack.RemoveAt(undoStack.Count - 1);
            if (pUndo.Count > 0 && (undoStack.Count == 0 ||
                pUndo[pUndo.Count - 1].time >= lastWeightEditT))
            {
                ParamSnap ps = pUndo[pUndo.Count - 1]; pUndo.RemoveAt(pUndo.Count - 1);
                ParamSnap cur = CaptureParams(ps.key); cur.region = ps.region;
                pRedo.Add(cur);
                ApplyParams(ps);
                SetStatus("undo: " + ps.key + " (" + (undoStack.Count + pUndo.Count) + " left)");
                return;
            }
            if (undoStack.Count == 0) { SetStatus("nothing to undo"); return; }
            WeightSnapshot s = undoStack[undoStack.Count - 1]; undoStack.RemoveAt(undoStack.Count - 1);
            redoStack.Add(WeightSnapshot.Of(s.region));
            s.Restore();
            AfterWeightEdit(s.region);
            SetStatus("undo (" + undoStack.Count + " left)");
        }

        void DoRedo()
        {
            while (redoStack.Count > 0 && !RegionLive(redoStack[redoStack.Count - 1].region))
                redoStack.RemoveAt(redoStack.Count - 1);
            if (pRedo.Count > 0)
            {
                ParamSnap ps = pRedo[pRedo.Count - 1]; pRedo.RemoveAt(pRedo.Count - 1);
                ParamSnap cur = CaptureParams(ps.key); cur.region = ps.region;
                pUndo.Add(cur);
                ApplyParams(ps);
                SetStatus("redo: " + ps.key);
                return;
            }
            if (redoStack.Count == 0) { SetStatus("nothing to redo"); return; }
            WeightSnapshot s = redoStack[redoStack.Count - 1]; redoStack.RemoveAt(redoStack.Count - 1);
            undoStack.Add(WeightSnapshot.Of(s.region));
            s.Restore();
            AfterWeightEdit(s.region);
            SetStatus("redo");
        }

        void AfterWeightEdit(SuiteRegion r)
        {
            if (r != null) r.Sync();   // a group pick hands the region a new bone list
            if (selProxy != null)
            {
                selProxy.RebuildSims(boundAvatar, boundAnimator);
                if (selProxy.overlayOn) selProxy.RefreshOverlayColors(selRegion);
                QueueStageRebuild(selProxy);
            }
            SaveConfig();   // regions are the source of truth for Wobble Studio's mirror: keep the file fresh
        }

        void Update()
        {
            // the heading lights follow the sliders while the window is open
            if (window != null && window.activeInHierarchy && (lightT += Time.unscaledDeltaTime) > 0.2f) { lightT = 0f; RefreshSectionTicks(); }
            // tooltip auto-close: 5 s after the cursor leaves the bubble
            if (tipBubble != null)
            {
                RectTransform brt = (RectTransform)tipBubble.transform;
                Canvas cv2 = tipBubble.GetComponentInParent<Canvas>();
                Camera cam2 = cv2 != null && cv2.renderMode != RenderMode.ScreenSpaceOverlay ? cv2.worldCamera : null;
                bool over = RectTransformUtility.RectangleContainsScreenPoint(brt, Input.mousePosition, cam2);
                tipIdleT = over ? 0f : tipIdleT + Time.deltaTime;
                if (tipIdleT > 5f) { Destroy(tipBubble); tipBubble = null; tipOwner = null; }
            }

            // F10: collider visualisation + perf/build info (troubleshooting)
            if (Input.GetKeyDown(KeyCode.F10))
            {
                MeshProxy.debugDraw = !MeshProxy.debugDraw;
                Debug.Log("[Squish] collider debug " + (MeshProxy.debugDraw ? "ON" : "OFF"));
                if (MeshProxy.debugDraw)
                    for (int i = 0; i < proxies.Count; i++)
                        if (proxies[i] != null && proxies[i].Alive) proxies[i].LogColliderInfo();
                FieldProxy.debugDraw = MeshProxy.debugDraw;
                SoftBodySuite.Jello.MeshProxy.followDiag = MeshProxy.debugDraw || FollowDiagFileOn();   // the follow logger rides the collider view
                if (FieldProxy.debugDraw)
                    for (int i = 0; i < fldProxies.Count; i++)
                        if (fldProxies[i] != null && fldProxies[i].Alive) fldProxies[i].LogFieldInfo();
            }

            // F9: pass-through identity check. With no source active this must report a maxDelta
            // of exactly 0 every frame at Field Mix 0 AND at 1: the publish path is a
            // memcpy, so there is no epsilon here and anything non-zero is a real bug.
            if (Input.GetKeyDown(KeyCode.F9))
            {
                SoftBodySuite.Field.FieldDiag.identityWatch = !SoftBodySuite.Field.FieldDiag.identityWatch;
                Debug.Log("[SfxField] identity watch " +
                          (SoftBodySuite.Field.FieldDiag.identityWatch ? "ON" : "OFF"));
                for (int i = 0; i < fldProxies.Count; i++)
                {
                    if (fldProxies[i] == null || !fldProxies[i].Alive) continue;
                    float md;
                    bool ok = fldProxies[i].VerifyIdentityNow(out md);
                    Debug.Log("[SfxField]   identity now: " + (ok ? "BIT-IDENTICAL" : "DIFFERS")
                              + " maxDelta=" + md.ToString("R"));
                }
            }

            // F11: dump displaced/rest mesh + solver fields for offline analysis
            if (Input.GetKeyDown(KeyCode.F11))
            {
                for (int i = 0; i < proxies.Count; i++)
                    if (proxies[i] != null && proxies[i].Alive) proxies[i].DumpDebug();
                for (int i = 0; i < fldProxies.Count; i++)
                    if (fldProxies[i] != null && fldProxies[i].Alive) fldProxies[i].DumpDebug();
            }

            // Ctrl+Z / Ctrl+Shift+Z while the window is open
            if (window == null || !window.activeSelf) return;
            CageWatch();
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (ctrl && Input.GetKeyDown(KeyCode.Z))
            {
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                if (shift) DoRedo(); else DoUndo();
            }
        }

        // ==================== lifecycle ====================
        void RunGpuProbe()
        {
            try
            {
                if (!SystemInfo.supportsComputeShaders)
                { Debug.Log("[GPU] probe: this device reports NO compute shader support (" + SystemInfo.graphicsDeviceName + ")"); return; }
                if (gpuProbe == null)
                { Debug.Log("[GPU] probe: the compute shader did NOT arrive in the bundle (field is null)"); return; }
                int k = gpuProbe.FindKernel("Probe");
                const int N = 4096;
                float[] data = new float[N];
                for (int i = 0; i < N; i++) data[i] = i * 0.5f;
                ComputeBuffer buf = new ComputeBuffer(N, 4);
                buf.SetData(data);
                gpuProbe.SetBuffer(k, "Data", buf);
                gpuProbe.SetInt("Count", N);
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                gpuProbe.Dispatch(k, (N + 63) / 64, 1, 1);
                float[] back = new float[N];
                buf.GetData(back);
                float ms = (float)sw.Elapsed.TotalMilliseconds;
                buf.Release();
                int bad = 0;
                for (int i = 0; i < N; i++) if (Mathf.Abs(back[i] - (i * 0.5f * 2f + i)) > 1e-3f) bad++;
                Debug.Log("[GPU] probe: " + (bad == 0 ? "PASS" : ("FAIL, " + bad + " wrong values"))
                    + ", kernel ran on " + SystemInfo.graphicsDeviceName + " (" + SystemInfo.graphicsDeviceType
                    + "), dispatch + readback " + ms.ToString("0.00") + " ms");
            }
            catch (Exception e) { Debug.Log("[GPU] probe: threw " + e.GetType().Name + ": " + e.Message); }
        }

        void Awake()
        {
            RunGpuProbe();
            // the clothes logger can also be switched on with no clicking: drop an empty
            // file called softfleshfield.followdiag.on next to the settings
            if (FollowDiagFileOn())
            {
                SoftBodySuite.Jello.MeshProxy.followDiag = true;
                Debug.Log("[SfxField] follow logger ON (softfleshfield.followdiag.on exists)");
            }
            try { VNyanInterface.VNyanInterface.VNyanUI.registerPluginButton(BUTTON_NAME, this); }
            catch (Exception e) { Debug.LogWarning("[Squish] registerPluginButton failed: " + e.Message); }
            savePath = Path.Combine(Application.persistentDataPath, CONFIG_FILE);
            LoadConfig();
            SetupWindow();
            // one GitHub release check per start (cached for 6 h, quiet when offline); it runs
            // on this plugin object, so it does not wait for the window to be opened
            if (windowRt != null)
                PluginChrome.CheckForUpdate(this, windowRt, REPO, VERSION, "[SfxField] ", null, badgeInset, OnUpdateBadge);
            Debug.Log("[Squish] initialized. Config: " + configPath);
        }

        public void pluginButtonClicked()
        {
            if (window == null) return;
            bool show = !window.activeSelf;
            window.SetActive(show);
            if (show) { window.transform.SetAsLastSibling(); RefreshMeshList(); }
        }

        void EnsureAvatar()
        {
            GameObject av = null;
            try { av = (GameObject)VNyanInterface.VNyanInterface.VNyanAvatar.getAvatarObject(); }
            catch { }
            if (av == null)
            {
                if (boundAvatar != null) { DetachAll(); boundAvatar = null; }
                return;
            }
            if (ReferenceEquals(av, boundAvatar)) return;
            boundAvatar = av;
            boundAnimator = av.GetComponentInChildren<Animator>();
            AutoLoadPresetFor(av);   // per-model tuning, before anything binds
            { string fz, ex, hw; PresetStore.Identify(av, out fz, out ex, out hw);
              Debug.Log("[SoftBody] avatar identified as '" + ex + "' (" + hw + ", key '" + fz + "')"); }
            Rebind();
            RefreshGarmentUi();   // the list is built from this avatar's meshes
            Debug.Log("[Squish] bound to avatar '" + av.name + "'");
        }

        // one entry per configured mesh, index-aligned with `proxies` (the squish stage)
        readonly List<WobbleProxy> wobProxies = new List<WobbleProxy>();
        readonly List<JelloProxy> jelProxies = new List<JelloProxy>();
        readonly List<FieldProxy> fldProxies = new List<FieldProxy>();
        int lastStageFlags = -1;
        bool guardWarned;

        // ---------- presets ----------
        // One preset now carries the whole look: all three stages' numbers, the paint and
        // the clothes settings, because they all live in one config.
        PresetFile presets;
        string presetPath;
        Dropdown presetDropdown;
        InputField presetNameInput;
        Toggle presetAutoToggle;
        string lastAutoKey = "~none~";

        void EnsurePresets()
        {
            if (presets != null) return;
            presetPath = Path.Combine(Application.persistentDataPath, PRESET_FILE);
            // One-shot import of the classic suite's presets. Copy, never move: going
            // back to Soft Body Suite must stay possible, so its file is never touched.
            if (!File.Exists(presetPath))
            {
                string upPresets = Path.Combine(Application.persistentDataPath, UPSTREAM_PRESETS);
                if (File.Exists(upPresets))
                {
                    try
                    {
                        File.Copy(upPresets, presetPath, false);
                        Debug.Log("[SfxField] imported presets from " + UPSTREAM_PRESETS
                                  + " (the original is untouched)");
                    }
                    catch (Exception e)
                    { Debug.LogWarning("[SfxField] preset import failed: " + e.Message); }
                }
            }
            presets = PresetStore.Load(presetPath);
        }

        List<string> PresetNames()
        {
            EnsurePresets();
            List<string> names = new List<string>(presets.presets.Keys);
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        void RefreshPresetList() { RefreshPresetList(SelectedPresetName()); }

        // keep: the preset to leave selected (callers that rename or delete pass the name
        // they captured BEFORE changing the list, since the index shifts underneath it)
        void RefreshPresetList(string keep)
        {
            if (presetDropdown == null) return;
            List<string> names = PresetNames();
            if (names.Count == 0) names.Add("(no presets)");
            suppress = true;
            presetDropdown.ClearOptions();
            presetDropdown.AddOptions(names);
            int keepAt = string.IsNullOrEmpty(keep) ? -1 : names.IndexOf(keep);
            presetDropdown.value = keepAt >= 0 ? keepAt : 0;
            presetDropdown.RefreshShownValue();
            if (presetAutoToggle != null) presetAutoToggle.isOn = presets.autoLoad;
            suppress = false;
            RebuildPresetMgr();
            RebuildRuleMgr();
        }

        string SelectedPresetName()
        {
            if (presetDropdown == null) return null;
            List<string> names = PresetNames();
            int v = presetDropdown.value;
            return (v >= 0 && v < names.Count) ? names[v] : null;
        }

        void OnPresetSave()
        {
            EnsurePresets();
            string name = presetNameInput != null ? presetNameInput.text.Trim() : "";
            if (name.Length == 0) name = SelectedPresetName();
            if (string.IsNullOrEmpty(name)) { SetStatus("type a preset name first"); return; }
            presets.presets[name] = PresetStore.Clone(config);
            if (!PresetStore.Save(presetPath, presets)) { SetStatus("could not write the preset file, '" + name + "' is not saved"); return; }
            RefreshPresetList(name);
            SetStatus("preset '" + name + "' saved");
        }

        void ApplyPreset(SquishConfig src, string label)
        {
            // A preset written before v3 carries NO field data at all, so cloning it
            // silently resets the whole field stage to its defaults: stage off (see
            // FieldStageSettings's constructor), every region's sfxMix back to 0, and the
            // cage's own remeshSize back to the factory 0.008. It also stamps the config back
            // to version 2. Preset auto-load fires on every model change, so in practice
            // the field could never stay on, and from the outside that looks exactly like
            // "the new code does nothing". A preset that cannot describe the stage must not
            // be allowed to erase it.
            //
            // Keeping settings.field WHOLE is also what keeps the cage tuning: remeshSize,
            // remeshPasses, projAvg and proxySmooth all live inside that object, and moving
            // the cage edge back to 0.008 invalidates every footprint number tuned against
            // the real edge.
            bool srcHasField = src != null && src.settings != null
                               && src.settings.version >= CONFIG_VERSION;
            FieldStageSettings keepStage = null;
            Dictionary<string, FieldRegion> keepRegions = null;
            if (!srcHasField && config != null && config.settings != null)
            {
                keepStage = config.settings.field;
                keepRegions = new Dictionary<string, FieldRegion>();
                if (config.meshes != null)
                    for (int m = 0; m < config.meshes.Count; m++)
                    {
                        SquishMesh sm = config.meshes[m];
                        if (sm == null || sm.regions == null) continue;
                        for (int r = 0; r < sm.regions.Count; r++)
                        {
                            SuiteRegion reg = sm.regions[r];
                            if (reg == null || reg.field == null) continue;
                            keepRegions[sm.mesh + "/" + reg.name] = reg.field;
                        }
                    }
            }

            config = PresetStore.Clone(src);
            pUndo.Clear(); pRedo.Clear();   // their regions and settings belonged to the config that was just replaced

            // BEFORE Sync(): a kept FieldRegion still points at the OLD region's paint
            // arrays, and Sync is what re-wires every stage block to the region it now
            // hangs off. Restoring after it would leave the field solving last avatar's
            // vertices.
            if (keepStage != null && config.settings != null)
            {
                config.settings.field = keepStage;
                config.settings.version = CONFIG_VERSION;
                int restored = 0;
                if (config.meshes != null)
                    for (int m = 0; m < config.meshes.Count; m++)
                    {
                        SquishMesh sm = config.meshes[m];
                        if (sm == null || sm.regions == null) continue;
                        for (int r = 0; r < sm.regions.Count; r++)
                        {
                            SuiteRegion reg = sm.regions[r];
                            if (reg == null) continue;
                            FieldRegion had;
                            if (keepRegions.TryGetValue(sm.mesh + "/" + reg.name, out had) && had != null)
                            { reg.field = had; restored++; }
                        }
                    }
                Debug.Log("[SfxField] preset '" + label + "' predates the field stage; kept the"
                          + " current settings (stage + " + restored.ToString() + " region block(s))"
                          + " instead of resetting them.");
            }

            // Clone round-trips through JSON, so every [JsonIgnore] paint pointer on every
            // stage block (FieldRegion included) comes back null. Rebind runs before
            // SaveConfig's own Sync(), so it has to happen here or the stages attach to a
            // region with no paint, no colliders and no refBone, silently.
            config.Sync();
            Rebind();
            RefreshMeshList();
            PushRegionToUI();
            PushSettingsToUI();      // global sliders/toggles showed the OLD preset's values
            RefreshSectionTicks();   // and so did the stage on/off ticks
            SaveConfig();
            SetStatus("preset '" + label + "' applied");
        }

        void OnPresetLoad()
        {
            EnsurePresets();
            string name = SelectedPresetName();
            SquishConfig src;
            if (string.IsNullOrEmpty(name) || !presets.presets.TryGetValue(name, out src))
            { SetStatus("no preset selected"); return; }
            ApplyPreset(src, name);
        }

        void OnPresetDelete()
        {
            EnsurePresets();
            string name = SelectedPresetName();
            if (string.IsNullOrEmpty(name) || !presets.presets.ContainsKey(name)) { SetStatus("no preset selected"); return; }
            presets.presets.Remove(name);
            for (int i = presets.rules.Count - 1; i >= 0; i--)
                if (presets.rules[i] != null && presets.rules[i].preset == name) presets.rules.RemoveAt(i);
            PresetStore.Save(presetPath, presets);
            RefreshPresetList();
            SetStatus("preset '" + name + "' deleted");
        }

        // Bind the selected preset to whatever avatar is loaded right now.
        void OnPresetBindAvatar()
        {
            EnsurePresets();
            string name = SelectedPresetName();
            if (string.IsNullOrEmpty(name) || !presets.presets.ContainsKey(name)) { SetStatus("save/select a preset first"); return; }
            if (boundAvatar == null) { SetStatus("load an avatar first"); return; }

            string fuzzy, exact, how;
            PresetStore.Identify(boundAvatar, out fuzzy, out exact, out how);
            PresetRule r = new PresetRule();
            r.preset = name;
            if (PresetStore.NameIsUsable(fuzzy)) { r.key = fuzzy; r.fuzzy = true; r.note = "matched by " + how; }
            else
            {
                // nothing deterministic in the name OR the model info: pin to this exact
                // avatar rather than fuzzy-matching a bare number against every model
                r.key = exact; r.fuzzy = false; r.note = "this model only (no usable name/model info)";
            }
            for (int i = presets.rules.Count - 1; i >= 0; i--)
                if (presets.rules[i] != null && presets.rules[i].key == r.key && presets.rules[i].fuzzy == r.fuzzy)
                    presets.rules.RemoveAt(i);
            presets.rules.Add(r);
            PresetStore.Save(presetPath, presets);
            pendingRuleDelete = null;
            RebuildRuleMgr();   // an open rules window would otherwise edit rules that are gone
            lastAutoKey = exact;   // don't immediately re-apply over what the user has now
            SetStatus(r.fuzzy
                ? "'" + name + "' will auto-load for models named like '" + r.key + "'"
                : "'" + name + "' will auto-load for THIS model only (" + r.note + ")");
        }

        // Called when the bound avatar changes.
        void AutoLoadPresetFor(GameObject avatar)
        {
            EnsurePresets();
            if (!presets.autoLoad || avatar == null || presets.rules.Count == 0) return;
            string fuzzy, exact, how;
            PresetStore.Identify(avatar, out fuzzy, out exact, out how);
            if (exact == lastAutoKey) return;             // already handled this avatar
            lastAutoKey = exact;
            for (int i = 0; i < presets.rules.Count; i++)
            {
                PresetRule r = presets.rules[i];
                if (!PresetStore.Matches(r, fuzzy, exact)) continue;
                SquishConfig src;
                if (!presets.presets.TryGetValue(r.preset, out src)) continue;
                ApplyPreset(src, r.preset);
                Debug.Log("[SoftBody] auto-loaded preset '" + r.preset + "' for '" + exact
                    + "' (" + (r.fuzzy ? "fuzzy '" + r.key + "' via " + how : "exact pin") + ")");
                return;
            }
        }


        // ---- PERF PROBE: where the frame actually goes, every 4 s ----
        readonly System.Diagnostics.Stopwatch perfSw = new System.Diagnostics.Stopwatch();
        float perfJel, perfFld, perfClo, perfT; int perfFrames;
        int jobsWob, jobsJel, jobsClo;   // wide loops started per stage (main thread side)
        // wobble, squish and the whole plugin were not in the probe at all, so the
        // biggest unknowns were the ones nobody could see. "slow" counts frames that
        // missed a 60 fps cap (over 17.5 ms), "worst" is the longest frame in the window.
        readonly System.Diagnostics.Stopwatch perfAllSw = new System.Diagnostics.Stopwatch();
        float perfWob, perfSq, perfAll, perfWorst; int perfSlow, perfGc0 = -1;
        double perfDispatchUs = -1;
        bool passTestDone;
        float pkAll, pkWob, pkJel, pkFld, pkClo; int perfSlowOurs;
        float fWob, fJel, fFld, fClo;   // this frame's stage times
        // ---- LOOK PROBE: how much the body really moves, so a cheaper setting can be
        // held against the old one by numbers instead of by eye. Every 37th vert only
        // (about 1000 on a 38k body), so it costs microseconds. Offset = wobble + jell-o.
        const int LOOK_STRIDE = 37;
        Vector3[] lookPrev; bool lookPrevValid;
        bool lookWin;   // the probe ran in this perf window (it is off while the perf line is)
        double lookSum, lookSpeed2; float lookMax, lookWobMax; int lookN, lookNv;
        void LookSample(Vector3[] a, Vector3[] b, float dt)
        {
            int n = a != null ? a.Length : (b != null ? b.Length : 0);
            if (n == 0 || dt <= 0f) { lookPrevValid = false; return; }
            int ns = (n + LOOK_STRIDE - 1) / LOOK_STRIDE;
            if (lookPrev == null || lookPrev.Length != ns) { lookPrev = new Vector3[ns]; lookPrevValid = false; }
            float inv2 = 1f / (dt * dt);
            for (int i = 0, k = 0; i < n; i += LOOK_STRIDE, k++)
            {
                Vector3 o = Vector3.zero;
                if (a != null && i < a.Length)
                {
                    o += a[i];
                    float wm = a[i].sqrMagnitude;
                    if (wm > lookWobMax) lookWobMax = wm;   // wobble's own share, squared
                }
                if (b != null && i < b.Length) o += b[i];
                float m = o.magnitude;
                if (m > 0.00005f) { lookSum += m; lookN++; if (m > lookMax) lookMax = m; }
                if (lookPrevValid)
                {
                    float v = (o - lookPrev[k]).sqrMagnitude;
                    if (v > 1e-14f) { lookSpeed2 += v * inv2; lookNv++; }
                }
                lookPrev[k] = o;
            }
            lookPrevValid = true;
        }

        float perfFileT = -10f; bool perfFileOn;
        bool PerfFileOn()
        {
            if (Time.realtimeSinceStartup - perfFileT < 10f) return perfFileOn;
            perfFileT = Time.realtimeSinceStartup;
            try { perfFileOn = File.Exists(Path.Combine(Application.persistentDataPath, "softfleshfield.perf.on")); }
            catch (System.Exception) { perfFileOn = false; }
            return perfFileOn;
        }

        void PerfTick()
        {
            perfFrames++;
            float dt = Time.unscaledDeltaTime;
            perfT += dt;
            if (dt > perfWorst) perfWorst = dt;
            if (dt > 0.0175f) perfSlow++;
            if (perfT < 4f) return;
            float f = Mathf.Max(1, perfFrames);
            int gc = System.GC.CollectionCount(0);
            // Quiet in normal use: the perf line (and the pass timers behind it) only run when
            // the softfleshfield.perf.on flag file exists or the collider view is up.
            SoftBodySuite.Field.FieldDiag.verbose = PerfFileOn() || SoftBodySuite.Squish.MeshProxy.debugDraw;
            if (SoftBodySuite.Field.FieldDiag.verbose)
            Debug.Log("[Perf] fps=" + (perfFrames / perfT).ToString("0.0")
                + "  per frame: wobble=" + (perfWob / f).ToString("0.00") + "ms"
                + " jello-stage=" + (perfJel / f).ToString("0.00") + "ms"
                + " squish=" + (perfSq / f).ToString("0.00") + "ms"
                + " field-stage=" + (perfFld / f).ToString("0.00") + "ms"
                + " clothes=" + (perfClo / f).ToString("0.00") + "ms"
                + " plugin-total=" + (perfAll / f).ToString("0.00") + "ms"
                + " slow=" + perfSlow + "/" + perfFrames
                + " worst=" + (perfWorst * 1000f).ToString("0.0") + "ms"
                + " gc=" + (perfGc0 < 0 ? 0 : gc - perfGc0)
                + " peak[all=" + pkAll.ToString("0.0") + " wob=" + pkWob.ToString("0.0") + " jel=" + pkJel.ToString("0.0")
                + " fld=" + pkFld.ToString("0.0") + " clo=" + pkClo.ToString("0.0") + "] slowOurs=" + perfSlowOurs
                + " bindMax=" + SoftBodySuite.Jello.MeshProxy.bindMaxMs.ToString("0.0") + "ms"
                + " pool=" + (SoftBodySuite.Field.ParallelLoop.PoolCalls / f).ToString("0.0")
                + " guard[helpers=" + SoftBodySuite.Field.LoopPool.Active + " stalls=" + SoftBodySuite.Field.LoopPool.Stalls + "/" + SoftBodySuite.Field.LoopPool.BigStalls
                + " drops=" + SoftBodySuite.Field.LoopPool.Drops + " raises=" + SoftBodySuite.Field.LoopPool.Raises + "] jelloSolve[here=" + SoftBodySuite.Jello.MeshProxy.solveRanHere + " startMax=" + SoftBodySuite.Jello.MeshProxy.solveStartMaxMs.ToString("0.0") + "ms]"
                + " par=" + (SoftBodySuite.Field.ParallelLoop.ParCalls / f).ToString("0.0")
                + "/" + (SoftBodySuite.Field.ParallelLoop.SerialCalls / f).ToString("0.0")
                + " jobs[wob=" + (jobsWob / f).ToString("0.0") + " jel+fld=" + (jobsJel / f).ToString("0.0") + " clo=" + (jobsClo / f).ToString("0.0") + "]"
                + (perfDispatchUs >= 0 ? " dispatch=" + perfDispatchUs.ToString("0.0") + "us" : "")
                + (lookWin
                    ? "\n[Look] moving=" + (lookN / f).ToString("0.0")
                    + " mean=" + (lookN > 0 ? lookSum / lookN * 1000.0 : 0.0).ToString("0.000") + "mm"
                    + " max=" + (lookMax * 1000f).ToString("0.00") + "mm"
                    + " speed=" + (lookNv > 0 ? System.Math.Sqrt(lookSpeed2 / lookNv) * 1000.0 : 0.0).ToString("0.0") + "mm/s"
                    + " wobbleMax=" + (Mathf.Sqrt(lookWobMax) * 1000f).ToString("0.000") + "mm"
                    : "\n[Look] no samples this window (the probe starts with the perf line)")
                + "\n" + SoftBodySuite.Field.FieldDiag.Report());
            lookSum = lookSpeed2 = 0.0; lookMax = lookWobMax = 0f; lookN = lookNv = 0;
            lookWin = false;
            perfGc0 = gc;
            // measured once, a minute in (pool warm, avatar loaded): the floor every
            // parallel loop pays before doing any work
            if (perfDispatchUs < 0 && Time.realtimeSinceStartup > 60f && SoftBodySuite.Field.FieldDiag.verbose)
                perfDispatchUs = SoftBodySuite.Field.ParallelLoop.MeasureDispatchUs(200);
            // once per session: a multi-pass hand-off must give exactly the pass-by-pass result
            if (!passTestDone && Time.realtimeSinceStartup > 45f)
            {
                passTestDone = true;
                int bad = SoftBodySuite.Field.ParallelLoop.SelfTestPasses(50);
                if (bad > 0)
                {
                    SoftBodySuite.Field.ParallelLoop.PassJobs = false;
                    Debug.LogWarning("[SoftBody] multi-pass self-check: " + bad + " of 50 runs differed, multi-pass hand-offs switched off");
                }
                else if (SoftBodySuite.Field.FieldDiag.verbose) Debug.Log("[SoftBody] multi-pass self-check: 50 of 50 identical");
            }
            System.Threading.Interlocked.Exchange(ref SoftBodySuite.Field.ParallelLoop.ParCalls, 0);
            System.Threading.Interlocked.Exchange(ref SoftBodySuite.Field.ParallelLoop.SerialCalls, 0);
            System.Threading.Interlocked.Exchange(ref SoftBodySuite.Field.ParallelLoop.PoolCalls, 0);
            System.Threading.Interlocked.Exchange(ref SoftBodySuite.Field.LoopPool.Stalls, 0);
            System.Threading.Interlocked.Exchange(ref SoftBodySuite.Field.LoopPool.BigStalls, 0);
            System.Threading.Interlocked.Exchange(ref SoftBodySuite.Field.LoopPool.Drops, 0);
            System.Threading.Interlocked.Exchange(ref SoftBodySuite.Field.LoopPool.Raises, 0);
            SoftBodySuite.Jello.MeshProxy.solveRanHere = 0; SoftBodySuite.Jello.MeshProxy.solveStartMaxMs = 0f;
            SoftBodySuite.Jello.MeshProxy.bindMaxMs = 0f;
            pkAll = pkWob = pkJel = pkFld = pkClo = 0f; perfSlowOurs = 0;
            perfJel = perfFld = perfClo = perfT = perfWob = perfSq = perfAll = perfWorst = 0f;
            jobsWob = jobsJel = jobsClo = 0;
            perfFrames = 0; perfSlow = 0;
        }

        void DetachAll()
        {
            for (int i = 0; i < wobProxies.Count; i++) wobProxies[i].Detach();
            for (int i = 0; i < jelProxies.Count; i++) jelProxies[i].Detach();
            for (int i = 0; i < proxies.Count; i++) proxies[i].Detach();
            for (int i = 0; i < fldProxies.Count; i++) fldProxies[i].Detach();
            wobProxies.Clear();
            jelProxies.Clear();
            proxies.Clear();
            fldProxies.Clear();
            selProxy = null;
        }

        // WHICH STAGES ARE ACTUALLY LIVE, printed every time the binding changes.
        //
        // The config file is NOT the answer to this question. A preset auto-load runs
        // after the file is read and restores the PRESET's stage toggles, so a file that
        // says "all four off" can be a session with all four on - which is exactly how a
        // measurement of "the field stage alone" was taken with Wobble, Jell-o, Squish
        // and Clothes all running underneath it. Read this line, not the JSON.
        void LogStagesLive()
        {
            if (config != null && config.settings != null)
            {
                SuiteSettings ss = config.settings;
                Debug.Log("[SfxField] STAGES LIVE: wobble=" + ss.wobble.enabled
                    + " jello=" + ss.jello.enabled + " squish=" + ss.squish.enabled
                    + " field=" + ss.field.enabled + " cloth=" + ss.cloth.enabled
                    + "  (master=" + ss.enabled + ")");
            }
        }

        // The field proxy of mesh i as it is NOW. The clothes callbacks below look it up each
        // call instead of holding one, because switching the Field stage swaps the proxy.
        FieldProxy FieldAt(int i)
        {
            return (i >= 0 && i < fldProxies.Count) ? fldProxies[i] : null;
        }

        // Switching ONLY the Field stage does not need a rebind. Everything the other stages and
        // the clothes know about it is read per frame (which array is the finished body, whether
        // the field passed the body through, which mesh is drawn), so only the field's own proxy
        // is dropped and, when the stage is on, built again from scratch: the same thing a
        // rebind did for it, without re-binding every garment. Returns false when there is
        // nothing safe to switch (the caller then rebinds as before).
        bool SwitchFieldStage(SuiteSettings st)
        {
            int n = proxies.Count;
            if (n == 0 || boundAvatar == null || wobProxies.Count != n || jelProxies.Count != n || fldProxies.Count != n)
                return false;
            for (int i = 0; i < n; i++)
                if (!wobProxies[i].Alive || !jelProxies[i].Alive || !proxies[i].Alive) return false;
            bool on = st.field.enabled;
            try
            {
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                LogStagesLive();
                FieldProxy.settingsRef = config.settings;
                FieldProxy.configRef = config;
                SoftBodySuite.Field.FieldDiag.identityWatch = config.settings != null && config.settings.field.diagIdentityWatch;
                int changed = 0;
                for (int i = 0; i < n; i++)
                {
                    FieldProxy old = fldProxies[i];
                    if (old != null && old.Alive == on) continue;   // already as wanted (a rebind just ran)
                    MeshProxy sp = proxies[i];
                    // the other stages still own this mesh: its skinned original stays hidden
                    if (old != null) old.Detach(true);
                    FieldProxy fp = new FieldProxy();
                    // in the list before Attach: if Attach throws, the rebind that follows
                    // detaches it with the rest instead of leaving a half-made copy on screen
                    fldProxies[i] = fp;
                    if (on)
                    {
                        fp.Attach(sp.smr, sp.cfg, boundAvatar, boundAnimator);
                        fp.SetVisible(false);   // shown by the frame loop after its first publish
                    }
                    // the squish stage's skin guard binds against the finished body, which has
                    // just changed hands: bind it again, as a new proxy would
                    sp.ClipGuardInvalidate();
                    // exactly one proxy on screen, also on a frame that ends before the loop below
                    jelProxies[i].SetVisible(!st.squish.enabled && !on);
                    sp.SetVisible(st.squish.enabled && !on);
                    changed++;
                }
                Debug.Log("[SfxField] field stage " + (on ? "on" : "off") + ": " + changed + " of " + n
                    + " mesh(es) switched without a rebind in " + sw.Elapsed.TotalMilliseconds.ToString("0.0") + " ms");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SfxField] switching the field stage failed, rebinding instead: " + e.Message);
                return false;
            }
        }

        void Rebind()
        {
            LogStagesLive();
            if (config != null) config.Sync();   // new regions and the multi-mesh apply start wired
            DetachAll();
            lookPrevValid = false;   // a new binding is not a continuation of the old motion
            JelloProxy.directChain = true;
            MeshProxy.directChain = true;
            MeshProxy.settingsRef = config.settings;
            MeshProxy.configRef = config;
            JelloProxy.settingsRef = config.settings;
            JelloProxy.configRef = config;
            FieldProxy.settingsRef = config.settings;
            FieldProxy.configRef = config;
            SoftBodySuite.Field.FieldDiag.identityWatch =
                config.settings != null && config.settings.field.diagIdentityWatch;
            if (boundAvatar == null || config.meshes == null) return;
            SkinnedMeshRenderer[] rends = boundAvatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int m = 0; m < config.meshes.Count; m++)
            {
                SquishMesh sm = config.meshes[m];
                if (sm == null || !sm.enabled) continue;
                SkinnedMeshRenderer target = null;
                for (int r = 0; r < rends.Length; r++)
                    if (rends[r] != null && rends[r].name == sm.mesh) { target = rends[r]; break; }
                if (target == null) { Debug.LogWarning("[Squish] mesh '" + sm.mesh + "' not found"); continue; }
                // All three stages attach to the same renderer. Which of them actually
                // runs is decided per frame from the stage toggles, so a stage can be
                // switched off and back on without a rebind.
                WobbleProxy wp = new WobbleProxy();
                wp.Attach(target, sm, boundAvatar, boundAnimator);
                wobProxies.Add(wp);
                JelloProxy jp = new JelloProxy();
                jp.Attach(target, sm, boundAvatar, boundAnimator);
                jelProxies.Add(jp);
                MeshProxy p = new MeshProxy();
                p.Attach(target, sm, boundAvatar, boundAnimator);
                proxies.Add(p);
                // Constructed either way so fldProxies stays index-aligned with proxies,
                // but only ATTACHED when the stage is on: Attach kicks off a cage remesh
                // per mesh, and an off stage must cost nothing. Toggling the stage flips a
                // bit in `flags` below, and SwitchFieldStage swaps this proxy for a new one,
                // so it is never stale (the callbacks below look it up by index).
                FieldProxy fp = new FieldProxy();
                if (config.settings != null && config.settings.field.enabled)
                    fp.Attach(target, sm, boundAvatar, boundAnimator);
                fldProxies.Add(fp);
                int fi = fldProxies.Count - 1;
                // Clothes follow the FINISHED body, but only ask the squish stage for it
                // while that stage is actually running. Switched off, its verts are last
                // frame's leftovers, and the clothes were being dragged onto them.
                // The garments are fitted to the FINISHED body, so this has to name the LAST
                // enabled deformer: field if it is on, else squish, else nothing. Point it at
                // the squish stage while the field runs and the clothes lag one whole stage
                // behind, which reads as a cloth bug rather than a wiring one.
                jp.finalBodySource = delegate ()
                {
                    SuiteSettings fs = config.settings;
                    if (fs == null) return null;
                    if (fs.field.enabled) { FieldProxy cf = FieldAt(fi); return cf != null ? cf.OutVerts : null; }
                    if (fs.squish.enabled) return p.OutVerts;
                    return null;
                };
                // Field on, squish off: the field's input IS jell-o's output, so a
                // pass-through frame means the clothes see exactly jell-o's verts.
                jp.finalIsOwnOutput = delegate ()
                {
                    SuiteSettings fs = config.settings;
                    if (fs == null || !fs.field.enabled || fs.squish.enabled) return false;
                    FieldProxy cf = FieldAt(fi);
                    return cf != null && cf.passThrough;
                };
                // NOTE: do NOT feed wobble's displacement in here. The cage re-samples the
                // body every frame, so wobble is already in the surface the clothes wrap
                // to; adding it again drove them twice as far and smeared them.
                jp.upstreamExtra = null;
            }
            // restore selection
            selProxy = null;
            for (int i = 0; i < proxies.Count; i++)
                if (proxies[i].cfg == selMesh) selProxy = proxies[i];
            if (selProxy == null && proxies.Count > 0) { selProxy = proxies[0]; selMesh = selProxy.cfg; }
            if (selMesh != null && (selRegion == null || !selMesh.regions.Contains(selRegion)))
                selRegion = selMesh.regions.Count > 0 ? selMesh.regions[0] : null;
            ApplyOverlayToSel();
            ApplyNativeOverride();
        }

        // The Show overlay tick belongs to the window, not to one proxy: a new proxy (after a rebind or a
        // mesh change) has to pick it up, with the opacity the slider shows.
        void ApplyOverlayToSel()
        {
            for (int i = 0; i < proxies.Count; i++)
                if (proxies[i] != selProxy && proxies[i].overlayOn) proxies[i].SetOverlay(false);
            if (selProxy == null) return;
            bool want = overlayToggle != null && overlayToggle.isOn;
            if (want != selProxy.overlayOn) selProxy.SetOverlay(want);
            if (selProxy.overlayOn) { selProxy.SetOverlayOpacity(overlayOpacityVal); selProxy.RefreshOverlayColors(selRegion); }
        }

        static bool FollowDiagFileOn()
        {
            try { return File.Exists(Path.Combine(Application.persistentDataPath, "softfleshfield.followdiag.on")); }
            catch (Exception) { return false; }
        }

        void OnDestroy() { RestoreNative(); DetachAll(); }

        // The probe wraps the whole pass, so it also ticks with the master off: that
        // run is the budget everything else gets measured against.
        void LateUpdate()
        {
            perfAllSw.Reset(); perfAllSw.Start();
            fWob = fJel = fFld = fClo = 0f;
            LateUpdateBody();
            float all = (float)perfAllSw.Elapsed.TotalMilliseconds;
            perfAll += all;
            if (all > pkAll) pkAll = all;
            if (fWob > pkWob) pkWob = fWob;
            if (fJel > pkJel) pkJel = fJel;
            if (fFld > pkFld) pkFld = fFld;
            if (fClo > pkClo) pkClo = fClo;
            if (Time.unscaledDeltaTime > 0.0175f && lastAll > 8f) perfSlowOurs++;
            lastAll = all;
            PerfTick();
            if (++poolCheckTick >= 600) PoolCheck();
        }
        float lastAll;   // the plugin's time LAST frame (a long frame shows up as the next dt)

        // Every 600 frames (the first 8 times a session) the loop pool runs a few small jobs
        // and they must match the plain loops value for value. Starts 300 frames in, half a
        // period away from the field's own checks.
        int poolCheckTick = 300, poolChecks;
        void PoolCheck()
        {
            poolCheckTick = 0;
            if (poolChecks >= 8) return;
            poolChecks++;
            int total; float largest;
            int bad = SoftBodySuite.Field.ParallelLoop.CheckPool(out total, out largest);
            SoftBodySuite.Field.FieldDiag.Check("[SoftBody] pass2 check 'loop pool': " + bad + " of " + total
                + " differ (largest " + largest.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)");
        }

        void LateUpdateBody()
        {
            EnsureAvatar();
            if (boundAvatar == null) return;
            if (config.settings == null || !config.settings.enabled)
            {
                if (proxies.Count > 0) DetachAll();   // never leave a frozen copy behind
                if (nativeDisabled.Count > 0) RestoreNative();   // and give the spring bones back
                return;
            }

            SuiteSettings st = config.settings;
            JiggleGlobal.strength = Mathf.Clamp(st.jiggleStrength, 0f, 1f);
            JiggleGlobal.decayMul = 1f / Mathf.Clamp(st.jiggleSettle, 0.1f, 1f);

            // Turning a stage off leaves its arrays and bindings where they were; turning it
            // back on has to start clean, or it carries on from a stale frame. This is what
            // the master switch was doing by hand.
            int flags = (st.wobble.enabled ? 1 : 0) | (st.jello.enabled ? 2 : 0)
                      | (st.squish.enabled ? 4 : 0) | (st.cloth.enabled ? 8 : 0)
                      | (st.cloth.follow.enabled ? 16 : 0) | (st.cloth.guard.enabled ? 32 : 0)
                      | (st.field.enabled ? 64 : 0);
            if (flags != lastStageFlags)
            {
                // Only the Field switch moved: swap just its proxies and carry on this frame.
                // Any other change (or nothing bound yet) rebinds everything, as it always did.
                bool fieldOnly = lastStageFlags >= 0 && ((flags ^ lastStageFlags) & ~64) == 0;
                lastStageFlags = flags;
                if (!(fieldOnly && SwitchFieldStage(st))) { Rebind(); return; }
            }

            if (!st.wobble.enabled && !st.jello.enabled && !st.squish.enabled && !st.field.enabled)
            {
                if (proxies.Count > 0) DetachAll();   // nothing left to draw: give the body back
                return;
            }

            WobbleProxy.halfRate = st.wobble.halfRate;
            WobbleProxy.halfRateLerp = st.wobble.halfRateLerp;
            WobbleProxy.asyncSim = st.wobble.asyncSim;
            // the jell-o stage's frame-rate savers were never being handed over, so its
            // half-rate settings did nothing at all
            JelloProxy.halfRate = st.jello.halfRate;
            JelloProxy.halfRateLerp = st.jello.halfRateLerp;
            MeshProxy.halfRate = st.squish.halfRate;
            MeshProxy.halfRateLerp = st.squish.halfRateLerp;
            MeshProxy.asyncSim = st.squish.asyncSim;
            FieldProxy.halfRate = st.field.halfRate;
            FieldProxy.halfRateLerp = st.field.halfRateLerp;
            // the field stage runs its solve on a worker thread when this is on (it falls back
            // to the plain path by itself if the worker fails)
            FieldProxy.asyncSim = st.field.asyncSim;

            float dtW = Mathf.Min(Time.deltaTime, st.wobble.maxDeltaTime);
            float dtJ = Mathf.Min(Time.deltaTime, st.jello.maxDeltaTime);
            float dtS = Mathf.Min(Time.deltaTime, st.squish.maxDeltaTime);
            float dtF = Mathf.Min(Time.deltaTime, st.field.maxDeltaTime);
            if (dtW <= 0f || dtJ <= 0f || dtS <= 0f || dtF <= 0f) return;

            bool anyDead = false;
            for (int i = 0; i < proxies.Count; i++)
            {
                WobbleProxy wp = wobProxies[i];
                JelloProxy jp = jelProxies[i];
                MeshProxy sp = proxies[i];
                FieldProxy fp = fldProxies[i];
                // a scale change after attach has to reach every proxy, stage on or off:
                // squish's also serves painting, the overlay and the clip guard
                wp.SyncScale(); jp.SyncScale(); sp.SyncScale(); fp.SyncScale();

                // Each stage hands its verts to the next one that is switched on; the last
                // one running is the only one on screen.
                Vector3[] v = null, nrm = null;
                int jobs0 = SoftBodySuite.Field.ParallelLoop.ParCalls;
                if (st.wobble.enabled)
                {
                    perfSw.Reset(); perfSw.Start();
                    wp.Frame(dtW, Mathf.Clamp(st.wobble.substeps, 1, 8), Vector3.down, true);
                    fWob += (float)perfSw.Elapsed.TotalMilliseconds;
                    perfWob += (float)perfSw.Elapsed.TotalMilliseconds;
                    v = wp.OutVerts; nrm = wp.OutNormals;
                }
                // The jell-o stage ALWAYS runs, even switched off: with its sim disabled it
                // simply passes the body through. It has to, because the clothes are fitted
                // from here, and they need a body that is up to date this frame.
                jp.upVerts = v; jp.upNormals = nrm;
                jp.upDisp = st.wobble.enabled ? wp.Disp : null;   // lets it attach clothes un-wobbled
                int jobs1 = SoftBodySuite.Field.ParallelLoop.ParCalls;
                perfSw.Reset(); perfSw.Start();
                jp.Frame(dtJ, Mathf.Clamp(st.jello.substeps, 1, 8), Vector3.down, st.jello.enabled);
                fJel += (float)perfSw.Elapsed.TotalMilliseconds;
                perfJel += (float)perfSw.Elapsed.TotalMilliseconds;
                v = jp.OutVerts; nrm = jp.OutNormals;
                if (st.squish.enabled)
                {
                    sp.upVerts = v; sp.upNormals = nrm;
                    perfSw.Reset(); perfSw.Start();
                    sp.Frame(dtS, Mathf.Clamp(st.squish.substeps, 1, 8), Vector3.down, true);
                    perfSq += (float)perfSw.Elapsed.TotalMilliseconds;
                    v = sp.OutVerts; nrm = sp.OutNormals;
                }
                // stage 4 runs AFTER squish and BEFORE the cloth passes
                if (st.field.enabled)
                {
                    fp.upVerts = v; fp.upNormals = nrm;
                    perfSw.Reset(); perfSw.Start();
                    fp.Frame(dtF, Vector3.down, true);
                    fFld += (float)perfSw.Elapsed.TotalMilliseconds;
                    perfFld += (float)perfSw.Elapsed.TotalMilliseconds;
                }

                // the sharpness view reads the finished body, so it goes after the last stage
                if (sharpOn)
                {
                    Vector3[] sv = v, sn = nrm;
                    if (st.field.enabled && fp.Alive) { sv = fp.OutVerts; sn = fp.OutNormals; }
                    if (!jp.SharpOn) jp.SetSharp(true);
                    jp.SharpFrame(sv, sn);
                }

                // Exactly ONE of these is on screen. Get it wrong and you get two
                // overlapping copies of the body, which is how this class of bug always
                // shows up first.
                wp.SetVisible(false);              // jell-o always runs downstream of it
                jp.SetVisible(!st.squish.enabled && !st.field.enabled);
                sp.SetVisible(st.squish.enabled && !st.field.enabled);
                fp.SetVisible(st.field.enabled);

                // ----- clothes, once, at the very end -----
                // The garments are fitted to the finished body first; only then does the
                // guard tuck any remaining poke-through back inside them.
                // when the pass cannot run the garments must be handed back, or they
                // freeze at whatever shape we last drove them to
                int jobs2 = SoftBodySuite.Field.ParallelLoop.ParCalls;
                perfSw.Reset(); perfSw.Start();
                if (st.cloth.enabled && st.cloth.follow.enabled) jp.LateFollowUpdate();
                else jp.ReleaseFollowers();
                fClo += (float)perfSw.Elapsed.TotalMilliseconds;
                perfClo += (float)perfSw.Elapsed.TotalMilliseconds;
                int jobs3 = SoftBodySuite.Field.ParallelLoop.ParCalls;
                jobsWob += jobs1 - jobs0; jobsJel += jobs2 - jobs1; jobsClo += jobs3 - jobs2;
                // The guard moves the BODY back inside the clothes, and it only knows how
                // to move the squish stage's copy. With the field on, that copy is hidden
                // and one stage out of date, so running it would poke a mesh nobody can
                // see. It is switched off instead of quietly doing the wrong thing: the
                // field stage has no guard of its own yet.
                if (st.cloth.enabled && st.cloth.guard.enabled && st.squish.enabled && !st.field.enabled)
                    sp.RunClipGuard();
                else if (st.cloth.enabled && st.cloth.guard.enabled && st.field.enabled && !guardWarned)
                {
                    guardWarned = true;
                    Debug.LogWarning("[SfxField] the clip guard is off while the field stage is the "
                        + "final deformer: it can only correct the squish stage's copy of the body, "
                        + "which the field then replaces. Turn the field stage off to use it.");
                }

                // the clothes have read the body: the field's pass-through check can compare now
                if (st.field.enabled) fp.PassCheckEnd();

                // fp is deliberately unattached while the stage is off; only a field
                // proxy that was SUPPOSED to be alive counts as a dead one.
                if (i == 0)
                {
                    // the look probe only feeds the perf line, so it only runs while that prints
                    if (SoftBodySuite.Field.FieldDiag.verbose)
                    {
                        lookWin = true;
                        LookSample(st.wobble.enabled ? wp.Disp : null, st.jello.enabled ? jp.Disp : null, Time.deltaTime);
                    }
                    else lookPrevValid = false;   // no stale speed sample when it comes back on
                }
                if (!sp.Alive || !jp.Alive || !wp.Alive) anyDead = true;
                if (st.field.enabled && !fp.Alive) anyDead = true;
            }
            if (anyDead) { Rebind(); return; }   // a stage self-detached (mesh swap): reattach cleanly

            HandlePainting();
            HandleRipplePick();
            RunQueuedStageRebuild();
            RunQueuedFieldCage();
            RunQueuedJelloCage();
        }

        // ==================== ripple start points ====================
        bool ripplePick;

        void HookRipplePickButtons()
        {
            Button pick = FindControl<Button>("Button_fx_ripplepick");
            if (pick != null) pick.onClick.AddListener(delegate ()
            {
                ripplePick = !ripplePick;
                if (ripplePick && paintToggle != null && paintToggle.isOn) paintToggle.isOn = false;   // one click mode at a time
                FieldProxy.showOrigins = ripplePick;
                SetStatus(ripplePick
                    ? "ripple points: click the body to add one, click a dot to remove it, press Pick again when done"
                    : "ripple point picking off");
            });
            Button clr = FindControl<Button>("Button_fx_rippleclear");
            if (clr != null) clr.onClick.AddListener(delegate ()
            {
                if (selRegion == null) { SetStatus("select a region first"); return; }
                selRegion.field.ripplePoints.Clear();
                SetStatus("ripple points cleared on '" + selRegion.name + "'");
            });
        }

        void HandleRipplePick()
        {
            if (!ripplePick || selRegion == null || !Input.GetMouseButtonDown(0)) return;
            if (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject()) return;
            Camera cam = Camera.main;
            if (cam == null && Camera.allCamerasCount > 0) cam = Camera.allCameras[0];
            if (cam == null) return;
            int pi = proxies.IndexOf(selProxy);
            FieldProxy fp = (pi >= 0 && pi < fldProxies.Count) ? fldProxies[pi] : null;
            if (fp == null || !fp.Alive) { SetStatus("switch the Field stage on for this mesh first"); return; }
            int v;
            if (!fp.PickVertex(cam.ScreenPointToRay(Input.mousePosition), out v))
            { SetStatus("missed the body: click right on the skin"); return; }
            if (selRegion.field.ripplePoints == null) selRegion.field.ripplePoints = new List<int>();
            List<int> pts = selRegion.field.ripplePoints;
            int near = fp.NearestPicked(pts, v, 0.02f);
            if (near >= 0) { pts.RemoveAt(near); SetStatus("ripple point removed (" + pts.Count + " left)"); return; }
            if (pts.Count >= 6) { SetStatus("6 points max per region: click a dot to remove one"); return; }
            pts.Add(v);
            SetStatus("ripple point added (" + pts.Count + ")"
                + (selRegion.field.rippleFromPicked < 0.5f ? ": switch on 'Start: my picked points' to use them" : ""));
        }

        // ==================== painting ====================
        void HandlePainting()
        {
            if (!paintMode || selProxy == null || selRegion == null) { EndStroke(); return; }
            if (!Input.GetMouseButton(0)) { EndStroke(); return; }
            if (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject()) return;
            Camera cam = Camera.main;
            if (cam == null && Camera.allCamerasCount > 0) cam = Camera.allCameras[0];
            if (cam == null) return;
            if (!stroking) { PushUndo(selRegion); stroking = true; }   // one undo step per stroke
            Ray ray = cam.ScreenPointToRay(Input.mousePosition);
            if (selProxy.PaintStroke(selRegion, ray, brushRadius, brushStrength * Time.deltaTime * 8f, paintBrushMode))
                selProxy.RefreshOverlayColors(selRegion);
        }

        void EndStroke()
        {
            if (!stroking) return;
            stroking = false;
            // stroke finished: apply the new weights to the live sim. A region added this
            // session has stage blocks that do not point at its paint yet.
            if (selRegion != null) selRegion.Sync();
            if (selProxy != null) selProxy.RebuildSims(boundAvatar, boundAnimator);
            QueueStageRebuild(selProxy);
        }

        // Paint edits used to rebuild ONLY the Squish stage. The field's per-region cages, the
        // jell-o cage the clothes ride and the wobble sims kept the OLD paint until a restart,
        // so a freshly painted region simply did nothing. Debounced: a cage build takes
        // seconds, so it waits until the strokes stop.
        MeshProxy stageRebuildFor;
        float stageRebuildAt = -1f;

        void QueueStageRebuild(MeshProxy sp)
        {
            if (sp == null) return;
            stageRebuildFor = sp;
            stageRebuildAt = Time.realtimeSinceStartup + 0.8f;
        }

        // Cage edge length and Remesh passes only matter when the cage is built, so a change
        // starts a new build once the slider has rested for 0.7 s. The build runs on a worker
        // thread; the jell-o stage pauses until it is done and the old shape is dropped then.
        float jelCageAt = -1f;

        void QueueJelloCage()
        {
            jelCageAt = Time.realtimeSinceStartup + 0.7f;
        }

        void RunQueuedJelloCage()
        {
            if (jelCageAt < 0f || Time.realtimeSinceStartup < jelCageAt) return;
            jelCageAt = -1f;
            if (config == null || config.settings == null || config.settings.jello.useRemesh <= 0.5f) return;
            int n = 0;
            for (int i = 0; i < jelProxies.Count; i++)
                if (jelProxies[i] != null && jelProxies[i].Alive) { jelProxies[i].RebuildSims(boundAvatar, boundAnimator); n++; }
            if (n > 0) SetStatus("rebuilding the jell-o cage with the new size (a few seconds, the game keeps running)");
        }

        void RunQueuedStageRebuild()
        {
            if (stageRebuildAt < 0f || Time.realtimeSinceStartup < stageRebuildAt) return;
            if (stroking) { stageRebuildAt = Time.realtimeSinceStartup + 0.4f; return; }
            stageRebuildAt = -1f;
            int i = proxies.IndexOf(stageRebuildFor);
            stageRebuildFor = null;
            if (i < 0) return;
            if (i < wobProxies.Count && wobProxies[i] != null && wobProxies[i].Alive) wobProxies[i].RebuildSims(boundAvatar, boundAnimator);
            if (i < jelProxies.Count && jelProxies[i] != null && jelProxies[i].Alive) jelProxies[i].RebuildSims(boundAvatar, boundAnimator);
            if (i < fldProxies.Count && fldProxies[i] != null && fldProxies[i].Alive) fldProxies[i].RebuildSims(boundAvatar, boundAnimator);
            Debug.Log("[SfxField] paint changed: rebuilt the wobble, jell-o and field stages for '"
                + (i < proxies.Count && proxies[i] != null && proxies[i].cfg != null ? proxies[i].cfg.mesh : "?") + "'");
        }

        // The cage edge and the number of remesh passes are only read when a cage is built, so a slider
        // move rebuilds the field cages once it has been still for a second.
        float fieldCageAt = -1f;
        void QueueFieldCageRebuild() { fieldCageAt = Time.realtimeSinceStartup + 1f; }

        void RunQueuedFieldCage()
        {
            if (fieldCageAt < 0f || Time.realtimeSinceStartup < fieldCageAt) return;
            fieldCageAt = -1f;
            int n = 0;
            for (int i = 0; i < fldProxies.Count; i++)
                if (fldProxies[i] != null && fldProxies[i].Alive) { fldProxies[i].RebuildSims(boundAvatar, boundAnimator); n++; }
            if (n > 0) SetStatus("field cage rebuilt with the new settings");
        }

        // ==================== window ====================
        void SetupWindow()
        {
            if (windowPrefab == null) return;
            try { window = (GameObject)VNyanInterface.VNyanInterface.VNyanUI.instantiateUIPrefab(windowPrefab); }
            catch (Exception e) { Debug.LogWarning("[Squish] instantiateUIPrefab failed: " + e.Message); window = null; }
            if (window == null) return;

            statusLabel = FindControl<Text>("Label_Status");
            meshDropdown = FindControl<Dropdown>("Dropdown_Mesh");
            regionDropdown = FindControl<Dropdown>("Dropdown_Region");
            groupDropdown = FindControl<Dropdown>("Dropdown_Group");
            colliderDropdown = FindControl<Dropdown>("Dropdown_Collider");
            colMeshDropdown = FindControl<Dropdown>("Dropdown_ColMesh");
            regionNameInput = FindControl<InputField>("Input_RegionName");
            refBoneInput = FindControl<InputField>("Input_RefBone");
            refBoneDropdown = FindControl<Dropdown>("Dropdown_RefBone");
            if (refBoneDropdown != null) refBoneDropdown.onValueChanged.AddListener(i =>
            {
                if (suppress || selRegion == null) return;
                selRegion.refBone = (i <= 0 || i >= refBoneOptions.Count) ? "" : refBoneOptions[i];
                selRegion.Sync();
                RebindSel();
            });
            colBoneInput = FindControl<InputField>("Input_ColBone");
            colBoneDropdown = FindControl<Dropdown>("Dropdown_ColBonePick");
            colRadiusInput = FindControl<InputField>("Input_ColRadius");
            enabledToggle = FindControl<Toggle>("Toggle_Enabled");
            regionEnabledToggle = FindControl<Toggle>("Toggle_RegionEnabled");
            paintToggle = FindControl<Toggle>("Toggle_Paint");
            overlayToggle = FindControl<Toggle>("Toggle_Overlay");
            gravityPoseToggle = FindControl<Toggle>("Toggle_GravityPose");

            HookToggle(enabledToggle, v => { if (config.settings != null) config.settings.enabled = v;
                if (!v) { DetachAll(); RestoreNative(); } else Rebind();   // off also gives the spring bones back
                SaveConfig(); });   // OFF must fully detach (frozen-copy bug); state persists across restarts
            if (enabledToggle != null && config.settings != null)
            { suppress = true; enabledToggle.isOn = config.settings.enabled; suppress = false; }
            // paint mode + overlay start OFF (prefab toggles default to on)
            suppress = true;
            if (paintToggle != null) paintToggle.isOn = false;
            if (overlayToggle != null) overlayToggle.isOn = false;
            suppress = false;
            paintMode = false;
            FixDropdown(meshDropdown); FixDropdown(regionDropdown); FixDropdown(groupDropdown);
            FixDropdown(colliderDropdown); FixDropdown(colMeshDropdown); FixDropdown(refBoneDropdown);
            AddTooltips(SuiteTips.All());
            HookToggle(regionEnabledToggle, v =>
            {
                if (selRegion == null) return;
                selRegion.enabled = v;
                // the stage blocks hold a copy of the flag, and the jell-o cage and the field
                // are built from the enabled regions: without this the tick only took effect
                // after a save, and the cage never grew to include the region at all
                selRegion.Sync();
                if (selProxy != null) selProxy.RebuildSims(boundAvatar, boundAnimator);
                QueueStageRebuild(selProxy);
            });
            HookToggle(paintToggle, v =>
            {
                paintMode = v;
                if (v && overlayToggle != null && !overlayToggle.isOn) overlayToggle.isOn = true;
                bool live = config.settings != null && config.settings.enabled && selProxy != null;
                SetStatus(!v ? "paint off" : live ? "painting: LMB adds weight (Subtract button for erase)"
                                               : "painting needs the suite switched On (top right)");
            });
            HookToggle(overlayToggle, v => { ApplyOverlayToSel(); });
            HookToggle(gravityPoseToggle, v => { if (selRegion != null) { selRegion.gravityPoseOnly = v; selRegion.Sync(); } });

            if (meshDropdown != null) meshDropdown.onValueChanged.AddListener(OnMeshSelected);
            if (regionDropdown != null) regionDropdown.onValueChanged.AddListener(OnRegionSelected);
            if (regionNameInput != null) regionNameInput.onEndEdit.AddListener(t => { if (!suppress && selRegion != null && t.Length > 0) { selRegion.name = t; selRegion.Sync(); RefreshRegionList(); } });
            if (refBoneInput != null) refBoneInput.onEndEdit.AddListener(t => { if (!suppress && selRegion != null) { selRegion.refBone = t; selRegion.Sync(); RebindSel(); } });

            WireButton("Button_EnableMesh", OnEnableMesh);
            WireButton("Button_DisableMesh", OnDisableMesh);
            WireButton("Button_AddRegion", OnAddRegion);
            WireButton("Button_RemoveRegion", OnRemoveRegion);
            WireButton("Button_PaintAdd", () => { paintBrushMode = 0; SetStatus("brush: ADD"); });
            WireButton("Button_PaintSub", () => { paintBrushMode = 1; SetStatus("brush: SUBTRACT"); });
            WireButton("Button_PickGroups", OpenGroupPanel);
            WireButton("Button_ClearWeights", OnClearWeights);
            WireButton("Button_AddMeshCol", OnAddMeshCollider);
            WireButton("Button_ShowCol", () =>
            {
                MeshProxy.debugDraw = !MeshProxy.debugDraw;
                SetStatus("collider visualisation " + (MeshProxy.debugDraw ? "ON" : "OFF"));
                if (MeshProxy.debugDraw)
                    for (int i = 0; i < proxies.Count; i++)
                        if (proxies[i] != null && proxies[i].Alive) proxies[i].LogColliderInfo();
                // the field stage draws its own (orange) capsules; this button used to
                // leave it off, so with Field running alone nothing ever appeared
                FieldProxy.debugDraw = MeshProxy.debugDraw;
                SoftBodySuite.Jello.MeshProxy.followDiag = MeshProxy.debugDraw || FollowDiagFileOn();   // the follow logger rides the collider view
                int fc = 0;
                for (int i = 0; i < fldProxies.Count; i++)
                    if (fldProxies[i] != null && fldProxies[i].Alive) fc += fldProxies[i].CapsuleCount;
                if (MeshProxy.debugDraw) SetStatus("collider visualisation ON, field capsules: " + fc);
            });
            WireButton("Button_ShowRemesh", OnShowCage);
            WireButton("Button_SharpOverlay", OnSharpOverlay);
            WireButton("Button_HideMeshes", OnHideMeshes);
            SetButtonCaption("Button_HideMeshes", "Meshes to skip...");   // it hides nothing on screen
            WireButton("Button_BlurWeights", OnBlurWeights);
            SetupRegionPresetUi();
            WireButton("Button_ApplyMulti", OpenApplyPanel);
            // Each stage has its own frame-rate cheats now, so each gets its own row.
            // Half-rate and half-rate-lerp are two ways of doing the same thing, so
            // ticking one unticks the other for that stage.
            WirePerf("wob", () => config.settings.wobble, true);
            WirePerf("jel", () => config.settings.jello, false);   // jell-o has no worker thread
            WirePerf("sq", () => config.settings.squish, true);
            HookToggle(FindControl<Toggle>("Toggle_NativeOff"), v => { config.settings.nativeDisable = v; ApplyNativeOverride(); });
            HookToggle(FindControl<Toggle>("Toggle_NativeScoped"), v => { config.settings.nativeScoped = v; ApplyNativeOverride(); });
            WireButton("Button_Undo", DoUndo);
            WireButton("Button_Redo", DoRedo);
            HookToggle(FindControl<Toggle>("Toggle_GroupChildren"), v => groupChildren = v);
            WireButton("Button_AddCollider", OnAddCollider);
            WireButton("Button_RemoveCollider", OnRemoveCollider);
            WireButton("Button_Reload", ReloadFromDisk);
            WireButton("Button_Save", SaveConfig);
            // Button_Close is replaced by the X in the header (SetupWindowChrome)

            // sliders: key -> range
            HookSlider("radius", 0.005f, 0.3f, v => brushRadius = v);
            HookSlider("strength", 0.02f, 1f, v => brushStrength = v);
            HookSlider("overlayop", 0.05f, 1f, v => { overlayOpacityVal = v; if (selProxy != null) selProxy.SetOverlayOpacity(v); });
            HookSlider("groupthr", 0.01f, 1f, v => groupThreshold = v);
            clipGuardToggle = FindControl<Toggle>("Toggle_clipguard");
            if (clipGuardToggle != null) clipGuardToggle.onValueChanged.AddListener(v =>
            {
                if (suppress || config.settings == null) return;
                PushParamUndo("clipguard");
                config.settings.cloth.guard.enabled = v;
                // same rule as the follow switch: the Clothes stage runs while either half is on
                config.settings.cloth.enabled = config.settings.cloth.follow.enabled || v;
                for (int i = 0; i < proxies.Count; i++) proxies[i].ClipGuardInvalidate();
                SetStatus(v ? "tuck on: flesh is held inside the clothes covering it"
                            : "tuck off");
                ClothesChanged();
            });
            HookSlider("clipclear", 0f, 0.03f, v =>
            { if (config.settings != null) config.settings.cloth.guard.clearance = v; });
            HookSlider("cliprange", 0.005f, 0.15f, v =>
            { if (config.settings != null) config.settings.cloth.guard.range = v; });
            HookSlider("clipstr", 0f, 1f, v =>
            { if (config.settings != null) config.settings.cloth.guard.strength = v; });
            if (config.settings != null)
            {
                suppress = true;
                if (clipGuardToggle != null) clipGuardToggle.isOn = config.settings.cloth.guard.enabled;
                Slider cs;
                if (sliders.TryGetValue("clipclear", out cs) && cs != null)
                { cs.value = config.settings.cloth.guard.clearance; SetValueLabel("clipclear", cs.value); }
                if (sliders.TryGetValue("cliprange", out cs) && cs != null)
                { cs.value = config.settings.cloth.guard.range; SetValueLabel("cliprange", cs.value); }
                if (sliders.TryGetValue("clipstr", out cs) && cs != null)
                { cs.value = config.settings.cloth.guard.strength; SetValueLabel("clipstr", cs.value); }
                suppress = false;
            }
            // ---- global settings that came from the other two studios ----
            HookSlider("remeshsize", 0.002f, 0.15f, v => { if (config.settings != null) { config.settings.jello.remeshSize = v; QueueJelloCage(); } });
            HookSlider("remeshpasses", 5f, 20f, v => { if (config.settings != null) { config.settings.jello.remeshPasses = v; QueueJelloCage(); } });
            HookSlider("projavg", 0f, 30f, v => { if (config.settings != null) config.settings.jello.projAvg = v; });
            HookSlider("proxysmooth", 0f, 60f, v => { if (config.settings != null) config.settings.jello.proxySmooth = v; });
            HookSlider("seamlevel", 0f, 40f, v => { if (config.settings != null) config.settings.jello.seamLevel = v; });
            HookSlider("seamrange", 0f, 0.08f, v => { if (config.settings != null) config.settings.jello.seamRange = v; });
            HookSlider("seammax", 0f, 0.05f, v => { if (config.settings != null) config.settings.jello.seamMaxStretch = v; });
            HookSlider("cagefollow", 0.005f, JelloProxy.FOLLOW_RANGE_MAX, v => { if (config.settings != null) config.settings.cloth.follow.range = v; });
            HookSlider("cagefolx", -0.5f, 0.5f, v => { if (config.settings != null) config.settings.cloth.follow.offsetX = v; });
            HookSlider("cagefoly", -0.5f, 0.5f, v => { if (config.settings != null) config.settings.cloth.follow.offsetY = v; });
            HookSlider("cagefolz", -0.5f, 0.5f, v => { if (config.settings != null) config.settings.cloth.follow.offsetZ = v; });
            HookSlider("cagerigid", 0f, 1f, v => { if (config.settings != null) config.settings.cloth.follow.rigidFloat = v; });
            HookSlider("cagefloat", 0.002f, 0.1f, v => { if (config.settings != null) config.settings.cloth.follow.floatDist = v; });
            HookSlider("cagefit", 0.25f, 1.5f, v => { if (config.settings != null) config.settings.cloth.follow.fitStrength = v; });
            HookSlider("cageinflate", 0f, 0.02f, v => { if (config.settings != null) config.settings.cloth.follow.inflate = v; });
            HookSlider("cageinflatedyn", 0f, 1f, v => { if (config.settings != null) config.settings.cloth.follow.inflateDyn = v; });
            HookSlider("fillmax", 0f, 2000f, v => { if (config.settings != null) config.settings.cloth.follow.fillMax = v; });
            HookSlider("anchormin", 10f, 2000f, v => { if (config.settings != null) config.settings.cloth.follow.anchorMin = v; });
            HookSlider("cageminclear", 0f, 0.02f, v => { if (config.settings != null) config.settings.cloth.follow.minClear = v; });
            HookSlider("cagefolsharp", 0f, 1f, v => { if (config.settings != null) config.settings.cloth.follow.folSharp = v; });
            HookSlider("cagefolsm", 0f, 40f, v => { if (config.settings != null) config.settings.cloth.follow.folSmooth = v; });
            HookToggle(FindControl<Toggle>("Toggle_skinguard"), v => { if (config.settings != null) { PushParamUndo("skinguard"); config.settings.cloth.follow.skinGuard = v; } });
            HookSlider("sggap", 0f, 0.03f, v => { if (config.settings != null) config.settings.cloth.follow.guardGap = v; });
            HookSlider("sgreach", 0.01f, 0.2f, v => { if (config.settings != null) config.settings.cloth.follow.guardReach = v; });
            HookSlider("sgsoft", 0.1f, 6f, v => { if (config.settings != null) config.settings.cloth.follow.guardSoft = v; });
            HookSlider("sgstr", 0f, 1f, v => { if (config.settings != null) config.settings.cloth.follow.guardStrength = v; });
            HookSlider("sgsunk", 0f, 0.05f, v => { if (config.settings != null) config.settings.cloth.follow.guardSunk = v; });
            HookSlider("jigstrength", 0f, 1f, v => { if (config.settings != null) config.settings.jiggleStrength = v; });
            HookSlider("jigsettle", 0.1f, 1f, v => { if (config.settings != null) config.settings.jiggleSettle = v; });
            HookSlider("cliprimfade", 0f, 0.1f, v => { if (config.settings != null) config.settings.cloth.guard.rimFade = v; });
            HookSlider("wob_substeps", 1f, 8f, v => { if (config.settings != null) config.settings.wobble.substeps = Mathf.RoundToInt(v); });
            HookSlider("jel_substeps", 1f, 8f, v => { if (config.settings != null) config.settings.jello.substeps = Mathf.RoundToInt(v); });
            HookSlider("sq_substeps", 1f, 8f, v => { if (config.settings != null) config.settings.squish.substeps = Mathf.RoundToInt(v); });
            HookToggle(FindControl<Toggle>("Toggle_useremesh"), v => { if (config.settings != null) { config.settings.jello.useRemesh = v ? 1f : 0f; Rebind(); } });
            HookToggle(FindControl<Toggle>("Toggle_cagepieces"), v => { if (config.settings != null) { config.settings.jello.cagePieces = v; Rebind(); } });
            HookToggle(FindControl<Toggle>("Toggle_cagedrive"), v => { if (config.settings != null) { PushParamUndo("cagedrive"); config.settings.cloth.follow.enabled = v; config.settings.cloth.enabled = config.settings.cloth.follow.enabled || config.settings.cloth.guard.enabled; ClothesChanged(); } });
            HookToggle(FindControl<Toggle>("Toggle_cagewhole"), v => { if (config.settings != null) { PushParamUndo("cagewhole"); config.settings.cloth.follow.bindWhole = v; } });
            HookToggle(FindControl<Toggle>("Toggle_bonefilter"), v => { if (config.settings != null) { PushParamUndo("bonefilter"); config.settings.cloth.follow.boneFilter = v; } });
            HookToggle(FindControl<Toggle>("Toggle_clothout"), v => { if (config.settings != null) { PushParamUndo("clothout"); config.settings.cloth.follow.clothOutside = v; } });

            EnsurePresets();
            presetDropdown = FindControl<Dropdown>("Dropdown_Preset");
            if (presetDropdown != null) FixDropdown(presetDropdown);
            presetNameInput = FindControl<InputField>("Input_presetname");
            presetAutoToggle = FindControl<Toggle>("Toggle_presetauto");
            if (presetAutoToggle != null) presetAutoToggle.onValueChanged.AddListener(v =>
            {
                if (suppress || presets == null) return;
                presets.autoLoad = v; PresetStore.Save(presetPath, presets);
                SetStatus(v ? "presets will auto-load when a model loads" : "preset auto-load off");
            });
            WireButton("Button_PresetSave", OnPresetSave);
            WireButton("Button_PresetLoad", OnPresetLoad);
            WireButton("Button_PresetBind", OnPresetBindAvatar);
            WireButton("Button_PresetDelete", OnPresetDelete);
            autoNameInput = FindControl<InputField>("Input_autoname");
            WireButton("Button_PresetBindName", OnPresetBindName);
            WireButton("Button_ManagePresets", OpenPresetMgr);
            WireButton("Button_ManageRules", OpenRuleMgr);
            RefreshPresetList();

            // Every stage keeps its own copy of the shared numbers, so the same region can
            // wobble hard, jiggle gently and barely squish at once: exactly as the three
            // separate plugins allowed.
            // ----- Wobble -----
            HookRegionSlider("wob_jiggle", 0f, 2f, (r, v) => r.wobble.jiggle = v, r => r.wobble.jiggle);
            HookRegionSlider("wob_stiffness", 0.5f, 30f, (r, v) => r.wobble.stiffness = v, r => r.wobble.stiffness);
            HookRegionSlider("wob_damping", 0f, 1f, (r, v) => r.wobble.damping = v, r => r.wobble.damping);
            HookRegionSlider("wob_bounce", 0f, 2f, (r, v) => r.wobble.bounce = v, r => r.wobble.bounce);
            HookRegionSlider("wob_maxoff", 0.005f, 0.25f, (r, v) => r.wobble.maxOffset = v, r => r.wobble.maxOffset);
            HookRegionSlider("wob_gravity", 0f, 2f, (r, v) => r.wobble.gravity = v, r => r.wobble.gravity);
            HookRegionSlider("wob_cloth", 0f, 1f, (r, v) => r.wobble.clothRipple = v, r => r.wobble.clothRipple);
            HookRegionSlider("wob_clothsize", 0f, 1f, (r, v) => r.wobble.clothSize = v, r => r.wobble.clothSize);
            HookRegionSlider("wob_jello", 0f, 1f, (r, v) => r.wobble.jello = v, r => r.wobble.jello);
            HookRegionSlider("wob_jellosize", 0f, 1f, (r, v) => r.wobble.jelloSize = v, r => r.wobble.jelloSize);
            HookRegionSlider("wob_liquid", 0f, 1f, (r, v) => r.wobble.liquid = v, r => r.wobble.liquid);
            HookRegionSlider("wob_liquidsize", 0f, 1f, (r, v) => r.wobble.liquidSize = v, r => r.wobble.liquidSize);
            HookRegionSlider("wob_wavespeed", 0.1f, 3f, (r, v) => r.wobble.waveSpeed = v, r => r.wobble.waveSpeed);
            HookRegionSlider("wob_sway", 0f, 1f, (r, v) => r.wobble.sway = v, r => r.wobble.sway);
            HookRegionSlider("wob_twistj", 0f, 1f, (r, v) => r.wobble.twistJiggle = v, r => r.wobble.twistJiggle);
            HookRegionSlider("wob_pulse", 0f, 1f, (r, v) => r.wobble.pulse = v, r => r.wobble.pulse);
            HookRegionSlider("wob_pulserate", 0f, 1f, (r, v) => r.wobble.pulseRate = v, r => r.wobble.pulseRate);
            HookRegionSlider("wob_stretch", 0f, 1f, (r, v) => r.wobble.stretch = v, r => r.wobble.stretch);
            HookRegionSlider("wob_turb", 0f, 1f, (r, v) => r.wobble.turbulence = v, r => r.wobble.turbulence);
            HookRegionSlider("wob_turbsize", 0f, 1f, (r, v) => r.wobble.turbSize = v, r => r.wobble.turbSize);
            HookRegionSlider("wob_squish", 0f, 2f, (r, v) => r.wobble.squish = v, r => r.wobble.squish);
            HookRegionSlider("wob_squishdepth", 0f, 0.2f, (r, v) => r.wobble.squishDepth = v, r => r.wobble.squishDepth);
            HookRegionSlider("wob_bulge", 0f, 2f, (r, v) => r.wobble.bulge = v, r => r.wobble.bulge);
            HookRegionSlider("wob_selfsquish", 0f, 2f, (r, v) => r.wobble.selfSquish = v, r => r.wobble.selfSquish);
            HookRegionSlider("wob_ropepull", 0f, 2f, (r, v) => r.wobble.ropePull = v, r => r.wobble.ropePull);
            HookRegionSlider("wob_ropeease", 0.05f, 3f, (r, v) => r.wobble.ropePullEase = v, r => r.wobble.ropePullEase);
            HookRegionSlider("wob_jellospeed", 0.05f, 3f, (r, v) => r.wobble.jelloSpeed = v, r => r.wobble.jelloSpeed);
            HookRegionSlider("wob_jellorand", 0f, 1f, (r, v) => r.wobble.jelloRandomSize = v, r => r.wobble.jelloRandomSize);
            HookRegionSlider("wob_jellorandsp", 0f, 3f, (r, v) => r.wobble.jelloRandomSpeed = v, r => r.wobble.jelloRandomSpeed);
            HookRegionSlider("wob_swayspeed", 0.05f, 3f, (r, v) => r.wobble.swaySpeed = v, r => r.wobble.swaySpeed);
            HookRegionSlider("wob_swaydamp", 0f, 1f, (r, v) => r.wobble.swayDamp = v, r => r.wobble.swayDamp);
            HookRegionSlider("wob_twistspeed", 0.05f, 3f, (r, v) => r.wobble.twistSpeed = v, r => r.wobble.twistSpeed);
            HookRegionSlider("wob_twistdamp", 0f, 1f, (r, v) => r.wobble.twistDamp = v, r => r.wobble.twistDamp);
            HookRegionSlider("wob_clap", 0f, 2f, (r, v) => r.wobble.clap = v, r => r.wobble.clap);
            HookRegionSlider("wob_claplift", 0f, 3f, (r, v) => r.wobble.clapLift = v, r => r.wobble.clapLift);
            HookRegionSlider("wob_clapspread", -1f, 1f, (r, v) => r.wobble.clapSpread = v, r => r.wobble.clapSpread);
            HookRegionSlider("wob_clapfwd", 0f, 1f, (r, v) => r.wobble.clapForward = v, r => r.wobble.clapForward);
            HookRegionSlider("wob_clapliftsp", 0.05f, 3f, (r, v) => r.wobble.clapLiftSpeed = v, r => r.wobble.clapLiftSpeed);
            HookRegionSlider("wob_clapliftdamp", 0f, 1f, (r, v) => r.wobble.clapLiftDamp = v, r => r.wobble.clapLiftDamp);
            HookRegionSlider("wob_clapswingsp", 0.05f, 3f, (r, v) => r.wobble.clapSwingSpeed = v, r => r.wobble.clapSwingSpeed);
            HookRegionSlider("wob_clapswingdamp", 0f, 1f, (r, v) => r.wobble.clapSwingDamp = v, r => r.wobble.clapSwingDamp);
            HookRegionSlider("wob_clapgap", 0f, 10f, (r, v) => r.wobble.clapGap = v, r => r.wobble.clapGap);
            HookRegionSlider("wob_clapbounce", 0f, 1f, (r, v) => r.wobble.clapBounce = v, r => r.wobble.clapBounce);
            HookRegionSlider("wob_clapsquash", 0f, 1f, (r, v) => r.wobble.clapSquash = v, r => r.wobble.clapSquash);
            HookRegionSlider("wob_clapripple", 0f, 1f, (r, v) => r.wobble.clapRipple = v, r => r.wobble.clapRipple);
            HookRegionSlider("wob_clapwave", 0f, 1.5f, (r, v) => r.wobble.clapWave = v, r => r.wobble.clapWave);
            HookRegionSlider("wob_clapwavesp", 0.5f, 10f, (r, v) => r.wobble.clapWaveSpeed = v, r => r.wobble.clapWaveSpeed);
            HookRegionSlider("wob_clapwavew", 0.08f, 0.4f, (r, v) => r.wobble.clapWaveWidth = v, r => r.wobble.clapWaveWidth);
            HookRegionSlider("wob_clapwavereach", 0.3f, 2f, (r, v) => r.wobble.clapWaveReach = v, r => r.wobble.clapWaveReach);
            HookRegionSlider("wob_clapwavefade", 0f, 4f, (r, v) => r.wobble.clapWaveFade = v, r => r.wobble.clapWaveFade);
            HookRegionSlider("wob_claphang", 0f, 1f, (r, v) => r.wobble.clapHang = v, r => r.wobble.clapHang);
            HookRegionSlider("wob_clapreach", 0.005f, 0.2f, (r, v) => r.wobble.clapReach = v, r => r.wobble.clapReach);
            HookRegionSlider("wob_clapdrop", 0.005f, 0.2f, (r, v) => r.wobble.clapDrop = v, r => r.wobble.clapDrop);
            HookRegionSlider("wob_clapsnap", 0f, 1f, (r, v) => r.wobble.clapSnap = v, r => r.wobble.clapSnap);
            HookRegionSlider("wob_clapslam", 1f, 3f, (r, v) => r.wobble.clapSlam = v, r => r.wobble.clapSlam);
            HookRegionSlider("wob_clapside", 0f, 3f, (r, v) => r.wobble.clapSide = v, r => r.wobble.clapSide);
            HookRegionSlider("wob_clapmid", 0f, 1f, (r, v) => r.wobble.clapMid = v, r => r.wobble.clapMid);
            HookRegionSlider("wob_clapuneven", 0f, 1f, (r, v) => r.wobble.clapUneven = v, r => r.wobble.clapUneven);
            HookRegionSlider("wob_clapsmooth", 0f, 0.15f, (r, v) => r.wobble.clapSmooth = v, r => r.wobble.clapSmooth);
            HookRegionSlider("wob_clapcircle", 0f, 2f, (r, v) => r.wobble.clapCircle = v, r => r.wobble.clapCircle);
            HookRegionSlider("wob_clapcircdir", -1f, 1f, (r, v) => r.wobble.clapCircleDir = v, r => r.wobble.clapCircleDir);

            // ----- Jell-o -----
            HookRegionSlider("jel_jiggle", 0f, 2f, (r, v) => r.jello.jiggle = v, r => r.jello.jiggle);
            HookRegionSlider("jel_stiffness", 0.5f, 30f, (r, v) => r.jello.stiffness = v, r => r.jello.stiffness);
            HookRegionSlider("jel_damping", 0f, 1f, (r, v) => r.jello.damping = v, r => r.jello.damping);
            HookRegionSlider("jel_bounce", 0f, 2f, (r, v) => r.jello.bounce = v, r => r.jello.bounce);
            HookRegionSlider("jel_maxoff", 0.005f, 0.25f, (r, v) => r.jello.maxOffset = v, r => r.jello.maxOffset);
            HookRegionSlider("jel_gravity", 0f, 1f, (r, v) => r.jello.gravity = v, r => r.jello.gravity);
            HookRegionSlider("jel_cloth", 0f, 1f, (r, v) => r.jello.clothRipple = v, r => r.jello.clothRipple);
            HookRegionSlider("jel_clothsize", 0f, 1f, (r, v) => r.jello.clothSize = v, r => r.jello.clothSize);
            HookRegionSlider("jel_jello", 0f, 1f, (r, v) => r.jello.jello = v, r => r.jello.jello);
            HookRegionSlider("jel_jellosize", 0f, 1f, (r, v) => r.jello.jelloSize = v, r => r.jello.jelloSize);
            HookRegionSlider("jel_liquid", 0f, 1f, (r, v) => r.jello.liquid = v, r => r.jello.liquid);
            HookRegionSlider("jel_liquidsize", 0f, 1f, (r, v) => r.jello.liquidSize = v, r => r.jello.liquidSize);
            HookRegionSlider("jel_wavespeed", 0.1f, 3f, (r, v) => r.jello.waveSpeed = v, r => r.jello.waveSpeed);
            HookRegionSlider("jel_sway", 0f, 1f, (r, v) => r.jello.sway = v, r => r.jello.sway);
            HookRegionSlider("jel_twistj", 0f, 1f, (r, v) => r.jello.twistJiggle = v, r => r.jello.twistJiggle);
            HookRegionSlider("jel_pulse", 0f, 1f, (r, v) => r.jello.pulse = v, r => r.jello.pulse);
            HookRegionSlider("jel_pulserate", 0f, 1f, (r, v) => r.jello.pulseRate = v, r => r.jello.pulseRate);
            HookRegionSlider("jel_stretch", 0f, 1f, (r, v) => r.jello.stretch = v, r => r.jello.stretch);
            HookRegionSlider("jel_turb", 0f, 1f, (r, v) => r.jello.turbulence = v, r => r.jello.turbulence);
            HookRegionSlider("jel_turbsize", 0f, 1f, (r, v) => r.jello.turbSize = v, r => r.jello.turbSize);
            HookRegionSlider("jel_squishdepth", 0f, 0.2f, (r, v) => r.jello.squishDepth = v, r => r.jello.squishDepth);
            HookRegionSlider("jel_selfsquish", 0f, 2f, (r, v) => r.jello.selfSquish = v, r => r.jello.selfSquish);
            HookRegionSlider("jel_xiter", 1f, 20f, (r, v) => r.jello.xIter = v, r => r.jello.xIter);
            HookRegionSlider("jel_xstretch", 0f, 1f, (r, v) => r.jello.xStretch = v, r => r.jello.xStretch);
            HookRegionSlider("jel_xattach", 0f, 1f, (r, v) => r.jello.xAttach = v, r => r.jello.xAttach);
            HookRegionSlider("jel_xmaxstretch", 0f, 0.4f, (r, v) => r.jello.xMaxStretch = v, r => r.jello.xMaxStretch);
            HookRegionSlider("jel_xtether", 0f, 1f, (r, v) => r.jello.xTether = v, r => r.jello.xTether);
            HookRegionSlider("jel_xpressure", 0f, 2f, (r, v) => r.jello.xPressure = v, r => r.jello.xPressure);
            HookRegionSlider("jel_xgrid", 0.002f, 1f, (r, v) => r.jello.xGrid = v, r => r.jello.xGrid);
            HookRegionSlider("jel_xgridmin", 0.001f, 0.05f, (r, v) => r.jello.xGridMin = v, r => r.jello.xGridMin);
            HookRegionSlider("jel_xgridmax", 0.002f, 0.1f, (r, v) => r.jello.xGridMax = v, r => r.jello.xGridMax);
            HookRegionSlider("jel_xgridauto", 0f, 1f, (r, v) => r.jello.xGridAuto = v, r => r.jello.xGridAuto);
            HookRegionSlider("jel_xsigma", 0.001f, 0.05f, (r, v) => r.jello.xSigma = v, r => r.jello.xSigma);
            HookRegionSlider("jel_xcorr", 0.0005f, 0.02f, (r, v) => r.jello.xCorr = v, r => r.jello.xCorr);
            HookRegionSlider("jel_xcolrelax", 0f, 1f, (r, v) => r.jello.xColRelax = v, r => r.jello.xColRelax);
            HookRegionSlider("jel_xcompress", 0f, 1f, (r, v) => r.jello.xCompress = v, r => r.jello.xCompress);
            HookRegionSlider("jel_xbend", 0f, 2f, (r, v) => r.jello.xBend = v, r => r.jello.xBend);
            HookRegionSlider("jel_xtension", 0f, 1f, (r, v) => r.jello.xTension = v, r => r.jello.xTension);
            HookRegionSlider("jel_xsmooth", 0f, 20f, (r, v) => r.jello.xSmoothPasses = v, r => r.jello.xSmoothPasses);

            // ----- Squish -----
            HookRegionSlider("sq_jiggle", 0f, 2f, (r, v) => r.squish.jiggle = v, r => r.squish.jiggle);
            HookRegionSlider("sq_stiffness", 0.5f, 30f, (r, v) => r.squish.stiffness = v, r => r.squish.stiffness);
            HookRegionSlider("sq_damping", 0f, 1f, (r, v) => r.squish.damping = v, r => r.squish.damping);
            HookRegionSlider("sq_bounce", 0f, 2f, (r, v) => r.squish.bounce = v, r => r.squish.bounce);
            HookRegionSlider("sq_maxoff", 0.005f, 0.25f, (r, v) => r.squish.maxOffset = v, r => r.squish.maxOffset);
            HookRegionSlider("sq_gravity", 0f, 2f, (r, v) => r.squish.gravity = v, r => r.squish.gravity);
            HookRegionSlider("sq_cloth", 0f, 1f, (r, v) => r.squish.clothRipple = v, r => r.squish.clothRipple);
            HookRegionSlider("sq_clothsize", 0f, 1f, (r, v) => r.squish.clothSize = v, r => r.squish.clothSize);
            HookRegionSlider("sq_jello", 0f, 1f, (r, v) => r.squish.jello = v, r => r.squish.jello);
            HookRegionSlider("sq_jellosize", 0f, 1f, (r, v) => r.squish.jelloSize = v, r => r.squish.jelloSize);
            HookRegionSlider("sq_liquid", 0f, 1f, (r, v) => r.squish.liquid = v, r => r.squish.liquid);
            HookRegionSlider("sq_liquidsize", 0f, 1f, (r, v) => r.squish.liquidSize = v, r => r.squish.liquidSize);
            HookRegionSlider("sq_wavespeed", 0.1f, 3f, (r, v) => r.squish.waveSpeed = v, r => r.squish.waveSpeed);
            HookRegionSlider("sq_sway", 0f, 1f, (r, v) => r.squish.sway = v, r => r.squish.sway);
            HookRegionSlider("sq_twistj", 0f, 1f, (r, v) => r.squish.twistJiggle = v, r => r.squish.twistJiggle);
            HookRegionSlider("sq_pulse", 0f, 1f, (r, v) => r.squish.pulse = v, r => r.squish.pulse);
            HookRegionSlider("sq_pulserate", 0f, 1f, (r, v) => r.squish.pulseRate = v, r => r.squish.pulseRate);
            HookRegionSlider("sq_stretch", 0f, 1f, (r, v) => r.squish.stretch = v, r => r.squish.stretch);
            HookRegionSlider("sq_turb", 0f, 1f, (r, v) => r.squish.turbulence = v, r => r.squish.turbulence);
            HookRegionSlider("sq_turbsize", 0f, 1f, (r, v) => r.squish.turbSize = v, r => r.squish.turbSize);
            HookRegionSlider("sq_squish", 0f, 2f, (r, v) => r.squish.squish = v, r => r.squish.squish);
            HookRegionSlider("sq_squishdepth", 0f, 0.2f, (r, v) => r.squish.squishDepth = v, r => r.squish.squishDepth);
            HookRegionSlider("sq_bulge", 0f, 2f, (r, v) => r.squish.bulge = v, r => r.squish.bulge);
            HookRegionSlider("sq_selfsquish", 0f, 2f, (r, v) => r.squish.selfSquish = v, r => r.squish.selfSquish);
            HookRegionSlider("sq_maxdent", 0f, 0.15f, (r, v) => r.squish.maxDent = v, r => r.squish.maxDent);
            HookRegionSlider("sq_evacbone", 0f, 2f, (r, v) => r.squish.evacBone = v, r => r.squish.evacBone);
            HookRegionSlider("sq_evacall", 0f, 2f, (r, v) => r.squish.evacAllBones = v, r => r.squish.evacAllBones);
            HookRegionSlider("sq_evacblob", 0f, 2f, (r, v) => r.squish.evacBlob = v, r => r.squish.evacBlob);

            // Belt as well as braces: the Field UI is one section of this window, and a
            // throw inside it used to take SetupWindow (and therefore every other control
            // in the plugin) down with it, from Awake, before anything was wired.
            try { BuildFieldUi(); }
            catch (Exception e)
            {
                Debug.LogWarning("[SfxField] the field UI failed to build: " + e.Message
                    + ". The rest of the window is still being set up.");
            }

            PushSettingsToUI();
            BuildSections();
            try { FinishUi(); }
            catch (Exception e) { Debug.LogWarning("[SoftBody] ui: the finishing pass failed: " + e); }
            // last, so the X ends up the last child of the window and nothing covers its clicks
            try { SetupWindowChrome(); }
            catch (Exception e) { Debug.LogWarning("[SfxField] window X / header layout failed: " + e.Message); }
            window.SetActive(false);
        }

        // ---------- window chrome: the shared X, the On toggle moved clear of it, no footer Close ----------
        RectTransform windowRt;   // the main window root (null until SetupWindow made it)
        float badgeInset;         // CheckForUpdate's extraRightInset: keeps the update badge left of the On toggle

        void SetupWindowChrome()
        {
            windowRt = window.transform as RectTransform;
            if (windowRt == null) return;
            float W = windowRt.rect.width;                                  // 440
            float xLeft = W - PluginChrome.XInset - PluginChrome.XSize;     // the X covers x xLeft..W-12, y 8..32
            float freeRight = xLeft;                                        // header controls end 6 px left of this
            // The master "On" toggle sat in the top-right corner (x 376..432) with its "?" chip
            // pinned to its own top-right corner, right where the X goes: slide both left.
            RectTransform on = window.transform.Find("Toggle_Enabled") as RectTransform;
            if (on != null)
            {
                float left = on.anchorMin.x * W + on.anchoredPosition.x - on.pivot.x * on.rect.width;
                float shift = (xLeft - 6f) - (left + on.rect.width);
                if (shift < 0f) { on.anchoredPosition += new Vector2(shift, 0f); left += shift; }
                freeRight = left;
            }
            badgeInset = Mathf.Max(0f, xLeft - freeRight);
            PluginChrome.EnsureCloseX(windowRt, delegate { window.SetActive(false); }, null);
            // the footer was Reload | Save | Close; Reload and Save now share the row
            PluginChrome.HideOtherClose(windowRt, "Button_Close");
        }

        // The badge lands over the right half of the centred title, so while it is shown the
        // title moves to the left end of the header row and stops short of the badge.
        void OnUpdateBadge(RectTransform badge)
        {
            if (badge == null || windowRt == null) return;
            Transform tt = windowRt.Find("Title");
            Text title = tt != null ? tt.GetComponent<Text>() : null;
            if (title != null)
            {
                RectTransform trt = title.rectTransform;
                float badgeLeft = windowRt.rect.width + badge.anchoredPosition.x - badge.rect.width;
                title.alignment = TextAnchor.MiddleLeft;
                trt.sizeDelta = new Vector2(Mathf.Max(60f, badgeLeft - 6f - trt.anchoredPosition.x), trt.sizeDelta.y);
            }
            Transform x = windowRt.Find(PluginChrome.CloseXName);
            if (x != null) x.SetAsLastSibling();
        }

        // The shared X in a runtime panel's top-right corner. The panel's "Title" row is
        // narrowed to end before it, and a long title shrinks to fit instead of running under it.
        void PanelCloseX(GameObject panel, UnityEngine.Events.UnityAction onClose)
        {
            RectTransform prt = panel != null ? panel.transform as RectTransform : null;
            if (prt == null) return;
            Transform tt = prt.Find("Title");
            Text title = tt != null ? tt.GetComponent<Text>() : null;
            if (title != null)
            {
                RectTransform trt = title.rectTransform;
                float maxW = prt.rect.width - PluginChrome.XInset - PluginChrome.XSize - 6f - trt.anchoredPosition.x;
                if (trt.sizeDelta.x > maxW) trt.sizeDelta = new Vector2(maxW, trt.sizeDelta.y);
                title.horizontalOverflow = HorizontalWrapMode.Wrap;
                title.verticalOverflow = VerticalWrapMode.Truncate;
                title.resizeTextMaxSize = title.fontSize;
                title.resizeTextMinSize = 9;
                title.resizeTextForBestFit = true;
            }
            PluginChrome.EnsureCloseX(prt, onClose, null);
        }

        // ==================== stage 4: the field UI ====================
        // Every field control is DECLARED by the source that owns it and CLONED from a
        // template row at runtime, so there is no prefab to keep in step. SelfCheck is the
        // whole point: the classic suite hooked 142 slider keys against 78 prefab rows and
        // said nothing about the 64 that were invisible. If `missing` is ever non-zero that
        // is a bug to fix, not a line to filter.
        SoftBodySuite.Field.UiSchema fieldSchema;
        readonly Dictionary<string, SoftBodySuite.Field.UiRow> fieldToggles =
            new Dictionary<string, SoftBodySuite.Field.UiRow>();

        void BuildFieldUi()
        {
            if (window == null) return;
            fieldSchema = new SoftBodySuite.Field.UiSchema();
            SoftBodySuite.Field.FieldPresets.DescribeAll(fieldSchema);
            DescribeFieldStageRows(fieldSchema);
            DescribeFieldPresetButtons(fieldSchema);
            DescribeGarmentRows(fieldSchema);

            // sectionContent is normally assigned inside BuildSections, which has not run
            // yet: Materialise has to go first so BuildSections picks the clones up when
            // it rescans child names. So find the scroll content once, here.
            Transform content = FindDeep(window.transform, "Content");
            sectionContent = content as RectTransform;
            if (sectionContent == null)
            {
                Debug.LogWarning("[SfxField] no 'Content' transform in the window: no field rows built");
                return;
            }

            int made = fieldSchema.Materialise(window.transform, sectionContent);
            AddTooltips(SuiteTips.All());   // rows made at runtime
            AddTooltips(fieldSchema.Tooltips());
            int missing, orphaned;
            fieldSchema.SelfCheck(window.transform, out missing, out orphaned);
            Debug.Log("[SfxField] UI schema: " + fieldSchema.Count + " rows, " + made
                      + " materialised, " + missing + " missing, " + orphaned + " orphaned");

            for (int i = 0; i < fieldSchema.Count; i++)
            {
                SoftBodySuite.Field.UiRow captured = fieldSchema.Get(i);
                if (captured == null || captured.get == null || captured.set == null) continue;

                if (captured.kind == SoftBodySuite.Field.UiKind.Slider)
                {
                    HookRegionSlider(captured.key, captured.min, captured.max,
                        delegate (SuiteRegion r, float vv) { captured.set(r.field, vv); },
                        delegate (SuiteRegion r) { return captured.get(r.field); });
                }
                else if (captured.kind == SoftBodySuite.Field.UiKind.Toggle)
                {
                    // Toggles ride the same float field, so undo, presets and the region
                    // copy all keep working without a second path.
                    Toggle t = FindControl<Toggle>("Toggle_" + captured.key);
                    if (t == null) continue;
                    fieldToggles[captured.key] = captured;
                    t.onValueChanged.AddListener(delegate (bool vv)
                    {
                        if (suppress || selRegion == null) return;
                        PushParamUndo("Toggle_" + captured.key);
                        captured.set(selRegion.field, vv ? 1f : 0f);
                    });
                }
            }

            HookFieldPresetButtons();
            HookGarmentButton();
            HookFieldStageRows();
            HookRipplePickButtons();
        }

        // Per-STAGE rows: they sit on SuiteSettings.field, not on a region, so they carry
        // no FieldRegion get/set and are hooked by hand below.
        void DescribeFieldStageRows(SoftBodySuite.Field.UiSchema sch)
        {
            string sec = "Field · Cage";
            sch.AddSection(sec);
            sch.AddSlider(sec, "fld_remeshsize", "Cage Edge", 0.002f, 0.05f, 0.008f, null, null);
            sch.AddSlider(sec, "fld_remeshpasses", "Remesh Passes", 5f, 16f, 8f, null, null).wholeNumbers = true;   // rounded to whole passes
            sch.AddSlider(sec, "fld_projavg", "Projection Average", 0f, 8f, 0f, null, null).wholeNumbers = true;
            sch.AddSlider(sec, "fld_proxysmooth", "Proxy Smooth", 0f, 8f, 0f, null, null).wholeNumbers = true;
            sch.AddToggle(sec, "fld_cagepieces", "Keep Pieces Apart", true, null, null);
            sch.AddToggle(sec, "fld_HalfRate", "Half Rate", false, null, null);
            sch.AddToggle(sec, "fld_HalfRateLerp", "Half Rate (blend)", false, null, null);
            sch.AddToggle(sec, "fld_AsyncSim", "Async Sim", false, null, null);
        }

        // The cage numbers sit on the settings object, which a preset or Reload replaces, so every
        // handler looks it up when it runs instead of holding the one that existed at start.
        FieldStageSettings FieldStage()
        {
            return config != null && config.settings != null ? config.settings.field : null;
        }

        void HookFieldStageRows()
        {
            if (config == null || config.settings == null) return;
            HookSlider("fld_remeshsize", 0.002f, 0.05f, delegate (float v) { FieldStageSettings f = FieldStage(); if (f != null) { f.remeshSize = v; QueueFieldCageRebuild(); } });
            HookSlider("fld_remeshpasses", 5f, 16f, delegate (float v) { FieldStageSettings f = FieldStage(); if (f != null) { f.remeshPasses = v; QueueFieldCageRebuild(); } });
            HookSlider("fld_projavg", 0f, 8f, delegate (float v) { FieldStageSettings f = FieldStage(); if (f != null) f.projAvg = v; });
            HookSlider("fld_proxysmooth", 0f, 8f, delegate (float v) { FieldStageSettings f = FieldStage(); if (f != null) f.proxySmooth = v; });
            HookToggle(FindControl<Toggle>("Toggle_fld_cagepieces"), delegate (bool v)
            { FieldStageSettings f = FieldStage(); if (f != null) { PushParamUndo("fld_cagepieces"); f.cagePieces = v; Rebind(); } });
            WirePerf("fld", () => FieldStage(), true);   // the solve is Transform-free; see FieldProxy.SolveStep
        }

        // Twelve preset buttons, cloned like every other row. With Field Mix on a slider
        // next to them, comparing two presets on a live avatar is two clicks.
        void DescribeFieldPresetButtons(SoftBodySuite.Field.UiSchema sch)
        {
            string sec = "Field · Presets";
            sch.AddSection(sec);
            string[] names = SoftBodySuite.Field.FieldPresets.Names();
            if (names == null) return;
            for (int i = 0; i < names.Length; i++)
            {
                sch.AddButton(sec, PresetKey(names[i]), names[i]);
                sch.Tooltip(PresetKey(names[i]), SoftBodySuite.Field.FieldPresets.Description(names[i]));
            }
        }

        static string PresetKey(string name)
        {
            // a control name has to survive FindDeep's exact-name match, so keep it plain
            char[] c = name.ToCharArray();
            for (int i = 0; i < c.Length; i++)
                if (!char.IsLetterOrDigit(c[i])) c[i] = '_';
            return "fxp_" + new string(c);
        }

        void HookFieldPresetButtons()
        {
            string[] names = SoftBodySuite.Field.FieldPresets.Names();
            if (names == null) return;
            for (int i = 0; i < names.Length; i++)
            {
                string captured = names[i];
                Button b = FindControl<Button>("Button_" + PresetKey(captured));
                if (b == null) continue;
                b.onClick.AddListener(delegate ()
                {
                    if (selRegion == null) { SetStatus("select a region first"); return; }
                    PushParamUndo("field preset " + captured);
                    if (!SoftBodySuite.Field.FieldPresets.Apply(captured, selRegion.field))
                    { SetStatus("field preset '" + captured + "' not found"); return; }
                    PushRegionToUI();
                    PushSettingsToUI();
                    SetStatus("field preset '" + captured + "' applied to '" + selRegion.name
                              + "' (Field Mix untouched)");
                });
            }
        }

        // The slider half of the field rows rides regionGetters, which PushRegionToUI
        // already walks. The toggles need their own pass.
        void PushFieldTogglesToUI()
        {
            if (selRegion == null) return;
            foreach (KeyValuePair<string, SoftBodySuite.Field.UiRow> kv in fieldToggles)
            {
                Toggle t = FindControl<Toggle>("Toggle_" + kv.Key);
                if (t != null && kv.Value.get != null) t.isOn = kv.Value.get(selRegion.field) > 0.5f;
            }
        }

        // ==================== garment list: which clothes effect each garment gets ====================
        // One row per skinned mesh on the avatar that could be a garment, with Off / Follow /
        // Guard / Both. The choices live in settings.cloth.garments, keyed by renderer name.
        // The row that opens this panel is declared in the schema and cloned at runtime like
        // the field rows, so the window prefab does not change.
        const string GarmentKey = "garmentlist";
        GameObject garmentPanel;
        ScrollRect garmentScroll;
        float garmentScrollPos = 1f;   // 1 = top; kept across the rebuild after each click
        Vector2 garmentPos = new Vector2(-300f, 0f);

        class GarmentRow
        {
            public string key;      // renderer name, what the settings file stores
            public string label;    // what is shown (the key plus a note)
            public bool onAvatar;
        }

        void DescribeGarmentRows(SoftBodySuite.Field.UiSchema sch)
        {
            string sec = "Garments";
            sch.AddSection(sec);
            sch.AddButton(sec, GarmentKey, "Choose per garment...");
            // tight fit: the knobs live in settings.cloth.follow
            sch.AddToggle(sec, "tf_on", "Tight fit", false, null, null);
            sch.AddSlider(sec, "tf_gap", "Gap (mm)", 0f, 5f, 1f, null, null);
            sch.AddSlider(sec, "tf_curve", "Curve allowance", 0f, 3f, 1f, null, null);
            sch.AddSlider(sec, "tf_reach", "Reach (mm)", 2f, 20f, 10f, null, null);
        }

        void HookTightFit()
        {
            HookToggle(FindControl<Toggle>("Toggle_tf_on"), delegate (bool v)
            { if (config != null && config.settings != null) config.settings.cloth.follow.tightFit = v; });
            HookSlider("tf_gap", 0f, 5f, delegate (float v)
            { if (config != null && config.settings != null) config.settings.cloth.follow.tightGap = v / 1000f; });
            HookSlider("tf_curve", 0f, 3f, delegate (float v)
            { if (config != null && config.settings != null) config.settings.cloth.follow.tightCurve = v; });
            HookSlider("tf_reach", 2f, 20f, delegate (float v)
            { if (config != null && config.settings != null) config.settings.cloth.follow.tightReach = v / 1000f; });
        }

        // the tight fit controls show the loaded settings (runs under `suppress`)
        void PushTightFitToUI()
        {
            if (config == null || config.settings == null) return;
            ClothFollow cf = config.settings.cloth.follow;
            SetTog("Toggle_tf_on", cf.tightFit);
            SetSlider("tf_gap", cf.tightGap * 1000f);
            SetSlider("tf_curve", cf.tightCurve);
            SetSlider("tf_reach", cf.tightReach * 1000f);
        }

        void HookGarmentButton()
        {
            HookTightFit();
            Button b = FindControl<Button>("Button_" + GarmentKey);
            if (b == null) return;
            b.onClick.AddListener(delegate ()
            {
                try { OpenGarmentPanel(); }
                catch (Exception e) { SetStatus("garment list failed: " + e.Message); }
            });
            RefreshGarmentButton();
        }

        void RefreshGarmentButton()
        {
            Button b = FindControl<Button>("Button_" + GarmentKey);
            if (b == null) return;
            Text t = b.GetComponentInChildren<Text>(true);
            if (t == null) return;
            int n = config != null && config.settings != null ? ClothRules.Count(config.settings.cloth) : 0;
            t.text = n > 0 ? "Choose per garment... (" + n + " changed)" : "Choose per garment...";
            FitButtonCaption(b);
        }

        // a mesh a stage is already driving as a body is not a garment
        bool IsStageBody(SkinnedMeshRenderer r)
        {
            if (config != null && config.meshes != null)
                for (int m = 0; m < config.meshes.Count; m++)
                    if (config.meshes[m] != null && config.meshes[m].enabled && config.meshes[m].mesh == r.name) return true;
            return r.transform.Find(r.name + "_WobbleProxy") != null
                || r.transform.Find(r.name + "_SoftBodyProxy") != null
                || r.transform.Find(r.name + "_SquishProxy") != null
                || r.transform.Find(r.name + "_JelloProxy") != null
                || r.transform.Find(r.name + "_FieldProxy") != null;
        }

        List<GarmentRow> GarmentRows()
        {
            List<GarmentRow> rows = new List<GarmentRow>();
            HashSet<string> seen = new HashSet<string>();
            if (boundAvatar != null)
            {
                SkinnedMeshRenderer[] rends = boundAvatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                for (int i = 0; i < rends.Length; i++)
                {
                    SkinnedMeshRenderer r = rends[i];
                    if (r == null || r.sharedMesh == null || string.IsNullOrEmpty(r.name)) continue;
                    if (IsStageBody(r)) continue;
                    if (!seen.Add(r.name)) continue;   // two renderers with one name share one choice
                    GarmentRow g = new GarmentRow();
                    g.key = r.name; g.onAvatar = true;
                    g.label = r.name + ((!r.enabled || !r.gameObject.activeInHierarchy) ? "  (hidden)" : "");
                    rows.Add(g);
                }
            }
            rows.Sort(delegate (GarmentRow a, GarmentRow b) { return string.Compare(a.key, b.key, StringComparison.OrdinalIgnoreCase); });
            // choices kept for meshes this avatar does not have (another outfit, another model)
            // stay in the list so they can be reset
            List<GarmentRow> gone = new List<GarmentRow>();
            ClothSettings cs = config != null && config.settings != null ? config.settings.cloth : null;
            if (cs != null && cs.garments != null)
                for (int i = 0; i < cs.garments.Count; i++)
                {
                    ClothGarment cg = cs.garments[i];
                    if (cg == null || string.IsNullOrEmpty(cg.mesh) || seen.Contains(cg.mesh)) continue;
                    seen.Add(cg.mesh);
                    GarmentRow g = new GarmentRow();
                    g.key = cg.mesh; g.onAvatar = false; g.label = cg.mesh + "  (not on this avatar)";
                    gone.Add(g);
                }
            gone.Sort(delegate (GarmentRow a, GarmentRow b) { return string.Compare(a.key, b.key, StringComparison.OrdinalIgnoreCase); });
            rows.AddRange(gone);
            return rows;
        }

        void OpenGarmentPanel()
        {
            if (garmentPanel != null) { CloseGarmentPanel(); return; }
            BuildGarmentPanel();
        }

        void CloseGarmentPanel()
        {
            if (garmentPanel == null) return;
            garmentPos = garmentPanel.GetComponent<RectTransform>().anchoredPosition;
            Destroy(garmentPanel); garmentPanel = null;
        }

        void RebuildGarmentPanel()
        {
            if (garmentPanel == null) return;
            if (garmentScroll != null) garmentScrollPos = garmentScroll.verticalNormalizedPosition;
            garmentPos = garmentPanel.GetComponent<RectTransform>().anchoredPosition;
            Destroy(garmentPanel); garmentPanel = null;
            BuildGarmentPanel();
        }

        // after a model load, a preset or a reload: the names on screen may be out of date
        // the switches in Clothes decide which of the popup's warnings apply
        void ClothesChanged()
        {
            RefreshSectionTicks();
            RefreshGarmentUi();
        }

        void RefreshGarmentUi()
        {
            RefreshGarmentButton();
            if (garmentPanel != null) RebuildGarmentPanel();
        }

        void SetGarmentMode(string mesh, ClothMode mode)
        {
            if (config == null || config.settings == null) return;
            PushParamUndo("garment " + mesh);
            ClothRules.SetMode(config.settings.cloth, mesh, mode);
            JelloProxy.NudgeFollow(mesh);   // a garment that was backing off gets a fresh try now
            RefreshGarmentButton();
            RebuildGarmentPanel();
            SetStatus("'" + mesh + "': " + mode + ". Press Save to keep it.");
        }

        void SetAllGarments(List<GarmentRow> rows, ClothMode mode)
        {
            if (config == null || config.settings == null) return;
            PushParamUndo("all garments");
            for (int i = 0; i < rows.Count; i++) ClothRules.SetMode(config.settings.cloth, rows[i].key, mode);
            JelloProxy.NudgeFollow(null);
            RefreshGarmentButton();
            RebuildGarmentPanel();
            SetStatus("every listed garment: " + mode + ". Press Save to keep it.");
        }

        void BuildGarmentPanel()
        {
            if (window == null || config == null || config.settings == null) return;
            List<GarmentRow> rows = GarmentRows();
            ClothSettings cs = config.settings.cloth;
            float w = 480f, rowH = 24f, step = 28f, pad = 10f;
            int visRows = FitRows(rows.Count, 146f, step, 16);
            float vpH = visRows * step;
            float h = 136f + vpH + 10f;
            garmentPanel = MakeMgrPanel("SoftBodyGarmentList", w, h, garmentPos);
            rtParent = garmentPanel;

            float y = pad;
            RtText("Title", "Garments", pad, y, w - 2 * pad, 20f, 13, FontStyle.Bold); y += 22f;
            RtText("Sub", "Not changed means Both. Off: left alone. Follow: the cloth moves with the body. Guard: the body is tucked inside the cloth.",
                pad, y, w - 2 * pad, 28f, 10, FontStyle.Italic); y += 30f;
            string off = "";
            SuiteSettings gs = config.settings;
            if (!cs.enabled) off = "The Clothes section is switched off (its header tick), so these choices do nothing yet.";
            else if (!cs.follow.enabled && !cs.guard.enabled) off = "Move the clothes onto the body and Tuck flesh back inside the clothes are both off.";
            else if (!cs.follow.enabled) off = "Move the clothes onto the body is off, so Follow does nothing yet.";
            else if (!cs.guard.enabled) off = "Tuck flesh back inside the clothes is off, so Guard does nothing yet.";
            // the tuck only runs in the squish stage and only while the field is not the final stage
            if (cs.guard.enabled && (!gs.squish.enabled || gs.field.enabled))
                off += (off.Length > 0 ? " " : "") + "Tuck needs Squish on and Field off, so Guard does nothing yet.";
            if (off.Length > 0) RtText("Warn", off, pad, y, w - 2 * pad, 28f, 10, FontStyle.Italic);
            y += 32f;

            // one row of buttons that sets every listed garment at once
            float bw = 60f, gap = 4f;
            float nameW = (w - 2 * pad) - 4 * (bw + gap) - 4f;
            RtText("AllLbl", "All garments", pad, y + 3f, nameW, 18f, 11, FontStyle.Bold);
            ClothMode[] modes = new ClothMode[] { ClothMode.Off, ClothMode.Follow, ClothMode.Guard, ClothMode.Both };
            for (int k = 0; k < 4; k++)
            {
                ClothMode mk = modes[k];
                RtButton("All_" + k, mk.ToString(), pad + nameW + 4f + k * (bw + gap), y, bw, rowH,
                    delegate { SetAllGarments(rows, mk); });
            }
            y += rowH + 8f;

            ScrollRect sr;
            GameObject ct = MakeMgrList(garmentPanel, pad, y, w - 2 * pad, vpH, Mathf.Max(1, rows.Count) * step, out sr);
            garmentScroll = sr;
            rtParent = ct;
            if (rows.Count == 0) RtText("None", "no skinned meshes on this avatar yet", 4f, 0f, w - 2 * pad, rowH, 11, FontStyle.Italic);
            for (int i = 0; i < rows.Count; i++)
            {
                GarmentRow g = rows[i];
                string key = g.key;
                ClothMode cur = ClothRules.ModeOf(cs, key);
                float ry = i * step;
                RtText("N_" + i, g.label, 4f, ry + 3f, nameW - 4f, 18f, 11, FontStyle.Normal);
                for (int k = 0; k < 4; k++)
                {
                    ClothMode mk = modes[k];
                    bool on = mk == cur;
                    RtButton("M_" + i + "_" + k, on ? "[" + mk + "]" : mk.ToString(), nameW + 4f + k * (bw + gap), ry, bw, rowH,
                        delegate { SetGarmentMode(key, mk); },
                        on ? new Color(0.65f, 1f, 0.65f, 1f) : new Color(1f, 1f, 1f, 0.75f));
                }
            }
            rtParent = garmentPanel;
            PanelCloseX(garmentPanel, CloseGarmentPanel);
            if (rows.Count > visRows) sr.verticalNormalizedPosition = Mathf.Clamp01(garmentScrollPos);
        }

        float groupThreshold = 0.25f;

        void ForceRestDisplay()
        {
            for (int i = 0; i < proxies.Count; i++)
                for (int r = 0; r < proxies[i].sims.Count; r++) proxies[i].sims[r].ResetState();
            for (int i = 0; i < fldProxies.Count; i++) fldProxies[i].ResetState();
        }

        void RebindSel()
        {
            if (selProxy == null) return;
            for (int r = 0; r < selProxy.sims.Count; r++)
                selProxy.ResolveRegionRefs(selProxy.sims[r], boundAvatar, boundAnimator);
            selProxy.ResolveColliderMeshes(boundAvatar);
            // wobble, jell-o and field read their colliders and ref bone when their sims are built
            QueueStageRebuild(selProxy);
            // the field kept its old collider list until a restart
            int i = proxies.IndexOf(selProxy);
            if (i >= 0 && i < fldProxies.Count && fldProxies[i] != null && fldProxies[i].Alive)
                fldProxies[i].RefreshColliders(boundAvatar);
        }

        // ---------- UI helpers ----------
        void HookToggle(Toggle t, Action<bool> set)
        {
            if (t != null) t.onValueChanged.AddListener(v => { if (!suppress) set(v); });
        }
        void HookSlider(string key, float min, float max, Action<float> set)
        {
            Slider s = FindControl<Slider>("Slider_" + key);
            if (s == null) return;
            s.minValue = min; s.maxValue = max;
            sliders[key] = s;
            s.onValueChanged.AddListener(v => { if (!suppress) { PushParamUndo(key); set(v); SetValueLabel(key, v); } });

            // manual-entry box next to the slider: type a value, hit enter
            InputField inp = FindControl<InputField>("Value_" + key);
            if (inp != null)
            {
                valueInputs[key] = inp;
                inp.onEndEdit.AddListener(txt =>
                {
                    if (suppress) return;
                    // leaving the box without typing must not write the rounded label back
                    string shown;
                    if (shownText.TryGetValue(key, out shown) && txt == shown) return;
                    float v;
                    if (!float.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) { SetValueLabel(key, s.value); return; }
                    v = Mathf.Clamp(v, min, max);
                    s.value = v;              // fires the listener above (set + label)
                    SetValueLabel(key, v);
                });
            }
        }
        void HookRegionSlider(string key, float min, float max, Action<SuiteRegion, float> set, Func<SuiteRegion, float> get)
        {
            regionGetters[key] = get;
            HookSlider(key, min, max, v => { if (selRegion != null) set(selRegion, v); });
        }
        readonly Dictionary<string, Func<SuiteRegion, float>> regionGetters = new Dictionary<string, Func<SuiteRegion, float>>();
        readonly Dictionary<string, string> shownText = new Dictionary<string, string>();


        // Wires one stage's half-rate / half-rate-lerp / async row.
        // `get` hands back the stage block of the CURRENT config: a preset load or Reload
        // replaces the whole settings object, so a block captured at wire time went stale.
        void WirePerf(string prefix, Func<StageSettings> get, bool canAsync)
        {
            Toggle tHR = FindControl<Toggle>("Toggle_" + prefix + "_HalfRate");
            Toggle tHL = FindControl<Toggle>("Toggle_" + prefix + "_HalfRateLerp");
            Toggle tAS = FindControl<Toggle>("Toggle_" + prefix + "_AsyncSim");
            if (tHR != null) tHR.onValueChanged.AddListener(v =>
            {
                if (suppress) return;
                StageSettings st = get();
                st.halfRate = v;
                if (v && st.halfRateLerp)
                { st.halfRateLerp = false; suppress = true; if (tHL != null) tHL.isOn = false; suppress = false; }
            });
            if (tHL != null) tHL.onValueChanged.AddListener(v =>
            {
                if (suppress) return;
                StageSettings st = get();
                st.halfRateLerp = v;
                if (v && st.halfRate)
                { st.halfRate = false; suppress = true; if (tHR != null) tHR.isOn = false; suppress = false; }
            });
            if (tAS != null)
            {
                if (!canAsync)
                {
                    // The jell-o solver reads collider transforms while it steps, which a
                    // worker thread is not allowed to do, so this one stays off.
                    tAS.interactable = false;
                }
                else tAS.onValueChanged.AddListener(v => { if (!suppress) get().asyncSim = v; });
            }
            PushPerfToUI(prefix, get(), canAsync);
        }

        // the three frame-rate toggles of one stage, from the settings
        void PushPerfToUI(string prefix, StageSettings st, bool canAsync)
        {
            if (st == null) return;
            if (!canAsync) st.asyncSim = false;
            bool was = suppress;
            suppress = true;
            SetTog("Toggle_" + prefix + "_HalfRate", st.halfRate);
            SetTog("Toggle_" + prefix + "_HalfRateLerp", st.halfRateLerp);
            SetTog("Toggle_" + prefix + "_AsyncSim", canAsync && st.asyncSim);
            suppress = was;
        }


        // Put the saved settings INTO the controls. Everything here runs under `suppress`
        // so setting a value cannot fire the listener that would write it straight back.
        void PushSettingsToUI()
        {
            if (config == null || config.settings == null) return;
            SuiteSettings st = config.settings;
            suppress = true;

            SetSlider("remeshsize", st.jello.remeshSize);
            SetSlider("remeshpasses", st.jello.remeshPasses);
            SetSlider("projavg", st.jello.projAvg);
            SetSlider("proxysmooth", st.jello.proxySmooth);
            SetSlider("seamlevel", st.jello.seamLevel);
            SetSlider("seamrange", st.jello.seamRange);
            SetSlider("seammax", st.jello.seamMaxStretch);

            SetSlider("cagefollow", st.cloth.follow.range);
            SetSlider("cagefolx", st.cloth.follow.offsetX);
            SetSlider("cagefoly", st.cloth.follow.offsetY);
            SetSlider("cagefolz", st.cloth.follow.offsetZ);
            SetSlider("cagerigid", st.cloth.follow.rigidFloat);
            SetSlider("cagefloat", st.cloth.follow.floatDist);
            SetSlider("cagefit", st.cloth.follow.fitStrength);
            SetSlider("cageinflate", st.cloth.follow.inflate);
            SetSlider("cageinflatedyn", st.cloth.follow.inflateDyn);
            SetSlider("fillmax", st.cloth.follow.fillMax);
            SetSlider("anchormin", st.cloth.follow.anchorMin);
            SetSlider("cageminclear", st.cloth.follow.minClear);
            SetSlider("cagefolsharp", st.cloth.follow.folSharp);
            SetSlider("cagefolsm", st.cloth.follow.folSmooth);
            SetTog("Toggle_skinguard", st.cloth.follow.skinGuard);
            SetSlider("sggap", st.cloth.follow.guardGap);
            SetSlider("sgreach", st.cloth.follow.guardReach);
            SetSlider("sgsoft", st.cloth.follow.guardSoft);
            SetSlider("sgstr", st.cloth.follow.guardStrength);
            SetSlider("sgsunk", st.cloth.follow.guardSunk);
            SetSlider("jigstrength", st.jiggleStrength);
            SetSlider("jigsettle", st.jiggleSettle);
            SetSlider("cliprimfade", st.cloth.guard.rimFade);

            SetSlider("wob_substeps", st.wobble.substeps);
            SetSlider("jel_substeps", st.jello.substeps);
            SetSlider("sq_substeps", st.squish.substeps);
            PushPerfToUI("wob", st.wobble, true);
            PushPerfToUI("jel", st.jello, false);
            PushPerfToUI("sq", st.squish, true);
            SetTog("Toggle_NativeOff", st.nativeDisable);
            SetTog("Toggle_NativeScoped", st.nativeScoped);
            if (enabledToggle != null) enabledToggle.isOn = st.enabled;

            SetSlider("fld_remeshsize", st.field.remeshSize);
            SetSlider("fld_remeshpasses", st.field.remeshPasses);
            SetSlider("fld_projavg", st.field.projAvg);
            SetSlider("fld_proxysmooth", st.field.proxySmooth);
            SetTog("Toggle_fld_HalfRate", st.field.halfRate);
            SetTog("Toggle_fld_HalfRateLerp", st.field.halfRateLerp);

            SetTog("Toggle_useremesh", st.jello.useRemesh > 0.5f);
            SetTog("Toggle_cagepieces", st.jello.cagePieces);
            SetTog("Toggle_fld_cagepieces", st.field.cagePieces);
            SetTog("Toggle_cagedrive", st.cloth.follow.enabled);
            SetTog("Toggle_cagewhole", st.cloth.follow.bindWhole);
            SetTog("Toggle_bonefilter", st.cloth.follow.boneFilter);
            SetTog("Toggle_clothout", st.cloth.follow.clothOutside);
            SetTog("Toggle_clipguard", st.cloth.guard.enabled);
            PushTightFitToUI();
            // paint tools and the tuck sliders are not covered above
            SetSlider("radius", brushRadius);
            SetSlider("strength", brushStrength);
            SetSlider("overlayop", overlayOpacityVal);
            SetSlider("groupthr", groupThreshold);
            SetTog("Toggle_GroupChildren", groupChildren);
            SetSlider("clipclear", st.cloth.guard.clearance);
            SetSlider("cliprange", st.cloth.guard.range);
            SetSlider("clipstr", st.cloth.guard.strength);
            SetTog("Toggle_fld_AsyncSim", st.field.asyncSim);
            if (enabledToggle != null) enabledToggle.isOn = st.enabled;

            suppress = false;
            RefreshGarmentUi();
        }

        void SetSlider(string key, float v)
        {
            Slider sl;
            if (!sliders.TryGetValue(key, out sl) || sl == null) return;
            sl.value = Mathf.Clamp(v, sl.minValue, sl.maxValue);
            SetValueLabel(key, sl.value);
        }

        void SetTog(string name, bool v)
        {
            Toggle t = FindControl<Toggle>(name);
            if (t != null) t.isOn = v;
        }

        void SetValueLabel(string key, float v)
        {
            InputField inp;
            if (valueInputs.TryGetValue(key, out inp) && inp != null && !inp.isFocused)
            {
                // enough decimals for the slider's range, so small values are not rounded away
                Slider sl;
                float span = sliders.TryGetValue(key, out sl) && sl != null ? sl.maxValue - sl.minValue : 1f;
                inp.text = v.ToString(span <= 0.05f ? "0.0000" : span <= 0.3f ? "0.000" : "0.00", CultureInfo.InvariantCulture);
                shownText[key] = inp.text;
            }
        }

        // Unity dropdowns sometimes leave the closed caption blank after options rebuild
        // wire the caption Text permanently so Unity itself refreshes it on USER selection:
        // the prefab dropdowns ship with captionText unassigned, which is why the closed box
        // showed blank even though the value was set (ForceCaption only covered rebuilds)
        static void FixDropdown(Dropdown dd)
        {
            if (dd == null) return;
            Text cap = dd.captionText;
            if (cap == null)
            {
                Transform lbl = dd.transform.Find("Label");
                if (lbl != null) cap = lbl.GetComponent<Text>();
                if (cap == null)
                    for (int i = 0; i < dd.transform.childCount && cap == null; i++)
                        cap = dd.transform.GetChild(i).GetComponent<Text>();
                dd.captionText = cap;
            }
            if (cap != null)
            {
                if (cap.font == null) cap.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                cap.horizontalOverflow = HorizontalWrapMode.Overflow;
                cap.verticalOverflow = VerticalWrapMode.Overflow;
                if (cap.fontSize > 13 || cap.fontSize < 8) cap.fontSize = 12;
                cap.color = new Color(0.05f, 0.05f, 0.07f, 1f);
            }
            Dropdown captured = dd;
            dd.onValueChanged.AddListener(_ => ForceCaption(captured));
            ForceCaption(dd);
        }

        static void ForceCaption(Dropdown dd)
        {
            if (dd == null || dd.options.Count == 0) return;
            dd.RefreshShownValue();
            Text cap = dd.captionText;
            if (cap == null)
            {
                Transform lbl = dd.transform.Find("Label");
                if (lbl != null) cap = lbl.GetComponent<Text>();
            }
            if (cap != null)
            {
                int v = Mathf.Clamp(dd.value, 0, dd.options.Count - 1);
                cap.text = dd.options[v].text;
                cap.horizontalOverflow = HorizontalWrapMode.Overflow;
            }
        }
        void SetButtonCaption(string name, string caption)
        {
            Button b = FindControl<Button>(name);
            Text t = b != null ? b.GetComponentInChildren<Text>(true) : null;
            if (t != null) t.text = caption;
        }

        void WireButton(string name, UnityEngine.Events.UnityAction act)
        {
            Button b = FindControl<Button>(name);
            if (b != null) b.onClick.AddListener(act);
        }

        T FindControl<T>(string name) where T : Component
        {
            if (window == null) return null;
            Transform t = FindDeep(window.transform, name);
            return t != null ? t.GetComponent<T>() : null;
        }
        static Transform FindDeep(Transform root, string name)
        {
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform r = FindDeep(root.GetChild(i), name);
                if (r != null) return r;
            }
            return null;
        }
        void SetStatus(string msg) { if (statusLabel != null) statusLabel.text = msg; }

        // ---------- mesh / region management ----------
        void RefreshMeshList()
        {
            if (meshDropdown == null || boundAvatar == null) return;
            List<string> opts = new List<string>();
            SkinnedMeshRenderer[] rends = boundAvatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < rends.Length; i++)
            {
                bool on = false;
                for (int m = 0; m < config.meshes.Count; m++) if (config.meshes[m].mesh == rends[i].name && config.meshes[m].enabled) { on = true; break; }
                opts.Add((on ? "● " : "") + rends[i].name);
            }
            suppress = true;
            meshDropdown.ClearOptions(); meshDropdown.AddOptions(opts);
            int sel = 0;
            if (selMesh != null)
                for (int i = 0; i < rends.Length; i++) if (rends[i].name == selMesh.mesh) { sel = i; break; }
            meshDropdown.value = sel; ForceCaption(meshDropdown);
            if (colMeshDropdown != null)
            {
                List<string> cm = new List<string>();
                cm.Add("(all meshes)");
                for (int i = 0; i < rends.Length; i++) if (rends[i] != null) cm.Add(rends[i].name);
                colMeshDropdown.ClearOptions(); colMeshDropdown.AddOptions(cm);
                colMeshDropdown.value = 0; ForceCaption(colMeshDropdown);
            }
            if (colBoneDropdown != null)
            {
                // every bone that skins any mesh, deduped + sorted: an actual picker
                // instead of typing bone names by hand
                HashSet<string> bset = new HashSet<string>();
                for (int i = 0; i < rends.Length; i++)
                {
                    if (rends[i] == null || rends[i].bones == null) continue;
                    foreach (Transform b in rends[i].bones) if (b != null) bset.Add(b.name);
                }
                List<string> bl = new List<string>(bset);
                bl.Sort(System.StringComparer.OrdinalIgnoreCase);
                bl.Insert(0, "(pick bone)");
                colBoneDropdown.ClearOptions(); colBoneDropdown.AddOptions(bl);
                colBoneDropdown.value = 0; ForceCaption(colBoneDropdown);
            }
            suppress = false;
            RefreshRegionList();
            RefreshGroupList();
            RefreshGarmentUi();
        }

        string MeshNameAt(int index)
        {
            if (boundAvatar == null) return null;
            SkinnedMeshRenderer[] rends = boundAvatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            if (index < 0 || index >= rends.Length) return null;
            return rends[index].name;
        }

        void OnMeshSelected(int index)
        {
            if (suppress) return;
            string nm = MeshNameAt(index);
            if (nm == null) return;
            selMesh = null; selProxy = null;
            for (int m = 0; m < config.meshes.Count; m++) if (config.meshes[m].mesh == nm) selMesh = config.meshes[m];
            for (int p = 0; p < proxies.Count; p++) if (proxies[p].cfg == selMesh) selProxy = proxies[p];
            selRegion = (selMesh != null && selMesh.regions.Count > 0) ? selMesh.regions[0] : null;
            ApplyOverlayToSel();   // the heat map follows the mesh that is selected
            CloseApplyPanel();   // its source/target lists are stale now
            RefreshRegionList(); RefreshGroupList(); PushRegionToUI();
        }

        void OnEnableMesh()
        {
            if (meshDropdown == null) return;
            string nm = MeshNameAt(meshDropdown.value);
            if (nm == null) { SetStatus("no mesh selected"); return; }
            SquishMesh sm = null;
            for (int m = 0; m < config.meshes.Count; m++) if (config.meshes[m].mesh == nm) sm = config.meshes[m];
            if (sm == null) { sm = new SquishMesh(); sm.mesh = nm; config.meshes.Add(sm); }
            sm.enabled = true;
            if (sm.regions.Count == 0) { SuiteRegion r = new SuiteRegion(); r.name = "region 1"; sm.regions.Add(r); }
            selMesh = sm; selRegion = sm.regions[0];
            Rebind(); RefreshMeshList(); PushRegionToUI();
            SetStatus("squish enabled on '" + nm + "'. Paint a region, then Save");
        }

        void OnDisableMesh()
        {
            if (selMesh == null) { SetStatus("squish is not enabled on this mesh"); return; }
            selMesh.enabled = false;
            Rebind(); RefreshMeshList();
            SetStatus("squish disabled on '" + selMesh.mesh + "'");
        }

        void RefreshRegionList()
        {
            if (regionDropdown == null) return;
            List<string> opts = new List<string>();
            if (selMesh != null)
                for (int r = 0; r < selMesh.regions.Count; r++) opts.Add(selMesh.regions[r].name);
            if (opts.Count == 0) opts.Add("(none)");
            suppress = true;
            regionDropdown.ClearOptions(); regionDropdown.AddOptions(opts);
            int sel = selMesh != null ? selMesh.regions.IndexOf(selRegion) : -1;
            regionDropdown.value = Mathf.Max(0, sel); regionDropdown.RefreshShownValue();
            suppress = false;
            PushRegionToUI();
            RefreshCopyRegionList();
        }

        void OnRegionSelected(int index)
        {
            if (suppress || selMesh == null) return;
            if (index >= 0 && index < selMesh.regions.Count) selRegion = selMesh.regions[index];
            PushRegionToUI();
            RefreshCopyRegionList();
            if (selProxy != null && selProxy.overlayOn) selProxy.RefreshOverlayColors(selRegion);
        }

        void OnAddRegion()
        {
            if (selMesh == null) { SetStatus("enable squish on a mesh first"); return; }
            SuiteRegion r = new SuiteRegion(); r.name = "region " + (selMesh.regions.Count + 1);
            selMesh.regions.Add(r); selRegion = r;
            Rebind(); RefreshRegionList();
            SetStatus("added '" + r.name + "'. Paint weights or select from a bone group");
        }

        void OnRemoveRegion()
        {
            if (selMesh == null || selRegion == null) return;
            string nm = selRegion.name;
            selMesh.regions.Remove(selRegion);
            selRegion = selMesh.regions.Count > 0 ? selMesh.regions[0] : null;
            CloseApplyPanel();
            Rebind(); RefreshRegionList();
            SetStatus("removed region '" + nm + "'");
        }

        SuiteRegion mutedFor;
        float lightT;

        void PushRegionToUI()
        {
            if (selRegion == null) return;
            suppress = true;
            if (regionNameInput != null) regionNameInput.text = selRegion.name;
            if (refBoneInput != null) refBoneInput.text = selRegion.refBone ?? "";
            if (refBoneDropdown != null)
            {
                int sel = 0;
                for (int i = 1; i < refBoneOptions.Count; i++)
                    if (refBoneOptions[i] == selRegion.refBone) { sel = i; break; }
                refBoneDropdown.value = sel; refBoneDropdown.RefreshShownValue();
            }
            if (regionEnabledToggle != null) regionEnabledToggle.isOn = selRegion.enabled;
            if (gravityPoseToggle != null) gravityPoseToggle.isOn = selRegion.gravityPoseOnly;
            foreach (KeyValuePair<string, Func<SuiteRegion, float>> kv in regionGetters)
            {
                Slider s;
                if (sliders.TryGetValue(kv.Key, out s) && s != null)
                { s.value = kv.Value(selRegion); SetValueLabel(kv.Key, s.value); }
            }
            PushFieldTogglesToUI();
            suppress = false;
            if (mutedFor != selRegion)   // values a light zeroed belong to the region they came from
            {
                mutedFor = selRegion;
                for (int i = 0; i < sections.Count; i++) sections[i].muted.Clear();
            }
            RefreshSectionTicks();   // the lights show this region, not the one before
            RefreshColliderList();
        }

        // ---------- vertex groups (skin-weight quick select) ----------
        void RefreshGroupList()
        {
            List<string> bones = selProxy != null ? selProxy.BoneNamesWithWeights() : new List<string>();
            // legacy dropdown (removed from the window; kept null-safe)
            if (groupDropdown != null)
            {
                suppress = true;
                groupDropdown.ClearOptions();
                groupDropdown.AddOptions(bones.Count > 0 ? bones : new List<string> { "(no mesh)" });
                groupDropdown.value = 0; groupDropdown.RefreshShownValue();
                suppress = false;
            }
            // ref-bone dropdown: "(auto)" + every skinned bone of this mesh
            if (refBoneDropdown != null)
            {
                refBoneOptions = new List<string>(); refBoneOptions.Add("(auto: highest weight)");
                refBoneOptions.AddRange(bones);
                suppress = true;
                refBoneDropdown.ClearOptions(); refBoneDropdown.AddOptions(refBoneOptions);
                int rsel = 0;
                if (selRegion != null)
                    for (int i = 1; i < refBoneOptions.Count; i++)
                        if (refBoneOptions[i] == selRegion.refBone) { rsel = i; break; }
                refBoneDropdown.value = rsel; refBoneDropdown.RefreshShownValue();   // the list is rebuilt here, so show the region's own choice
                suppress = false;
            }
            groupSel.Clear();
        }

        // ----- multi vertex-group picker (checkbox panel) -----
        GameObject groupPanel;
        ScrollRect groupScroll;
        float groupScrollPos = 1f;   // 1 = top; remembered across the per-click rebuilds
        readonly HashSet<string> groupSel = new HashSet<string>();
        List<string> lastGroupPick = new List<string>();   // remembered for apply-to-meshes

        void SaveGroupScroll() { if (groupScroll != null) groupScrollPos = groupScroll.verticalNormalizedPosition; }

        void OpenGroupPanel()
        {
            if (selProxy == null || selRegion == null) { SetStatus("select a mesh and a region first"); return; }
            if (groupPanel != null) { Destroy(groupPanel); groupPanel = null; return; }
            BuildGroupPanel();
        }

        void BuildGroupPanel()
        {
            List<string> bones = selProxy.BoneNamesWithWeights();
            if (bones.Count == 0) { SetStatus("This mesh has no bones to pick from."); return; }
            float w = 320f, rowH = 22f, pad = 10f;
            int visRows = FitRows(bones.Count, 66f + rowH + 46f, rowH, 24);
            float vpH = visRows * rowH;
            float h = 66f + rowH + vpH + 46f;

            groupPanel = new GameObject("SquishGroupPanel", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform prt = groupPanel.GetComponent<RectTransform>();
            prt.SetParent(window.transform.parent, false);
            prt.anchorMin = prt.anchorMax = new Vector2(0.5f, 0.5f);
            prt.pivot = new Vector2(0.5f, 0.5f);
            prt.sizeDelta = new Vector2(w, h);
            prt.anchoredPosition = ClampPanelPos(new Vector2(-260f, 0f), h);
            groupPanel.GetComponent<Image>().color = new Color(0.10f, 0.09f, 0.14f, 0.98f);
            groupPanel.AddComponent<SquishWindowDrag>();
            groupPanel.transform.SetAsLastSibling();
            rtParent = groupPanel;

            float y = pad;
            RtText("Title", "Pick vertex groups for '" + selRegion.name + "'", pad, y, w - 2 * pad, 20f, 13, FontStyle.Bold); y += 24f;
            RtText("Sub", "All ticked groups are used" + (groupChildren ? ", plus the bones under them" : "")
                + (bones.Count > visRows ? ". Scroll to see all " + bones.Count : ""), pad, y, w - 2 * pad, 16f, 10, FontStyle.Italic); y += 20f;

            float half = (w - 2 * pad - 6f) / 2f;
            RtButton("All", "All", pad, y, half, rowH, () => { groupSel.Clear(); for (int i = 0; i < bones.Count; i++) groupSel.Add(bones[i]); SaveGroupScroll(); RebuildGroupPanel(); });
            RtButton("None", "None", pad + half + 6f, y, half, rowH, () => { groupSel.Clear(); SaveGroupScroll(); RebuildGroupPanel(); }); y += rowH + 4f;

            // scrollable bone list (mouse wheel or drag), every skinned bone
            GameObject vp = new GameObject("VP", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(RectMask2D));
            RectTransform vprt = vp.GetComponent<RectTransform>();
            vprt.SetParent(groupPanel.transform, false);
            vprt.anchorMin = vprt.anchorMax = new Vector2(0f, 1f); vprt.pivot = new Vector2(0f, 1f);
            vprt.sizeDelta = new Vector2(w - 2 * pad, vpH);
            vprt.anchoredPosition = new Vector2(pad, -y);
            vp.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.02f);

            GameObject ct = new GameObject("CT", typeof(RectTransform));
            RectTransform ctrt = ct.GetComponent<RectTransform>();
            ctrt.SetParent(vp.transform, false);
            ctrt.anchorMin = new Vector2(0f, 1f); ctrt.anchorMax = new Vector2(0f, 1f); ctrt.pivot = new Vector2(0f, 1f);
            ctrt.sizeDelta = new Vector2(w - 2 * pad, bones.Count * rowH);
            ctrt.anchoredPosition = Vector2.zero;

            ScrollRect sr = vp.AddComponent<ScrollRect>();
            sr.content = ctrt; sr.viewport = vprt;
            sr.horizontal = false; sr.vertical = true;
            sr.movementType = ScrollRect.MovementType.Clamped;
            sr.scrollSensitivity = 24f;
            groupScroll = sr;

            rtParent = ct;
            for (int i = 0; i < bones.Count; i++)
            {
                string nm = bones[i];
                bool on = groupSel.Contains(nm);
                RtTick("G_" + nm, nm, 0f, i * rowH, w - 2 * pad, rowH, on,
                    () => { if (!groupSel.Remove(nm)) groupSel.Add(nm); SaveGroupScroll(); RebuildGroupPanel(); }, false);
            }
            rtParent = groupPanel;
            y += vpH + 6f;
            // Select gets the whole row: the X in the top-right corner closes the panel now
            RtButton("Sel", "Select (" + groupSel.Count + " groups)", pad, y, w - 2 * pad, 30f, OnGroupsApply, new Color(0.7f, 1f, 0.7f, 1f));
            PanelCloseX(groupPanel, () => { Destroy(groupPanel); groupPanel = null; });

            // restore where the user was scrolled before this click's rebuild
            if (bones.Count > visRows) sr.verticalNormalizedPosition = Mathf.Clamp01(groupScrollPos);
        }

        void RebuildGroupPanel() { if (groupPanel != null) { Destroy(groupPanel); groupPanel = null; } BuildGroupPanel(); }

        void OnGroupsApply()
        {
            if (selProxy == null || selRegion == null || groupSel.Count == 0) { SetStatus("tick at least one group"); return; }
            PushUndo(selRegion);
            lastGroupPick = new List<string>(groupSel);
            selRegion.srcBones = new List<string>(lastGroupPick);   // consumers filter cloth by these
            MeshProxy.SelectFromBoneGroups(selProxy.smr, selRegion, lastGroupPick, groupThreshold, groupChildren);
            AfterWeightEdit(selRegion);
            Destroy(groupPanel); groupPanel = null;
            SetStatus("Region '" + selRegion.name + "' now uses " + lastGroupPick.Count + " group(s)"
                + (groupChildren ? " and the bones under them" : "") + " (" + selRegion.vertIndex.Count + " points painted): " + MeshProxy.lastPickReport);
        }

        void OnClearWeights()
        {
            if (selRegion == null) return;
            PushUndo(selRegion);
            selRegion.vertIndex.Clear(); selRegion.weight.Clear();
            AfterWeightEdit(selRegion);
            SetStatus("weights cleared");
        }

        // Scale the region's paint so its strongest vert is 1, keeping the shape. A region
        // picked from bone weights can top out far below 1 (thighs at 0.19, for example), and every
        // stage multiplies by the paint, so such a region barely moves at any setting.
        void OnNormalizeWeights()
        {
            if (selRegion == null) { SetStatus("select a mesh and a region first"); return; }
            float mx = 0f;
            for (int i = 0; i < selRegion.weight.Count; i++) if (selRegion.weight[i] > mx) mx = selRegion.weight[i];
            if (mx <= 1e-4f) { SetStatus("nothing painted to normalize"); return; }
            if (mx >= 0.999f) { SetStatus("already full strength (strongest = " + (mx * 100f).ToString("0") + "%)"); return; }
            PushUndo(selRegion);
            float k = 1f / mx;
            for (int i = 0; i < selRegion.weight.Count; i++) selRegion.weight[i] = Mathf.Clamp01(selRegion.weight[i] * k);
            AfterWeightEdit(selRegion);
            SetStatus("normalized '" + selRegion.name + "': strongest was " + (mx * 100f).ToString("0") + "%, now 100% (shape kept)");
        }

        // ==================== region presets / copy ====================
        // A region's whole tuning (wobble, jell-o, squish and field blocks) as a named preset
        // that can go onto any other region, plus a straight copy from another region. Paint,
        // colliders, the name and picked ripple points stay with the region they belong to.
        public class RegionPreset
        {
            public string savedFrom = "";
            public string savedAt = "";
            public bool gravityPoseOnly = true;
            public WobbleRegion wobble;
            public JelloRegion jello;
            public SoftBodySuite.SquishRegion squish;
            public FieldRegion field;
        }
        public class RegionPresetFile
        {
            public Dictionary<string, RegionPreset> presets = new Dictionary<string, RegionPreset>();
        }
        const string REGION_PRESET_FILE = "softfleshfield.regionpresets.json";
        RegionPresetFile regPresets;
        Dropdown regPresetDropdown, copyRegionDropdown;
        InputField regPresetNameInput;
        readonly List<SuiteRegion> copyRegionList = new List<SuiteRegion>();

        static string BlocksJson(SuiteRegion r)
        {
            if (r == null) return null;
            RegionPreset p = new RegionPreset();
            p.gravityPoseOnly = r.gravityPoseOnly;
            p.wobble = r.wobble; p.jello = r.jello; p.squish = r.squish; p.field = r.field;
            return JsonConvert.SerializeObject(p);
        }

        static void ApplyBlocks(RegionPreset p, SuiteRegion dst)
        {
            if (p == null || dst == null) return;
            // picked ripple points are vertex numbers on THIS region's mesh: never carried over
            List<int> keepPts = dst.field != null ? dst.field.ripplePoints : null;
            if (p.wobble != null) CopyStageParams(p.wobble, dst.wobble);
            if (p.jello != null) CopyStageParams(p.jello, dst.jello);
            if (p.squish != null) CopyStageParams(p.squish, dst.squish);
            if (p.field != null) CopyStageParams(p.field, dst.field);
            if (dst.field != null) dst.field.ripplePoints = keepPts != null ? keepPts : new List<int>();
            dst.gravityPoseOnly = p.gravityPoseOnly;
            dst.Sync();   // the stage blocks mirror that flag
        }

        static void RestoreBlocks(SuiteRegion dst, string json)
        {
            RegionPreset p = null;
            try { p = JsonConvert.DeserializeObject<RegionPreset>(json); } catch (Exception) { p = null; }
            if (p == null) return;
            List<int> keepPts = dst.field != null ? dst.field.ripplePoints : null;
            ApplyBlocks(p, dst);
            // undo restores the points too (ApplyBlocks keeps the current ones)
            if (p.field != null && p.field.ripplePoints != null && dst.field != null) dst.field.ripplePoints = new List<int>(p.field.ripplePoints);
            else if (dst.field != null && keepPts != null) dst.field.ripplePoints = keepPts;
        }

        string RegPresetPath() { return Path.Combine(Application.persistentDataPath, REGION_PRESET_FILE); }

        void LoadRegPresets()
        {
            regPresets = null;
            try
            {
                if (File.Exists(RegPresetPath()))
                    regPresets = JsonConvert.DeserializeObject<RegionPresetFile>(File.ReadAllText(RegPresetPath()));
            }
            catch (Exception e) { Debug.LogWarning("[SfxField] region presets unreadable, starting empty: " + e.Message); }
            if (regPresets == null) regPresets = new RegionPresetFile();
            if (regPresets.presets == null) regPresets.presets = new Dictionary<string, RegionPreset>();
        }

        bool SaveRegPresets()
        {
            try
            {
                string p = RegPresetPath(), tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(regPresets, Formatting.Indented), new System.Text.UTF8Encoding(false));
                if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
                return true;
            }
            catch (Exception e) { SetStatus("could not save region presets: " + e.Message); return false; }
        }

        void SetupRegionPresetUi()
        {
            LoadRegPresets();
            regPresetDropdown = FindControl<Dropdown>("Dropdown_RegPreset");
            regPresetNameInput = FindControl<InputField>("Input_RegPresetName");
            copyRegionDropdown = FindControl<Dropdown>("Dropdown_CopyRegion");
            FixDropdown(regPresetDropdown); FixDropdown(copyRegionDropdown);
            WireButton("Button_RegPresetSave", OnRegPresetSave);
            WireButton("Button_RegPresetApply", OnRegPresetApply);
            WireButton("Button_RegPresetDelete", OnRegPresetDelete);
            WireButton("Button_CopyRegion", OnCopyRegion);
            WireButton("Button_NormalizeWeights", OnNormalizeWeights);
            int found = 0;
            string[] names = { "Dropdown_RegPreset", "Input_RegPresetName", "Dropdown_CopyRegion", "Button_RegPresetSave",
                               "Button_RegPresetApply", "Button_RegPresetDelete", "Button_CopyRegion", "Button_NormalizeWeights" };
            for (int i = 0; i < names.Length; i++) if (FindDeep(window.transform, names[i]) != null) found++;
            Debug.Log("[SfxField] region presets UI: " + found + "/" + names.Length + " controls found, "
                + regPresets.presets.Count + " saved region preset(s)");
            AddTooltips(SuiteTips.All());
            RefreshRegPresetList(null);
            RefreshCopyRegionList();
            try
            {
                if (File.Exists(Path.Combine(Application.persistentDataPath, "softfleshfield.selftest.on"))) RegionPresetSelfTest();
            }
            catch (Exception e) { Debug.LogWarning("[SfxField] region preset self-test threw: " + e); }
        }

        // Proves save -> file -> load -> apply -> undo round-trips every value, with no
        // clicking. Runs only while softfleshfield.selftest.on exists; never touches the
        // user's regions or preset file (it works on fresh copies and a temp file).
        void RegionPresetSelfTest()
        {
            SuiteRegion src = null;
            if (config != null && config.meshes != null)
                for (int m = 0; m < config.meshes.Count && src == null; m++)
                    if (config.meshes[m] != null && config.meshes[m].regions != null)
                        for (int r = 0; r < config.meshes[m].regions.Count; r++)
                            if (config.meshes[m].regions[r].vertIndex.Count > 0) { src = config.meshes[m].regions[r]; break; }
            if (src == null) { Debug.Log("[SfxField] SELFTEST region presets: no painted region to test with"); return; }
            string want = BlocksJson(src);
            // 1) preset through a real file
            RegionPresetFile f = new RegionPresetFile();
            RegionPreset p = JsonConvert.DeserializeObject<RegionPreset>(want);
            f.presets["selftest"] = p;
            string tmp = Path.Combine(Application.persistentDataPath, "softfleshfield.selftest.tmp.json");
            File.WriteAllText(tmp, JsonConvert.SerializeObject(f, Formatting.Indented));
            RegionPresetFile back = JsonConvert.DeserializeObject<RegionPresetFile>(File.ReadAllText(tmp));
            File.Delete(tmp);
            // 2) apply onto a fresh region and compare (picked points are excluded by design)
            SuiteRegion dst = new SuiteRegion();
            dst.field.ripplePoints.Add(123);
            ApplyBlocks(back.presets["selftest"], dst);
            bool ptsKept = dst.field.ripplePoints.Count == 1 && dst.field.ripplePoints[0] == 123;
            dst.field.ripplePoints = new List<int>(src.field.ripplePoints);
            string got = BlocksJson(dst);
            // 3) undo path
            SuiteRegion und = new SuiteRegion();
            RestoreBlocks(und, want);
            string gotU = BlocksJson(und);
            string diff = FirstDiff(want, got), diffU = FirstDiff(want, gotU);
            Debug.Log("[SfxField] SELFTEST region presets (from '" + src.name + "', " + want.Length + " chars): "
                + (diff == null ? "apply PASS" : "apply FAIL at " + diff)
                + ", " + (diffU == null ? "undo PASS" : "undo FAIL at " + diffU)
                + ", " + (ptsKept ? "picked points kept PASS" : "picked points FAIL"));
        }

        static string FirstDiff(string a, string b)
        {
            if (a == b) return null;
            int i = 0, n = Mathf.Min(a.Length, b.Length);
            while (i < n && a[i] == b[i]) i++;
            int s0 = Mathf.Max(0, i - 60);
            return "char " + i + ": ..." + a.Substring(s0, Mathf.Min(120, a.Length - s0)) + " | vs | " + b.Substring(s0, Mathf.Min(120, b.Length - s0));
        }

        void RefreshRegPresetList(string keep)
        {
            if (regPresetDropdown == null || regPresets == null) return;
            List<string> names = new List<string>(regPresets.presets.Keys);
            names.Sort(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 0) names.Add("(no region presets)");
            suppress = true;
            regPresetDropdown.ClearOptions(); regPresetDropdown.AddOptions(names);
            int at = string.IsNullOrEmpty(keep) ? -1 : names.IndexOf(keep);
            regPresetDropdown.value = at >= 0 ? at : 0;
            ForceCaption(regPresetDropdown);
            suppress = false;
        }

        string SelectedRegPreset()
        {
            if (regPresetDropdown == null || regPresets == null) return null;
            List<string> names = new List<string>(regPresets.presets.Keys);
            names.Sort(StringComparer.OrdinalIgnoreCase);
            int v = regPresetDropdown.value;
            return (v >= 0 && v < names.Count) ? names[v] : null;
        }

        void RefreshCopyRegionList()
        {
            if (copyRegionDropdown == null) return;
            copyRegionList.Clear();
            List<string> opts = new List<string>();
            opts.Add("(pick a region)");
            if (config != null && config.meshes != null)
                for (int m = 0; m < config.meshes.Count; m++)
                {
                    SquishMesh sm = config.meshes[m];
                    if (sm == null || sm.regions == null) continue;
                    for (int r = 0; r < sm.regions.Count; r++)
                    {
                        SuiteRegion reg = sm.regions[r];
                        if (reg == null || reg == selRegion) continue;
                        copyRegionList.Add(reg);
                        opts.Add(sm.mesh + " / " + reg.name);
                    }
                }
            suppress = true;
            copyRegionDropdown.ClearOptions(); copyRegionDropdown.AddOptions(opts);
            copyRegionDropdown.value = 0; ForceCaption(copyRegionDropdown);
            suppress = false;
        }

        void OnRegPresetSave()
        {
            if (selRegion == null) { SetStatus("select a region first"); return; }
            if (regPresets == null) LoadRegPresets();
            string name = regPresetNameInput != null ? regPresetNameInput.text.Trim() : "";
            if (name.Length == 0) name = SelectedRegPreset();
            if (string.IsNullOrEmpty(name)) { SetStatus("type a name for the region preset first"); return; }
            RegionPreset p = JsonConvert.DeserializeObject<RegionPreset>(BlocksJson(selRegion));   // a detached copy
            if (p.field != null) p.field.ripplePoints = new List<int>();
            p.savedFrom = (selMesh != null ? selMesh.mesh : "?") + " / " + selRegion.name;
            p.savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            regPresets.presets[name] = p;
            if (!SaveRegPresets()) return;
            if (regPresetNameInput != null) regPresetNameInput.text = "";
            RefreshRegPresetList(name);
            SetStatus("region preset '" + name + "' saved from '" + selRegion.name + "'");
        }

        void OnRegPresetApply()
        {
            if (selRegion == null) { SetStatus("select a region first"); return; }
            string name = SelectedRegPreset();
            RegionPreset p;
            if (string.IsNullOrEmpty(name) || regPresets == null || !regPresets.presets.TryGetValue(name, out p))
            { SetStatus("no region preset picked"); return; }
            PushParamUndo("regionpreset");
            ApplyBlocks(p, selRegion);
            PushRegionToUI();
            SaveConfig();
            SetStatus("region preset '" + name + "' applied to '" + selRegion.name + "' (paint and colliders kept; Undo reverts)");
        }

        void OnRegPresetDelete()
        {
            string name = SelectedRegPreset();
            if (string.IsNullOrEmpty(name) || regPresets == null || !regPresets.presets.Remove(name))
            { SetStatus("no region preset picked"); return; }
            SaveRegPresets();
            RefreshRegPresetList(null);
            SetStatus("region preset '" + name + "' deleted");
        }

        void OnCopyRegion()
        {
            if (selRegion == null) { SetStatus("select a region first"); return; }
            int idx = copyRegionDropdown != null ? copyRegionDropdown.value - 1 : -1;
            if (idx < 0 || idx >= copyRegionList.Count) { SetStatus("pick a region to copy from"); return; }
            SuiteRegion src = copyRegionList[idx];
            RegionPreset p = JsonConvert.DeserializeObject<RegionPreset>(BlocksJson(src));
            PushParamUndo("copyregion");
            ApplyBlocks(p, selRegion);
            PushRegionToUI();
            SaveConfig();
            SetStatus("copied the settings of '" + src.name + "' into '" + selRegion.name + "' (paint and colliders kept; Undo reverts)");
        }

        void OnBlurWeights()
        {
            if (selProxy == null || selRegion == null) { SetStatus("select a mesh and a region first"); return; }
            if (selRegion.vertIndex.Count == 0) { SetStatus("nothing painted to blur"); return; }
            PushUndo(selRegion);
            selProxy.BlurRegion(selRegion, 0.6f);
            AfterWeightEdit(selRegion);
            SetStatus("blurred (" + selRegion.vertIndex.Count + " points). Click again for more");
        }

        // ---------- colliders ----------
        void RefreshColliderList()
        {
            if (colliderDropdown == null) return;
            List<string> opts = new List<string>();
            if (selRegion != null)
                for (int c = 0; c < selRegion.colliders.Count; c++)
                {
                    SquishCollider sc = selRegion.colliders[c];
                    string label = string.IsNullOrEmpty(sc.mesh) ? sc.bone : "[mesh] " + sc.mesh;
                    opts.Add(label + " (r=" + sc.radius.ToString("0.00") + ")");
                }
            if (opts.Count == 0) opts.Add("(none)");
            suppress = true;
            colliderDropdown.ClearOptions(); colliderDropdown.AddOptions(opts);
            colliderDropdown.value = 0; ForceCaption(colliderDropdown);
            suppress = false;
        }

        void OnAddCollider()
        {
            if (selRegion == null) return;
            string bone = "";
            if (colBoneDropdown != null && colBoneDropdown.value > 0)
                bone = colBoneDropdown.options[colBoneDropdown.value].text;
            if (string.IsNullOrEmpty(bone) && colBoneInput != null) bone = colBoneInput.text.Trim();
            if (string.IsNullOrEmpty(bone)) { SetStatus("pick a bone in the dropdown first"); return; }
            float rad = 0.015f;   // what the empty box hints at
            float parsed;
            if (colRadiusInput != null && float.TryParse(colRadiusInput.text, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) rad = parsed;
            SquishCollider c = new SquishCollider(); c.bone = bone; c.radius = Mathf.Max(0.005f, rad);
            selRegion.colliders.Add(c);
            RebindSel(); RefreshColliderList();
            SetStatus("collider '" + bone + "' added. Save to keep");
        }

        // Add the mesh currently shown in the Mesh dropdown as a WHOLE-MESH collider for
        // the selected region (its animated surface squishes the region; if it's the
        // region's own mesh, the painted verts are excluded so hands still poke chest).
        void OnAddMeshCollider()
        {
            if (selRegion == null) { SetStatus("select a region first"); return; }
            string nm = null;
            if (colMeshDropdown != null && colMeshDropdown.options.Count > 0)
                nm = colMeshDropdown.options[colMeshDropdown.value].text;
            if (nm == "(all meshes)") nm = "*";   // one collider entry covering EVERY skinned mesh
            else if (string.IsNullOrEmpty(nm) || nm.StartsWith("(")) { SetStatus("pick a collider mesh in the dropdown"); return; }
            float rad = 0.015f;
            float parsedM;
            if (colRadiusInput != null && float.TryParse(colRadiusInput.text, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedM)) rad = parsedM;
            SquishCollider c = new SquishCollider();
            c.mesh = nm; c.radius = Mathf.Clamp(rad, 0.004f, 0.1f);
            selRegion.colliders.Add(c);
            Rebind(); RefreshColliderList();
            SetStatus("mesh collider '" + nm + "' added (r=" + c.radius.ToString("0.000") + "). Save to keep");
        }

        void OnRemoveCollider()
        {
            if (selRegion == null || colliderDropdown == null || selRegion.colliders.Count == 0) return;
            int i = Mathf.Clamp(colliderDropdown.value, 0, selRegion.colliders.Count - 1);
            selRegion.colliders.RemoveAt(i);
            RebindSel(); RefreshColliderList();
        }

        // ==================== sim cage view ====================
        // One switch for both cages: the jell-o cage (blue to red) and the field cages (green to
        // yellow). The proxies read the static flags every frame, so the view survives a rebind,
        // a rebuilt cage, a stage swap and a new avatar; this only flips the flags and reports.
        bool cageWasBuilding;
        float cageWatchAt;

        void OnShowCage()
        {
            try
            {
                bool on = !JelloProxy.showCage;
                JelloProxy.showCage = on;
                FieldProxy.showCage = on;
                cageWasBuilding = CageBuildingNow();
                SetStatus(CageReport());
            }
            catch (Exception e) { SetStatus("cage view failed: " + e.Message); }
        }

        bool CageBuildingNow()
        {
            for (int i = 0; i < jelProxies.Count; i++)
                if (jelProxies[i] != null && jelProxies[i].Alive && jelProxies[i].CageBuilding) return true;
            for (int i = 0; i < fldProxies.Count; i++)
                if (fldProxies[i] != null && fldProxies[i].Alive && fldProxies[i].CagesBuilding > 0) return true;
            return false;
        }

        string CageReport()
        {
            if (!JelloProxy.showCage) return "sim cage view OFF";
            SuiteSettings st = config != null ? config.settings : null;
            if (st == null || boundAvatar == null || jelProxies.Count == 0)
                return "sim cage view ON, but no mesh is bound yet (it shows up once one is)";
            int jPts = 0, jBuild = 0, jAlive = 0;
            for (int i = 0; i < jelProxies.Count; i++)
            {
                JelloProxy jp = jelProxies[i];
                if (jp == null || !jp.Alive) continue;
                jAlive++; jPts += jp.CagePoints; if (jp.CageBuilding) jBuild++;
            }
            string j;
            if (st.jello.useRemesh <= 0.5f) j = "Jell-o has no cage (it simulates the body directly, tick 'Simulate on a remeshed cage')";
            else if (jBuild > 0) j = "Jell-o cage still building";
            else if (jPts > 0) j = "Jell-o cage (blue to red) " + jPts + " points" + (st.jello.enabled ? "" : ", Jell-o stage is off");
            else j = "Jell-o has no cage (no painted region with Jell-o on)";
            int fPts = 0, fBuild = 0, fRegions = 0;
            for (int i = 0; i < fldProxies.Count; i++)
            {
                FieldProxy fp = fldProxies[i];
                if (fp == null || !fp.Alive) continue;
                fPts += fp.CagePoints; fBuild += fp.CagesBuilding; fRegions += fp.RegionCount;
            }
            string f;
            if (!st.field.enabled) f = "Field stage is off, so no Field cage";
            else if (fRegions == 0) f = "Field has no painted region";
            else if (fBuild > 0) f = "Field cage still building" + (fPts > 0 ? " (" + fPts + " points ready)" : "");
            else if (fPts > 0) f = "Field cage (green to yellow) " + fPts + " points";
            else f = "Field has no cage";
            return "sim cage view ON: " + j + "; " + f;
        }

        // once the cages finish building, say what is on screen now
        void CageWatch()
        {
            if (!JelloProxy.showCage || Time.unscaledTime < cageWatchAt) return;
            cageWatchAt = Time.unscaledTime + 0.5f;
            bool b = CageBuildingNow();
            if (cageWasBuilding && !b) SetStatus(CageReport());
            cageWasBuilding = b;
        }

        // ==================== sharpness view ====================
        // Red = sharp or jagged points on the finished body, blue = smooth. The jell-o proxy
        // draws it from the last stage's output (see the frame loop); the flag lives here so
        // a rebind, a preset or a new avatar gets the view back on its own.
        bool sharpOn;

        void OnSharpOverlay()
        {
            try
            {
                sharpOn = !sharpOn;
                if (!sharpOn)
                    for (int i = 0; i < jelProxies.Count; i++)
                        if (jelProxies[i] != null) jelProxies[i].SetSharp(false);
                SetStatus(sharpOn ? "sharpness view ON: red = sharp or jagged, blue = smooth (the finished body)"
                                  : "sharpness view off");
            }
            catch (Exception e) { SetStatus("sharpness view failed: " + e.Message); }
        }

        // ==================== Hide meshes: the clothes-follow skip list ====================
        // settings.hiddenMeshes is read by the jell-o stage: a listed mesh is never picked up
        // by "Move the clothes onto the body", and one already followed is let go. Nothing is
        // hidden on screen (Pose Studio's Hide Mesh does that), and nothing here fights it.
        GameObject hidePanel;
        ScrollRect hideScroll;
        float hideScrollPos = 1f;
        Vector2 hidePos = new Vector2(-300f, 0f);

        void OnHideMeshes()
        {
            try
            {
                if (hidePanel != null) { CloseHidePanel(); return; }
                BuildHidePanel();
            }
            catch (Exception e) { SetStatus("mesh list failed: " + e.Message); }
        }

        void CloseHidePanel()
        {
            if (hidePanel == null) return;
            hidePos = hidePanel.GetComponent<RectTransform>().anchoredPosition;
            Destroy(hidePanel); hidePanel = null;
        }

        void RebuildHidePanel()
        {
            if (hidePanel == null) return;
            if (hideScroll != null) hideScrollPos = hideScroll.verticalNormalizedPosition;
            CloseHidePanel();
            BuildHidePanel();
        }

        void ToggleHiddenMesh(string name)
        {
            if (config == null || config.settings == null) return;
            if (config.settings.hiddenMeshes == null) config.settings.hiddenMeshes = new List<string>();
            bool was = config.settings.hiddenMeshes.Remove(name);
            if (!was) config.settings.hiddenMeshes.Add(name);
            RebuildHidePanel();
            SetStatus("'" + name + "': " + (was ? "the clothes follow it again" : "the clothes follow now skips it") + ". Press Save to keep it.");
        }

        void BuildHidePanel()
        {
            if (window == null || config == null || config.settings == null) return;
            if (config.settings.hiddenMeshes == null) config.settings.hiddenMeshes = new List<string>();
            List<string> skip = config.settings.hiddenMeshes;
            List<GarmentRow> rows = GarmentRows();
            // listed names this avatar does not have stay in the list, so they can be cleared
            HashSet<string> have = new HashSet<string>();
            for (int i = 0; i < rows.Count; i++) have.Add(rows[i].key);
            List<GarmentRow> extra = new List<GarmentRow>();
            for (int i = 0; i < skip.Count; i++)
                if (!string.IsNullOrEmpty(skip[i]) && have.Add(skip[i]))
                {
                    GarmentRow g = new GarmentRow();
                    g.key = skip[i]; g.onAvatar = false; g.label = skip[i] + "  (not on this avatar)";
                    extra.Add(g);
                }
            rows.AddRange(extra);

            float w = 440f, rowH = 24f, step = 28f, pad = 10f;
            int visRows = FitRows(rows.Count, 106f, step, 16);
            float vpH = visRows * step;
            float h = 96f + vpH + 10f;
            hidePanel = MakeMgrPanel("SoftBodyHideList", w, h, hidePos);
            rtParent = hidePanel;
            float y = pad;
            RtText("Title", "Meshes the clothes follow skips", pad, y, w - 2 * pad, 20f, 13, FontStyle.Bold); y += 22f;
            RtText("Sub", "Lit = the clothes follow leaves this mesh alone. It does not hide anything on screen: use Pose Studio's Hide Mesh for that.",
                pad, y, w - 2 * pad, 30f, 10, FontStyle.Italic); y += 34f;
            RtText("Count", skip.Count + " listed", pad, y, w - 2 * pad, 16f, 10, FontStyle.Normal); y += 20f;

            ScrollRect sr;
            GameObject ct = MakeMgrList(hidePanel, pad, y, w - 2 * pad, vpH, Mathf.Max(1, rows.Count) * step, out sr);
            hideScroll = sr;
            rtParent = ct;
            if (rows.Count == 0) RtText("None", "no skinned meshes on this avatar yet", 4f, 0f, w - 2 * pad, rowH, 11, FontStyle.Italic);
            for (int i = 0; i < rows.Count; i++)
            {
                string key = rows[i].key;
                bool on = skip.Contains(key);
                float ry = i * step;
                RtTick("H_" + i, rows[i].label, 0f, ry, w - 2 * pad, rowH, on,
                    delegate { ToggleHiddenMesh(key); }, !rows[i].onAvatar);
            }
            rtParent = hidePanel;
            PanelCloseX(hidePanel, CloseHidePanel);
            if (rows.Count > visRows) sr.verticalNormalizedPosition = Mathf.Clamp01(hideScrollPos);
        }

        // ==================== native bone physics override ====================
        // Disables VRM SpringBone / DynamicBone / MagicaCloth / SPCR solvers that fight
        // the mesh squish, either globally or only where their bones skin painted
        // regions. Everything is restored when toggled off, rebound, or destroyed.
        readonly List<Behaviour> nativeDisabled = new List<Behaviour>();

        void RestoreNative()
        {
            for (int i = 0; i < nativeDisabled.Count; i++)
                if (nativeDisabled[i] != null) nativeDisabled[i].enabled = true;
            nativeDisabled.Clear();
        }

        void ApplyNativeOverride()
        {
            RestoreNative();
            if (config.settings == null || !config.settings.nativeDisable || boundAvatar == null) return;

            HashSet<Transform> regionBones = config.settings.nativeScoped ? CollectRegionBones() : null;
            Behaviour[] all = boundAvatar.GetComponentsInChildren<Behaviour>(true);
            int disabled = 0, left = 0;
            for (int i = 0; i < all.Length; i++)
            {
                Behaviour b = all[i];
                if (b == null) continue;
                string fn = b.GetType().FullName.ToLowerInvariant();
                if (!(fn.Contains("springbone") || fn.Contains("dynamicbone")
                   || fn.Contains("magicacloth") || fn.Contains("spcrjointdynamics"))) continue;
                if (fn.Contains("collider")) continue;               // groups/colliders are harmless
                if (regionBones != null && !SolverOverlaps(b, regionBones)) { left++; continue; }
                if (b.enabled) { b.enabled = false; nativeDisabled.Add(b); disabled++; }
            }
            Debug.Log("[Squish] native physics override: " + disabled + " disabled"
                + (regionBones != null ? ", " + left + " left (out of scope)" : " (global)"));
            SetStatus("native bone physics: " + disabled + " solver(s) disabled");
        }

        // Bones that DOMINANTLY move painted flesh. "Any painted vert touches it > 0.1"
        // pulled in neighbouring chains too (breast paint carries residual weights to
        // belly/spine bones, so the belly's spring bones died when only breast bones
        // were selected). A bone now qualifies only when the PAINTED share of its total
        // skin influence is significant: its own flesh is mostly inside the region.
        HashSet<Transform> CollectRegionBones()
        {
            HashSet<Transform> set = new HashSet<Transform>();
            for (int p = 0; p < proxies.Count; p++)
            {
                MeshProxy px = proxies[p];
                if (!px.Alive || px.smr.sharedMesh == null) continue;
                BoneWeight[] bw = px.smr.sharedMesh.boneWeights;
                Transform[] bones = px.smr.bones;

                float[] paintOf = new float[bw.Length];
                for (int r = 0; r < px.cfg.regions.Count; r++)
                {
                    SuiteRegion reg = px.cfg.regions[r];
                    if (!reg.enabled) continue;
                    for (int v = 0; v < reg.vertIndex.Count; v++)
                    {
                        int vi = reg.vertIndex[v];
                        if (vi >= 0 && vi < paintOf.Length && reg.weight[v] > paintOf[vi]) paintOf[vi] = reg.weight[v];
                    }
                }

                float[] painted = new float[bones.Length];
                float[] total = new float[bones.Length];
                for (int v = 0; v < bw.Length; v++)
                {
                    BoneWeight w4 = bw[v];
                    float pw = paintOf[v];
                    if (w4.boneIndex0 < total.Length) { total[w4.boneIndex0] += w4.weight0; painted[w4.boneIndex0] += w4.weight0 * pw; }
                    if (w4.boneIndex1 < total.Length) { total[w4.boneIndex1] += w4.weight1; painted[w4.boneIndex1] += w4.weight1 * pw; }
                    if (w4.boneIndex2 < total.Length) { total[w4.boneIndex2] += w4.weight2; painted[w4.boneIndex2] += w4.weight2 * pw; }
                    if (w4.boneIndex3 < total.Length) { total[w4.boneIndex3] += w4.weight3; painted[w4.boneIndex3] += w4.weight3 * pw; }
                }
                string names = "";
                for (int b = 0; b < bones.Length; b++)
                {
                    if (bones[b] == null || painted[b] < 0.5f) continue;
                    if (painted[b] < 0.35f * Mathf.Max(0.0001f, total[b])) continue;   // mostly-unpainted bone: leave its physics alone
                    if (set.Add(bones[b]) && names.Length < 220)
                        names += (names.Length > 0 ? ", " : "") + bones[b].name;
                }
                if (names.Length > 0)
                    Debug.Log("[Squish] scoped native override bones (" + px.smr.name + "): " + names);
            }
            return set;
        }

        // does this solver drive any of the region bones? (reflects its root-bone list;
        // when we can't tell, we leave it running rather than break unrelated physics)
        static bool SolverOverlaps(Behaviour b, HashSet<Transform> regionBones)
        {
            List<Transform> roots = new List<Transform>();
            System.Type t = b.GetType();
            string[] fieldNames = { "RootBones", "m_Root", "m_Roots", "rootBones", "root" };
            for (int f = 0; f < fieldNames.Length; f++)
            {
                object val = null;
                System.Reflection.FieldInfo fi = t.GetField(fieldNames[f],
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (fi != null) val = fi.GetValue(b);
                else
                {
                    System.Reflection.PropertyInfo pi = t.GetProperty(fieldNames[f],
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (pi != null && pi.CanRead) { try { val = pi.GetValue(b, null); } catch { } }
                }
                if (val == null) continue;
                Transform single = val as Transform;
                if (single != null) roots.Add(single);
                System.Collections.IEnumerable many = val as System.Collections.IEnumerable;
                if (many != null)
                    foreach (object o in many) { Transform tr = o as Transform; if (tr != null) roots.Add(tr); }
            }
            if (roots.Count == 0) return false;   // undeterminable: leave it running
            foreach (Transform rb in regionBones)
                for (int r = 0; r < roots.Count; r++)
                    if (roots[r] != null && (rb == roots[r] || rb.IsChildOf(roots[r]))) return true;
            return false;
        }

        // ==================== apply-to-meshes panel ====================
        GameObject applyPanel;
        readonly HashSet<string> applySel = new HashSet<string>();
        int applyMethod = 2;           // 0 = by bone group, 1 = by surface transfer, 2 = auto (region's own bones)
        float applyRadius = 0.03f;     // surface-transfer projection radius (metres)
        float applyBoneShare = 0.10f;  // auto mode: min share of the region's total skin weight
        bool applyAllRegions = false;  // copy every region on this mesh, not just the selected one
        ScrollRect applyScroll;
        float applyScrollPos = 1f;     // 1 = top; kept across the rebuild after each click

        void OpenApplyPanel()
        {
            // destroy-toggle FIRST so the button can always close a stale panel
            if (applyPanel != null) { Destroy(applyPanel); applyPanel = null; return; }
            if (selMesh == null || selRegion == null) { SetStatus("select a mesh and a region first"); return; }
            applyScrollPos = 1f;
            BuildApplyPanel();
        }

        void CloseApplyPanel() { if (applyPanel != null) { Destroy(applyPanel); applyPanel = null; } }

        void BuildApplyPanel()
        {
            if (window == null) return;
            // selection can die while the panel is open (mesh switch, region delete, reload)
            // and every option click rebuilds, so bail out here instead of failing half way
            if (selMesh == null || selRegion == null)
            { CloseApplyPanel(); SetStatus("Copy panel closed. Select a mesh and a region first."); return; }
            SkinnedMeshRenderer[] rends = boundAvatar != null
                ? boundAvatar.GetComponentsInChildren<SkinnedMeshRenderer>(true) : new SkinnedMeshRenderer[0];

            List<string> targets = new List<string>();
            for (int i = 0; i < rends.Length; i++)
                if (rends[i] != null && rends[i].name != selMesh.mesh) targets.Add(rends[i].name);
            // ticks remembered from another source mesh may no longer be valid targets
            // (the SOURCE itself must never be in here: copying onto itself would wipe its paint)
            applySel.RemoveWhere(delegate(string n) { return !targets.Contains(n); });

            float w = 340f, rowH = 24f, pad = 10f;
            // everything above and below the mesh list always shows; only the list scrolls
            const float topH = 234f, botH = 48f;
            int visRows = FitRows(targets.Count, topH + botH, rowH, 24);
            float vpH = visRows * rowH;
            float h = topH + vpH + botH;

            applyPanel = new GameObject("SquishApplyPanel", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform prt = applyPanel.GetComponent<RectTransform>();
            prt.SetParent(window.transform.parent, false);
            prt.anchorMin = prt.anchorMax = new Vector2(0.5f, 0.5f);
            prt.pivot = new Vector2(0.5f, 0.5f);
            prt.sizeDelta = new Vector2(w, h);
            prt.anchoredPosition = ClampPanelPos(new Vector2(240f, 0f), h);
            Image bg = applyPanel.GetComponent<Image>();
            bg.color = new Color(0.10f, 0.09f, 0.14f, 0.98f);
            applyPanel.AddComponent<SquishWindowDrag>();
            applyPanel.transform.SetAsLastSibling();
            rtParent = applyPanel;

            float y = pad;
            RtText("Title", "Copy " + (applyAllRegions ? "all regions" : "region '" + selRegion.name + "'") + " to other meshes",
                pad, y, w - 2 * pad, 20f, 13, FontStyle.Bold); y += 26f;

            RtButton("M2", (applyMethod == 2 ? "(o)" : "( )") + " Auto: same bones as the painted area", pad, y, w - 2 * pad, rowH,
                () => { applyMethod = 2; RebuildApply(); }); y += rowH + 2f;
            RtButton("M0", (applyMethod == 0 ? "(o)" : "( )") + " By vertex group (the groups you last picked)", pad, y, w - 2 * pad, rowH,
                () => { applyMethod = 0; applyAllRegions = false; RebuildApply(); }); y += rowH + 2f;
            RtButton("M1", (applyMethod == 1 ? "(o)" : "( )") + " By surface (paint goes to whatever lies close by)", pad, y, w - 2 * pad, rowH,
                () => { applyMethod = 1; RebuildApply(); }); y += rowH + 8f;

            RtTick("AllReg", applyMethod == 0
                ? "Copy all regions (not with By vertex group)"
                : "Copy all regions of this mesh (" + selMesh.regions.Count + ")",
                pad, y, w - 2 * pad, rowH, applyMethod != 0 && applyAllRegions,
                () =>
                {
                    if (applyMethod == 0) { SetStatus("By vertex group can only fill one region. Use Auto or By surface for all regions."); return; }
                    applyAllRegions = !applyAllRegions; RebuildApply();
                }, applyMethod == 0); y += rowH + 2f;

            RtText("LblRad", "How far to search (surface):", pad, y + 4f, 170f, 18f, 11, FontStyle.Normal);
            RtButton("RadDn", "-", pad + 178f, y, 26f, rowH, () => { applyRadius = Mathf.Max(0.005f, applyRadius * 0.75f); RebuildApply(); });
            RtText("RadV", applyRadius.ToString("0.000") + " m", pad + 210f, y + 4f, 60f, 18f, 11, FontStyle.Bold);
            RtButton("RadUp", "+", pad + 274f, y, 26f, rowH, () => { applyRadius = Mathf.Min(0.3f, applyRadius * 1.3333f); RebuildApply(); });
            y += rowH + 2f;

            RtText("LblShare", "Auto: bone share at least", pad, y + 4f, 170f, 18f, 11, FontStyle.Normal);
            RtButton("ShDn", "-", pad + 178f, y, 26f, rowH, () => { applyBoneShare = Mathf.Max(0.02f, applyBoneShare - 0.02f); RebuildApply(); });
            RtText("ShV", Mathf.RoundToInt(applyBoneShare * 100f) + " %", pad + 210f, y + 4f, 60f, 18f, 11, FontStyle.Bold);
            RtButton("ShUp", "+", pad + 274f, y, 26f, rowH, () => { applyBoneShare = Mathf.Min(0.6f, applyBoneShare + 0.02f); RebuildApply(); });
            y += rowH + 8f;

            float half = (w - 2 * pad - 6f) / 2f;
            RtButton("All", "All meshes", pad, y, half, rowH, () => { applySel.Clear(); for (int i = 0; i < targets.Count; i++) applySel.Add(targets[i]); RebuildApply(); });
            RtButton("None", "None", pad + half + 6f, y, half, rowH, () => { applySel.Clear(); RebuildApply(); }); y += rowH + 6f;

            ScrollRect asr;
            GameObject act = MakeMgrList(applyPanel, pad, y, w - 2 * pad, vpH, Mathf.Max(1, targets.Count) * rowH, out asr);
            applyScroll = asr;
            rtParent = act;
            if (targets.Count == 0) RtText("None", "no other meshes on this avatar", 4f, 0f, w - 2 * pad, rowH, 11, FontStyle.Italic);
            for (int i = 0; i < targets.Count; i++)
            {
                string nm = targets[i];
                bool on = applySel.Contains(nm);
                RtTick("T_" + nm, nm, 0f, i * rowH, w - 2 * pad, rowH, on,
                    () => { if (!applySel.Remove(nm)) applySel.Add(nm); RebuildApply(); }, false);
            }
            rtParent = applyPanel;
            y += vpH + 8f;
            // Apply gets the whole row: the X in the top-right corner closes the panel now
            RtButton("Apply", "Apply (" + applySel.Count + ")", pad, y, w - 2 * pad, 30f, OnApplyMulti, new Color(0.7f, 1f, 0.7f, 1f));
            PanelCloseX(applyPanel, () => { Destroy(applyPanel); applyPanel = null; });
            if (targets.Count > visRows) asr.verticalNormalizedPosition = Mathf.Clamp01(applyScrollPos);
        }

        void RebuildApply()
        {
            if (applyPanel != null)
            {
                if (applyScroll != null) applyScrollPos = applyScroll.verticalNormalizedPosition;
                Destroy(applyPanel); applyPanel = null;
            }
            BuildApplyPanel();
        }


        // ==================== preset + auto-load manager windows ====================
        GameObject presetMgrPanel, ruleMgrPanel;
        ScrollRect presetMgrScroll, ruleMgrScroll;
        float presetMgrScrollPos = 1f, ruleMgrScrollPos = 1f;
        Vector2 presetMgrPos = new Vector2(-300f, 0f), ruleMgrPos = new Vector2(330f, 0f);
        string pendingPresetDelete = "";     // waiting for its "Sure?" second click
        PresetRule pendingRuleDelete;
        InputField autoNameInput;

        // Auto-load for any model whose name INCLUDES what was typed, for when the file
        // name alone is not what should be matched on.
        void OnPresetBindName()
        {
            EnsurePresets();
            string name = SelectedPresetName();
            if (string.IsNullOrEmpty(name) || !presets.presets.ContainsKey(name)) { SetStatus("save/select a preset first"); return; }
            string typed = autoNameInput != null ? autoNameInput.text.Trim() : "";
            string key = PresetStore.Normalise(typed);
            if (!PresetStore.NameIsUsable(key)) { SetStatus("type at least 4 letters of the model's name"); return; }
            for (int i = presets.rules.Count - 1; i >= 0; i--)
                if (presets.rules[i] != null && presets.rules[i].fuzzy && presets.rules[i].key == key)
                    presets.rules.RemoveAt(i);
            PresetRule r = new PresetRule();
            r.key = key; r.preset = name; r.fuzzy = true; r.note = "typed: " + typed;
            presets.rules.Add(r);
            PresetStore.Save(presetPath, presets);
            RebuildRuleMgr();
            SetStatus("'" + name + "' will auto-load for models whose name includes '" + typed + "'");
        }

        string CurrentModelLabel()
        {
            if (boundAvatar == null) return "(no model loaded)";
            string fz, ex, how;
            PresetStore.Identify(boundAvatar, out fz, out ex, out how);
            return ex + (fz.Length > 0 ? "   (matches text: " + fz + ")" : "");
        }

        GameObject MakeMgrPanel(string goName, float w, float h, Vector2 pos)
        {
            GameObject p = new GameObject(goName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform prt = p.GetComponent<RectTransform>();
            prt.SetParent(window.transform.parent, false);
            prt.anchorMin = prt.anchorMax = new Vector2(0.5f, 0.5f);
            prt.pivot = new Vector2(0.5f, 0.5f);
            prt.sizeDelta = new Vector2(w, h);
            prt.anchoredPosition = ClampPanelPos(pos, h);
            p.GetComponent<Image>().color = new Color(0.10f, 0.09f, 0.14f, 0.98f);
            p.AddComponent<SquishWindowDrag>();
            p.transform.SetAsLastSibling();
            return p;
        }

        // a scrolling list inside a manager window; rows are added to the returned object
        GameObject MakeMgrList(GameObject panel, float x, float y, float w, float vpH, float contentH, out ScrollRect sr)
        {
            GameObject vp = new GameObject("VP", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(RectMask2D));
            RectTransform vprt = vp.GetComponent<RectTransform>();
            vprt.SetParent(panel.transform, false);
            vprt.anchorMin = vprt.anchorMax = new Vector2(0f, 1f); vprt.pivot = new Vector2(0f, 1f);
            vprt.sizeDelta = new Vector2(w, vpH);
            vprt.anchoredPosition = new Vector2(x, -y);
            vp.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.02f);
            GameObject ct = new GameObject("CT", typeof(RectTransform));
            RectTransform ctrt = ct.GetComponent<RectTransform>();
            ctrt.SetParent(vp.transform, false);
            ctrt.anchorMin = ctrt.anchorMax = new Vector2(0f, 1f); ctrt.pivot = new Vector2(0f, 1f);
            ctrt.sizeDelta = new Vector2(w, contentH);
            ctrt.anchoredPosition = Vector2.zero;
            sr = vp.AddComponent<ScrollRect>();
            sr.content = ctrt; sr.viewport = vprt;
            sr.horizontal = false; sr.vertical = true;
            sr.movementType = ScrollRect.MovementType.Clamped;
            sr.scrollSensitivity = 24f;
            return ct;
        }

        // a single-line text box; onCommit fires on Enter or when it loses focus
        InputField RtInput(string name, string text, float x, float y, float w, float h,
                           UnityEngine.Events.UnityAction<string> onCommit)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.12f);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(rtParent.transform, false);
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f); rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(w, h); rt.anchoredPosition = new Vector2(x, -y);
            GameObject tg = new GameObject("Text", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            Text t = tg.GetComponent<Text>();
            t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            t.fontSize = 12; t.color = Color.white; t.alignment = TextAnchor.MiddleLeft; t.supportRichText = false;
            RectTransform trt = tg.GetComponent<RectTransform>();
            trt.SetParent(go.transform, false);
            trt.anchorMin = Vector2.zero; trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(6f, 1f); trt.offsetMax = new Vector2(-6f, -1f);
            // added last, so the text it drives already exists when it wakes up
            InputField f = go.AddComponent<InputField>();
            f.textComponent = t;
            f.targetGraphic = go.GetComponent<Image>();
            f.lineType = InputField.LineType.SingleLine;
            f.text = text ?? "";
            // Only Enter commits. onEndEdit also fires when the box merely loses focus, and
            // committing then rebuilt the window in the middle of the very click that moved
            // the focus, so that click was lost. Clicking away now just puts the text back.
            string start = f.text;
            InputField self = f;
            if (onCommit != null) f.onEndEdit.AddListener(delegate (string v)
            {
                bool enter = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
                if (!enter || (v ?? "") == start) { if (self != null) self.text = start; return; }
                onCommit(v);
            });
            return f;
        }

        // ---------------- presets window ----------------
        void OpenPresetMgr()
        {
            if (presetMgrPanel != null) { ClosePresetMgr(); return; }
            BuildPresetMgr();
        }

        void ClosePresetMgr()
        {
            if (presetMgrPanel == null) return;
            presetMgrPos = presetMgrPanel.GetComponent<RectTransform>().anchoredPosition;
            Destroy(presetMgrPanel); presetMgrPanel = null;
            pendingPresetDelete = "";
        }

        void RebuildPresetMgr()
        {
            if (presetMgrPanel == null) return;
            if (presetMgrScroll != null) presetMgrScrollPos = presetMgrScroll.verticalNormalizedPosition;
            presetMgrPos = presetMgrPanel.GetComponent<RectTransform>().anchoredPosition;
            Destroy(presetMgrPanel); presetMgrPanel = null;
            BuildPresetMgr();
        }

        void BuildPresetMgr()
        {
            if (window == null) return;
            EnsurePresets();
            List<string> names = PresetNames();
            float w = 380f, rowH = 26f, step = 30f, pad = 10f;
            int visRows = FitRows(names.Count, 76f, step, 14);
            float vpH = visRows * step;
            float h = 66f + vpH + 10f;   // no bottom Close row any more: the X closes it
            presetMgrPanel = MakeMgrPanel("SoftBodyPresetMgr", w, h, presetMgrPos);
            rtParent = presetMgrPanel;

            float y = pad;
            RtText("Title", "Presets", pad, y, w - 2 * pad, 20f, 13, FontStyle.Bold); y += 22f;
            RtText("Sub", "Edit a name and press Enter to rename it. Delete asks twice.",
                pad, y, w - 2 * pad, 16f, 10, FontStyle.Italic); y += 24f;

            ScrollRect sr;
            GameObject ct = MakeMgrList(presetMgrPanel, pad, y, w - 2 * pad, vpH, Mathf.Max(1, names.Count) * step, out sr);
            presetMgrScroll = sr;
            rtParent = ct;
            if (names.Count == 0) RtText("None", "no presets saved yet", 4f, 0f, w - 2 * pad, rowH, 11, FontStyle.Italic);
            float bw = 58f, gap = 4f, nameW = (w - 2 * pad) - 2 * (bw + gap) - 4f;
            for (int i = 0; i < names.Count; i++)
            {
                string nm = names[i];          // one fresh variable per row, for the lambdas
                float ry = i * step;
                bool sure = pendingPresetDelete == nm;
                RtInput("N_" + i, nm, 0f, ry, nameW, rowH, delegate (string v) { RenamePreset(nm, v); });
                RtButton("L_" + i, "Load", nameW + gap, ry, bw, rowH, delegate { ApplyPresetNamed(nm); });
                RtButton("D_" + i, sure ? "Sure?" : "Delete", nameW + gap + bw + gap, ry, bw, rowH,
                    delegate
                    {
                        if (pendingPresetDelete == nm) DeletePresetNamed(nm);
                        else { pendingPresetDelete = nm; RebuildPresetMgr(); }
                    },
                    sure ? new Color(1f, 0.55f, 0.55f, 1f) : Color.white);
            }
            rtParent = presetMgrPanel;
            PanelCloseX(presetMgrPanel, ClosePresetMgr);
            if (names.Count > visRows) sr.verticalNormalizedPosition = Mathf.Clamp01(presetMgrScrollPos);
        }

        void ApplyPresetNamed(string nm)
        {
            SquishConfig src;
            if (presets != null && presets.presets.TryGetValue(nm, out src))
            {
                ApplyPreset(src, nm);
                RefreshPresetList(nm);   // so the main Save/Delete now act on this one
            }
        }

        void RenamePreset(string oldName, string newName)
        {
            string sel = SelectedPresetName();   // read before the list changes under it
            newName = (newName ?? "").Trim();
            if (newName.Length == 0 || newName == oldName) return;
            if (presets.presets.ContainsKey(newName))
            { SetStatus("a preset called '" + newName + "' already exists"); RebuildPresetMgr(); return; }
            SquishConfig p;
            if (!presets.presets.TryGetValue(oldName, out p)) return;
            presets.presets.Remove(oldName);
            presets.presets[newName] = p;
            for (int i = 0; i < presets.rules.Count; i++)   // auto-load rules follow the rename
                if (presets.rules[i] != null && presets.rules[i].preset == oldName) presets.rules[i].preset = newName;
            PresetStore.Save(presetPath, presets);
            RefreshPresetList(sel == oldName ? newName : sel);
            SetStatus("renamed '" + oldName + "' to '" + newName + "'");
        }

        void DeletePresetNamed(string nm)
        {
            pendingPresetDelete = "";
            string sel = SelectedPresetName();   // read before the list changes under it
            if (!presets.presets.Remove(nm)) { RebuildPresetMgr(); return; }
            int gone = 0;
            for (int i = presets.rules.Count - 1; i >= 0; i--)
                if (presets.rules[i] != null && presets.rules[i].preset == nm) { presets.rules.RemoveAt(i); gone++; }
            PresetStore.Save(presetPath, presets);
            RefreshPresetList(sel);
            SetStatus("preset '" + nm + "' deleted" + (gone > 0 ? " (and " + gone + " auto-load rule" + (gone > 1 ? "s" : "") + ")" : ""));
        }

        // ---------------- auto-load window ----------------
        void OpenRuleMgr()
        {
            if (ruleMgrPanel != null) { CloseRuleMgr(); return; }
            BuildRuleMgr();
        }

        void CloseRuleMgr()
        {
            if (ruleMgrPanel == null) return;
            ruleMgrPos = ruleMgrPanel.GetComponent<RectTransform>().anchoredPosition;
            Destroy(ruleMgrPanel); ruleMgrPanel = null;
            pendingRuleDelete = null;
        }

        void RebuildRuleMgr()
        {
            if (ruleMgrPanel == null) return;
            if (ruleMgrScroll != null) ruleMgrScrollPos = ruleMgrScroll.verticalNormalizedPosition;
            ruleMgrPos = ruleMgrPanel.GetComponent<RectTransform>().anchoredPosition;
            Destroy(ruleMgrPanel); ruleMgrPanel = null;
            BuildRuleMgr();
        }

        void BuildRuleMgr()
        {
            if (window == null) return;
            EnsurePresets();
            List<string> pnames = PresetNames();
            List<PresetRule> rules = presets.rules;
            float w = 480f, rowH = 26f, step = 46f, pad = 10f;
            int visRows = FitRows(rules.Count, 100f, step, 10);
            float vpH = visRows * step;
            float h = 90f + vpH + 10f;   // no bottom Close row any more: the X closes it
            ruleMgrPanel = MakeMgrPanel("SoftBodyRuleMgr", w, h, ruleMgrPos);
            rtParent = ruleMgrPanel;

            float y = pad;
            RtText("Title", "Auto-load rules", pad, y, w - 2 * pad, 20f, 13, FontStyle.Bold); y += 22f;
            RtText("Sub", "A preset loads when the model's name includes the text. Edit the text and press Enter.",
                pad, y, w - 2 * pad, 16f, 10, FontStyle.Italic); y += 18f;
            RtText("Cur", "This model: " + CurrentModelLabel(), pad, y, w - 2 * pad, 16f, 10, FontStyle.Italic); y += 26f;

            ScrollRect sr;
            GameObject ct = MakeMgrList(ruleMgrPanel, pad, y, w - 2 * pad, vpH, Mathf.Max(1, rules.Count) * step, out sr);
            ruleMgrScroll = sr;
            rtParent = ct;
            if (rules.Count == 0) RtText("None", "no auto-load rules yet", 4f, 0f, w - 2 * pad, rowH, 11, FontStyle.Italic);
            float cw = w - 2 * pad, gap = 4f;
            float onW = 34f, delW = 58f, keyW = (cw - onW - delW - 3 * gap) * 0.55f;
            float preW = cw - onW - delW - keyW - 3 * gap;
            for (int i = 0; i < rules.Count; i++)
            {
                PresetRule r = rules[i];       // one fresh variable per row, for the lambdas
                if (r == null) continue;
                float ry = i * step;
                bool inert = r.fuzzy && !PresetStore.NameIsUsable(r.key);
                bool missing = !presets.presets.ContainsKey(r.preset);
                bool sure = ReferenceEquals(pendingRuleDelete, r);
                float x = 0f;
                RtTick("E_" + i, "", x, ry, onW, rowH, r.enabled,
                    delegate { if (!RuleLive(r)) return; r.enabled = !r.enabled; SaveRules(); }, false);
                x += onW + gap;
                RtInput("K_" + i, r.key, x, ry, keyW, rowH, delegate (string v) { EditRuleKey(r, v); });
                x += keyW + gap;
                RtButton("P_" + i, (missing ? "(missing) " : "") + r.preset, x, ry, preW, rowH,
                    delegate { CycleRulePreset(r, pnames); },
                    missing ? new Color(1f, 0.6f, 0.6f, 1f) : Color.white);
                x += preW + gap;
                RtButton("D_" + i, sure ? "Sure?" : "Delete", x, ry, delW, rowH,
                    delegate
                    {
                        if (!RuleLive(r)) return;
                        if (ReferenceEquals(pendingRuleDelete, r)) { presets.rules.Remove(r); pendingRuleDelete = null; SaveRules(); }
                        else { pendingRuleDelete = r; RebuildRuleMgr(); }
                    },
                    sure ? new Color(1f, 0.55f, 0.55f, 1f) : Color.white);
                string note = inert ? "never matches: this is VNyan's placeholder name. Edit it or delete it."
                            : (r.fuzzy ? "name includes the text" : "this exact model only");
                if (!inert && !string.IsNullOrEmpty(r.note)) note += " (" + r.note + ")";
                RtText("Note_" + i, note, onW + gap, ry + rowH + 1f, cw - onW - gap, 14f, 9, FontStyle.Italic);
            }
            rtParent = ruleMgrPanel;
            PanelCloseX(ruleMgrPanel, CloseRuleMgr);
            if (rules.Count > visRows) sr.verticalNormalizedPosition = Mathf.Clamp01(ruleMgrScrollPos);
        }

        void SaveRules()
        {
            PresetStore.Save(presetPath, presets);
            RebuildRuleMgr();
        }

        // editing the text always makes it a "name includes" rule, that is what it means
        bool RuleLive(PresetRule r)
        {
            if (presets != null && presets.rules.Contains(r)) return true;
            RebuildRuleMgr();
            return false;
        }

        void EditRuleKey(PresetRule r, string typed)
        {
            if (!RuleLive(r)) return;
            string key = PresetStore.Normalise(typed);
            if (key == r.key && r.fuzzy) return;
            if (!PresetStore.NameIsUsable(key))
            { SetStatus("needs at least 4 letters of the model's name"); RebuildRuleMgr(); return; }
            r.key = key; r.fuzzy = true; r.note = "typed: " + (typed ?? "").Trim();
            SaveRules();
            SetStatus("rule now loads '" + r.preset + "' for names including '" + key + "'");
        }

        void CycleRulePreset(PresetRule r, List<string> names)
        {
            if (!RuleLive(r)) return;
            if (names == null || names.Count == 0) return;
            int at = names.IndexOf(r.preset);
            r.preset = names[(at + 1) % names.Count];
            SaveRules();
        }

        // stage on/off ticks are read once when the window is built; a preset load or a
        // reload changes the stages underneath them
        void RefreshSectionTicks()
        {
            suppress = true;
            for (int i = 0; i < sections.Count; i++)
            {
                UiSection sec = sections[i];
                if (sec.onBox != null) sec.onBox.isOn = !SectionIsZero(sec);
            }
            suppress = false;
        }

        GameObject rtParent;   // which runtime panel RtText/RtButton attach to

        void RtText(string name, string text, float x, float y, float w, float h, int size, FontStyle style)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            Text t = go.GetComponent<Text>();
            t.text = text; t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            t.fontSize = size; t.fontStyle = style; t.color = Color.white;
            t.alignment = TextAnchor.MiddleLeft;
            t.horizontalOverflow = h > 22f ? HorizontalWrapMode.Wrap : HorizontalWrapMode.Overflow;   // a tall row is a wrapped note
            t.verticalOverflow = VerticalWrapMode.Overflow;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(rtParent.transform, false);
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f); rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(w, h); rt.anchoredPosition = new Vector2(x, -y);
        }

        void RtButton(string name, string label, float x, float y, float w, float h,
                      UnityEngine.Events.UnityAction act, Color? txtCol = null)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            go.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.06f);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(rtParent.transform, false);
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f); rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(w, h); rt.anchoredPosition = new Vector2(x, -y);
            go.GetComponent<Button>().onClick.AddListener(act);
            GameObject tg = new GameObject("Txt", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            Text t = tg.GetComponent<Text>();
            t.text = label; t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            t.fontSize = 12; t.color = txtCol ?? Color.white; t.alignment = TextAnchor.MiddleLeft;
            t.horizontalOverflow = HorizontalWrapMode.Overflow; t.verticalOverflow = VerticalWrapMode.Overflow;
            RectTransform trt = tg.GetComponent<RectTransform>();
            trt.SetParent(go.transform, false);
            trt.anchorMin = Vector2.zero; trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(8f, 0f); trt.offsetMax = Vector2.zero;
        }

        // Copies the tuned numbers of ALL THREE stages, plus the region's own settings.
        // Reflection rather than a field list, so a slider added to one stage later cannot
        // quietly stop being copied.
        static void CopyStageParams(StageRegion src, StageRegion dst)
        {
            if (src == null || dst == null) return;
            System.Reflection.FieldInfo[] fs = src.GetType().GetFields(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            for (int i = 0; i < fs.Length; i++)
            {
                if (fs[i].IsDefined(typeof(Newtonsoft.Json.JsonIgnoreAttribute), true)) continue;
                object val = fs[i].GetValue(src);
                List<int> li = val as List<int>;
                if (li != null) val = new List<int>(li);   // picked ripple points: a copy, never a shared list
                fs[i].SetValue(dst, val);
            }
        }

        static void CopyRegionParams(SuiteRegion src, SuiteRegion dst)
        {
            if (src == null || dst == null || src == dst) return;   // src==dst would wipe colliders mid-copy
            dst.enabled = src.enabled;
            dst.gravityPoseOnly = src.gravityPoseOnly;
            dst.refBone = src.refBone;
            CopyStageParams(src.wobble, dst.wobble);
            CopyStageParams(src.jello, dst.jello);
            CopyStageParams(src.squish, dst.squish);
            CopyStageParams(src.field, dst.field);
            dst.field.ripplePoints = new List<int>();   // picked points are vertex numbers of the source mesh
            dst.colliders = new List<SquishCollider>();
            for (int i = 0; i < src.colliders.Count; i++)
            {
                SquishCollider c = new SquishCollider();
                c.bone = src.colliders[i].bone; c.mesh = src.colliders[i].mesh;
                c.radius = src.colliders[i].radius;
                c.length = src.colliders[i].length; c.enabled = src.colliders[i].enabled;
                dst.colliders.Add(c);
            }
        }

        void OnApplyMulti()
        {
            if (applySel.Count == 0) { SetStatus("tick at least one target mesh"); return; }
            if (selProxy == null || selMesh == null || selRegion == null) return;

            List<SuiteRegion> srcs = new List<SuiteRegion>();
            if (applyAllRegions) { for (int r = 0; r < selMesh.regions.Count; r++) if (selMesh.regions[r] != null) srcs.Add(selMesh.regions[r]); }
            else srcs.Add(selRegion);
            if (srcs.Count == 0) { SetStatus("no regions on this mesh"); return; }

            if (applyMethod == 0 && lastGroupPick.Count == 0)
            { SetStatus("By vertex group needs groups picked on the source region first (Pick vertex groups)."); return; }

            // per-source-region precompute: world samples (projection) / derived bones (auto)
            List<List<Vector4>> samplesPer = new List<List<Vector4>>();
            List<List<string>> bonesPer = new List<List<string>>();
            string skipped = "";
            for (int i = 0; i < srcs.Count; i++)
            {
                samplesPer.Add(applyMethod == 1 ? selProxy.RegionWorldSamples(srcs[i]) : null);
                bonesPer.Add(applyMethod == 2 ? selProxy.DeriveRegionBones(srcs[i], applyBoneShare) : null);
                bool empty = (applyMethod == 1 && samplesPer[i].Count == 0) ||
                             (applyMethod == 2 && bonesPer[i].Count == 0);
                if (empty) skipped += (skipped.Length > 0 ? ", " : "") + srcs[i].name;
            }
            if (skipped.Length > 0)
            {
                int live = 0;
                for (int i = 0; i < srcs.Count; i++)
                    if (!((applyMethod == 1 && samplesPer[i].Count == 0) || (applyMethod == 2 && bonesPer[i].Count == 0))) live++;
                if (live == 0) { SetStatus("no painted weights to copy from (" + skipped + ")"); return; }
            }

            SkinnedMeshRenderer[] rends = boundAvatar.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            string report = "";
            bool anyApplied = false;
            foreach (string nm in applySel)
            {
                if (nm == selMesh.mesh) continue;   // never let the source be its own target
                SkinnedMeshRenderer target = null;
                for (int r = 0; r < rends.Length; r++) if (rends[r] != null && rends[r].name == nm) { target = rends[r]; break; }
                if (target == null) continue;

                // existing config entry only: created lazily on the first real commit so a
                // fully-failed apply doesn't enable a do-nothing proxy on this mesh
                SquishMesh sm = null;
                for (int m = 0; m < config.meshes.Count; m++) if (config.meshes[m].mesh == nm) sm = config.meshes[m];

                int meshTotal = 0;
                HashSet<SuiteRegion> claimed = new HashSet<SuiteRegion>();   // duplicate src names stay 1:1
                for (int s = 0; s < srcs.Count; s++)
                {
                    SuiteRegion src = srcs[s];
                    if (applyMethod == 1 && samplesPer[s].Count == 0) continue;
                    if (applyMethod == 2 && bonesPer[s].Count == 0) continue;

                    // trial-transfer into a scratch region: existing paint on the target is
                    // only overwritten when the method actually found vertices there
                    SuiteRegion trial = new SuiteRegion();
                    if (applyMethod == 0)
                        MeshProxy.SelectFromBoneGroups(target, trial, lastGroupPick, groupThreshold, groupChildren);
                    else if (applyMethod == 2)
                        MeshProxy.SelectFromBonesOn(target, trial, bonesPer[s], groupThreshold, false);
                    else
                        MeshProxy.TransferWeights(target, trial, samplesPer[s], applyRadius);
                    if (trial.vertIndex.Count == 0) continue;

                    if (sm == null) { sm = new SquishMesh(); sm.mesh = nm; config.meshes.Add(sm); }
                    SuiteRegion reg = null;
                    for (int r = 0; r < sm.regions.Count; r++)
                        if (sm.regions[r].name == src.name && !claimed.Contains(sm.regions[r])) { reg = sm.regions[r]; break; }
                    if (reg == null) { reg = new SuiteRegion(); reg.name = src.name; sm.regions.Add(reg); }
                    claimed.Add(reg);

                    PushUndo(reg);
                    CopyRegionParams(src, reg);
                    reg.vertIndex = trial.vertIndex;
                    reg.weight = trial.weight;
                    reg.srcBones = applyMethod == 0 ? new List<string>(lastGroupPick)
                                 : applyMethod == 2 ? new List<string>(bonesPer[s])
                                 : new List<string>(src.srcBones);
                    meshTotal += reg.vertIndex.Count;
                }
                if (meshTotal > 0 && sm != null) { sm.enabled = true; anyApplied = true; }
                report += (report.Length > 0 ? ", " : "") + nm + ":" + meshTotal;
            }

            Destroy(applyPanel); applyPanel = null;
            Rebind(); RefreshMeshList();
            // auto-save like every other weight edit: this is what triggers the
            // Wobble/Jello region mirror (2 s mtime watch) and their cage rebuilds
            if (anyApplied) SaveConfig();
            string msg = "applied " + (applyAllRegions ? srcs.Count + " region(s)" : "'" + selRegion.name + "'")
                + " to " + report + " painted points";
            if (skipped.Length > 0) msg += " (skipped empty: " + skipped + ")";
            if (applyMethod == 2 && bonesPer.Count > 0 && bonesPer[0] != null && bonesPer[0].Count > 0)
            {
                string bl = "";
                for (int i = 0; i < bonesPer[0].Count && i < 4; i++) bl += (i > 0 ? ", " : "") + bonesPer[0][i];
                if (bonesPer[0].Count > 4) bl += " +" + (bonesPer[0].Count - 4);
                msg += " [bones: " + bl + "]";
            }
            SetStatus(msg + (anyApplied ? ". Saved, and it reaches Wobble and Jell-o in about 2 seconds." : ""));
        }

        // ==================== config IO ====================
        void ReloadFromDisk()
        {
            try
            {
                LoadConfig(); Rebind(); RefreshMeshList();
                PushSettingsToUI();   // every slider and tick shows the file's values, not the ones from before
                PushRegionToUI();
                RefreshSectionTicks();
                SetStatus(loadFailed ? "the settings file could not be read: started from defaults, a copy of the file was kept next to it"
                                     : "reloaded from disk");
            }
            catch (Exception e) { SetStatus("reload failed: " + e.Message); }
        }

        void LoadConfig()
        {
            configPath = savePath;
            loadFailed = false;
            try
            {
                bool migrated;
                // First run reads the three old files and writes the merged one. They are
                // left exactly as they are, so going back is always possible.
                config = ConfigMigrate.RunIfNeeded(Application.persistentDataPath,
                                                   CONFIG_FILE, UPSTREAM_CONFIG, MIGRATE_LOG,
                                                   out migrated);
                if (config == null) config = new SquishConfig();
                if (config.settings == null) config.settings = new SquishSettings();
                if (config.meshes == null) config.meshes = new List<SquishMesh>();
                config.Sync();
                if (migrated)
                    Debug.Log("[SoftBody] imported settings from an older config: see "
                              + MIGRATE_LOG);

                // settings.version has been written since v2 and read by nobody. Two log
                // lines cost nothing and they are the only early warning anyone gets.
                int ver = config.settings.version;
                if (ver < 3)
                {
                    Debug.Log("[SfxField] loaded a pre-Field config (version " + ver + "). Every "
                              + "region's field stage is at factory defaults and Field Mix is 0, "
                              + "so this renders exactly as it did before.");
                    config.settings.version = 3;
                }
                else if (ver > 3)
                {
                    Debug.LogWarning("[SfxField] this config was written by a NEWER build (version "
                                     + ver + " > 3). Values this build does not know about will "
                                     + "be ignored and dropped on the next save.");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SoftBody] config load failed: " + e.Message);
                loadFailed = true;
                // the next save would overwrite the unreadable file with defaults: keep a copy first
                try { if (File.Exists(savePath)) File.Copy(savePath, savePath + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); }
                catch (Exception) { }
                config = new SquishConfig();
            }
            // reloading replaces every region object, so snapshots referencing the old ones are dead
            undoStack.Clear(); redoStack.Clear(); pUndo.Clear(); pRedo.Clear();
            selMesh = null; selRegion = null;
        }

        void SaveConfig()
        {
            try
            {
                config.Sync();
                // write beside it, then swap it in, so a crash mid-write cannot leave a half file
                string tmp = savePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(config, Formatting.Indented));
                if (File.Exists(savePath)) File.Replace(tmp, savePath, null); else File.Move(tmp, savePath);
                configPath = savePath;
                SetStatus("saved to " + savePath);
                Debug.Log("[SoftBody] Saved to " + savePath);
            }
            catch (Exception e) { SetStatus("save failed: " + e.Message); }
        }
    }
}
