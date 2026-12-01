using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.UI;

namespace SoftDent
{
    // The settings window: built in code (no layout in the bundle, only an empty panel prefab).
    public partial class SoftDentPlugin
    {
        public GameObject windowPrefab;   // set by the bundle build

        const float WinW = 470f, WinH = 620f;
        // the slider's "?" sits just left of its track (16 px), so labels end before it
        const float LabelX = 4f, LabelW = 142f, SliderX = 170f, SliderW = 194f, BoxX = 372f, BoxW = 70f;

        GameObject window;
        RectTransform winRoot, body;
        ScrollRect bodyScroll;
        Tooltips tips;
        Text statusText, infoText;
        Toggle powerToggle;
        float nextInfo, saveAt = -1f;
        readonly HashSet<string> openSections = new HashSet<string>();
        readonly List<Action> pushers = new List<Action>();   // fill each control from cfg

        // ---------------------------------------------------------------- rows (one per control)

        class Row
        {
            public string key, section, label, help;
            public float min, max, scale = 1f;
            public bool whole, toggle;
            public Func<SoftDentConfig, float> get;
            public Action<SoftDentConfig, float> set;
            public Func<SoftDentConfig, bool> getB;
            public Action<SoftDentConfig, bool> setB;
        }

        static Row S(string section, string key, string label, float min, float max, float scale, bool whole,
                     Func<SoftDentConfig, float> get, Action<SoftDentConfig, float> set, string help)
        {
            return new Row { section = section, key = key, label = label, min = min, max = max, scale = scale, whole = whole, get = get, set = set, help = help };
        }

        static Row T(string section, string key, string label, Func<SoftDentConfig, bool> get, Action<SoftDentConfig, bool> set, string help)
        {
            return new Row { section = section, key = key, label = label, toggle = true, getB = get, setB = set, help = help };
        }

        static readonly string[] Sections = { "Dent shape", "Hands", "Soft Body Suite", "Test ball", "Performance" };

        static readonly Row[] Rows =
        {
            S("Dent shape", "soft", "Soft edge (cm)", 0.2f, 5f, 100f, false, c => c.soft, (c, v) => c.soft = v,
              "How far around a finger the skin is pulled in with it. Wider looks softer and smoother; narrow looks crisp but can show the mesh's own steps."),
            S("Dent shape", "maxPress", "Deepest press (cm)", 0.5f, 8f, 100f, false, c => c.maxPress, (c, v) => c.maxPress = v,
              "The deepest dent a hand can make. Anything pushed in further is treated as the other side of the body, so the back of the body never dents from a hand in front."),
            S("Dent shape", "bulge", "Bulge", 0f, 1f, 1f, false, c => c.bulge, (c, v) => c.bulge = v,
              "A soft raised ring of flesh pushed up around each dent. 0 = no ring."),
            S("Dent shape", "reach", "Bulge width", 0.05f, 2f, 1f, false, c => c.reach, (c, v) => c.reach = v,
              "How wide that ring is, in finger widths."),
            S("Dent shape", "normalStep", "Shading detail (mm)", 0.5f, 5f, 1000f, false, c => c.normalStep, (c, v) => c.normalStep = v,
              "How finely the lighting of a dent is worked out. Smaller is sharper, bigger is smoother."),

            T("Hands", "handsOn", "Hands and fingers dent", c => c.handsOn, (c, v) => c.handsOn = v,
              "Fingers, thumbs and palms of both hands press into the body."),
            S("Hands", "fitScale", "Finger thickness", 0.5f, 1.3f, 1f, false, c => c.fitScale, (c, v) => c.fitScale = v,
              "Finger and palm sizes are measured from the avatar's own hands; this scales them. Below 1 keeps the press just inside the skin."),
            S("Hands", "fingerRadius", "Finger size (mm)", 0f, 15f, 1000f, false, c => c.fingerRadius, (c, v) => c.fingerRadius = v,
              "0 = measured from the hand. Set a size to use it for every finger instead."),
            S("Hands", "palmRadius", "Palm size (mm)", 0f, 30f, 1000f, false, c => c.palmRadius, (c, v) => c.palmRadius = v,
              "0 = measured from the hand. Set a size to use it for the palm instead."),
            T("Hands", "selfMask", "Hands never dent themselves", c => c.selfMask, (c, v) => c.selfMask = v,
              "The skin of the hands and forearms (and sleeves on them) never dents, so a hand cannot sink into itself."),

            T("Soft Body Suite", "handoff", "Let hands through the soft body", c => c.handoff, (c, v) => c.handoff = v,
              "With the Soft Body Suite running, its colliders push the flesh away from a hand before it can touch, so there is nothing left to dent. " +
              "On: the Suite ignores the hands, and Soft Dent presses them in instead. Off: the Suite keeps pushing as before."),
            S("Soft Body Suite", "clapWave", "Clap wave in the shader", 0f, 3f, 1f, false, c => c.clapWave, (c, v) => c.clapWave = v,
              "When the Suite's Clap flesh wave rolls (Wobble), the dent shader draws the same wave again at the same moment, with its own lighting. " +
              "1 = as deep as the Suite's own wave (on top of it), 0 = off."),

            T("Test ball", "probeOn", "Test ball", c => c.probeOn, (c, v) => c.probeOn = v,
              "A ball that presses into the chest and back out, to check the dent works without moving the hands. Turn it off when you are done."),
            S("Test ball", "probeSide", "Sideways (cm)", -25f, 25f, 100f, false, c => c.probeSide, (c, v) => c.probeSide = v,
              "Moves the ball's aim sideways from the middle of the chest (plus = the avatar's right)."),
            S("Test ball", "probeUp", "Up / down (cm)", -25f, 25f, 100f, false, c => c.probeUp, (c, v) => c.probeUp = v,
              "Moves the ball's aim up or down."),
            S("Test ball", "probeRadius", "Ball size (cm)", 1f, 10f, 100f, false, c => c.probeRadius, (c, v) => c.probeRadius = v,
              "The ball's radius."),
            S("Test ball", "probeDepth", "Ball press (cm)", 0.5f, 8f, 100f, false, c => c.probeDepth, (c, v) => c.probeDepth = v,
              "How deep the ball presses in."),

            S("Performance", "measureEvery", "Check press every N frames", 1f, 6f, 1f, true, c => c.measureEvery, (c, v) => c.measureEvery = Mathf.RoundToInt(v),
              "How often the hands' press depth is measured (it drives the bulge ring). 1 = every frame; higher costs less."),
        };

