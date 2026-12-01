using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite
{
    /// <summary>
    /// Lets another plugin take over hand contact. SoftDent presses fingers and palms into the
    /// body in the shader; when the suite's colliders also hold the flesh away from the hands,
    /// there is nothing left for it to press. While a caller keeps renewing Hands(seconds), every
    /// stage leaves the hands out of its colliders (forearms stay). When the calls stop (the
    /// other plugin is off or removed), the hands come back by themselves.
    /// Main thread only: stages read HandsOut while capturing a frame.
    /// </summary>
    public static class Handoff
    {
        static float handsUntil = -1f;

        /// <summary>Leave the hands out for the next <paramref name="seconds"/> (at most 5).</summary>
        public static void Hands(float seconds)
        {
            handsUntil = Time.realtimeSinceStartup + Mathf.Clamp(seconds, 0f, 5f);
        }

        public static bool HandsOut
        {
            get { return handsUntil > 0f && Time.realtimeSinceStartup < handsUntil; }
        }

        static readonly Dictionary<Transform, bool> handBone = new Dictionary<Transform, bool>();

        /// <summary>
        /// A hand, finger or thumb bone, or a wrist bone between the forearm and the hand
        /// (humanoid rig; by name when there is none).
        /// </summary>
        public static bool IsHandBone(Transform t)
        {
            if (t == null) return false;
            bool v;
            if (handBone.TryGetValue(t, out v)) return v;
            v = FindHand(t);
            if (handBone.Count > 4096) handBone.Clear();
            handBone[t] = v;
            return v;
        }

        static bool FindHand(Transform t)
        {
            Animator a = t.GetComponentInParent<Animator>();
            if (a != null && a.isHuman)
            {
                for (int s = 0; s < 2; s++)
                {
                    Transform h = a.GetBoneTransform(s == 0 ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
                    if (h == null) continue;
                    if (t == h || t.IsChildOf(h)) return true;
                    Transform low = a.GetBoneTransform(s == 0 ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
                    if (low != null && t != low && t.IsChildOf(low) && h.IsChildOf(t)) return true;
                }
                return false;
            }
            string n = t.name.ToLowerInvariant();
            return n.Contains("hand") || n.Contains("finger") || n.Contains("thumb") || n.Contains("wrist") || n.Contains("palm");
        }

        static readonly Dictionary<Mesh, bool[]> handVerts = new Dictionary<Mesh, bool[]>();
        static readonly Dictionary<Mesh, SkinnedMeshRenderer> handVertsFor = new Dictionary<Mesh, SkinnedMeshRenderer>();

        /// <summary>Per vertex of the renderer's mesh: its strongest bone is a hand bone. Null if unknown.</summary>
        public static bool[] HandVerts(SkinnedMeshRenderer smr)
        {
            Mesh m = smr != null ? smr.sharedMesh : null;
            if (m == null) return null;
            bool[] v;
            SkinnedMeshRenderer owner;
            if (handVerts.TryGetValue(m, out v) && handVertsFor.TryGetValue(m, out owner) && ReferenceEquals(owner, smr)) return v;
            v = null;
            BoneWeight[] bw = m.boneWeights;
            Transform[] bones = smr.bones;
            if (bw != null && bw.Length == m.vertexCount && bones != null && bones.Length > 0)
            {
                var isHand = new bool[bones.Length];
                for (int i = 0; i < bones.Length; i++) isHand[i] = IsHandBone(bones[i]);
                v = new bool[bw.Length];
                for (int i = 0; i < bw.Length; i++)
                {
                    BoneWeight w = bw[i];
                    int b = w.boneIndex0; float wt = w.weight0;
                    if (w.weight1 > wt) { b = w.boneIndex1; wt = w.weight1; }
                    if (w.weight2 > wt) { b = w.boneIndex2; wt = w.weight2; }
                    if (w.weight3 > wt) { b = w.boneIndex3; }
                    v[i] = b >= 0 && b < isHand.Length && isHand[b];
                }
            }
            if (handVerts.Count > 64) { handVerts.Clear(); handVertsFor.Clear(); }
            handVerts[m] = v;
            handVertsFor[m] = smr;
            return v;
        }
    }
}
