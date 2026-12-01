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
        int hookMats, poiyomiMats;
        bool hookShown;         // a dent material is on something visible
        string bodySkin = "";   // Poiyomi materials on the main body mesh that have no dent yet
        int msState = -1;       // Material Studio: -1 not looked yet, 0 not installed, 1 too old, 2 has "Soft dent"
        float nextMsLook;
        bool nudgeOnBind;       // just switched on: say so if nothing can dent

        partial void DevAdjustHooks(ref int hooks);

        // Soft Body Suite: SoftBodySuite.Handoff.Hands(float seconds)
        MethodInfo suiteHands;
        bool suiteLooked;
        float nextSuiteLook, nextBeat;
        string handoffState = "";

        /// <summary>Counts the materials on the avatar that carry the dent hook (from Material Studio's "Soft dent" tick).</summary>
        void CountHooks()
        {
            hookMats = 0;
            hookShown = false;
            poiyomiMats = 0;
            waveMats = 0;
            if (avatar == null) return;
            var seen = new HashSet<Material>();
            foreach (Renderer r in avatar.GetComponentsInChildren<Renderer>(true))
                foreach (Material m in r.sharedMaterials)
                {
                    if (m == null || m.shader == null) continue;
                    if (!hookShown && r.enabled && r.gameObject.activeInHierarchy && m.HasProperty("_SoftDentAmount")) hookShown = true;
                    if (!seen.Add(m)) continue;
                    if (m.HasProperty("_SoftDentAmount"))
                    {
                        hookMats++;
                        if (m.HasProperty("_SoftDentVersion") && m.GetFloat("_SoftDentVersion") >= 2f) waveMats++;
                    }
                    else if (IsPoiyomi(m)) poiyomiMats++;
                }
            DevAdjustHooks(ref hookMats);

            // the skin to tick: Poiyomi without the dent on the biggest visible skinned mesh
            SkinnedMeshRenderer body = null;
            int best = -1;
            foreach (SkinnedMeshRenderer smr in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (Usable(smr) && smr.sharedMesh != null && smr.sharedMesh.vertexCount > best) { best = smr.sharedMesh.vertexCount; body = smr; }
            var names = new List<string>();
            if (body != null)
                foreach (Material m in body.sharedMaterials)
                    if (m != null && m.shader != null && !m.HasProperty("_SoftDentAmount") && IsPoiyomi(m) && !names.Contains(m.name)) names.Add(m.name);
            if (names.Count > 3) names.RemoveRange(3, names.Count - 3);
            bodySkin = names.Count > 0 ? "\"" + string.Join("\", \"", names.ToArray()) + "\" on " + body.name : "";
        }

        static bool IsPoiyomi(Material m)
        {
            return m.HasProperty("_ShaderOptimizerEnabled") || m.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Whether Material Studio is installed, and new enough to have the "Soft dent" tick.</summary>
        int MaterialStudioState()
        {
            float now = Time.realtimeSinceStartup;
            if (msState == 2 || (msState >= 0 && now < nextMsLook)) return msState;
            nextMsLook = now + 10f;
            msState = 0;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = a.GetType("MaterialStudio.MaterialStudioPlugin", false); } catch { }
                if (t == null) continue;
                msState = t.GetMethod("SetSoftDent", BindingFlags.NonPublic | BindingFlags.Instance) != null ? 2 : 1;
                break;
            }
            return msState;
        }

        /// <summary>What to do when nothing on the avatar has the dent yet.</summary>
        string NoDentHint()
        {
            switch (MaterialStudioState())
            {
                case 0: return "Nothing can dent yet. Soft Dent needs Material Studio (v1.2.0 or newer) to add the dent to your skin materials.";
                case 1: return "Nothing can dent yet. Update Material Studio to v1.2.0 or newer, then tick \"Soft dent\" on the skin.";
                default:
                    return "Nothing can dent yet. In Material Studio, pick " + (bodySkin.Length > 0 ? bodySkin : "the skin") +
                           " (and the clothes over it) and tick \"Soft dent\".";
            }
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
                suiteHands = FindSuiteHands();
            }
            if (suiteHands == null) { handoffState = "not running"; return; }
            try
            {
                suiteHands.Invoke(null, new object[] { 2f });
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
                sb.Append("<color=#FFC75A>").Append(hookMats - waveMats).Append(" dent material(s) are from an older Material Studio: untick and tick \"Soft dent\" there to get the clap wave.</color>\n");
            string ws = waveState;
            if (ws.Length == 0) ws = cfg.clapWave > 0f ? "waiting" : "off";
            sb.Append("Clap wave: ").Append(ws);
            return sb.ToString();
        }
    }
}