        // ---------------------------------------------------------------- window

        void BuildWindow()
        {
            if (windowPrefab == null) { Debug.LogWarning(Tag + "no window prefab in the bundle."); return; }
            window = (GameObject)VNyanInterface.VNyanInterface.VNyanUI.instantiateUIPrefab(windowPrefab);
            if (window == null) return;
            if (Ui.font == null) Ui.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            Ui.OnError = delegate (string s) { SetStatus(s); };
            winRoot = (RectTransform)window.transform;
            winRoot.sizeDelta = new Vector2(WinW, WinH);
            winRoot.anchoredPosition = Vector2.zero;
            Image bg = window.GetComponent<Image>();
            if (bg != null) bg.color = Ui.Bg;
            if (window.GetComponent<WindowDrag>() == null) window.AddComponent<WindowDrag>();
            tips = new Tooltips(winRoot);

            Ui.Label("Title", winRoot, "Soft Dent", 10, 6, 100, 26, 16, TextAnchor.MiddleLeft, FontStyle.Bold);
            powerToggle = Ui.Check("Toggle_On", winRoot, "On", 112, 8, 50, 22, cfg.enabled, delegate (bool v)
            {
                Change("enabled", delegate { cfg.enabled = v; });
                if (v) { nudgeOnBind = true; nextScan = 0f; }
            });
            tips.Chip((RectTransform)powerToggle.transform, "On", "Soft Dent on or off. Off puts every dent back at once; nothing is changed on the avatar.", false);
            Button b = Ui.Button("Button_Undo", winRoot, "Undo", 170, 7, 52, 24, Undo, 11);
            tips.Chip((RectTransform)b.transform, "Undo", "Undo the last change (Ctrl+Z while the cursor is over this window).", false);
            b = Ui.Button("Button_Redo", winRoot, "Redo", 226, 7, 52, 24, Redo, 11);
            tips.Chip((RectTransform)b.transform, "Redo", "Redo what you just undid (Ctrl+Shift+Z).", false);
            PluginChrome.EnsureCloseX(winRoot, delegate { window.SetActive(false); }, Ui.font);

            Image info = Ui.Box("Info", winRoot, 8, 38, WinW - 16, 108, Ui.Panel);
            infoText = Ui.Label("Label_Info", info.transform, "", 8, 4, WinW - 32, 100, 11, TextAnchor.UpperLeft);
            infoText.verticalOverflow = VerticalWrapMode.Overflow;
            infoText.supportRichText = true;   // the "nothing can dent yet" note is yellow

            body = Ui.Scroll("Body", winRoot, 8, 152, WinW - 16, WinH - 152 - 34, out bodyScroll);
            statusText = Ui.Label("Label_Status", winRoot, "", 10, WinH - 30, WinW - 20, 26, 11);
            statusText.color = Ui.TextDim;

            Layout();
            window.SetActive(false);
            try
            {
                PluginChrome.CheckForUpdate(this, winRoot, REPO, VERSION, Tag, Ui.font, 0f);
            }
            catch (Exception e) { Debug.Log(Tag + "update check: " + e.Message); }
        }

