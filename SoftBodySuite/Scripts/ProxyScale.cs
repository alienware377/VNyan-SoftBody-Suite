using UnityEngine;

namespace SoftBodySuite
{
    // BakeMesh output already carries the renderer's world scale: it sits in the renderer's
    // position and rotation frame at world size (measured on a scaled avatar root,
    // 2026-11-18). Every proxy is a child of its renderer, so on a scaled avatar the proxy
    // applied that scale a second time and drew the mesh at scale squared.
    //
    // A scaled renderer's proxy keeps its parent and its name but gets the inverse scale as
    // its own localScale, and anything that maps bake data to the world uses position and
    // rotation only. A renderer within Eps of scale 1 on every axis keeps the plain
    // Transform calls, so its numbers stay exactly what they were. A zero or mirrored scale
    // keeps them too: BakeMesh was never measured there.
    //
    // All of that holds only for a renderer Unity really skins: bones, and a mesh with bone
    // weights (see Skins). Without them (a blend-shape-only prop, say) BakeMesh gives
    // plain mesh space with either flag (measured on Unity 2022.3, 2026-11-19), and a proxy
    // at scale 1 already draws that right at any size. BakeScale() is the scale a bake
    // really carries, so an unskinned renderer counts as unscaled everywhere: its proxy
    // keeps scale 1 and its bake goes through the full matrix.
    public static class ProxyScale
    {
        public const float Eps = 1e-4f;
        const float MinScale = 1e-5f;

        public static bool Scaled(Vector3 s)
        {
            if (Mathf.Abs(s.x - 1f) < Eps && Mathf.Abs(s.y - 1f) < Eps && Mathf.Abs(s.z - 1f) < Eps) return false;
            return s.x > MinScale && s.y > MinScale && s.z > MinScale;
        }

        // the localScale a proxy needs under a renderer of world scale s
        public static Vector3 Inverse(Vector3 s)
        {
            if (!Scaled(s)) return Vector3.one;
            return new Vector3(1f / s.x, 1f / s.y, 1f / s.z);
        }

        // Puts the proxy's localScale at Inverse(srcScale). Writes only on a change, so an
        // unscaled renderer's proxy keeps the Vector3.one it was made with. True if it wrote.
        public static bool Sync(Transform proxy, Vector3 srcScale)
        {
            Vector3 want = Inverse(srcScale);
            Vector3 cur = proxy.localScale;
            if (cur.x == want.x && cur.y == want.y && cur.z == want.z) return false;
            // lossyScale moves in its last bits every frame while a parent turns: not a
            // change. Going back to unscaled always writes the exact Vector3.one.
            if (Scaled(srcScale) && Near(cur.x, want.x) && Near(cur.y, want.y) && Near(cur.z, want.z)) return false;
            proxy.localScale = want;
            return true;
        }

        static bool Near(float a, float b)
        {
            return Mathf.Abs(a - b) <= 1e-5f * Mathf.Abs(b);
        }

        // bake vertex to world, for a renderer where Scaled() is true
        public static Matrix4x4 BakeToWorld(Transform t)
        {
            return Matrix4x4.TRS(t.position, t.rotation, Vector3.one);
        }

        // world to bake space, for a renderer where Scaled() is true
        public static Matrix4x4 WorldToBake(Transform t)
        {
            Quaternion iq = Quaternion.Inverse(t.rotation);
            return Matrix4x4.TRS(iq * -t.position, iq, Vector3.one);
        }

        // True when Unity really skins the renderer, so its bake carries the world scale.
        // It does not with no bone weights, with no bindposes, or with fewer bones than
        // bindposes (measured: both bakes come out in mesh space then). Reading bones
        // allocates: keep the answer in a SkinCheck.
        public static bool Skins(SkinnedMeshRenderer smr)
        {
            Mesh m = smr != null ? smr.sharedMesh : null;
            if (m == null || !m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.BlendIndices)) return false;
            int poses = m.bindposeCount;
            Transform[] b = smr.bones;
            return poses > 0 && b != null && b.Length >= poses;
        }

        // The world scale a renderer's bake carries: its lossy scale, except that a scaled
        // renderer Unity does not skin bakes in mesh space and carries none. The skin is only
        // looked at once the scale is off 1, so an unscaled renderer gets lossy straight back.
        public static Vector3 BakeScale(SkinnedMeshRenderer smr, Vector3 lossy, SkinCheck skin)
        {
            return Scaled(lossy) && !skin.Of(smr) ? Vector3.one : lossy;
        }

