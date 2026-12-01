using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace SoftBodySuite
{
    // Window look and layout: fold-out sections and sub-sections, the green on/off lights,
    // the "?" chips and their bubble, label and caption fitting.
    public partial class SquishPlugin
    {
        // ==================== shared look of every on/off light ====================
        static readonly Color LightOffColor = new Color(1f, 1f, 1f, 0.22f);
        static readonly Color LightOnColor = new Color(0.55f, 1f, 0.65f, 1f);
        const float LightSize = 16f;

        static Font UiFont() { return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); }

        // a grey square with a green fill inside it; returns the square
        static RectTransform MakeLight(Transform parent, bool on)
        {
            GameObject go = new GameObject("Light", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.sizeDelta = new Vector2(LightSize, LightSize);
            Image bg = go.GetComponent<Image>();
            bg.color = LightOffColor;
            bg.raycastTarget = false;
            GameObject ck = new GameObject("Check", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform crt = ck.GetComponent<RectTransform>();
            crt.SetParent(rt, false);
            crt.anchorMin = new Vector2(0.18f, 0.18f);
            crt.anchorMax = new Vector2(0.82f, 0.82f);
            crt.offsetMin = Vector2.zero; crt.offsetMax = Vector2.zero;
            Image ci = ck.GetComponent<Image>();
            ci.color = LightOnColor;
            ci.raycastTarget = false;
            ck.SetActive(on);
            return rt;
        }

        // Shrinks one line of text until it fits the width (never below minSz).
        static void FitLine(Text t, float availW, int maxSz, int minSz)
        {
            if (t == null) return;
            t.resizeTextForBestFit = false;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            int sz = maxSz;
            t.fontSize = sz;
            while (sz > minSz && t.preferredWidth > availW) { sz--; t.fontSize = sz; }
        }

        // ==================== sections and sub-sections ====================
        // The window is one long list of rows in the scroll content. Rows that sit on one
        // visual line form a line; a "Hdr_*" line starts a section and a "Sub_*" line starts
        // a sub-section of the section above it. Every header folds its rows, all closed at
        // first. Positions are recomputed from scratch on every fold, so the order of the
        // sections and the gaps between them are decided here and not by the built window.
        class UiLine
        {
            public readonly List<RectTransform> items = new List<RectTransform>();
            public readonly List<float> baseY = new List<float>();
            public float top0;       // highest y of the line when it was captured
            public float h;          // height of the line
            public float gapAfter;   // space that followed it in the built window
            public void Add(RectTransform rt) { items.Add(rt); baseY.Add(rt.anchoredPosition.y); }
        }

        class UiSection
        {
            public string label;           // as shown, without the decorative dashes
            public Text hdr;
            public UiLine hdrLine;
            public UiSection parent;       // null for a top section
            public readonly List<UiSection> kids = new List<UiSection>();
            public readonly List<UiLine> lines = new List<UiLine>();   // rows before the first sub-section
            public string stage = "";      // which stage the light switches (top sections only)
            public Toggle onBox;
            public RectTransform boxRt;
            public readonly List<string> keys = new List<string>();    // sliders the light zeroes
            public readonly Dictionary<string, float> muted = new Dictionary<string, float>();
            public bool open = false;
            public string baseText = "";   // label without the open/closed marker
            public string TipKey() { return parent == null ? "Sec_" + label : "Sec_" + parent.label + "/" + label; }
        }

        readonly List<UiSection> sections = new List<UiSection>();      // every section and sub-section
        readonly List<UiSection> topSections = new List<UiSection>();
        readonly List<UiLine> looseLines = new List<UiLine>();
        readonly List<UiLine> footerLines = new List<UiLine>();
        RectTransform sectionContent;

        // Row keys to leave out of the window (label, slider and value box together, no gap
        // left behind). A key without its prefix, e.g. "cagefolsharp" or a field key such as
        // "fx_wet". The controls stay in the hierarchy, so their hooks keep working.
        static readonly string[] HiddenRows = new string[] { "cagefolsharp", "fx_wet" };
        readonly HashSet<string> hiddenNames = new HashSet<string>();

        bool IsHiddenRow(string objName)
        {
            if (HiddenRows.Length == 0) return false;
            int u = objName.IndexOf('_');
            if (u <= 0) return false;
            string pre = objName.Substring(0, u);
            if (pre != "Lbl" && pre != "Slider" && pre != "Value" && pre != "Toggle"
                && pre != "Button" && pre != "Dropdown" && pre != "Input") return false;
            string key = objName.Substring(u + 1);
            for (int i = 0; i < HiddenRows.Length; i++)
                if (HiddenRows[i] == key) return true;
            return false;
        }

        const float TopGap = 12f, SubGap = 5f, AfterHeader = 4f, SubIndent = 14f;

        // the top sections in the order the body is processed; anything unknown goes
        // before the last one
        static readonly string[] TopOrder = new string[] {
            "overall jiggle", "mesh & region", "weight painting", "colliders", "wobble", "jell-o",
            "squish", "field", "clothes", "performance", "presets" };

        static int TopRank(string label)
        {
            string l = label.ToLowerInvariant();
            for (int i = 0; i < TopOrder.Length; i++)
                if (l.StartsWith(TopOrder[i])) return i * 2;
            return (TopOrder.Length - 1) * 2 - 1;
        }

        static string CleanTitle(string s)
        {
            if (s == null) return "";
            char[] trim = new char[] { ' ', '-', '\u2014', '\u2013', '\u2012', '\u2015', '\u2212', '\u00a0' };
            s = s.Trim().Trim(trim).Trim();
            // the field sections are written both ways; show them all the same way
            if (s.StartsWith("Field - ")) s = "Field \u00b7 " + s.Substring(8);
            return s;
        }

        // "" for a normal section; otherwise which stage this section switches on and off.
        // Only top sections are asked, so a sub-section can never be taken for a stage.
        static string SectionStage(string label)
        {
            string l = label.ToLowerInvariant();
            // the field family: only its Master header switches the stage
            if (l.StartsWith("field")) return l.Contains("master") ? "field" : "";
            if (l.Contains("wobble")) return "wobble";
            if (l.Contains("jell")) return "jello";
            if (l.Contains("clothes")) return "cloth";
            if (l.Contains("squish")) return "squish";
            return "";
        }

        // Sub-sections whose own light zeroes a few "amount" sliders. Only sliders where 0 truly
        // means off in the solver are listed; sizes and speeds stay out because they cannot
        // reach zero or do not mean off there.
        static string[] SubMuteKeys(string parent, string sub)
        {
            string k = (parent + "/" + sub).ToLowerInvariant();
            if (k == "wobble/waves and ripples")
                return new string[] { "wob_cloth", "wob_jello", "wob_ropepull", "wob_liquid" };
            if (k == "wobble/extra jiggle modes")
                return new string[] { "wob_sway", "wob_twistj", "wob_pulse", "wob_stretch", "wob_turb" };
            if (k == "jell-o/edge seam (painted / unpainted)")
                return new string[] { "seamlevel", "seamrange", "seammax" };
            return null;
        }

        bool StageOn(string stage)
        {
            if (config == null || config.settings == null) return true;
            if (stage == "wobble") return config.settings.wobble.enabled;
            if (stage == "jello") return config.settings.jello.enabled;
            if (stage == "squish") return config.settings.squish.enabled;
            if (stage == "cloth") return config.settings.cloth.enabled;
            if (stage == "field") return config.settings.field.enabled;
            return true;
        }

        void SetStageOn(string stage, bool on)
        {
            if (config == null || config.settings == null) return;
            if (stage == "wobble") config.settings.wobble.enabled = on;
            else if (stage == "jello") config.settings.jello.enabled = on;
            else if (stage == "squish") config.settings.squish.enabled = on;
            else if (stage == "cloth") config.settings.cloth.enabled = on;
            else if (stage == "field") config.settings.field.enabled = on;
        }

        static void Reparent(List<UiSection> tops, UiSection child, UiSection parent)
        {
            tops.Remove(child);
            child.parent = parent;
            parent.kids.Add(child);
        }

        void BuildSections()
        {
            sections.Clear(); topSections.Clear(); looseLines.Clear(); footerLines.Clear(); hiddenNames.Clear();
            if (window == null) return;
            Transform content = FindDeep(window.transform, "Content");
            sectionContent = content as RectTransform;
            if (sectionContent == null) return;

            List<RectTransform> kids = new List<RectTransform>();
            for (int i = 0; i < content.childCount; i++)
            {
                RectTransform rt = content.GetChild(i) as RectTransform;
                if (rt == null) continue;
                if (IsHiddenRow(rt.name))
                {
                    hiddenNames.Add(rt.name);
                    rt.gameObject.SetActive(false);
                    continue;
                }
                kids.Add(rt);
                // one-line notes would run off the window: let them wrap
                if (rt.name == "Hint" || rt.name.StartsWith("Note_"))
                {
                    Text nt = rt.GetComponent<Text>();
                    if (nt != null) { nt.horizontalOverflow = HorizontalWrapMode.Wrap; nt.verticalOverflow = VerticalWrapMode.Overflow; }
                }
            }
            // visual order: anchoredPosition y runs negative downwards
            kids.Sort(delegate (RectTransform a, RectTransform b)
            { return b.anchoredPosition.y.CompareTo(a.anchoredPosition.y); });

            // rows within a few pixels of each other are one visual line
            List<UiLine> all = new List<UiLine>();
            UiLine cur = null;
            for (int i = 0; i < kids.Count; i++)
            {
                float y = kids[i].anchoredPosition.y;
                if (cur == null || cur.top0 - y > 5f) { cur = new UiLine(); cur.top0 = y; all.Add(cur); }
                cur.Add(kids[i]);
            }
            for (int i = 0; i < all.Count; i++)
            {
                UiLine l = all[i];
                float bottom = l.top0;
                for (int k = 0; k < l.items.Count; k++)
                {
                    float b = l.baseY[k] - l.items[k].rect.height;
                    if (b < bottom) bottom = b;
                }
                l.h = Mathf.Max(1f, l.top0 - bottom);
            }
            for (int i = 0; i < all.Count; i++)
            {
                float gap = i + 1 < all.Count ? all[i].top0 - all[i + 1].top0 - all[i].h : 8f;
                all[i].gapAfter = Mathf.Clamp(gap, 3f, 8f);
            }

            UiSection curTop = null, curSec = null;
            for (int i = 0; i < all.Count; i++)
            {
                UiLine l = all[i];
                RectTransform hdrItem = null;
                bool isSub = false;
                for (int k = 0; k < l.items.Count; k++)
                {
                    string n = l.items[k].name;
                    if (n.StartsWith("Hdr_")) { hdrItem = l.items[k]; isSub = false; break; }
                    if (n.StartsWith("Sub_")) { hdrItem = l.items[k]; isSub = true; break; }
                }
                if (hdrItem != null)
                {
                    UiSection sec = new UiSection();
                    sec.hdr = hdrItem.GetComponent<Text>();
                    sec.hdrLine = l;
                    sec.label = CleanTitle(sec.hdr != null ? sec.hdr.text : hdrItem.name.Substring(4));
                    if (!isSub || curTop == null) { topSections.Add(sec); curTop = sec; }
                    else { sec.parent = curTop; curTop.kids.Add(sec); }
                    sections.Add(sec);
                    curSec = sec;
                }
                else if (l.items.Count == 1 && l.items[0].name == "Hint") footerLines.Add(l);
                else if (curSec == null) looseLines.Add(l);
                else curSec.lines.Add(l);
            }

            // the prefab has the cage button below the seam sliders; it belongs with the cage rows
            UiSection cageSec = null;
            for (int i = 0; i < sections.Count; i++) if (sections[i].label == "Sim cage") cageSec = sections[i];
            for (int i = 0; i < sections.Count && cageSec != null; i++)
                for (int k = sections[i].lines.Count - 1; k >= 0; k--)
                    if (sections[i] != cageSec && sections[i].lines[k].items[0].name == "Button_ShowRemesh")
                    { cageSec.lines.Add(sections[i].lines[k]); sections[i].lines.RemoveAt(k); }

            // tree: every "Field ..." section sits under "Field \u00b7 Master", Garments under Clothes
            UiSection master = null, clothes = null, garments = null;
            for (int s = 0; s < topSections.Count; s++)
            {
                string l = topSections[s].label.ToLowerInvariant();
                if (l.StartsWith("field") && l.Contains("master")) master = topSections[s];
                else if (l == "clothes") clothes = topSections[s];
                else if (l == "garments") garments = topSections[s];
            }
            if (master != null)
            {
                List<UiSection> copy = new List<UiSection>(topSections);
                for (int s = 0; s < copy.Count; s++)
                    if (copy[s] != master && copy[s].label.ToLowerInvariant().StartsWith("field"))
                        Reparent(topSections, copy[s], master);
            }
            if (garments != null && clothes != null) Reparent(topSections, garments, clothes);

            // stable sort of the tops into processing order
            List<UiSection> ordered = new List<UiSection>();
            for (int s = 0; s < topSections.Count; s++)
            {
                int at = ordered.Count;
                while (at > 0 && TopRank(ordered[at - 1].label) > TopRank(topSections[s].label)) at--;
                ordered.Insert(at, topSections[s]);
            }
            topSections.Clear(); topSections.AddRange(ordered);

            for (int s = 0; s < topSections.Count; s++) topSections[s].stage = SectionStage(topSections[s].label);

            // headers become fold buttons; sub-headers are indented under their section
            for (int s = 0; s < sections.Count; s++)
            {
                UiSection sec = sections[s];
                if (sec.parent != null && sec.parent.hdr != null && sec.hdr != null)
                {
                    RectTransform ph = sec.parent.hdr.rectTransform;
                    RectTransform h = sec.hdr.rectTransform;
                    float right = ph.anchoredPosition.x + ph.sizeDelta.x;
                    float x = ph.anchoredPosition.x + SubIndent;
                    h.anchoredPosition = new Vector2(x, h.anchoredPosition.y);
                    h.sizeDelta = new Vector2(Mathf.Max(60f, right - x), h.sizeDelta.y);
                }
                if (sec.hdr != null)
                {
                    UiSection captured = sec;
                    Button btn = sec.hdr.gameObject.GetComponent<Button>();
                    if (btn == null) btn = sec.hdr.gameObject.AddComponent<Button>();
                    btn.transition = Selectable.Transition.None;
                    btn.onClick.AddListener(delegate { ToggleSection(captured); });
                    sec.baseText = sec.label;
                    sec.hdr.text = Marker(sec.open) + sec.baseText;
                }
                if (sec.parent != null)
                {
                    string[] mk = SubMuteKeys(sec.parent.label, sec.label);
                    if (mk != null) sec.keys.AddRange(mk);
                }
                if (sec.stage.Length > 0 || sec.keys.Count > 0) MakeSectionBox(sec);
            }
            RelayoutSections();
        }

        void MakeSectionBox(UiSection sec)
        {
            if (sec.hdr == null || sectionContent == null) return;
            GameObject go = new GameObject("SecOn_" + sec.label,
                typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Toggle));
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(sectionContent, false);
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(LightSize, LightSize);
            RectTransform hrt = sec.hdr.rectTransform;
            rt.anchoredPosition = new Vector2(hrt.anchoredPosition.x + hrt.rect.width - 22f,
                                              hrt.anchoredPosition.y - 2f);
            Image bg = go.GetComponent<Image>();
            bg.color = LightOffColor;

            GameObject ck = new GameObject("Check", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform crt = ck.GetComponent<RectTransform>();
            crt.SetParent(rt, false);
            crt.anchorMin = new Vector2(0.18f, 0.18f);
            crt.anchorMax = new Vector2(0.82f, 0.82f);
            crt.offsetMin = Vector2.zero; crt.offsetMax = Vector2.zero;
            ck.GetComponent<Image>().color = LightOnColor;

            Toggle t = go.GetComponent<Toggle>();
            t.targetGraphic = bg;
            t.graphic = ck.GetComponent<Image>();
            t.isOn = !SectionIsZero(sec);   // unticked when it is already doing nothing
            sec.onBox = t;
            sec.boxRt = rt;
            UiSection captured = sec;
            t.onValueChanged.AddListener(delegate (bool on) { SetSectionOn(captured, on); });

            sec.hdrLine.Add(rt);   // moves with the header
        }

        bool SectionIsZero(UiSection sec)
        {
            if (sec.stage.Length > 0) return !StageOn(sec.stage);
            for (int i = 0; i < sec.keys.Count; i++)
            {
                Slider s;
                if (sliders.TryGetValue(sec.keys[i], out s) && s != null && Mathf.Abs(s.value) > 0.0001f)
                    return false;
            }
            return true;
        }

        void SetSectionOn(UiSection sec, bool on)
        {
            if (suppress) return;
            if (sec.stage.Length > 0)
            {
                SetStageOn(sec.stage, on);
                SetStatus(sec.label.Trim() + (on ? " on" : " off"));
                RefreshGarmentUi();
                return;   // the sliders keep their values; the stage just stops running
            }
            if (!on)
            {
                sec.muted.Clear();
                for (int i = 0; i < sec.keys.Count; i++)
                {
                    Slider s;
                    if (!sliders.TryGetValue(sec.keys[i], out s) || s == null) continue;
                    sec.muted[sec.keys[i]] = s.value;
                    s.value = Mathf.Clamp(0f, s.minValue, s.maxValue);
                }
                SetStatus(sec.label.Trim() + " turned off");
            }
            else
            {
                foreach (KeyValuePair<string, float> kv in sec.muted)
                {
                    Slider s;
                    if (sliders.TryGetValue(kv.Key, out s) && s != null) s.value = kv.Value;
                }
                sec.muted.Clear();
                SetStatus(sec.label.Trim() + " back on");
            }
        }

        static string Marker(bool open) { return open ? "[-] " : "[+] "; }

        void ToggleSection(UiSection sec)
        {
            sec.open = !sec.open;
            if (sec.hdr != null) sec.hdr.text = Marker(sec.open) + sec.baseText;
            RelayoutSections();
        }

        float PlaceLine(UiLine l, float cursor, bool visible)
        {
            float d = -cursor - l.top0;
            for (int i = 0; i < l.items.Count; i++)
            {
                RectTransform rt = l.items[i];
                if (rt == null) continue;
                if (rt.gameObject.activeSelf != visible) rt.gameObject.SetActive(visible);
                if (visible) rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, l.baseY[i] + d);
            }
            return visible ? cursor + l.h : cursor;   // hidden lines take no room
        }

        float PlaceBody(List<UiLine> lines, bool visible, float cursor)
        {
            float gap = AfterHeader;
            for (int i = 0; i < lines.Count; i++)
            {
                if (visible) cursor += gap;
                cursor = PlaceLine(lines[i], cursor, visible);
                gap = lines[i].gapAfter;
            }
            return cursor;
        }

        // Lays every line out from the top: closed sections and sub-sections are hidden and
        // the gaps are the same everywhere.
        void RelayoutSections()
        {
            if (sectionContent == null) return;
            float cursor = 6f;
            float gap = 0f;
            for (int i = 0; i < looseLines.Count; i++)
            {
                cursor += gap;
                cursor = PlaceLine(looseLines[i], cursor, true);
                gap = looseLines[i].gapAfter;
            }
            bool first = looseLines.Count == 0;
            for (int t = 0; t < topSections.Count; t++)
            {
                UiSection top = topSections[t];
                if (!first) cursor += TopGap;
                first = false;
                cursor = PlaceLine(top.hdrLine, cursor, true);
                cursor = PlaceBody(top.lines, top.open, cursor);
                for (int k = 0; k < top.kids.Count; k++)
                {
                    UiSection sub = top.kids[k];
                    if (top.open) cursor += SubGap;
                    cursor = PlaceLine(sub.hdrLine, cursor, top.open);
                    cursor = PlaceBody(sub.lines, top.open && sub.open, cursor);
                }
            }
            for (int i = 0; i < footerLines.Count; i++)
            {
                cursor += 10f;
                cursor = PlaceLine(footerLines[i], cursor, true);
            }
            sectionContent.sizeDelta = new Vector2(sectionContent.sizeDelta.x, Mathf.Max(60f, cursor + 14f));
        }

        // ==================== finishing pass over the built window ====================
        // Runs once after every control exists. Each step is safe to run again.
        void FinishUi()
        {
            if (window == null) return;
            AddTooltips(SuiteTips.All());
            AddSectionTips(SuiteTips.All());
            FixSliderLabels();
            StyleAllToggles();
            FitButtonCaptions();
            if (statusLabel != null)
            {
                statusLabel.resizeTextForBestFit = true;
                statusLabel.resizeTextMaxSize = statusLabel.fontSize; statusLabel.resizeTextMinSize = 7;
                statusLabel.horizontalOverflow = HorizontalWrapMode.Wrap; statusLabel.verticalOverflow = VerticalWrapMode.Truncate;
            }
            Transform note = FindDeep(window.transform, "Note_Cloth");
            Text noteText = note != null ? note.GetComponent<Text>() : null;
            if (noteText != null) noteText.text = "Runs last, on the finished body: the clothes are fitted to it, then anything poking through is fixed.";
            LogUiGaps();
        }

        // A slider label stays in its own column, left of the "?" chip and the track.
        void FixSliderLabels()
        {
            if (sectionContent == null) return;
            for (int i = 0; i < sectionContent.childCount; i++)
            {
                RectTransform lr = sectionContent.GetChild(i) as RectTransform;
                if (lr == null || !lr.name.StartsWith("Lbl_")) continue;
                RectTransform srt = sectionContent.Find("Slider_" + lr.name.Substring(4)) as RectTransform;
                if (srt == null) continue;
                float w = srt.anchoredPosition.x - lr.anchoredPosition.x - 20f;
                if (w < 40f) continue;
                lr.sizeDelta = new Vector2(w, lr.sizeDelta.y);
                Text t = lr.GetComponent<Text>();
                if (t == null) continue;
                int max = t.resizeTextForBestFit ? t.resizeTextMaxSize : t.fontSize;
                if (max < 8) max = 11;
                t.horizontalOverflow = HorizontalWrapMode.Wrap;
                t.verticalOverflow = VerticalWrapMode.Truncate;
                t.resizeTextForBestFit = true;
                t.resizeTextMaxSize = max;
                t.resizeTextMinSize = 7;
            }
        }

        void StyleAllToggles()
        {
            Toggle[] all = window.GetComponentsInChildren<Toggle>(true);
            for (int i = 0; i < all.Length; i++)
            {
                try { StyleToggle(all[i]); }
                catch (Exception e) { Debug.LogWarning("[SoftBody] ui: toggle '" + all[i].name + "' not restyled: " + e.Message); }
            }
        }

        // Every on/off toggle gets the look of the section lights: a grey square at the left of
        // its row with the label right after it, green when on, dimmed when it cannot be used.
        static void StyleToggle(Toggle t)
        {
            if (t == null) return;
            if (t.GetComponentInParent<Dropdown>() != null) return;   // the list items of a dropdown are not ours
            Image bg = t.targetGraphic as Image;
            if (bg == null)
            {
                Transform b = t.transform.Find("Background");
                if (b != null) bg = b.GetComponent<Image>();
            }
            Image ck = t.graphic as Image;
            if (ck == null && bg != null)
            {
                Transform c = bg.transform.Find("Checkmark");
                if (c != null) ck = c.GetComponent<Image>();
            }
            bool own = bg != null && bg.gameObject == t.gameObject;   // the section lights draw themselves
            if (!own && bg != null && ck != null)
            {
                bg.sprite = null; bg.type = Image.Type.Simple; bg.color = LightOffColor;
                RectTransform br = bg.rectTransform;
                br.anchorMin = new Vector2(0f, 0.5f); br.anchorMax = new Vector2(0f, 0.5f);
                br.pivot = new Vector2(0f, 0.5f);
                br.sizeDelta = new Vector2(LightSize, LightSize);
                br.anchoredPosition = Vector2.zero;
                if (t.targetGraphic != bg) t.targetGraphic = bg;

                ck.sprite = null; ck.type = Image.Type.Simple; ck.color = LightOnColor;
                RectTransform cr = ck.rectTransform;
                cr.anchorMin = new Vector2(0.18f, 0.18f); cr.anchorMax = new Vector2(0.82f, 0.82f);
                cr.pivot = new Vector2(0.5f, 0.5f);
                cr.offsetMin = Vector2.zero; cr.offsetMax = Vector2.zero;
                if (t.graphic != ck) t.graphic = ck;
                t.toggleTransition = Toggle.ToggleTransition.None;
                ck.canvasRenderer.SetAlpha(t.isOn ? 1f : 0f);

                ColorBlock cb = t.colors;
                cb.normalColor = Color.white;
                cb.highlightedColor = new Color(1.6f, 1.6f, 1.6f, 1f);
                cb.pressedColor = new Color(0.7f, 0.7f, 0.7f, 1f);
                cb.disabledColor = Color.white;
                t.colors = cb;

                // the label: right after the light, one line, never under the "?" chip
                bool chip = t.transform.Find("TipBtn") != null;
                Text lab = null;
                Transform lt = t.transform.Find("Label");
                if (lt != null) lab = lt.GetComponent<Text>();
                if (lab == null)
                {
                    Text[] ts = t.GetComponentsInChildren<Text>(true);
                    for (int i = 0; i < ts.Length && lab == null; i++)
                        if (!ts[i].transform.IsChildOf(bg.transform) && ts[i].transform.parent != null
                            && ts[i].transform.parent.name != "TipBtn") lab = ts[i];
                }
                if (lab != null)
                {
                    lab.text = lab.text.Trim();
                    RectTransform lr = lab.rectTransform;
                    lr.anchorMin = Vector2.zero; lr.anchorMax = Vector2.one; lr.pivot = new Vector2(0.5f, 0.5f);
                    lr.offsetMin = new Vector2(LightSize + 6f, 0f);
                    lr.offsetMax = new Vector2(chip ? -17f : -2f, 0f);
                    lab.alignment = TextAnchor.MiddleLeft;
                    lab.color = Color.white;
                    float rowW = ((RectTransform)t.transform).rect.width;
                    FitLine(lab, rowW - (LightSize + 6f) - (chip ? 17f : 2f), 11, 8);
                }

                // the whole row stays clickable, not just the square and the text
                Image hit = t.GetComponent<Image>();
                if (hit == null) hit = t.gameObject.AddComponent<Image>();
                hit.color = new Color(1f, 1f, 1f, 0f);   // even 1% shows as a grey strip in linear colour
                hit.raycastTarget = true;
            }
            // dim what cannot be used
            CanvasGroup cg = t.GetComponent<CanvasGroup>();
            if (!t.interactable)
            {
                if (cg == null) cg = t.gameObject.AddComponent<CanvasGroup>();
                cg.alpha = 0.4f;
            }
            else if (cg != null) cg.alpha = 1f;
        }

        void FitButtonCaptions()
        {
            Button[] all = window.GetComponentsInChildren<Button>(true);
            for (int i = 0; i < all.Length; i++)
            {
                string n = all[i].name;
                if (!n.StartsWith("Button_") || n == PluginChrome.CloseXName || n == PluginChrome.UpdateName) continue;
                try { FitButtonCaption(all[i]); }
                catch (Exception e) { Debug.LogWarning("[SoftBody] ui: caption of '" + n + "' not fitted: " + e.Message); }
            }
        }

        // The caption shrinks to fit inside the button, with room kept for the "?" chip.
        static void FitButtonCaption(Button b)
        {
            if (b == null) return;
            Text t = null;
            Text[] ts = b.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < ts.Length && t == null; i++)
                if (ts[i].transform.parent == null || ts[i].transform.parent.name != "TipBtn") t = ts[i];
            if (t == null) return;
            bool chip = b.transform.Find("TipBtn") != null;
            float rightPad = chip ? 17f : 4f;
            RectTransform tr = t.rectTransform;
            tr.anchorMin = Vector2.zero; tr.anchorMax = Vector2.one;
            tr.offsetMin = new Vector2(4f, 0f); tr.offsetMax = new Vector2(-rightPad, 0f);
            t.alignment = TextAnchor.MiddleCenter;
            float w = ((RectTransform)b.transform).rect.width - 4f - rightPad;
            FitLine(t, w, 12, 8);
        }

        // ==================== "?" chips and their bubble ====================
        GameObject tipBubble;
        Transform tipOwner;
        float tipIdleT;

        static string NormTipKey(string k)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < k.Length; i++)
            {
                char c = k[i];
                if (c == ' ') continue;
                if (c == '\u00b7' || c == '\u2014' || c == '\u2013') c = '-';
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        RectTransform MakeChip(Transform parent, Vector2 anchor, Vector2 pivot, Vector2 pos, Transform owner, string text)
        {
            GameObject go = new GameObject("TipBtn", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            go.GetComponent<Image>().color = new Color(0.22f, 0.30f, 0.55f, 0.95f);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchorMin = anchor; rt.anchorMax = anchor; rt.pivot = pivot;
            rt.sizeDelta = new Vector2(13f, 13f);
            rt.anchoredPosition = pos;
            go.transform.SetAsLastSibling();
            GameObject tg = new GameObject("T", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            Text t = tg.GetComponent<Text>();
            t.text = "?"; t.font = UiFont();
            t.fontSize = 10; t.fontStyle = FontStyle.Bold; t.color = Color.white;
            t.alignment = TextAnchor.MiddleCenter;
            t.raycastTarget = false;
            RectTransform trt = tg.GetComponent<RectTransform>();
            trt.SetParent(go.transform, false);
            trt.anchorMin = Vector2.zero; trt.anchorMax = Vector2.one;
            trt.offsetMin = Vector2.zero; trt.offsetMax = Vector2.zero;
            Transform own = owner; string txt = text; RectTransform chip = rt;
            go.GetComponent<Button>().onClick.AddListener(delegate { ShowTip(own, chip, txt); });
            return rt;
        }

        // a "?" on every control that has a text; sliders keep it just left of the track
        void AddTooltips(Dictionary<string, string> tips)
        {
            if (window == null || tips == null) return;
            foreach (KeyValuePair<string, string> kv in tips)
            {
                if (kv.Key.StartsWith("Sec_") || string.IsNullOrEmpty(kv.Value)) continue;
                Transform ctl = FindDeep(window.transform, kv.Key);
                if (ctl == null || ctl.Find("TipBtn") != null) continue;
                bool slider = kv.Key.StartsWith("Slider_");
                MakeChip(ctl, slider ? new Vector2(0f, 1f) : new Vector2(1f, 1f), new Vector2(1f, 1f),
                         slider ? new Vector2(-5f, -1f) : Vector2.zero, ctl, kv.Value);
            }
        }

        // a "?" on a heading, left of its light (Sec_<title> and Sec_<title>/<sub-title>)
        void AddSectionTips(Dictionary<string, string> tips)
        {
            if (tips == null) return;
            Dictionary<string, string> norm = new Dictionary<string, string>();
            foreach (KeyValuePair<string, string> kv in tips)
                if (kv.Key.StartsWith("Sec_")) norm[NormTipKey(kv.Key)] = kv.Value;
            for (int i = 0; i < sections.Count; i++)
            {
                UiSection sec = sections[i];
                string txt;
                if (sec.hdr == null) continue;
                if (!norm.TryGetValue(NormTipKey(sec.TipKey()), out txt) || string.IsNullOrEmpty(txt))
                    if (!norm.TryGetValue(NormTipKey("Sec_" + sec.label), out txt) || string.IsNullOrEmpty(txt)) continue;
                if (sec.hdr.transform.Find("TipBtn") != null) continue;
                MakeChip(sec.hdr.transform, new Vector2(1f, 0.5f), new Vector2(1f, 0.5f),
                         new Vector2(sec.boxRt != null ? -30f : -6f, 0f), sec.hdr.transform, txt);
            }
        }

        // One log line at startup so gaps show up: controls without a "?" text and tip keys
        // that match nothing.
        void LogUiGaps()
        {
            List<string> bare = new List<string>();
            CollectBare(window.transform, bare, hiddenNames);
            for (int i = 0; i < sections.Count; i++)
                if (sections[i].hdr != null && sections[i].hdr.transform.Find("TipBtn") == null)
                    bare.Add(sections[i].TipKey());
            HashSet<string> secKeys = new HashSet<string>();
            for (int i = 0; i < sections.Count; i++)
            {
                secKeys.Add(NormTipKey(sections[i].TipKey()));
                secKeys.Add(NormTipKey("Sec_" + sections[i].label));
            }
            List<string> unused = new List<string>();
            foreach (KeyValuePair<string, string> kv in SuiteTips.All())
            {
                if (kv.Key.StartsWith("Sec_")) { if (!secKeys.Contains(NormTipKey(kv.Key))) unused.Add(kv.Key); }
                else if (FindDeep(window.transform, kv.Key) == null) unused.Add(kv.Key);
            }
            if (bare.Count == 0 && !SoftBodySuite.Field.FieldDiag.verbose) return;
            string msg = "[SoftBody] ui: no explanation: " + (bare.Count > 0 ? string.Join(", ", bare.ToArray()) : "(none)");
            if (unused.Count > 0) msg += "; tip keys with no control: " + string.Join(", ", unused.ToArray());
            Debug.Log(msg);
        }

        static void CollectBare(Transform t, List<string> bare, HashSet<string> skip)
        {
            string n = t.name;
            if (n == "TipBtn") return;
            if ((n.StartsWith("Slider_") || n.StartsWith("Toggle_") || n.StartsWith("Button_")
                 || n.StartsWith("Dropdown_") || n.StartsWith("Input_"))
                && n != PluginChrome.CloseXName && n != PluginChrome.UpdateName && n != "Button_Close"
                && t.Find("TipBtn") == null && !skip.Contains(n))
                bare.Add(n);
            for (int i = 0; i < t.childCount; i++) CollectBare(t.GetChild(i), bare, skip);
        }

        void ShowTip(Transform owner, RectTransform anchor, string txt)
        {
            if (tipBubble != null)
            {
                bool same = tipOwner == owner;
                Destroy(tipBubble); tipBubble = null; tipOwner = null;
                if (same) return;   // clicking the same ? again just closes it
            }
            RectTransform wrt = window != null ? window.transform as RectTransform : null;
            if (wrt == null || string.IsNullOrEmpty(txt)) return;
            tipOwner = owner; tipIdleT = 0f;

            const float w = 320f, padX = 9f, padY = 7f, xRoom = 24f;
            tipBubble = new GameObject("TipBubble", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform rt = tipBubble.GetComponent<RectTransform>();
            rt.SetParent(wrt, false);
            rt.anchorMin = new Vector2(0.5f, 0.5f); rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0f);
            rt.sizeDelta = new Vector2(w, 60f);
            tipBubble.GetComponent<Image>().color = new Color(0.16f, 0.15f, 0.24f, 0.99f);

            // the text first, so the bubble can be sized to it
            GameObject tg = new GameObject("Txt", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            Text t = tg.GetComponent<Text>();
            t.text = txt; t.font = UiFont();
            t.fontSize = 12; t.color = Color.white; t.alignment = TextAnchor.UpperLeft;
            t.horizontalOverflow = HorizontalWrapMode.Wrap; t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            RectTransform trt = tg.GetComponent<RectTransform>();
            trt.SetParent(rt, false);
            trt.anchorMin = new Vector2(0f, 1f); trt.anchorMax = new Vector2(0f, 1f); trt.pivot = new Vector2(0f, 1f);
            trt.sizeDelta = new Vector2(w - padX - xRoom, 20f);
            trt.anchoredPosition = new Vector2(padX, -padY);
            float ph = t.preferredHeight;
            trt.sizeDelta = new Vector2(w - padX - xRoom, Mathf.Ceil(ph) + 2f);
            float h = Mathf.Max(34f, Mathf.Ceil(ph) + 2f * padY + 2f);
            rt.sizeDelta = new Vector2(w, h);

            // place it above the chip, or below when there is no room, inside the window
            Vector3 world = anchor != null ? anchor.TransformPoint(anchor.rect.center) : owner.position;
            Vector3 lp3 = wrt.InverseTransformPoint(world);
            Rect wr = wrt.rect;
            float chipH = anchor != null ? anchor.rect.height : 13f;
            float x = lp3.x;
            float y = lp3.y + chipH * 0.5f + 4f;
            if (y + h > wr.yMax - 4f) y = lp3.y - chipH * 0.5f - 4f - h;
            x = Mathf.Clamp(x, wr.xMin + 4f + w * 0.5f, wr.xMax - 4f - w * 0.5f);
            y = Mathf.Clamp(y, wr.yMin + 4f, Mathf.Max(wr.yMin + 4f, wr.yMax - 4f - h));
            rt.anchoredPosition = new Vector2(x - wr.center.x, y - wr.center.y);
            tipBubble.transform.SetAsLastSibling();
            KeepOnScreen(rt, wrt);

            GameObject cb = new GameObject("X", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            cb.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.10f);
            RectTransform crt2 = cb.GetComponent<RectTransform>();
            crt2.SetParent(rt, false);
            crt2.anchorMin = new Vector2(1f, 1f); crt2.anchorMax = new Vector2(1f, 1f); crt2.pivot = new Vector2(1f, 1f);
            crt2.sizeDelta = new Vector2(16f, 16f);
            crt2.anchoredPosition = new Vector2(-4f, -4f);
            GameObject xg = new GameObject("T", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            Text xt = xg.GetComponent<Text>();
            xt.text = "x"; xt.font = UiFont();
            xt.fontSize = 12; xt.color = Color.white; xt.alignment = TextAnchor.MiddleCenter;
            xt.raycastTarget = false;
            RectTransform xrt = xg.GetComponent<RectTransform>();
            xrt.SetParent(cb.transform, false);
            xrt.anchorMin = Vector2.zero; xrt.anchorMax = Vector2.one; xrt.offsetMin = Vector2.zero; xrt.offsetMax = Vector2.zero;
            cb.GetComponent<Button>().onClick.AddListener(delegate
            { if (tipBubble != null) { Destroy(tipBubble); tipBubble = null; tipOwner = null; } });
        }

        // the window can sit near a screen edge: nudge the bubble so it stays on screen
        static void KeepOnScreen(RectTransform bubble, RectTransform windowRt)
        {
            Canvas cv = bubble.GetComponentInParent<Canvas>();
            Camera cam = cv != null && cv.renderMode != RenderMode.ScreenSpaceOverlay ? cv.worldCamera : null;
            Vector3[] c = new Vector3[4];
            bubble.GetWorldCorners(c);
            Vector2 lo = RectTransformUtility.WorldToScreenPoint(cam, c[0]);
            Vector2 hi = RectTransformUtility.WorldToScreenPoint(cam, c[2]);
            float dx = 0f, dy = 0f;
            if (lo.x < 4f) dx = 4f - lo.x; else if (hi.x > Screen.width - 4f) dx = Screen.width - 4f - hi.x;
            if (hi.y > Screen.height - 4f) dy = Screen.height - 4f - hi.y;
            if (lo.y + dy < 4f) dy = 4f - lo.y;
            if (dx == 0f && dy == 0f) return;
            Vector2 a = RectTransformUtility.WorldToScreenPoint(cam, windowRt.TransformPoint(Vector3.zero));
            Vector2 b = RectTransformUtility.WorldToScreenPoint(cam, windowRt.TransformPoint(new Vector3(100f, 100f, 0f)));
            float kx = (b.x - a.x) / 100f, ky = (b.y - a.y) / 100f;
            if (Mathf.Abs(kx) < 0.0001f || Mathf.Abs(ky) < 0.0001f) return;
            bubble.anchoredPosition += new Vector2(dx / kx, dy / ky);
        }

        // ==================== runtime panels: size to the screen ====================
        // Height of the canvas the panels live on, never more than a 1080 p screen.
        float PanelCanvasH()
        {
            float ch = 1080f;
            RectTransform crt = window != null && window.transform.parent != null ? window.transform.parent as RectTransform : null;
            if (crt != null && crt.rect.height > 200f) ch = Mathf.Min(1080f, crt.rect.height);
            return ch;
        }

        // How many list rows fit when the rest of the panel needs fixedH, so the whole panel
        // always fits on screen. The list scrolls for the rest.
        int FitRows(int count, float fixedH, float step, int hardMax)
        {
            int fit = Mathf.Max(3, Mathf.FloorToInt((PanelCanvasH() - 60f - fixedH) / step));
            return Mathf.Clamp(count, 1, Mathf.Min(hardMax, fit));
        }

        // keeps a panel of height h inside the canvas vertically (a dragged position can be stale)
        Vector2 ClampPanelPos(Vector2 pos, float h)
        {
            float lim = Mathf.Max(0f, PanelCanvasH() * 0.5f - h * 0.5f - 4f);
            return new Vector2(pos.x, Mathf.Clamp(pos.y, -lim, lim));
        }

        // ==================== runtime panels: a light on its row ====================
        // A whole-row button with the shared light at its left (or alone, centred, when the
        // label is empty). The panels rebuild after every click, so the state is just drawn.
        void RtTick(string name, string label, float x, float y, float w, float h, bool on,
                    UnityAction act, bool dimmed)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            go.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.06f);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(rtParent.transform, false);
            rt.anchorMin = new Vector2(0f, 1f); rt.anchorMax = new Vector2(0f, 1f); rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(w, h); rt.anchoredPosition = new Vector2(x, -y);
            go.GetComponent<Button>().onClick.AddListener(act);
            bool alone = string.IsNullOrEmpty(label);
            RectTransform lr = MakeLight(rt, on);
            float ax = alone ? 0.5f : 0f;
            lr.anchorMin = new Vector2(ax, 0.5f); lr.anchorMax = new Vector2(ax, 0.5f); lr.pivot = new Vector2(ax, 0.5f);
            lr.anchoredPosition = new Vector2(alone ? 0f : 6f, 0f);
            if (alone) return;
            GameObject tg = new GameObject("Txt", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            Text t = tg.GetComponent<Text>();
            t.text = label; t.font = UiFont();
            t.fontSize = 12; t.color = dimmed ? new Color(1f, 1f, 1f, 0.5f) : Color.white;
            t.alignment = TextAnchor.MiddleLeft;
            t.horizontalOverflow = HorizontalWrapMode.Overflow; t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            RectTransform trt = tg.GetComponent<RectTransform>();
            trt.SetParent(rt, false);
            trt.anchorMin = Vector2.zero; trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(6f + LightSize + 6f, 0f); trt.offsetMax = Vector2.zero;
        }
    }
}
