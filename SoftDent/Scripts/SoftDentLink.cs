using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace SoftDent
{
    // Talking to the rest of the avatar: which materials carry the dent, and asking the Soft
    // Body Suite to leave the hands out of its colliders. No hard dependency either way: the
    // Suite is found by reflection, and without it nothing happens.
    public partial class SoftDentPlugin
    {
        int hookMats, poiyomiMats, fastMats;
        bool hookShown;         // a dent material is on something visible
        string bodySkin = "";   // Poiyomi materials on the main body mesh that have no dent yet
        int msState = -1;       // Material Studio: -1 not looked yet, 0 not installed, 1 too old, 2 has "Soft dent"
        int msVer = -1;         // its VERSION as major*1000000 + minor*1000 + patch, -1 when unknown
        string msVerText = "";  // the same as "v1.2.2", empty when unknown
        readonly HashSet<int> msLogged = new HashSet<int>();
        int msScanLoads;
        bool nudgeOnBind;       // just switched on: say so if nothing can dent

        partial void DevAdjustHooks(ref int hooks);

        // Soft Body Suite: SoftBodySuite.Handoff.Hands(float seconds)
        MethodInfo suiteHands;
        readonly object[] handArgs = new object[] { 2f };
        bool suiteLooked;
        float nextSuiteLook, nextBeat;
        int suiteMissLoads = -1;
        string handoffState = "";

        // Shader property ids and the lists the scans reuse (nothing is allocated per scan). The
        // ids are looked up on first use, not in a field initialiser. Property lookups are never
        // kept between scans: Material Studio swaps shaders on the same Material object.
        static int idDentAmount = -1, idDentVersion, idOptimizer;
        readonly List<Renderer> scanRends = new List<Renderer>();
        readonly List<Material> scanMats = new List<Material>();
        readonly List<Material> hookMatBuf = new List<Material>();   // HasHook only, so it never clobbers scanMats
        readonly HashSet<Material> scanSeen = new HashSet<Material>();
        readonly List<string> scanNames = new List<string>();

        static void EnsureShaderIds()
        {
            if (idDentAmount >= 0) return;
            idDentVersion = Shader.PropertyToID("_SoftDentVersion");
            idOptimizer = Shader.PropertyToID("_ShaderOptimizerEnabled");
            idDentAmount = Shader.PropertyToID("_SoftDentAmount");
        }

        /// <summary>Counts the materials on the avatar that carry the dent hook (from Material Studio's "Soft dent" tick).</summary>
        void CountHooks()
        {
            hookMats = 0;
            hookShown = false;
            poiyomiMats = 0;
            waveMats = 0;
            fastMats = 0;
            if (avatar == null) return;
            EnsureShaderIds();
            scanSeen.Clear();
            avatar.GetComponentsInChildren(true, scanRends);

            // the biggest visible skinned mesh is picked in the same walk (first one wins a tie)
            SkinnedMeshRenderer body = null;
            int best = -1;
            for (int i = 0; i < scanRends.Count; i++)
            {
                Renderer r = scanRends[i];
                SkinnedMeshRenderer smr = r as SkinnedMeshRenderer;
                if (smr != null && Usable(smr) && smr.sharedMesh != null && smr.sharedMesh.vertexCount > best) { best = smr.sharedMesh.vertexCount; body = smr; }
                bool visible = !hookShown && r.enabled && r.gameObject.activeInHierarchy;
                r.GetSharedMaterials(scanMats);
                for (int k = 0; k < scanMats.Count; k++)
                {
                    Material m = scanMats[k];
                    if (m == null || m.shader == null) continue;
                    if (!scanSeen.Add(m))
                    {
                        if (visible && !hookShown && m.HasProperty(idDentAmount)) hookShown = true;
                        continue;
                    }
                    if (m.HasProperty(idDentAmount))
                    {
                        if (visible) hookShown = true;
                        hookMats++;
                        float ver = m.HasProperty(idDentVersion) ? m.GetFloat(idDentVersion) : 0f;
                        if (ver >= 2f) waveMats++;
                        // the faster dent: the shader's own version, since a material re-locked from an
                        // older dent keeps its saved number
                        int vi = m.shader.FindPropertyIndex("_SoftDentVersion");
                        float sv = vi >= 0 ? m.shader.GetPropertyDefaultFloatValue(vi) : 0f;
                        if ((sv >= 0.5f ? sv : ver) >= 3f) fastMats++;
                    }
                    else if (IsPoiyomi(m)) poiyomiMats++;
                }
            }
            scanRends.Clear();
            scanSeen.Clear();
            DevAdjustHooks(ref hookMats);

            // the skin to tick: Poiyomi without the dent on the biggest visible skinned mesh.
            // Only shown when no material has the dent, so only built then.
            if (hookMats > 0 || body == null) { bodySkin = ""; scanMats.Clear(); return; }
            scanNames.Clear();
            body.GetSharedMaterials(scanMats);
            for (int k = 0; k < scanMats.Count; k++)
            {
                Material m = scanMats[k];
                if (m == null || m.shader == null || m.HasProperty(idDentAmount) || !IsPoiyomi(m)) continue;
                string n = m.name;
                if (!scanNames.Contains(n)) scanNames.Add(n);
            }
            scanMats.Clear();
            if (scanNames.Count > 3) scanNames.RemoveRange(3, scanNames.Count - 3);
            if (scanNames.Count == 0) { bodySkin = ""; return; }
            string joined = "\"" + scanNames[0] + "\"";
            for (int k = 1; k < scanNames.Count; k++) joined += ", \"" + scanNames[k] + "\"";
            bodySkin = joined + " on " + body.name;
            scanNames.Clear();
        }

        static bool IsPoiyomi(Material m)
        {
            return m.HasProperty(idOptimizer) || m.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        const int Ver122 = 1002002;   // Material Studio v1.2.2: faster dent, "Lock again"
        const int Ver120 = 1002000;   // Material Studio v1.2.0: first "Soft dent" tick

        /// <summary>Reads "v1.2.2" (anything after the third number is ignored). -1 when it is not a version.</summary>
        static int ParseVer(string s, out string text)
        {
            text = "";
            if (string.IsNullOrEmpty(s)) return -1;
            s = s.Trim();
            if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s.Substring(1);
            int[] p = new int[3];
            int pi = 0, cur = -1;
            for (int i = 0; i <= s.Length && pi < 3; i++)
            {
                char c = i < s.Length ? s[i] : '.';
                if (c >= '0' && c <= '9')
                {
                    cur = (cur < 0 ? 0 : cur) * 10 + (c - '0');
                    if (cur > 999) return -1;
                    continue;
                }
                if (cur < 0) break;
                p[pi++] = cur;
                cur = -1;
                if (c != '.') break;
            }
            if (pi < 2) return -1;
            text = "v" + p[0] + "." + p[1] + "." + p[2];
            return p[0] * 1000000 + p[1] * 1000 + p[2];
        }

        static string ReadVersion(Type t)
        {
            try
            {
                FieldInfo f = t.GetField("VERSION", BindingFlags.Public | BindingFlags.Static);
                if (f == null) return null;
                return (f.IsLiteral ? f.GetRawConstantValue() : f.GetValue(null)) as string;
            }
            catch { return null; }
        }

        /// <summary>Whether Material Studio is installed, and new enough to have the "Soft dent" tick. Its version is read in the same look (msVer). Looks again whenever a new assembly has loaded, so a late load is never missed.</summary>
        int MaterialStudioState()
        {
            if (msState == 2) return msState;
            int loads = AsmLoads();
            if (msState >= 0 && loads == msScanLoads) return msState;   // nothing new has loaded
            msScanLoads = loads;
            msState = 0;
            msVer = -1;
            msVerText = "";
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = a.GetType("MaterialStudio.MaterialStudioPlugin", false); } catch { }
                if (t == null) continue;
                string vt;
                msVer = ParseVer(ReadVersion(t), out vt);
                msVerText = msVer >= 0 ? vt : "";
                bool tick = false;
                try { tick = t.GetMethod("SetSoftDent", BindingFlags.NonPublic | BindingFlags.Instance) != null; } catch { }
                msState = tick || msVer >= Ver120 ? 2 : 1;
                break;
            }
            return msState;
        }

        /// <summary>0 not installed, 1 too old for the dent, 2 v1.2.0 or v1.2.1, 3 has the dent but the version is unknown, 4 v1.2.2 or newer.</summary>
        int MsKind()
        {
            int st = MaterialStudioState();
            if (st < 2) return st < 0 ? 0 : st;
            if (msVer < 0) return 3;
            return msVer >= Ver122 ? 4 : 2;
        }

        string MsHave() { return msVerText.Length > 0 ? " (" + msVerText + ")" : ""; }

        /// <summary>What to do when nothing on the avatar has the dent yet.</summary>
        string NoDentHint()
        {
            switch (MsKind())
            {
                case 0: return "Nothing can dent yet. Soft Dent needs Material Studio (v1.2.2 or newer) to add the dent to your skin materials.";
                case 1: return "Nothing can dent yet. Your Material Studio" + MsHave() + " is too old. Update it to v1.2.2 or newer, then tick \"Soft dent\" on the skin.";
                default:
                    return "Nothing can dent yet. In Material Studio, pick " + (bodySkin.Length > 0 ? bodySkin : "the skin") +
                           " (and the clothes over it) and tick \"Soft dent\".";
            }
        }

        /// <summary>The line about dent materials made by an older Material Studio. noWave: they have no clap wave; otherwise they only have the slower dent. Plain text.</summary>
        string OlderNote(bool noWave)
        {
            int kind = MsKind();
            if (noWave)
            {
                string n = (hookMats - waveMats) + " dent material(s) are from an older Material Studio";
                switch (kind)
                {
                    case 0: return n + ", and Material Studio is not installed. Install v1.2.2 or newer, then use Lock again next to Soft dent to get the clap wave.";
                    case 1: return n + ", and yours" + MsHave() + " is too old. Update it to v1.2.2 or newer, then use Lock again next to Soft dent to get the clap wave.";
                    case 4: return n + ": use Lock again next to Soft dent there to get the clap wave.";
                    default: return n + ": untick and tick \"Soft dent\" there to get the clap wave.";
                }
            }
            string s = (waveMats - fastMats) + " dent material(s) have the older, slower dent. It works";
            switch (kind)
            {
                case 0: return s + ". Install Material Studio v1.2.2 or newer, then use Lock again next to Soft dent to make it faster.";
                case 1:
                case 2: return s + ". Update Material Studio" + MsHave() + " to v1.2.2 or newer, then use Lock again next to Soft dent to make it faster.";
                case 4: return s + ". Use Lock again next to Soft dent in Material Studio to make it faster.";
                default: return s + "; Material Studio v1.2.2 or newer makes it faster with Lock again next to Soft dent.";
            }
        }

        // Once per situation, in the log: dent materials that can only be fixed with a Material
        // Studio that is missing or too old. Waits for the same few seconds as NudgeTick, because
        // plugins load in any order.
        void MsLogTick()
        {
            if (avatar == null || anim == null || Time.unscaledTime < boundAt + 6f || hookMats <= waveMats) return;
            int kind = MsKind();
            if (kind > 1 || !msLogged.Add(kind)) return;
            Debug.Log(Tag + OlderNote(true));
        }

        // After switching on (or starting on): say it if nothing can dent. Waits a few seconds
        // after binding, because Material Studio puts its materials back on after the load.
        void NudgeTick()
        {
            if (!nudgeOnBind || avatar == null || anim == null || Time.unscaledTime < boundAt + 6f) return;
            nudgeOnBind = false;
            if (hookMats > 0) return;
            SetStatus("Nothing can dent yet: see the yellow note at the top.");
            Debug.Log(Tag + NoDentHint());
        }

        /// <summary>Every half second: ask the Suite to leave the hands out for the next two seconds.</summary>
        void HandoffTick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextBeat) return;
            nextBeat = now + 0.5f;
            // only when the hands can really dent something, or they would neither push nor dent
            bool want = cfg.enabled && cfg.handsOn && cfg.handoff && avatar != null && anim != null && rigs.Count > 0 && hookMats > 0 && hookShown;
            if (!want) { handoffState = cfg.handoff ? "" : "off"; return; }
            if (suiteHands == null && (!suiteLooked || now >= nextSuiteLook))
            {
                suiteLooked = true;
                nextSuiteLook = now + 10f;
                int loads = AsmLoads();
                if (suiteMissLoads != loads)
                {
                    suiteHands = FindSuiteHands();
                    suiteMissLoads = suiteHands == null ? loads : -1;
                }
            }
            if (suiteHands == null) { handoffState = "not running"; return; }
            try
            {
                suiteHands.Invoke(null, handArgs);
                handoffState = "hands let through";
            }
            catch (Exception e)
            {
                suiteHands = null;
                handoffState = "failed (" + e.GetType().Name + ")";
            }
        }

        static MethodInfo FindSuiteHands()
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = a.GetType("SoftBodySuite.Handoff", false); } catch { }
                if (t == null) continue;
                MethodInfo mi = t.GetMethod("Hands", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(float) }, null);
                if (mi != null) return mi;
            }
            return null;
        }

        /// <summary>The status block at the top of the window.</summary>
        string InfoText()
        {
            var sb = new StringBuilder();
            if (avatar == null) { sb.Append("No avatar loaded yet."); return sb.ToString(); }
            sb.Append("Avatar: ").Append(avatar.name).Append(cfg.enabled ? "" : "   (Soft Dent is off)").Append('\n');
            if (hookMats == 0)
                sb.Append("<color=#FFC75A>").Append(NoDentHint()).Append("</color>\n");
            else
                sb.Append("Materials with the dent: ").Append(hookMats)
                  .Append(poiyomiMats > 0 ? "   (" + poiyomiMats + " other Poiyomi without it)" : "").Append('\n');
            MeasureSync();   // reads the press depth
            int caps = 0;
            float deep = 0f;
            foreach (HandRig h in rigs) { caps += h.count; deep = Mathf.Max(deep, h.pen); }
            if (!cfg.handsOn) sb.Append("Hands: off\n");
            else if (rigs.Count == 0) sb.Append("Hands: none found (needs a humanoid rig with finger bones)\n");
            else sb.Append("Hands: ").Append(rigs.Count).Append(" hand(s), ").Append(caps).Append(" finger and palm shapes; pressing in ")
                   .Append((deep * 1000f).ToString("0.0")).Append(" mm now\n");
            string hs = handoffState;
            if (hs.Length == 0) hs = cfg.handoff ? "waiting" : "off";
            sb.Append("Soft Body Suite: ").Append(hs).Append('\n');
            if (hookMats > waveMats)
                sb.Append("<color=#FFC75A>").Append(OlderNote(true)).Append("</color>\n");
            else if (waveMats > fastMats)
                sb.Append(OlderNote(false)).Append('\n');
            string ws = waveState;
            if (ws.Length == 0) ws = cfg.clapWave > 0f ? "waiting" : "off";
            sb.Append("Clap wave: ").Append(ws);
            return sb.ToString();
        }
    }
}