        // the same for a one-off bake
        public static Vector3 BakeScale(SkinnedMeshRenderer smr, Vector3 lossy)
        {
            return Scaled(lossy) && !Skins(smr) ? Vector3.one : lossy;
        }

        // Once at attach, scaled renderers only: where the proxy draws the bake against the
        // hidden renderer's own world bounds. A wide gap means the bake did not carry the
        // scale the way it was measured to (an own localScale on the renderer, say).
        public static void CheckBounds(string tag, Renderer src, Bounds bake, Transform proxy, SkinCheck skin)
        {
            if (src == null || proxy == null) return;
            Vector3 ls = src.transform.lossyScale;
            if (!Scaled(ls)) return;
            SkinnedMeshRenderer sk = src as SkinnedMeshRenderer;
            if (sk != null && !skin.Of(sk))
            {
                // a bake in mesh space under a proxy at scale 1 is drawn by the renderer's own
                // matrix: nothing to compare (and such a bake's bounds came out empty in a test)
                Debug.Log(tag + " scaled '" + src.name + "' lossyScale=" + ls.ToString("0.###")
                    + " is not skinned: its bake is in mesh space, proxy left at scale 1");
                return;
            }
            Bounds drawn = WorldBounds(proxy.localToWorldMatrix, bake);
            Bounds want = src.bounds;
            Vector3 ds = drawn.size, ws = want.size;
            float span = Mathf.Max(1e-4f, Mathf.Max(ws.x, Mathf.Max(ws.y, ws.z)));
            float gap = (drawn.center - want.center).magnitude;
            float worst = gap / span;
            for (int a = 0; a < 3; a++)
                worst = Mathf.Max(worst, Mathf.Abs(ds[a] - ws[a]) / Mathf.Max(ws[a], span * 0.05f));
            // only skinned bounds follow the mesh; authored ones are often padded far past it
            bool fitted = sk == null || sk.updateWhenOffscreen;
            Debug.Log(tag + " scaled '" + src.name + "' lossyScale=" + ls.ToString("0.###")
                + " proxyScale=" + proxy.localScale.ToString("0.###")
                + " drawnBounds=" + ds.ToString("0.###") + " smrBounds=" + ws.ToString("0.###")
                + " centreGap=" + gap.ToString("0.###") + " m" + (fitted ? "" : " (authored bounds, not compared)"));
            if (worst > 0.2f && fitted)
                Debug.LogWarning(tag + " '" + src.name + "' is drawn " + (worst * 100f).ToString("0")
                    + "% off the hidden renderer's own bounds on this scaled avatar: the mesh may be the wrong size or in the wrong place");

            // a rotated, non-uniformly scaled parent skews the renderer, and one localScale
            // can only approximately undo that
            Matrix4x4 pm = proxy.localToWorldMatrix, tm = BakeToWorld(src.transform);
            float skew = 0f;
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    skew = Mathf.Max(skew, Mathf.Abs(pm[r, c] - tm[r, c]));
            if (skew > 1e-3f)
                Debug.LogWarning(tag + " '" + src.name + "' sits under a skewed scale; the proxy is only approximately undone (off by "
                    + (skew * 100f).ToString("0.0") + "%)");
        }

        static Bounds WorldBounds(Matrix4x4 m, Bounds b)
        {
            Vector3 e = b.extents;
            Vector3 we = new Vector3(
                Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
            return new Bounds(m.MultiplyPoint3x4(b.center), we * 2f);
        }
    }

    // ProxyScale.Skins() for one renderer, kept until the renderer, its mesh, or that mesh's
    // bone weights or bindpose count change. Weight Studio writes weights into the mesh the
    // renderer already has, so the same mesh can start skinning; both are read here without
    // allocating. The bones array cannot be: bones are set when the avatar loads, before
    // anything attaches, and every attach starts with Forget(), so it is read fresh there.
    public sealed class SkinCheck
    {
        SkinnedMeshRenderer smr; Mesh mesh; bool weights; int poses = -1; bool skins;

        public bool Of(SkinnedMeshRenderer r)
        {
            Mesh m = r != null ? r.sharedMesh : null;
            bool w = m != null && m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.BlendIndices);
            int p = m != null ? m.bindposeCount : 0;
            if (!ReferenceEquals(r, smr) || !ReferenceEquals(m, mesh) || w != weights || p != poses)
            { smr = r; mesh = m; weights = w; poses = p; skins = ProxyScale.Skins(r); }
            return skins;
        }

        public void Forget() { smr = null; mesh = null; weights = false; poses = -1; skins = false; }
    }
}
