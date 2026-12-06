using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace SoftBodySuite
{
    /// <summary>
    /// Window chrome shared by all of our VNyan plugins (the same file in each plugin, in that
    /// plugin's namespace; keep the copies identical apart from the namespace line):
    ///  - one identical "X" close button at the window's top-right corner,
    ///  - hiding any other Close button and letting the buttons on its row take its space,
    ///  - a GitHub update check: a green "Update vX" button opens a small popup that can install the
    ///    update (download, check, then a helper script copies it in after VNyan closes) or open the release page.
    /// C# 5 only (some plugins compile with -langversion:5). Needs UnityEngine.UnityWebRequestModule; the updater also uses System.Diagnostics.Process and SHA256.
    /// </summary>
    internal static class PluginChrome
    {
        public const string CloseXName = "Button_CloseX";
        public const string UpdateName = "Button_UpdateAvailable";

        // the one X look, used by every plugin: the light default-skin "X" the Warudo and VRChat
        // importers already had (26x24, 12 px from the right edge, 8 px from the top)
        public const float XSize = 26f, XHeight = 24f, XInset = 12f, XTop = 8f;
        static readonly Color XInk = new Color(0.05f, 0.05f, 0.07f, 1f);
        static readonly Color UpdBg = new Color(0.16f, 0.52f, 0.30f, 1f);

        // ------------------------------------------------------------------ X close button

        /// <summary>
        /// Creates (or re-wires) the X at the top-right of <paramref name="window"/>. Safe to
        /// call more than once. <paramref name="font"/> may be null (builtin LegacyRuntime is used).
        /// </summary>
        public static Button EnsureCloseX(RectTransform window, UnityAction onClose, Font font)
        {
            if (window == null) return null;
            Transform found = window.Find(CloseXName);
            Button b = found != null ? found.GetComponent<Button>() : null;
            if (b == null)
            {
                GameObject go = new GameObject(CloseXName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                RectTransform rt = go.GetComponent<RectTransform>();
                rt.SetParent(window, false);
                Image img = go.GetComponent<Image>();
                img.color = Color.white;
                Sprite skin = UiSprite();
                if (skin != null) { img.sprite = skin; img.type = Image.Type.Sliced; }
                b = go.AddComponent<Button>();
                b.targetGraphic = img;
                ColorBlock cb = ColorBlock.defaultColorBlock;   // DefaultControls tint: 1 / 0.96 / 0.78
                b.colors = cb;
                Text t = MakeText(go.transform, "X", font, 13, FontStyle.Normal);
                t.color = XInk;
            }
            RectTransform r = (RectTransform)b.transform;
            r.anchorMin = new Vector2(1f, 1f);
            r.anchorMax = new Vector2(1f, 1f);
            r.pivot = new Vector2(1f, 1f);
            r.sizeDelta = new Vector2(XSize, XHeight);
            r.anchoredPosition = new Vector2(-XInset, -XTop);
            b.onClick.RemoveAllListeners();
            if (onClose != null) b.onClick.AddListener(onClose);
            r.SetAsLastSibling();
            return b;
        }

        /// <summary>
        /// Hides the named Close buttons (anywhere under the window) and lets the other buttons
        /// on the same row spread over the freed space. Hidden, not destroyed, so code that
        /// still holds a reference keeps working. Returns how many were hidden.
        /// </summary>
        public static int HideOtherClose(RectTransform window, params string[] names)
        {
            if (window == null || names == null) return 0;
            int n = 0;
            foreach (string name in names)
            {
                foreach (RectTransform rt in window.GetComponentsInChildren<RectTransform>(true))
                {
                    if (rt == null || rt.name != name || rt.name == CloseXName || !rt.gameObject.activeSelf) continue;
                    RespaceRowWithout(rt);
                    rt.gameObject.SetActive(false);
                    n++;
                }
            }
            return n;
        }

        // Buttons sharing the row (same parent, anchors, pivot, y and height) are spread evenly
        // over the row's old span, keeping the old gap between them.
        static void RespaceRowWithout(RectTransform gone)
        {
            RectTransform parent = gone.parent as RectTransform;
            if (parent == null) return;
            var row = new List<RectTransform>();
            for (int i = 0; i < parent.childCount; i++)
            {
                RectTransform c = parent.GetChild(i) as RectTransform;
                if (c == null || !c.gameObject.activeSelf || c.GetComponent<Button>() == null) continue;
                if (c.anchorMin != gone.anchorMin || c.anchorMax != gone.anchorMax || c.pivot != gone.pivot) continue;
                if (Mathf.Abs(c.anchoredPosition.y - gone.anchoredPosition.y) > 1f || Mathf.Abs(c.sizeDelta.y - gone.sizeDelta.y) > 1f) continue;
                if (Mathf.Abs(c.anchorMin.x - c.anchorMax.x) > 0.001f) return;   // stretched rows: leave alone
                row.Add(c);
            }
            if (row.Count < 2) return;
            row.Sort(delegate (RectTransform a, RectTransform b) { return a.anchoredPosition.x.CompareTo(b.anchoredPosition.x); });
            float left = float.MaxValue, right = float.MinValue, widthSum = 0f;
            foreach (RectTransform c in row)
            {
                float l = c.anchoredPosition.x - c.pivot.x * c.sizeDelta.x;
                left = Mathf.Min(left, l);
                right = Mathf.Max(right, l + c.sizeDelta.x);
                widthSum += c.sizeDelta.x;
            }
            float gap = Mathf.Max(0f, (right - left - widthSum) / (row.Count - 1));
            row.Remove(gone);
            int k = row.Count;
            float w = (right - left - gap * (k - 1)) / k;
            for (int i = 0; i < k; i++)
            {
                RectTransform c = row[i];
                c.sizeDelta = new Vector2(w, c.sizeDelta.y);
                float l = left + i * (w + gap);
                c.anchoredPosition = new Vector2(l + c.pivot.x * w, c.anchoredPosition.y);
            }
        }

        static Sprite uiSprite;
        static bool uiSpriteTried;

        /// <summary>Unity's built-in button skin (the one DefaultControls uses), or null.</summary>
        static Sprite UiSprite()
        {
            if (uiSpriteTried) return uiSprite;
            uiSpriteTried = true;
            try { uiSprite = Resources.GetBuiltinResource<Sprite>("UI/Skin/UISprite.psd"); } catch { uiSprite = null; }
            if (uiSprite == null)
                foreach (Sprite s in Resources.FindObjectsOfTypeAll<Sprite>())
                    if (s != null && s.name == "UISprite") { uiSprite = s; break; }
            return uiSprite;
        }

        // ------------------------------------------------------------------ update check and install

        /// <summary>
        /// Checks GitHub (at most every 6 hours, cached between launches) for a release newer
        /// than <paramref name="current"/> and, when there is one, shows an "Update vX" button
        /// left of the X (<paramref name="extraRightInset"/> = room taken by other header controls
        /// between the X and the badge). Clicking it opens a small popup: "Install update" downloads
        /// the release zip, checks it, and a helper copies it in once VNyan has closed;
        /// "What's new" opens the release page. Quiet on any problem; never blocks the plugin.
        /// </summary>
        public static void CheckForUpdate(MonoBehaviour host, RectTransform window, string repo, string current,
                                          string logTag, Font font, float extraRightInset)
        {
            CheckForUpdate(host, window, repo, current, logTag, font, extraRightInset, null);
        }

        /// <param name="onBadge">Called with the badge once it is shown and again whenever its width changes (to make room in a crowded header). May be null.</param>
        public static void CheckForUpdate(MonoBehaviour host, RectTransform window, string repo, string current,
                                          string logTag, Font font, float extraRightInset, Action<RectTransform> onBadge)
        {
            if (host == null || string.IsNullOrEmpty(repo)) return;
            try
            {
                UpdateUi ui = new UpdateUi(host, window, repo, current, logTag, font, extraRightInset, onBadge);
                host.StartCoroutine(ui.Run());
            }
            catch (Exception e) { Debug.Log(logTag + "update check not started: " + e.Message); }
        }

        /// <summary>Highest version among the published (non-prerelease) releases in a /releases JSON list.</summary>
        static string NewestTag(string json)
        {
            if (string.IsNullOrEmpty(json)) return "";
            MatchCollection tags = Regex.Matches(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
            string best = "";
            for (int i = 0; i < tags.Count; i++)
            {
                int start = tags[i].Index;
                int end = i + 1 < tags.Count ? tags[i + 1].Index : json.Length;
                string seg = json.Substring(start, end - start);
                if (Regex.IsMatch(seg, "\"prerelease\"\\s*:\\s*true") || Regex.IsMatch(seg, "\"draft\"\\s*:\\s*true")) continue;
                string t = tags[i].Groups[1].Value;
                if (best.Length == 0 || IsNewer(t, best)) best = t;
            }
            return best;
        }

        /// <summary>True when version <paramref name="a"/> is higher than <paramref name="b"/> ("v2.10.0" &gt; "v2.9.3").</summary>
        public static bool IsNewer(string a, string b)
        {
            int[] x = Parse(a), y = Parse(b);
            for (int i = 0; i < 4; i++)
            {
                if (x[i] != y[i]) return x[i] > y[i];
            }
            return false;
        }

        static int[] Parse(string v)
        {
            var r = new int[4];
            if (string.IsNullOrEmpty(v)) return r;
            Match m = Regex.Match(v, "(\\d+)(?:\\.(\\d+))?(?:\\.(\\d+))?(?:\\.(\\d+))?");
            for (int i = 0; i < 4; i++)
            {
                int n;
                if (m.Success && m.Groups[i + 1].Success && int.TryParse(m.Groups[i + 1].Value, out n)) r[i] = n;
            }
            return r;
        }

        static readonly Color PopBg = new Color(0.09f, 0.27f, 0.16f, 0.98f);
        static readonly Color GreyBtn = new Color(0.30f, 0.34f, 0.36f, 1f);
        const string DoneName = "Label_UpdateDone";
        const string PopupName = "Panel_UpdatePopup";

        /// <summary>Everything one plugin window shows about updates: badge, popup, download, queue.</summary>
        sealed class UpdateUi
        {
            readonly MonoBehaviour host;
            readonly RectTransform window;
            readonly string repo, current, logTag;
            readonly Font font;
            readonly float inset;
            readonly Action<RectTransform> onBadge;

            string dir, key, vnyan, own = "", asmName = "";
            bool dev, setupOk;
            string tag = "", releaseUrl = "", failNote;
            RectTransform badge;
            Text badgeText;
            Image badgeImg;
            int badgeMode;            // 0 = plain text, 1 = opens the popup
            bool badgeAnnounced;
            GameObject popup;
            bool busy;

            // outcome of the small steps (iterators cannot return values)
            string stepErr, stepPath, stepSha, stepFolders;
            long stepSize;

            public UpdateUi(MonoBehaviour host, RectTransform window, string repo, string current, string logTag, Font font,
                            float inset, Action<RectTransform> onBadge)
            {
                this.host = host; this.window = window; this.repo = repo; this.current = current;
                this.logTag = logTag; this.font = font; this.inset = inset; this.onBadge = onBadge;
                UpdateCore.Log = delegate (string s) { Debug.Log(logTag + s); };
            }

            void Say(string s) { Debug.Log(logTag + s); }

            // a message that already points to install.bat does not need the second sentence
            static string FailNote(string msg)
            {
                if (msg.IndexOf("install.bat", StringComparison.OrdinalIgnoreCase) >= 0) return "Update failed: " + msg + ".";
                return "Update failed: " + msg + ". Download it from the release page.";
            }

            void Init()
            {
                dir = Path.GetFullPath(Path.Combine(Application.persistentDataPath, "PluginUpdates"));
                Directory.CreateDirectory(dir);
                key = repo.Replace('/', '_');
                dev = UpdateCore.DevBase(dir) != null;
                vnyan = Path.GetFullPath(Directory.GetParent(Application.dataPath).FullName);
                System.Reflection.Assembly asm = typeof(PluginChrome).Assembly;
                asmName = asm.GetName().Name;
                own = UpdateCore.FindOwnFolder(asm, vnyan);
                setupOk = true;
            }

            public IEnumerator Run()
            {
                try { Init(); }
                catch (Exception e) { setupOk = false; Say("update setup failed: " + e.Message); }

                bool pending = false;
                if (setupOk)
                {
                    try { ShowLastResult(); } catch (Exception e) { Say("update result: " + e.Message); }
                    try { pending = CheckPending(); } catch (Exception e) { Say("update queue: " + e.Message); }
                }
                if (pending) ShowReady();
                else
                {
                    IEnumerator c = Check();
                    while (c.MoveNext()) yield return c.Current;
                }
                if (failNote != null)
                {
                    try { OpenPopup(failNote, true); } catch (Exception e) { Say("update popup: " + e.Message); }
                }
            }

            // ---- the check (cached 6 h)

            IEnumerator Check()
            {
                string newest = null;
                string cache = null;
                if (setupOk)
                {
                    try
                    {
                        cache = Path.Combine(dir, key + ".txt");
                        if (File.Exists(cache))
                        {
                            string[] lines = File.ReadAllLines(cache);
                            long ticks;
                            if (lines.Length >= 2 && long.TryParse(lines[0], out ticks) &&
                                (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalHours < 6.0)
                                newest = lines[1];
                        }
                    }
                    catch { cache = null; }
                }

                if (newest == null)
                {
                    UnityWebRequest req = UnityWebRequest.Get(UpdateCore.ReleasesUrl(dir, repo));
                    req.SetRequestHeader("User-Agent", "VNyan-plugin-update-check");
                    req.SetRequestHeader("Accept", "application/vnd.github+json");
                    req.timeout = 15;
                    yield return req.SendWebRequest();
                    bool ok = req.result == UnityWebRequest.Result.Success;
                    string body = ok ? req.downloadHandler.text : "";
                    long code = req.responseCode;
                    req.Dispose();
                    if (!ok && code != 404)
                    {
                        Say("update check skipped (" + (code > 0 ? "HTTP " + code : "offline") + ").");
                        yield break;
                    }
                    newest = ok ? NewestTag(body) : "";
                    try { if (cache != null) File.WriteAllLines(cache, new[] { DateTime.UtcNow.Ticks.ToString(), newest ?? "" }); } catch { }
                }

                if (string.IsNullOrEmpty(newest)) yield break;   // no releases published
                if (!IsNewer(newest, current))
                {
                    Say("up to date (" + current + ", newest release " + newest + ").");
                    yield break;
                }
                tag = newest;
                releaseUrl = "https://github.com/" + repo + "/releases/tag/" + Uri.EscapeDataString(tag);
                Say("update available: " + tag + " (installed " + current + ") " + releaseUrl);
                ShowAvailable();
            }

            // ---- what the last run of the helper said

            void ShowLastResult()
            {
                string rp = Path.Combine(Path.Combine(dir, "results"), key + ".txt");
                if (!File.Exists(rp)) return;
                Dictionary<string, string> kv = UpdateCore.ReadKv(rp);
                string time, status, rtag, msg;
                kv.TryGetValue("time", out time);
                kv.TryGetValue("status", out status);
                kv.TryGetValue("tag", out rtag);
                kv.TryGetValue("message", out msg);
                time = time ?? ""; status = status ?? ""; rtag = rtag ?? ""; msg = msg ?? "";
                string seen = Path.Combine(Path.Combine(dir, "results"), key + ".seen-" + UpdateCore.SafeFile(asmName));
                try { if (File.Exists(seen) && File.ReadAllText(seen).Trim() == time) return; } catch { }
                try { File.WriteAllText(seen, time); } catch { }
                if (status == "ok")
                {
                    if (rtag.Length > 0 && !IsNewer(rtag, current))
                    {
                        Say("updated to " + rtag + ".");
                        ShowDone("Updated to " + rtag);
                    }
                    else Say("the helper installed " + rtag + " but this plugin still reports " + current + ".");
                }
                else
                {
                    if (msg.Length == 0) msg = "the update could not be installed";
                    Say("update to " + rtag + " failed: " + msg);
                    if (rtag.Length > 0)
                    {
                        tag = rtag;
                        releaseUrl = "https://github.com/" + repo + "/releases/tag/" + Uri.EscapeDataString(tag);
                    }
                    else releaseUrl = "https://github.com/" + repo + "/releases";
                    failNote = FailNote(msg);
                }
            }

            // an update was queued earlier and is waiting for VNyan to close
            bool CheckPending()
            {
                string pdir = Path.Combine(dir, "pending");
                if (!Directory.Exists(pdir)) return false;
                string bestTag = null;
                foreach (string f in Directory.GetFiles(pdir, "*.job"))
                {
                    if (!f.EndsWith(".job", StringComparison.OrdinalIgnoreCase)) continue;
                    Dictionary<string, string> kv = UpdateCore.ReadKv(f);
                    string r, t;
                    kv.TryGetValue("repo", out r);
                    kv.TryGetValue("tag", out t);
                    if (r == null || t == null || !r.Equals(repo, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!IsNewer(t, current))
                    {
                        // already installed some other way: set the old job aside so it cannot downgrade anything
                        UpdateCore.MoveJobAway(dir, f, "stale");
                        Say("set aside a queued update to " + t + " (installed " + current + ").");
                        continue;
                    }
                    if (bestTag == null || IsNewer(t, bestTag)) bestTag = t;
                }
                if (bestTag == null) return false;
                tag = bestTag;
                releaseUrl = "https://github.com/" + repo + "/releases/tag/" + Uri.EscapeDataString(tag);
                Say("update " + tag + " is queued, it installs when VNyan closes.");
                StartApplyHelper();
                return true;
            }

            void StartApplyHelper()
            {
                int pid = 0;
                long start = 0;
                try
                {
                    System.Diagnostics.Process me = System.Diagnostics.Process.GetCurrentProcess();
                    pid = me.Id;
                    try { start = me.StartTime.ToUniversalTime().Ticks; } catch { start = 0; }
                }
                catch { }
                System.Diagnostics.Process p = UpdateCore.StartApply(dir, pid, start);
                if (p == null) Say("could not start the update helper.");
            }

            // ---- badge

            void ShowAvailable() { SetBadge("Update " + tag, 112f, UpdBg, 1); }
            void ShowReady() { SetBadge("Restart VNyan to finish", 156f, UpdBg, 0); }

            void EnsureBadge()
            {
                if (badge != null || window == null) return;
                Transform old = window.Find(UpdateName);
                if (old != null) UnityEngine.Object.Destroy(old.gameObject);
                GameObject go = new GameObject(UpdateName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                RectTransform rt = go.GetComponent<RectTransform>();
                rt.SetParent(window, false);
                rt.anchorMin = new Vector2(1f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(1f, 1f);
                rt.sizeDelta = new Vector2(112f, XHeight);
                rt.anchoredPosition = new Vector2(-(XInset + XSize + 6f + inset), -XTop);
                badgeImg = go.GetComponent<Image>();
                badgeImg.color = UpdBg;
                Button b = go.AddComponent<Button>();
                b.targetGraphic = badgeImg;
                ColorBlock cb = b.colors;
                cb.highlightedColor = new Color(1.25f, 1.25f, 1.25f, 1f);
                cb.colorMultiplier = 1.3f;
                b.colors = cb;
                badgeText = MakeText(go.transform, "", font, 11, FontStyle.Bold);
                badgeText.color = Color.white;
                b.onClick.AddListener(delegate
                {
                    try { if (badgeMode == 1 && !busy) { if (popup != null) ClosePopup(); else OpenPopup(null, false); } }
                    catch (Exception e) { Say("update button: " + e.Message); }
                });
                badge = rt;
                rt.SetAsLastSibling();
            }

            void SetBadge(string text, float width, Color color, int mode)
            {
                EnsureBadge();
                if (badge == null) return;
                badgeMode = mode;
                if (badgeText.text != text) badgeText.text = text;
                badgeImg.color = color;
                bool changed = !badgeAnnounced || Mathf.Abs(badge.sizeDelta.x - width) > 0.5f;
                badge.sizeDelta = new Vector2(width, XHeight);
                if (changed)
                {
                    badgeAnnounced = true;
                    if (onBadge != null)
                    {
                        try { onBadge(badge); } catch (Exception e) { Say("update badge layout: " + e.Message); }
                    }
                }
            }

            void ShowDone(string text)
            {
                if (window == null) return;
                Transform old = window.Find(DoneName);
                if (old != null) UnityEngine.Object.Destroy(old.gameObject);
                GameObject go = new GameObject(DoneName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                RectTransform rt = go.GetComponent<RectTransform>();
                rt.SetParent(window, false);
                rt.anchorMin = new Vector2(1f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(1f, 1f);
                rt.sizeDelta = new Vector2(130f, XHeight);
                rt.anchoredPosition = new Vector2(-(XInset + XSize + 6f + inset), -XTop);
                go.GetComponent<Image>().color = UpdBg;
                go.GetComponent<Image>().raycastTarget = false;
                Text t = MakeText(go.transform, text, font, 11, FontStyle.Bold);
                t.color = Color.white;
                rt.SetAsLastSibling();
                host.StartCoroutine(Remove(go, 8f));
            }

            IEnumerator Remove(GameObject go, float seconds)
            {
                yield return new WaitForSecondsRealtime(seconds);
                if (go != null) UnityEngine.Object.Destroy(go);
            }

            // ---- popup

            void ClosePopup()
            {
                if (popup != null) UnityEngine.Object.Destroy(popup);
                popup = null;
            }

            void OpenPopup(string note, bool isError)
            {
                ClosePopup();
                if (window == null) return;
                Transform old = window.Find(PopupName);
                if (old != null) UnityEngine.Object.Destroy(old.gameObject);
                float W = Mathf.Min(272f, window.rect.width - 2f * XInset);
                bool hasNote = !string.IsNullOrEmpty(note);
                float pad = 12f, iw = W - 2f * pad;
                float H = pad + 18f + 4f + 44f + (hasNote ? 52f : 0f) + 6f + 26f + pad;

                GameObject go = new GameObject(PopupName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                RectTransform rt = go.GetComponent<RectTransform>();
                rt.SetParent(window, false);
                rt.anchorMin = new Vector2(1f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(1f, 1f);
                rt.sizeDelta = new Vector2(W, H);
                rt.anchoredPosition = new Vector2(-XInset, -(XTop + XHeight + 6f));
                go.GetComponent<Image>().color = PopBg;

                float y = -pad;
                MakeLabel(rt, "Update " + tag, font, 12, FontStyle.Bold, pad, y, iw - 26f, 18f, Color.white);
                y -= 22f;
                MakeLabel(rt, "Install update downloads it now. It is put in place when you close VNyan, so start VNyan again afterwards.",
                          font, 11, FontStyle.Normal, pad, y, iw, 44f, new Color(0.88f, 0.96f, 0.90f, 1f));
                y -= 44f;
                if (hasNote)
                {
                    MakeLabel(rt, note, font, 11, FontStyle.Normal, pad, y, iw, 52f,
                              isError ? new Color(1f, 0.80f, 0.74f, 1f) : Color.white);
                    y -= 52f;
                }
                y -= 6f;
                float bw = (iw - 8f) * 0.5f;
                MakeButton(rt, isError ? "Try again" : "Install update", font, pad, y, bw, 26f, UpdBg, delegate
                {
                    try { ClosePopup(); host.StartCoroutine(Install()); }
                    catch (Exception e) { Say("update install: " + e.Message); }
                });
                MakeButton(rt, "What's new", font, pad + bw + 8f, y, bw, 26f, GreyBtn, delegate
                {
                    try { Application.OpenURL(releaseUrl); } catch (Exception e) { Say("update link: " + e.Message); }
                });

                // the same light X as the window's
                GameObject xo = new GameObject("X", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                RectTransform xr = xo.GetComponent<RectTransform>();
                xr.SetParent(rt, false);
                xr.anchorMin = new Vector2(1f, 1f);
                xr.anchorMax = new Vector2(1f, 1f);
                xr.pivot = new Vector2(1f, 1f);
                xr.sizeDelta = new Vector2(22f, 18f);
                xr.anchoredPosition = new Vector2(-8f, -8f);
                Image xi = xo.GetComponent<Image>();
                xi.color = Color.white;
                Sprite skin = UiSprite();
                if (skin != null) { xi.sprite = skin; xi.type = Image.Type.Sliced; }
                Button xb = xo.AddComponent<Button>();
                xb.targetGraphic = xi;
                xb.colors = ColorBlock.defaultColorBlock;
                Text xt = MakeText(xo.transform, "X", font, 11, FontStyle.Normal);
                xt.color = XInk;
                xb.onClick.AddListener(delegate { try { ClosePopup(); } catch (Exception e) { Say("update popup: " + e.Message); } });

                popup = go;
                rt.SetAsLastSibling();
            }

            // ---- install

            void Fail(string err)
            {
                busy = false;
                Say("update failed: " + err);
                try
                {
                    if (tag.Length > 0) ShowAvailable();
                    OpenPopup(FailNote(err), true);
                }
                catch (Exception e) { Say("update popup: " + e.Message); }
            }

            IEnumerator Install()
            {
                if (busy) yield break;
                busy = true;
                if (!setupOk || tag.Length == 0) { Fail("the update could not be prepared"); yield break; }
                SetBadge("Checking update", 112f, UpdBg, 0);

                // already queued by another plugin of the same release?
                string existingJob = null;
                try { if (File.Exists(UpdateCore.JobPath(dir, repo, tag))) existingJob = UpdateCore.JobPath(dir, repo, tag); } catch { }
                if (existingJob != null)
                {
                    Say("update " + tag + " is already queued.");
                    try { StartApplyHelper(); } catch (Exception e) { Say("update helper: " + e.Message); }
                    busy = false;
                    ShowReady();
                    yield break;
                }

                // the release's file list (fresh, not the 6 h cache)
                string body = null;
                string err = null;
                UnityWebRequest req = UnityWebRequest.Get(UpdateCore.ReleasesUrl(dir, repo));
                req.SetRequestHeader("User-Agent", "VNyan-plugin-update-check");
                req.SetRequestHeader("Accept", "application/vnd.github+json");
                req.timeout = 20;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                    err = "could not reach GitHub" + (req.responseCode > 0 ? " (HTTP " + req.responseCode + ")" : "");
                else body = req.downloadHandler.text;
                req.Dispose();
                if (err != null) { Fail(err); yield break; }

                List<UpdateAsset> assets = UpdateCore.ZipAssets(body, tag, own.Length > 0 ? own : asmName);
                if (assets.Count == 0) { Fail("the release has no zip file"); yield break; }

                string lastErr = "none of the zip files matches this plugin";
                string goodZip = null, goodSha = null, goodFolders = null;
                long goodSize = 0;
                for (int a = 0; a < assets.Count && a < 4 && goodZip == null; a++)
                {
                    stepErr = null;
                    yield return host.StartCoroutine(Download(assets[a]));
                    if (stepErr != null) { lastErr = stepErr; continue; }
                    string zipPath = stepPath, zipSha = stepSha;
                    long zipSize = stepSize;
                    stepErr = null;
                    yield return host.StartCoroutine(VerifyZip(zipPath));
                    if (stepErr != null) { lastErr = stepErr; continue; }
                    goodZip = zipPath; goodSha = zipSha; goodSize = zipSize; goodFolders = stepFolders;
                }
                if (goodZip == null) { Fail(lastErr); yield break; }

                try
                {
                    UpdateCore.QueueJob(dir, repo, tag, current, goodZip, goodSize, goodSha, vnyan, own, goodFolders);
                    StartApplyHelper();
                    Say("update " + tag + " downloaded and checked (" + goodSize + " bytes, folders " + goodFolders + "); it installs when VNyan closes.");
                }
                catch (Exception e) { err = "could not queue the update (" + e.Message + ")"; }
                if (err != null) { Fail(err); yield break; }
                busy = false;
                ShowReady();
            }

            IEnumerator Download(UpdateAsset asset)
            {
                stepErr = null; stepPath = null; stepSha = null; stepSize = 0;
                string part = null, final = null;
                try
                {
                    if (!UpdateCore.UrlAllowed(asset.Url, dev)) stepErr = "the download address is not on GitHub";
                    else
                    {
                        string dl = Path.Combine(dir, "downloads");
                        Directory.CreateDirectory(dl);
                        final = Path.Combine(dl, key + "_" + UpdateCore.SafeFile(tag) + "_" + UpdateCore.SafeFile(asset.Name));
                        part = final + ".part";
                    }
                }
                catch (Exception e) { stepErr = "could not prepare the download folder (" + e.Message + ")"; }
                if (stepErr != null) yield break;

                UnityWebRequest req = new UnityWebRequest(asset.Url, UnityWebRequest.kHttpVerbGET);
                DownloadHandlerFile handler = new DownloadHandlerFile(part);
                handler.removeFileOnAbort = true;
                req.downloadHandler = handler;
                req.SetRequestHeader("User-Agent", "VNyan-plugin-update-check");
                req.redirectLimit = 10;
                AsyncOperation op = req.SendWebRequest();
                float lastMove = Time.realtimeSinceStartup;
                ulong lastBytes = 0;
                bool stalled = false;
                int lastPct = -1;
                while (!op.isDone)
                {
                    ulong b = req.downloadedBytes;
                    float now = Time.realtimeSinceStartup;
                    if (b != lastBytes) { lastBytes = b; lastMove = now; }
                    else if (!stalled && now - lastMove > 40f) { stalled = true; req.Abort(); }
                    int pct = asset.Size > 0 ? (int)Mathf.Min(100f, 100f * b / asset.Size) : Mathf.RoundToInt(req.downloadProgress * 100f);
                    if (pct != lastPct) { lastPct = pct; SetBadge("Downloading " + pct + "%", 112f, UpdBg, 0); }
                    yield return null;
                }
                bool ok = req.result == UnityWebRequest.Result.Success;
                long code = req.responseCode;
                req.Dispose();
                if (stalled) { stepErr = "the download stopped"; yield break; }
                if (!ok) { stepErr = "the download failed" + (code > 0 ? " (HTTP " + code + ")" : ""); yield break; }

                SetBadge("Checking download", 120f, UpdBg, 0);
                yield return null;   // let the new text draw before hashing
                try
                {
                    long len = new FileInfo(part).Length;
                    if (asset.Size > 0 && len != asset.Size) stepErr = "the download has the wrong size";
                    else
                    {
                        string sha = UpdateCore.Sha256Hex(part);
                        string want = UpdateCore.DigestHex(asset);
                        if (want.Length > 0 && want != sha) stepErr = "the download does not match GitHub's checksum";
                        else
                        {
                            File.Copy(part, final, true);
                            File.Delete(part);
                            stepPath = final; stepSha = sha; stepSize = len;
                        }
                    }
                }
                catch (Exception e) { stepErr = "could not check the download (" + e.Message + ")"; }
            }

            IEnumerator VerifyZip(string zip)
            {
                stepErr = null; stepFolders = "";
                string outFile = Path.Combine(dir, "verify_" + Guid.NewGuid().ToString("N") + ".txt");
                System.Diagnostics.Process p = null;
                try { p = UpdateCore.StartVerify(dir, zip, own, outFile); }
                catch (Exception e) { Say("verify helper: " + e.Message); }
                if (p == null) { stepErr = "could not start the update helper"; yield break; }
                float t0 = Time.realtimeSinceStartup;
                bool timedOut = false;
                while (true)
                {
                    bool done = true;
                    try { done = p.HasExited; } catch { }
                    if (done) break;
                    if (Time.realtimeSinceStartup - t0 > 90f) { timedOut = true; break; }
                    yield return new WaitForSecondsRealtime(0.2f);
                }
                if (timedOut)
                {
                    try { p.Kill(); } catch { }
                    stepErr = "the check took too long";
                    yield break;
                }
                string folders;
                stepErr = UpdateCore.ReadVerify(outFile, out folders);
                stepFolders = folders;
                try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
            }
        }

        static Text MakeLabel(RectTransform parent, string s, Font font, int size, FontStyle style,
                              float x, float y, float w, float h, Color color)
        {
            Text t = MakeText(parent, s, font, size, style);
            t.color = color;
            t.alignment = TextAnchor.UpperLeft;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            RectTransform r = t.rectTransform;
            r.anchorMin = new Vector2(0f, 1f);
            r.anchorMax = new Vector2(0f, 1f);
            r.pivot = new Vector2(0f, 1f);
            r.sizeDelta = new Vector2(w, h);
            r.anchoredPosition = new Vector2(x, y);
            return t;
        }

        static void MakeButton(RectTransform parent, string label, Font font, float x, float y, float w, float h,
                               Color color, UnityAction onClick)
        {
            GameObject go = new GameObject("Btn_" + label.Replace(" ", "").Replace("'", ""), typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform r = go.GetComponent<RectTransform>();
            r.SetParent(parent, false);
            r.anchorMin = new Vector2(0f, 1f);
            r.anchorMax = new Vector2(0f, 1f);
            r.pivot = new Vector2(0f, 1f);
            r.sizeDelta = new Vector2(w, h);
            r.anchoredPosition = new Vector2(x, y);
            Image img = go.GetComponent<Image>();
            img.color = color;
            Button b = go.AddComponent<Button>();
            b.targetGraphic = img;
            ColorBlock cb = b.colors;
            cb.highlightedColor = new Color(1.25f, 1.25f, 1.25f, 1f);
            cb.colorMultiplier = 1.3f;
            b.colors = cb;
            Text t = MakeText(go.transform, label, font, 11, FontStyle.Bold);
            t.color = Color.white;
            b.onClick.AddListener(onClick);
        }

        static Text MakeText(Transform parent, string s, Font font, int size, FontStyle style)
        {
            GameObject go = new GameObject("Text", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            Text t = go.GetComponent<Text>();
            t.text = s;
            t.font = font != null ? font : Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            t.fontSize = size;
            t.fontStyle = style;
            t.alignment = TextAnchor.MiddleCenter;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            return t;
        }
    }

#region UpdateCore (plain .NET, no Unity types)
    /// <summary>One .zip file attached to a release.</summary>
    internal sealed class UpdateAsset
    {
        public string Name = "", Url = "", Digest = "";
        public long Size;
    }

    /// <summary>
    /// The parts of the one-click updater that do not touch Unity: release JSON, queue files,
    /// the helper script and how it is started. The unzipping and copying is done by the helper
    /// script (written next to the queue), so no plugin needs a zip reference.
    /// </summary>
    internal static class UpdateCore
    {
        public static Action<string> Log = delegate (string s) { };

        // ---- small file helpers

        public static string Q(string s) { return "\"" + s + "\""; }

        public static string SafeFile(string s)
        {
            if (string.IsNullOrEmpty(s)) return "x";
            return Regex.Replace(s, "[^A-Za-z0-9_.-]", "_");
        }

        public static string Sha256Hex(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 h = SHA256.Create())
            {
                byte[] hash = h.ComputeHash(fs);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static Dictionary<string, string> ReadKv(string path)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string l in File.ReadAllLines(path, Encoding.UTF8))
            {
                int i = l.IndexOf('=');
                if (i > 0) d[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
            }
            return d;
        }

        // ---- test hook: PluginUpdates\dev_api.txt holds another base URL for the GitHub API

        public static string DevBase(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir)) return null;
                string p = Path.Combine(dir, "dev_api.txt");
                if (!File.Exists(p)) return null;
                foreach (string l in File.ReadAllLines(p, Encoding.UTF8))
                {
                    string t = l.Trim().TrimEnd('/');
                    if (t.Length > 0) return t;
                }
            }
            catch { }
            return null;
        }

        public static string ReleasesUrl(string dir, string repo)
        {
            string b = DevBase(dir);
            return (b != null ? b : "https://api.github.com") + "/repos/" + repo + "/releases?per_page=20";
        }

        /// <summary>Downloads must come from GitHub over https (anything goes in the test hook).</summary>
        public static bool UrlAllowed(string url, bool dev)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (dev) return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || u.Scheme != "https") return false;
            string h = u.Host.ToLowerInvariant();
            return h == "github.com" || h.EndsWith(".github.com") || h.EndsWith(".githubusercontent.com");
        }

        // ---- release JSON

        /// <summary>The .zip assets of the release with this tag; ones whose name contains <paramref name="hint"/> come first.</summary>
        public static List<UpdateAsset> ZipAssets(string json, string tag, string hint)
        {
            List<UpdateAsset> first = new List<UpdateAsset>(), rest = new List<UpdateAsset>();
            List<object> rels = MiniJson.Parse(json) as List<object>;
            if (rels == null) return first;
            foreach (object o in rels)
            {
                Dictionary<string, object> r = o as Dictionary<string, object>;
                if (r == null || MiniJson.Str(r, "tag_name") != tag || MiniJson.IsTrue(r, "draft")) continue;
                List<object> assets = MiniJson.Get(r, "assets") as List<object>;
                if (assets == null) break;
                foreach (object ao in assets)
                {
                    Dictionary<string, object> a = ao as Dictionary<string, object>;
                    if (a == null) continue;
                    UpdateAsset x = new UpdateAsset();
                    x.Name = MiniJson.Str(a, "name");
                    x.Url = MiniJson.Str(a, "browser_download_url");
                    x.Digest = MiniJson.Str(a, "digest");
                    object sz = MiniJson.Get(a, "size");
                    if (sz is double) x.Size = (long)(double)sz;
                    string state = MiniJson.Str(a, "state");
                    if (!x.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || x.Url.Length == 0) continue;
                    if (state.Length > 0 && state != "uploaded") continue;
                    if (!string.IsNullOrEmpty(hint) && x.Name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0) first.Add(x);
                    else rest.Add(x);
                }
                break;
            }
            first.AddRange(rest);
            return first;
        }

        /// <summary>Empty string when the asset has no usable sha256 digest.</summary>
        public static string DigestHex(UpdateAsset a)
        {
            if (a == null || a.Digest == null) return "";
            string d = a.Digest.Trim();
            if (!d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) return "";
            return d.Substring(7).Trim().ToLowerInvariant();
        }

        // ---- the helper script

        public const string ScriptName = "updater.ps1";

        public static int ScriptVersionOf(string text)
        {
            if (text == null) return 0;
            Match m = Regex.Match(text, "^\\s*#\\s*updater-version\\s+(\\d+)");
            int v;
            return m.Success && int.TryParse(m.Groups[1].Value, out v) ? v : 0;
        }

        /// <summary>Writes updater.ps1 (UTF-8 with BOM) unless a copy of the same or a newer version is already there.</summary>
        public static string EnsureScript(string dir)
        {
            string path = Path.Combine(dir, ScriptName);
            string text = ScriptSource.Replace("\r\n", "\n").Replace("\n", "\r\n");
            try
            {
                Directory.CreateDirectory(dir);
                if (File.Exists(path))
                {
                    string cur = File.ReadAllText(path, Encoding.UTF8);
                    if (ScriptVersionOf(cur) > ScriptVersionOf(text) || cur == text) return path;
                }
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(true));
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
            catch (Exception e)
            {
                Log("could not write the update helper: " + e.Message);
                if (!File.Exists(path)) return null;
            }
            return path;
        }

        /// <summary>Starts the helper script hidden. Returns null when it could not be started.</summary>
        public static System.Diagnostics.Process RunScript(string dir, string args)
        {
            string script = EnsureScript(dir);
            if (script == null) return null;
            string root = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrEmpty(root)) root = "C:\\Windows";
            string ps = Path.Combine(root, "System32\\WindowsPowerShell\\v1.0\\powershell.exe");
            if (!File.Exists(ps)) ps = "powershell.exe";
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(ps,
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File " + Q(script) + " " + args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
            return System.Diagnostics.Process.Start(psi);
        }

        /// <summary>Starts the Verify run; the answer lands in <paramref name="outFile"/>.</summary>
        public static System.Diagnostics.Process StartVerify(string dir, string zip, string want, string outFile)
        {
            string a = "-Mode Verify -Dir " + Q(dir) + " -Zip " + Q(zip) + " -OutFile " + Q(outFile);
            if (!string.IsNullOrEmpty(want)) a += " -Want " + Q(want);
            return RunScript(dir, a);
        }

        /// <summary>Reads the Verify answer. Returns null when the zip is fine (folders filled in), else the reason.</summary>
        public static string ReadVerify(string outFile, out string folders)
        {
            folders = "";
            if (!File.Exists(outFile)) return "the update helper did not answer";
            Dictionary<string, string> kv = ReadKv(outFile);
            string ok, reason;
            kv.TryGetValue("ok", out ok);
            if (ok == "1")
            {
                kv.TryGetValue("folders", out folders);
                if (folders == null) folders = "";
                return null;
            }
            kv.TryGetValue("reason", out reason);
            return string.IsNullOrEmpty(reason) ? "the download is not a usable plugin zip" : reason;
        }

        /// <summary>Starts the helper that waits for <paramref name="pid"/> to exit and then installs every queued job.</summary>
        public static System.Diagnostics.Process StartApply(string dir, int pid, long startTicks)
        {
            // The hash of the script file as written just now: the helper hands it on to the
            // administrator run, which refuses to start if the file is not byte for byte this one.
            string script = EnsureScript(dir);
            if (script == null) return null;
            string sha = Sha256Hex(script);
            return RunScript(dir, "-Mode Apply -Dir " + Q(dir) + " -WaitPid " + pid + " -WaitStart " + startTicks + " -ScriptSha " + sha);
        }

        // ---- the queue

        public static string JobPath(string dir, string repo, string tag)
        {
            return Path.Combine(Path.Combine(dir, "pending"), repo.Replace('/', '_') + "__" + SafeFile(tag) + ".job");
        }

        public static string QueueJob(string dir, string repo, string tag, string old, string zip, long size, string sha,
                                      string vnyan, string own, string folders)
        {
            string path = JobPath(dir, repo, tag);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string[] lines =
            {
                "repo=" + repo, "tag=" + tag, "old=" + old, "zip=" + zip, "size=" + size.ToString(CultureInfo.InvariantCulture),
                "sha=" + sha, "vnyan=" + vnyan, "plugin=" + (own ?? ""), "folders=" + folders,
                "queued=" + DateTime.UtcNow.ToString("o")
            };
            string tmp = path + ".tmp";
            File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            return path;
        }

        /// <summary>Sets a job file aside (never deletes it).</summary>
        public static void MoveJobAway(string dir, string jobFile, string suffix)
        {
            string dd = Path.Combine(Path.Combine(dir, "pending"), "done");
            Directory.CreateDirectory(dd);
            File.Move(jobFile, Path.Combine(dd, Path.GetFileName(jobFile) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "." + suffix));
        }

        // ---- which Items\Assemblies folder this plugin lives in

        public static string FindOwnFolder(System.Reflection.Assembly asm, string vnyan)
        {
            try
            {
                string loc = asm.Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string d = Path.GetDirectoryName(loc);
                    string up = d != null ? Path.GetFileName(Path.GetDirectoryName(d)) : null;
                    if (up != null && up.Equals("Assemblies", StringComparison.OrdinalIgnoreCase)) return Path.GetFileName(d);
                }
            }
            catch { }
            try
            {
                string dll = asm.GetName().Name + ".dll";
                string root = Path.Combine(vnyan, "Items\\Assemblies");
                if (Directory.Exists(root))
                    foreach (string d in Directory.GetDirectories(root))
                        if (File.Exists(Path.Combine(d, dll))) return Path.GetFileName(d);
            }
            catch { }
            return "";
        }

        // ---- a small JSON reader (objects, arrays, strings, numbers, true/false/null)

        internal static class MiniJson
        {
            public static object Parse(string s)
            {
                if (string.IsNullOrEmpty(s)) return null;
                try { int i = 0; return Value(s, ref i); } catch { return null; }
            }

            public static object Get(Dictionary<string, object> d, string k)
            {
                object v;
                return d.TryGetValue(k, out v) ? v : null;
            }

            public static string Str(Dictionary<string, object> d, string k)
            {
                string s = Get(d, k) as string;
                return s ?? "";
            }

            public static bool IsTrue(Dictionary<string, object> d, string k)
            {
                object v = Get(d, k);
                return v is bool && (bool)v;
            }

            static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

            static object Value(string s, ref int i)
            {
                Ws(s, ref i);
                char c = s[i];
                if (c == '{')
                {
                    i++;
                    Dictionary<string, object> d = new Dictionary<string, object>();
                    Ws(s, ref i);
                    if (s[i] == '}') { i++; return d; }
                    while (true)
                    {
                        Ws(s, ref i);
                        string k = Text(s, ref i);
                        Ws(s, ref i);
                        if (s[i] != ':') throw new FormatException();
                        i++;
                        d[k] = Value(s, ref i);
                        Ws(s, ref i);
                        if (s[i] == ',') { i++; continue; }
                        if (s[i] == '}') { i++; return d; }
                        throw new FormatException();
                    }
                }
                if (c == '[')
                {
                    i++;
                    List<object> l = new List<object>();
                    Ws(s, ref i);
                    if (s[i] == ']') { i++; return l; }
                    while (true)
                    {
                        l.Add(Value(s, ref i));
                        Ws(s, ref i);
                        if (s[i] == ',') { i++; continue; }
                        if (s[i] == ']') { i++; return l; }
                        throw new FormatException();
                    }
                }
                if (c == '"') return Text(s, ref i);
                if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
                if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
                if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
                int st = i;
                while (i < s.Length && "+-.eE0123456789".IndexOf(s[i]) >= 0) i++;
                if (i == st) throw new FormatException();
                return double.Parse(s.Substring(st, i - st), CultureInfo.InvariantCulture);
            }

            static string Text(string s, ref int i)
            {
                if (s[i] != '"') throw new FormatException();
                i++;
                StringBuilder sb = new StringBuilder();
                while (true)
                {
                    char c = s[i++];
                    if (c == '"') break;
                    if (c != '\\') { sb.Append(c); continue; }
                    char e = s[i++];
                    switch (e)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'u':
                            sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            i += 4;
                            break;
                        default: sb.Append(e); break;
                    }
                }
                return sb.ToString();
            }
        }

        // The helper script (see src\updater.ps1). Everything that unzips or copies lives there.
        public const string ScriptSource = @"# updater-version 2
# Installs plugin updates that the plugins queued while VNyan was running.
#   -Mode Verify : open a downloaded zip and say which plugin folders it holds (-Zip, -Want, -OutFile)
#   -Mode Apply  : wait for VNyan to close, then copy every queued update in (-Dir, -WaitPid)
# When the plugin folder is write-protected, Apply starts a second copy of this script with
# administrator rights (-Elevated). That copy trusts nothing in the PluginUpdates folder: it
# re-reads the release from api.github.com and only installs a zip whose SHA-256 is the digest
# GitHub lists for it.
# Keep this file ASCII. It is saved with a UTF-8 BOM.
param(
    [string]$Mode = 'Apply',
    [string]$Dir = '',
    [string]$Zip = '',
    [string]$Want = '',
    [string]$OutFile = '',
    [int]$WaitPid = 0,
    [long]$WaitStart = 0,
    [string]$ScriptSha = '',
    [string]$Outbox = '',
    [switch]$Elevated,
    [switch]$NoElevate,
    [string]$TestApiBase = '',
    [switch]$TestElevate
)
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$isAdmin = $false
try { $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) } catch { }
# Test switches only work in a process that has no administrator rights to protect.
$apiBase = 'https://api.github.com'
if (-not $isAdmin -and $TestApiBase -ne '') { $apiBase = $TestApiBase.TrimEnd('/') }
$logFile = $null
if ($Elevated) {
    if ($Mode -eq 'Apply' -and $Outbox -ne '') { [void][IO.Directory]::CreateDirectory($Outbox); $logFile = Join-Path $Outbox 'elevated.log' }
} elseif ($Dir -ne '') { $logFile = Join-Path $Dir 'updater.log' }

function Log([string]$m) {
    if (-not $logFile) { return }
    try {
        $who = 'user'
        if ($Elevated) { $who = 'admin' }
        $line = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss') + ' [' + $Mode + ' ' + $who + ' ' + $PID + '] ' + $m + [Environment]::NewLine
        [IO.File]::AppendAllText($logFile, $line, $utf8)
    } catch { }
}

function Test-SafeName([string]$n) {
    if ($n.Length -eq 0 -or $n.Length -gt 120) { return $false }
    if ($n.Contains('..')) { return $false }
    return ($n -match '^[A-Za-z0-9][A-Za-z0-9 _.()+-]*\z')
}

function Safe-File([string]$s) { return [regex]::Replace($s, '[^A-Za-z0-9_.-]', '_') }

function Get-Sha([string]$path) {
    $s = [IO.File]::OpenRead($path)
    try {
        $h = [Security.Cryptography.SHA256]::Create()
        return ([BitConverter]::ToString($h.ComputeHash($s))).Replace('-', '').ToLower()
    } finally { $s.Dispose() }
}

function Read-Kv([string]$path) {
    $h = @{}
    foreach ($l in [IO.File]::ReadAllLines($path, $utf8)) {
        $i = $l.IndexOf('=')
        if ($i -gt 0) { $h[$l.Substring(0, $i).Trim()] = $l.Substring($i + 1).Trim() }
    }
    return $h
}

# Plugin folders in a zip: any folder (at any depth) that directly holds a .dll and a .vnobj.
function Inspect-Zip([string]$zipPath) {
    $res = @{ Ok = $false; Reason = ''; Folders = @() }
    try { Add-Type -AssemblyName System.IO.Compression.FileSystem } catch { }
    $z = $null
    try { $z = [IO.Compression.ZipFile]::OpenRead($zipPath) }
    catch { $res.Reason = 'the file is not a valid zip'; return $res }
    try {
        $dirs = @{}
        foreach ($e in $z.Entries) {
            $full = $e.FullName.Replace('\', '/')
            if ($full.EndsWith('/')) { continue }
            $parts = $full.Split('/')
            if ($parts.Length -lt 2) { continue }
            $file = $parts[$parts.Length - 1]
            if ($file -notmatch '\.(dll|vnobj)\z') { continue }
            $dirPath = [string]::Join('/', $parts, 0, $parts.Length - 1)
            if (-not $dirs.ContainsKey($dirPath)) { $dirs[$dirPath] = @{ Name = $parts[$parts.Length - 2]; Files = @{} } }
            $dirs[$dirPath].Files[$file] = $e.FullName
        }
        $found = @()
        $seen = @{}
        foreach ($k in ($dirs.Keys | Sort-Object)) {
            $d = $dirs[$k]
            $hasDll = $false
            $hasObj = $false
            foreach ($f in $d.Files.Keys) { if ($f -match '\.dll\z') { $hasDll = $true } else { $hasObj = $true } }
            if (-not ($hasDll -and $hasObj)) { continue }
            if (-not (Test-SafeName $d.Name)) { $res.Reason = 'a folder name in the zip is not allowed'; return $res }
            foreach ($f in $d.Files.Keys) {
                if (-not (Test-SafeName $f)) { $res.Reason = 'a file name in the zip is not allowed'; return $res }
            }
            if ($seen.ContainsKey($d.Name.ToLower())) { $res.Reason = 'the zip has two folders called ' + $d.Name; return $res }
            $seen[$d.Name.ToLower()] = $true
            $found += ,@{ Name = $d.Name; Files = $d.Files }
        }
        if ($found.Count -eq 0) { $res.Reason = 'the zip has no plugin folder with a .dll and a .vnobj'; return $res }
        $res.Folders = $found
        $res.Ok = $true
        return $res
    } finally { $z.Dispose() }
}

if ($Mode -eq 'Verify') {
    $lines = @()
    try {
        $r = Inspect-Zip $Zip
        if (-not $r.Ok) { $lines = @('ok=0', ('reason=' + $r.Reason)) }
        else {
            $names = @()
            foreach ($f in $r.Folders) { $names += $f.Name }
            if ($Want -ne '' -and ($names -notcontains $Want)) {
                $lines = @('ok=0', ('reason=the zip has no folder for this plugin (' + $Want + ')'))
            } else { $lines = @('ok=1', ('folders=' + ($names -join '|'))) }
        }
    } catch { $lines = @('ok=0', 'reason=the check failed'); Log ('verify error: ' + $_.Exception.Message) }
    [IO.File]::WriteAllLines($OutFile, $lines, $utf8)
    Log ('verify ' + $Zip + ' -> ' + ($lines -join ' / '))
    exit 0
}

if ($Mode -ne 'Apply' -or $Dir -eq '') { exit 2 }
if ($Elevated -and $Outbox -eq '') { exit 4 }

$pending = Join-Path $Dir 'pending'
# the hash of this very file as it was when the helper started (the plugin passes its own reading of the file)
$selfSha = $ScriptSha.ToLower()
if (-not $Elevated -and $selfSha -eq '') { try { $selfSha = Get-Sha $PSCommandPath } catch { } }

function Test-Writable([string]$d) {
    try {
        $p = Join-Path $d ('.updprobe-' + [Guid]::NewGuid().ToString('N'))
        $fs = [IO.File]::Create($p)
        $fs.Dispose()
        [IO.File]::Delete($p)
        return $true
    } catch { return $false }
}

function Get-Jobs {
    return @(Get-ChildItem -LiteralPath $pending -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -eq '.job' } | Sort-Object Name)
}

# Results go to PluginUpdates\results, except in the administrator run, which writes nothing
# into folders the user can change: it leaves them in its own protected folder for the first copy to pick up.
function Write-Result($job, [string]$status, [string]$msg, [int]$count) {
    try {
        $rd = Join-Path $Dir 'results'
        if ($Elevated) { $rd = $Outbox }
        [void][IO.Directory]::CreateDirectory($rd)
        $key = ([string]$job.repo).Replace('/', '_')
        $lines = @(('status=' + $status), ('repo=' + $job.repo), ('tag=' + $job.tag), ('old=' + $job.old),
                   ('files=' + $count), ('message=' + $msg), ('time=' + [DateTime]::UtcNow.ToString('o')))
        [IO.File]::WriteAllLines((Join-Path $rd ($key + '.txt')), $lines, $utf8)
    } catch { Log ('could not write the result: ' + $_.Exception.Message) }
}

function Move-JobAway($f, [string]$suffix) {
    if ($Elevated) { return }
    try {
        $dd = Join-Path $pending 'done'
        [void](New-Item -ItemType Directory -Force -Path $dd)
        $name = $f.Name + '.' + (Get-Date).ToString('yyyyMMddHHmmss') + '.' + $suffix
        Move-Item -LiteralPath $f.FullName -Destination (Join-Path $dd $name) -Force
    } catch { Log ('could not move the job file: ' + $_.Exception.Message) }
}

function Copy-Retry([string]$src, [string]$dst) {
    $last = $null
    for ($i = 0; $i -lt 20; $i++) {
        try { [IO.File]::Copy($src, $dst, $true); return } catch { $last = $_; Start-Sleep -Milliseconds 1500 }
    }
    throw $last
}

# Replace $dst with $src without ever leaving half a file: copy beside it, then swap.
function Put-File([string]$src, [string]$dst) {
    $tmp = $dst + '.updnew'
    [IO.File]::Copy($src, $tmp, $true)
    $last = $null
    for ($i = 0; $i -lt 20; $i++) {
        try {
            if ([IO.File]::Exists($dst)) { [IO.File]::Replace($tmp, $dst, [NullString]::Value) } else { [IO.File]::Move($tmp, $dst) }
            return
        } catch { $last = $_; Start-Sleep -Milliseconds 1500 }
    }
    throw $last
}

function Wait-VNyanGone([string]$vn) {
    $full = ''
    try { $full = [IO.Path]::GetFullPath($vn).TrimEnd('\') + '\' } catch { return }
    $waited = 0
    while ($true) {
        $running = $false
        foreach ($p in @(Get-Process -Name 'VNyan' -ErrorAction SilentlyContinue)) {
            $path = ''
            try { $path = $p.Path } catch { }
            if ($path -and $path.StartsWith($full, [StringComparison]::OrdinalIgnoreCase)) { $running = $true }
        }
        if (-not $running) { return }
        if ($waited -eq 0) { Log 'VNyan is running again, waiting for it to close' }
        $waited++
        Start-Sleep -Seconds 2
    }
}

# ---- what GitHub says about a release (used by the administrator path) ----

function Get-Json([string]$url) {
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch { }
    $req = [Net.HttpWebRequest]::Create($url)
    $req.UserAgent = 'VNyan-plugin-updater'
    $req.Accept = 'application/vnd.github+json'
    $req.Timeout = 20000
    $req.ReadWriteTimeout = 20000
    $resp = $req.GetResponse()
    try {
        $sr = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)
        return $sr.ReadToEnd()
    } finally { $resp.Close() }
}

# The SHA-256 GitHub lists for the release asset that $zipName was downloaded from.
# Throws FAIL:... when the repo is not one of ours, the release or asset cannot be found,
# or the asset has no digest (then only install.bat from the release can be trusted).
function Get-ExpectedDigest($job, [string]$zipName) {
    $repo = [string]$job.repo
    $tag = [string]$job.tag
    if ($repo -notmatch '^alienware377/VNyan-[A-Za-z0-9._-]+\z') { throw 'FAIL:that repository is not allowed' }
    if ($tag -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{0,40}\z') { throw 'FAIL:that release name is not allowed' }
    $rel = $null
    try { $rel = (Get-Json ($apiBase + '/repos/' + $repo + '/releases/tags/' + [Uri]::EscapeDataString($tag))) | ConvertFrom-Json }
    catch { Log ('release lookup failed: ' + $_.Exception.Message); throw 'FAIL:could not check the update with GitHub' }
    if ($rel -eq $null -or [string]$rel.tag_name -ne $tag) { throw 'FAIL:GitHub does not list that release' }
    $prefix = $repo.Replace('/', '_') + '_' + (Safe-File $tag) + '_'
    $asset = $null
    foreach ($a in @($rel.assets)) {
        $n = [string]$a.name
        if ($n -match '\.zip\z' -and (($prefix + (Safe-File $n)) -eq $zipName)) { $asset = $a }
    }
    if ($asset -eq $null) { throw 'FAIL:the zip is not a file of that release' }
    if ([string]$asset.digest -notmatch '^sha256:([0-9a-fA-F]{64})\z') { throw 'FAIL:Please run install.bat from the release' }
    return $Matches[1].ToLower()
}

function Assert-VNyanFolder([string]$vn) {
    $full = [IO.Path]::GetFullPath($vn).TrimEnd('\')
    if (-not ([IO.File]::Exists($full + '\VNyan.exe') -and [IO.Directory]::Exists($full + '\VNyan_Data') -and [IO.Directory]::Exists($full + '\Items\Assemblies'))) {
        throw 'FAIL:could not find the VNyan folder'
    }
}

function Get-Short([string]$msg) {
    if ($msg.StartsWith('FAIL:')) { return $msg.Substring(5) }
    if ($msg -match 'denied|not allowed|privilege') { return 'the VNyan plugin folder is write-protected' }
    if ($msg -match 'being used|in use|sharing') { return 'a plugin file is still in use' }
    return 'something went wrong, see updater.log'
}

function Process-Job($f) {
    $job = $null
    $stage = $null
    $stageRoot = $null
    $applied = @()
    $zcopy = $null
    try {
        $job = Read-Kv $f.FullName
        $need = @('repo', 'tag', 'zip', 'vnyan')
        if (-not $Elevated) { $need += @('size', 'sha') }
        foreach ($k in $need) {
            if (-not $job.ContainsKey($k) -or $job[$k] -eq '') { throw 'FAIL:the update job is incomplete' }
        }
        $old = ''
        if ($job.ContainsKey('old')) { $old = [string]$job.old }
        $label = ($old -replace '[^A-Za-z0-9_-]', '_')
        if ($label -eq '') { $label = 'old' }
        $vn = [string]$job.vnyan
        $assem = Join-Path $vn 'Items\Assemblies'
        if (-not (Test-Path -LiteralPath $assem)) { throw 'FAIL:could not find the VNyan plugin folder' }
        if ($Elevated) { Assert-VNyanFolder $vn }
        $assemFull = [IO.Path]::GetFullPath($assem).TrimEnd('\')
        Wait-VNyanGone $vn

        $zipFull = [IO.Path]::GetFullPath([string]$job.zip)
        $dl = [IO.Path]::GetFullPath((Join-Path $Dir 'downloads')).TrimEnd('\') + '\'
        if (-not $zipFull.StartsWith($dl, [StringComparison]::OrdinalIgnoreCase)) { throw 'FAIL:the download is not in the update folder' }
        if (-not [IO.File]::Exists($zipFull)) { throw 'FAIL:the downloaded file is missing' }

        $zipUse = $zipFull
        if ($Elevated) {
            # nothing from the PluginUpdates folder is believed: GitHub's digest decides, on a private copy
            $digest = Get-ExpectedDigest $job ([IO.Path]::GetFileName($zipFull))
            $work = $PSScriptRoot
            $zcopy = Join-Path $work ('job-' + [Guid]::NewGuid().ToString('N') + '.zip')
            [IO.File]::Copy($zipFull, $zcopy)
            if ((Get-Sha $zcopy) -ne $digest) { throw 'FAIL:the download does not match the checksum GitHub lists' }
            $zipUse = $zcopy
            $stageRoot = Join-Path $work 'staging'
        } else {
            if ((New-Object IO.FileInfo($zipFull)).Length -ne [long]$job.size) { throw 'FAIL:the downloaded file changed after it was checked' }
            if ((Get-Sha $zipFull) -ne ([string]$job.sha).ToLower()) { throw 'FAIL:the downloaded file changed after it was checked' }
            $stageRoot = Join-Path $Dir 'staging'
        }
        $r = Inspect-Zip $zipUse
        if (-not $r.Ok) { throw ('FAIL:' + $r.Reason) }

        # 1. unpack everything first, and hash it
        $key = ([string]$job.repo).Replace('/', '_')
        $stage = Join-Path $stageRoot ($key + '-' + (Get-Date).ToString('yyyyMMddHHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 6))
        [void][IO.Directory]::CreateDirectory($stage)
        $items = @()
        $z = [IO.Compression.ZipFile]::OpenRead($zipUse)
        try {
            foreach ($fo in $r.Folders) {
                $fd = Join-Path $stage $fo.Name
                [void][IO.Directory]::CreateDirectory($fd)
                foreach ($fn in $fo.Files.Keys) {
                    $entry = $z.GetEntry($fo.Files[$fn])
                    $target = Join-Path $fd $fn
                    $in = $entry.Open()
                    $out = [IO.File]::Create($target)
                    try { $in.CopyTo($out) } finally { $out.Dispose(); $in.Dispose() }
                    $items += ,@{ Folder = $fo.Name; File = $fn; Src = $target; Sha = (Get-Sha $target) }
                }
            }
        } finally { $z.Dispose() }

        # 2. copy, keeping a backup of every file that is replaced. Every target must resolve to
        #    <VNyan>\Items\Assemblies\<Name>\<file>, nothing above, below or beside that.
        foreach ($it in $items) {
            $tdir = [IO.Path]::GetFullPath((Join-Path $assem $it.Folder)).TrimEnd('\')
            if (-not ([IO.Path]::GetDirectoryName($tdir) -eq $assemFull)) { throw 'FAIL:a plugin folder name is not allowed' }
            $dst = [IO.Path]::GetFullPath((Join-Path $tdir $it.File))
            if (-not ([IO.Path]::GetDirectoryName($dst) -eq $tdir)) { throw 'FAIL:a plugin file name is not allowed' }
            if ([IO.Directory]::Exists($tdir)) {
                if (([IO.File]::GetAttributes($tdir) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'FAIL:a plugin folder is a link' }
            } else { [void][IO.Directory]::CreateDirectory($tdir) }
            $rec = @{ Dst = $dst; Bak = $null }
            if ([IO.File]::Exists($dst)) {
                if ((Get-Sha $dst) -ne $it.Sha) {
                    $bak = $dst + '.bak-' + $label
                    $n = 1
                    while ([IO.File]::Exists($bak)) { $n++; $bak = $dst + '.bak-' + $label + '-' + $n }
                    Copy-Retry $dst $bak
                    $rec.Bak = $bak
                }
            }
            $applied += ,$rec
            if ([IO.File]::Exists($dst) -and ((Get-Sha $dst) -eq $it.Sha)) { continue }
            Put-File $it.Src $dst
            if ((Get-Sha $dst) -ne $it.Sha) { throw 'FAIL:a copied file did not match the download' }
        }
        Write-Result $job 'ok' ('installed ' + $items.Count + ' files') $items.Count
        Log ('installed ' + $job.repo + ' ' + $job.tag + ' (' + $items.Count + ' files)')
        Move-JobAway $f 'ok'
    } catch {
        $msg = $_.Exception.Message
        $short = Get-Short $msg
        Log ('FAILED ' + $f.Name + ': ' + $msg)
        # put every replaced file back
        for ($i = $applied.Count - 1; $i -ge 0; $i--) {
            $a = $applied[$i]
            try { if ($a.Bak) { [IO.File]::Copy($a.Bak, $a.Dst, $true) } } catch { Log ('could not restore ' + $a.Dst + ': ' + $_.Exception.Message) }
            try { if ([IO.File]::Exists($a.Dst + '.updnew')) { [IO.File]::Delete($a.Dst + '.updnew') } } catch { }
        }
        if ($job -ne $null -and $job.ContainsKey('repo')) {
            $fake = @{ repo = $job.repo; tag = $job.tag; old = $job.old }
            Write-Result $fake 'fail' $short 0
        }
        Move-JobAway $f 'fail'
    } finally {
        if ($stage -and $stageRoot -and $stage.StartsWith($stageRoot) -and (Test-Path -LiteralPath $stage)) {
            try { Remove-Item -LiteralPath $stage -Recurse -Force } catch { }
        }
        if ($zcopy) { try { [IO.File]::Delete($zcopy) } catch { } }
    }
}

function Needs-Admin($files) {
    foreach ($f in $files) {
        try { $j = Read-Kv $f.FullName } catch { continue }
        if (-not $j.ContainsKey('vnyan')) { continue }
        $assem = Join-Path $j.vnyan 'Items\Assemblies'
        if (-not (Test-Path -LiteralPath $assem)) { continue }
        $names = @()
        if ($j.ContainsKey('folders')) { $names = ([string]$j.folders).Split('|') }
        foreach ($name in $names) {
            if ($name -eq '' -or -not (Test-SafeName $name)) { continue }
            $t = Join-Path $assem $name
            if (-not (Test-Path -LiteralPath $t)) { $t = $assem }
            if (-not (Test-Writable $t)) { return $true }
        }
    }
    return $false
}

# What the administrator process runs first. It reads this script once, checks the bytes against the
# hash the plugin passed, and runs a copy from a folder it creates itself, closed to everyone but
# Administrators and SYSTEM (the user only gets read and delete, so the result can be collected).
$bootTemplate = @'
$ErrorActionPreference = 'Stop'
$src = '%SRC%'; $want = '%SHA%'; $dir = '%DIR%'; $tmp = '%TMP%'; $user = '%SID%'
$bytes = [IO.File]::ReadAllBytes($src)
$h = ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes))).Replace('-', '').ToLower()
if ($h -ne $want) { exit 3 }
if ([IO.Directory]::Exists($tmp) -or [IO.File]::Exists($tmp)) { exit 4 }
$me = [Security.Principal.WindowsIdentity]::GetCurrent()
$admin = ([Security.Principal.WindowsPrincipal]$me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$sec = New-Object Security.AccessControl.DirectorySecurity
$sec.SetAccessRuleProtection($true, $false)
$inh = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
$none = [Security.AccessControl.PropagationFlags]::None
$allow = [Security.AccessControl.AccessControlType]::Allow
$ids = @('S-1-5-32-544', 'S-1-5-18')
if (-not $admin) { $ids += $me.User.Value }
foreach ($i in $ids) {
    $sid = New-Object Security.Principal.SecurityIdentifier($i)
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid, [Security.AccessControl.FileSystemRights]::FullControl, $inh, $none, $allow)))
}
if ($user -match '^S-1-[0-9-]+$') {
    $sid = New-Object Security.Principal.SecurityIdentifier($user)
    $r = [Security.AccessControl.FileSystemRights]'ReadAndExecute, Delete, DeleteSubdirectoriesAndFiles'
    $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid, $r, $inh, $none, $allow)))
}
[void][IO.Directory]::CreateDirectory($tmp, $sec)
$copy = Join-Path $tmp 'updater.ps1'
[IO.File]::WriteAllBytes($copy, $bytes)
& $copy -Mode Apply -Dir $dir -Elevated -Outbox (Join-Path $tmp 'out') %EXTRA%
exit 0
'@

function Esc([string]$s) { return $s.Replace(""'"", ""''"") }

# Runs the administrator copy and hands back the folder it worked in.
function Invoke-ElevatedRun {
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('vnupd-' + [Guid]::NewGuid().ToString('N'))
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $boot = $bootTemplate.Replace('%SRC%', (Esc $PSCommandPath)).Replace('%SHA%', $selfSha).Replace('%DIR%', (Esc $Dir)).Replace('%TMP%', (Esc $tmp)).Replace('%SID%', $sid)
    # test runs (no administrator rights at all) can point the copy at a local fake of the GitHub API; a real administrator run never gets this
    $extra = ''
    if ($TestElevate -and -not $isAdmin -and $TestApiBase -ne '') { $extra = '-TestApiBase ''' + (Esc $TestApiBase) + '''' }
    $boot = $boot.Replace('%EXTRA%', $extra)
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($boot))
    $exe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $argText = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand ' + $enc
    if ($TestElevate) { $p = Start-Process -FilePath $exe -ArgumentList $argText -Wait -PassThru -WindowStyle Hidden }
    else { $p = Start-Process -FilePath $exe -ArgumentList $argText -Verb RunAs -Wait -PassThru -WindowStyle Hidden }
    return @{ Tmp = $tmp; Exit = $p.ExitCode }
}

# Picks up what the administrator run left in its folder, then closes every job.
function Collect-ElevatedRun($run) {
    $out = Join-Path $run.Tmp 'out'
    $rd = Join-Path $Dir 'results'
    $got = @{}
    try {
        if ([IO.Directory]::Exists($out)) {
            [void][IO.Directory]::CreateDirectory($rd)
            foreach ($rf in @(Get-ChildItem -LiteralPath $out -File -Filter '*.txt' -ErrorAction SilentlyContinue)) {
                if ($rf.Name -notmatch '^[A-Za-z0-9_.-]+\.txt\z' -or $rf.Length -gt 4096) { continue }
                $kv = Read-Kv $rf.FullName
                $got[$rf.Name] = $kv
                [IO.File]::Copy($rf.FullName, (Join-Path $rd $rf.Name), $true)
            }
            $elog = Join-Path $out 'elevated.log'
            if ([IO.File]::Exists($elog)) { [IO.File]::AppendAllText($logFile, [IO.File]::ReadAllText($elog, $utf8), $utf8) }
        }
    } catch { Log ('could not collect the administrator results: ' + $_.Exception.Message) }
    $why = 'the update did not finish'
    if ($run.Exit -eq 3) { $why = 'the update helper changed while it waited. Please run install.bat from the release' }
    foreach ($f in (Get-Jobs)) {
        $j = $null
        try { $j = Read-Kv $f.FullName } catch { }
        $name = ''
        if ($j -ne $null -and $j.ContainsKey('repo')) { $name = ([string]$j.repo).Replace('/', '_') + '.txt' }
        if ($name -ne '' -and $got.ContainsKey($name)) {
            $suffix = 'fail'
            if ($got[$name].status -eq 'ok') { $suffix = 'ok' }
            Move-JobAway $f $suffix
        } else {
            if ($j -ne $null -and $j.ContainsKey('repo')) { Write-Result $j 'fail' $why 0 }
            Move-JobAway $f 'fail'
        }
    }
    try { if ([IO.Directory]::Exists($run.Tmp)) { [IO.Directory]::Delete($run.Tmp, $true) } } catch { Log 'left the administrator work folder in Temp, it can be deleted' }
}

# ---- Apply ----
$mutex = $null
if (-not $Elevated) {
    $got = $false
    try {
        $mutex = New-Object System.Threading.Mutex($false, 'Global\VNyanPluginUpdater')
        try { $got = $mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
    } catch { $got = $false }
    if (-not $got) { Log 'another update helper is already running'; exit 0 }

    Log ('waiting for VNyan (pid ' + $WaitPid + ') to close')
    if ($WaitPid -gt 0) {
        while ($true) {
            $p = Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
            if (-not $p) { break }
            if ($WaitStart -gt 0) {
                try {
                    if ([Math]::Abs($p.StartTime.ToUniversalTime().Ticks - $WaitStart) -gt 30000000) { break }
                } catch { }
            }
            Start-Sleep -Milliseconds 700
        }
        Start-Sleep -Seconds 2
    }
}

try {
    $files = Get-Jobs
    if ($files.Count -eq 0) { Log 'no queued updates'; exit 0 }
    Log ('VNyan closed, ' + $files.Count + ' queued update(s)')
    if (-not $Elevated -and ((Needs-Admin $files) -or ($TestElevate -and -not $isAdmin))) {
        if ($NoElevate) {
            Log 'the plugin folder is write-protected and elevation is switched off'
            foreach ($f in $files) {
                try {
                    $j = Read-Kv $f.FullName
                    Write-Result $j 'fail' 'needs administrator permission' 0
                } catch { }
                Move-JobAway $f 'fail'
            }
            exit 0
        }
        # Do not ask for administrator rights for an update that the administrator run would refuse anyway.
        $keep = @()
        foreach ($f in $files) {
            $j = $null
            try {
                $j = Read-Kv $f.FullName
                [void](Get-ExpectedDigest $j ([IO.Path]::GetFileName([string]$j.zip)))
                $keep += $f
            } catch {
                Log ('not asking for administrator rights for ' + $f.Name + ': ' + $_.Exception.Message)
                if ($j -ne $null -and $j.ContainsKey('repo')) { Write-Result $j 'fail' (Get-Short $_.Exception.Message) 0 }
                Move-JobAway $f 'fail'
            }
        }
        if ($keep.Count -eq 0) { exit 0 }
        Log 'the plugin folder is write-protected, asking for administrator permission'
        $run = $null
        try {
            $run = Invoke-ElevatedRun
            Log ('administrator run finished, exit code ' + $run.Exit)
        } catch {
            Log ('administrator run did not start: ' + $_.Exception.Message)
            foreach ($f in (Get-Jobs)) {
                try { $j = Read-Kv $f.FullName; Write-Result $j 'fail' 'administrator permission was not given' 0 } catch { }
                Move-JobAway $f 'fail'
            }
        }
        if ($run -ne $null) { Collect-ElevatedRun $run }
        exit 0
    }
    foreach ($f in $files) { Process-Job $f }
} finally {
    if ($mutex) { try { $mutex.ReleaseMutex() } catch { } }
}
exit 0
";
    }
    #endregion
}