        /// <summary>Lays out the sections (closed ones show only their header).</summary>
        void Layout()
        {
            float keep = bodyScroll != null ? bodyScroll.verticalNormalizedPosition : 1f;
            Ui.Clear(body);
            pushers.Clear();
            float y = 4f, w = WinW - 16f;
            foreach (string sec in Sections)
            {
                string s = sec;
                bool open = openSections.Contains(s);
                Button hb = Ui.Button("Hdr_" + s.Replace(" ", ""), body, (open ? "[-] " : "[+] ") + s, 4, y, w - 8, 24,
                                      delegate { if (!openSections.Remove(s)) openSections.Add(s); Layout(); }, 12);
                Text ht = hb.GetComponentInChildren<Text>();
                ht.alignment = TextAnchor.MiddleLeft;
                ht.fontStyle = FontStyle.Bold;
                y += 28f;
                if (!open) continue;
                foreach (Row r in Rows)
                {
                    if (r.section != s) continue;
                    y = r.toggle ? ToggleRow(r, y) : SliderRow(r, y);
                }
                y += 4f;
            }
            Ui.SetContentHeight(body, y + 8f);
            if (bodyScroll != null) bodyScroll.verticalNormalizedPosition = keep;
        }

        float SliderRow(Row r, float y)
        {
            Row row = r;
            RectTransform line = Ui.Rect("Row_" + r.key, body);
            Ui.Place(line, 0, y, WinW - 16f, 30);
            Text lab = Ui.Label("Label", line, r.label, LabelX, 0, LabelW, 30, 11, TextAnchor.MiddleRight);
            lab.horizontalOverflow = HorizontalWrapMode.Wrap;
            float shown = r.get(cfg) * r.scale;
            InputField box = null;
            Slider sl = Ui.Slider("Slider_" + r.key, line, SliderX, 8, SliderW, 16, r.min, r.max, shown, r.whole, null);
            box = Ui.Input("Input_" + r.key, line, Ui.F(shown), BoxX, 4, BoxW, 22, InputField.ContentType.DecimalNumber, null);
            box.textComponent.alignment = TextAnchor.MiddleRight;
            InputField boxRef = box;
            sl.onValueChanged.AddListener(delegate (float v)
            {
                Change(row.key, delegate { row.set(cfg, v / row.scale); });
                if (!boxRef.isFocused) boxRef.text = Ui.F(v);
            });
            box.onEndEdit.AddListener(delegate (string s)
            {
                float v;
                // commit on Enter only; leaving the box puts the current value back
                if (!UnityEngine.Input.GetKey(KeyCode.Return) && !UnityEngine.Input.GetKey(KeyCode.KeypadEnter)) { boxRef.text = Ui.F(sl.value); return; }
                if (!Ui.TryF(s, out v)) { boxRef.text = Ui.F(sl.value); return; }
                v = Mathf.Clamp(v, row.min, row.max);
                if (row.whole) v = Mathf.Round(v);
                sl.value = v;
                boxRef.text = Ui.F(v);
            });
            tips.Chip((RectTransform)sl.transform, r.key, r.help, true);
            pushers.Add(delegate
            {
                float v = row.get(cfg) * row.scale;
                sl.SetValueWithoutNotify(v);
                if (!boxRef.isFocused) boxRef.text = Ui.F(v);
            });
            return y + 32f;
        }

        float ToggleRow(Row r, float y)
        {
            Row row = r;
            Toggle t = Ui.Check("Toggle_" + r.key, body, r.label, SliderX - 4, y + 3, WinW - 16f - SliderX - 10, 22, r.getB(cfg),
                                delegate (bool v) { Change(row.key, delegate { row.setB(cfg, v); }); });
            tips.Chip((RectTransform)t.transform, r.key, r.help, false);
            pushers.Add(delegate { t.SetIsOnWithoutNotify(row.getB(cfg)); });
            return y + 30f;
        }

        void PushToUI()
        {
            foreach (Action p in pushers) { try { p(); } catch { } }
            if (powerToggle != null) powerToggle.SetIsOnWithoutNotify(cfg.enabled);
        }

        void ToggleWindow()
        {
            if (window == null) BuildWindow();
            if (window == null) return;
            bool show = !window.activeSelf;
            window.SetActive(show);
            if (show) { window.transform.SetAsLastSibling(); PushToUI(); RefreshInfo(); }
        }

        void SetStatus(string s)
        {
            if (statusText != null) statusText.text = s ?? "";
        }

        // ---------------------------------------------------------------- undo / save

        readonly List<string> undoStack = new List<string>();
        readonly List<string> redoStack = new List<string>();
        string lastKey;
        float lastKeyAt;

        /// <summary>One change from the window: remembered for Undo (slider drags coalesce), saved shortly after.</summary>
        void Change(string key, Action apply)
        {
            float now = Time.unscaledTime;
            if (key != lastKey || now - lastKeyAt > 1f)
            {
                undoStack.Add(JsonConvert.SerializeObject(cfg));
                if (undoStack.Count > 200) undoStack.RemoveAt(0);
                redoStack.Clear();
            }
            lastKey = key;
            lastKeyAt = now;
            apply();
            saveAt = now + 0.5f;
            AfterChange(key);
        }

        // Hand sizes are only worked out at a refit and the test ball only aims when asked:
        // redo those after a change to what they read.
        void AfterChange(string key)
        {
            if (key == null || key == "fitScale" || key == "fingerRadius" || key == "palmRadius") fitPending = true;
            if (key == null || key == "probeSide" || key == "probeUp") { if (cfg.probeOn) wantSurface = true; }
        }

        void Undo() { Step(undoStack, redoStack, "Undone."); }
        void Redo() { Step(redoStack, undoStack, "Redone."); }

        void Step(List<string> from, List<string> to, string msg)
        {
            if (from.Count == 0) { SetStatus("Nothing to " + (from == undoStack ? "undo." : "redo.")); return; }
            to.Add(JsonConvert.SerializeObject(cfg));
            string s = from[from.Count - 1];
            from.RemoveAt(from.Count - 1);
            var c = JsonConvert.DeserializeObject<SoftDentConfig>(s, new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace });
            if (c != null) cfg = c;
            lastKey = null;
            saveAt = Time.unscaledTime + 0.2f;
            PushToUI();
            AfterChange(null);
            SetStatus(msg);
        }

        /// <summary>Per frame while the window exists: tooltips, Ctrl+Z, the delayed save, the info lines.</summary>
        void WindowTick()
        {
            if (saveAt > 0f && Time.unscaledTime >= saveAt) { saveAt = -1f; SaveConfig(); }
            if (window == null || !window.activeSelf) return;
            tips.Tick();
            bool over = RectTransformUtility.RectangleContainsScreenPoint(winRoot, UnityEngine.Input.mousePosition, null);
            bool ctrl = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
            if (over && ctrl && UnityEngine.Input.GetKeyDown(KeyCode.Z))
            {
                if (UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift)) Redo(); else Undo();
            }
            if (Time.unscaledTime >= nextInfo) { nextInfo = Time.unscaledTime + 0.5f; RefreshInfo(); }
        }

        void RefreshInfo()
        {
            if (infoText == null) return;
            try { infoText.text = InfoText(); }
            catch (Exception e) { infoText.text = "(" + e.Message + ")"; }
        }
    }
}
