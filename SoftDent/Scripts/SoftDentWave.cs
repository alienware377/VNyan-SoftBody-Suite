using System;
using System.Reflection;
using UnityEngine;

namespace SoftDent
{
    // The Soft Body Suite's clap flesh wave, drawn again by the dent shader at the same moment and
    // the same place, with its own lighting. The suite shares it in SoftBodySuite.ClapWaveFeed
    // (found by reflection): per vertex how far each point is from where the wave starts, and per
    // frame where the fronts are. The shader numbers are set just before each camera draws, after
    // the suite has run, so both waves come from the same step.
    public partial class SoftDentPlugin
    {
        Type feedType;
        bool feedLooked;
        float nextFeedLook, nextWant;
        FieldInfo fMesh, fVert, fVertVersion, fFrame, fFrameAt;
        MethodInfo mWant;
        int waveVersionSet = -1, waveFrameSet = -1, waveMats;
        ComputeBuffer waveBuf, waveDummy;
        SkinnedMeshRenderer waveMesh;
        int sid_W0, sid_W1, sid_W2, sid_WF, sid_WS, sid_Wave, sid_WaveCount;
        string waveState = "";
        bool waveHooked;

        void WaveStart()
        {
            sid_W0 = Shader.PropertyToID("_SoftDentW0");
            sid_W1 = Shader.PropertyToID("_SoftDentW1");
            sid_W2 = Shader.PropertyToID("_SoftDentW2");
            sid_WF = Shader.PropertyToID("_SoftDentWF");
            sid_WS = Shader.PropertyToID("_SoftDentWS");
            sid_Wave = Shader.PropertyToID("_SoftDentWave");
            sid_WaveCount = Shader.PropertyToID("_SoftDentWaveCount");
            waveDummy = new ComputeBuffer(1, 8);
            waveDummy.SetData(new float[2] { -1f, 0f });
            Shader.SetGlobalBuffer(sid_Wave, waveDummy);
            Shader.SetGlobalFloat(sid_WaveCount, 0f);
            Shader.SetGlobalVector(sid_W0, Vector4.zero);
            Camera.onPreCull += WavePreCull;
            waveHooked = true;
        }

        void WaveStop()
        {
            if (waveHooked) { Camera.onPreCull -= WavePreCull; waveHooked = false; }
            try { Shader.SetGlobalVector(sid_W0, Vector4.zero); } catch { }
            ClearWaveBuffer();
            if (waveDummy != null) { waveDummy.Release(); waveDummy = null; }
        }

        bool FindFeed()
        {
            if (feedType != null) return true;
            float now = Time.realtimeSinceStartup;
            if (feedLooked && now < nextFeedLook) return false;
            feedLooked = true;
            nextFeedLook = now + 10f;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = a.GetType("SoftBodySuite.ClapWaveFeed", false); } catch { }
                if (t == null) continue;
                BindingFlags bf = BindingFlags.Public | BindingFlags.Static;
                fMesh = t.GetField("mesh", bf); fVert = t.GetField("vert", bf); fVertVersion = t.GetField("vertVersion", bf);
                fFrame = t.GetField("frame", bf); fFrameAt = t.GetField("frameAt", bf);
                mWant = t.GetMethod("Want", bf, null, new[] { typeof(float) }, null);
                if (fMesh != null && fVert != null && fVertVersion != null && fFrame != null && fFrameAt != null && mWant != null) { feedType = t; return true; }
            }
            return false;
        }

        /// <summary>From the coroutine: keep the suite sharing its wave while it can be drawn.</summary>
        void WaveTick()
        {
            bool want = cfg.enabled && cfg.clapWave > 0f && avatar != null && waveMats > 0;
            if (!want) { waveState = cfg.clapWave > 0f ? "" : "off"; return; }
            if (!FindFeed()) { waveState = "needs the Soft Body Suite"; return; }
            float now = Time.realtimeSinceStartup;
            if (now >= nextWant)
            {
                nextWant = now + 0.5f;
                try { mWant.Invoke(null, new object[] { 2f }); } catch { feedType = null; }
            }
        }

        // just before a camera draws: the suite has run for this frame by now
        void WavePreCull(Camera cam)
        {
            if (waveFrameSet == Time.frameCount) return;
            waveFrameSet = Time.frameCount;
            try { SetWaveGlobals(); }
            catch (Exception e) { if (!loggedErrEnd) { loggedErrEnd = true; Debug.Log(Tag + "wave error: " + e.Message); } }
        }

        void SetWaveGlobals()
        {
            bool on = cfg.enabled && cfg.clapWave > 0f && feedType != null && avatar != null && waveMats > 0;
            int at = on ? (int)fFrameAt.GetValue(null) : -1;
            if (!on || at < Time.frameCount - 2)
            {
                Shader.SetGlobalVector(sid_W0, Vector4.zero);
                if (on) waveState = "waiting for a clap (Clap flesh wave in the suite's Wobble)";
                return;
            }
            var mesh = fMesh.GetValue(null) as SkinnedMeshRenderer;
            int version = (int)fVertVersion.GetValue(null);
            if (mesh != waveMesh || version != waveVersionSet)
            {
                var vert = fVert.GetValue(null) as float[];
                UploadWave(mesh, vert);
                waveVersionSet = version;
            }
            var f = (float[])fFrame.GetValue(null);
            Shader.SetGlobalVector(sid_W0, new Vector4(f[0], f[1], f[2], f[3]));
            Shader.SetGlobalVector(sid_W1, new Vector4(f[4], f[5], cfg.clapWave, 0f));
            Shader.SetGlobalVector(sid_W2, new Vector4(f[6], f[7], f[8], 0f));
            Shader.SetGlobalVector(sid_WF, new Vector4(f[9], f[10], f[11], f[12]));
            Shader.SetGlobalVector(sid_WS, new Vector4(f[13], f[14], f[15], f[16]));
            waveState = f[0] > 0.5f ? "waves rolling: " + (int)f[0] : "in step with the suite";
        }

        // the per-vertex distances and weights onto the region's mesh and the proxies drawing it
        void UploadWave(SkinnedMeshRenderer mesh, float[] vert)
        {
            if (mesh == null || vert == null || vert.Length < 2) { ClearWaveBuffer(); return; }
            int nv = vert.Length / 2;
            if (waveBuf == null || waveBuf.count != nv)
            {
                ClearWaveBuffer();
                waveBuf = new ComputeBuffer(nv, 8);
            }
            waveBuf.SetData(vert);
            if (mesh != waveMesh && waveMesh != null) SetWaveOn(waveMesh, null, 0);
            waveMesh = mesh;
            SetWaveOn(mesh, waveBuf, nv);
        }

        void SetWaveOn(SkinnedMeshRenderer smr, ComputeBuffer buf, int count)
        {
            if (smr == null) return;
            if (mpb == null) mpb = new MaterialPropertyBlock();
            Apply(smr, buf, count);
            foreach (MeshFilter mf in smr.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh == null || mf.sharedMesh.vertexCount != (smr.sharedMesh != null ? smr.sharedMesh.vertexCount : -1)) continue;
                Renderer r = mf.GetComponent<MeshRenderer>();
                if (r != null) Apply(r, buf, count);
            }
        }

        void Apply(Renderer r, ComputeBuffer buf, int count)
        {
            r.GetPropertyBlock(mpb);
            mpb.SetBuffer(sid_Wave, buf != null ? buf : waveDummy);
            mpb.SetFloat(sid_WaveCount, count);
            r.SetPropertyBlock(mpb);
        }

        void ClearWaveBuffer()
        {
            try { if (waveMesh != null && waveDummy != null) SetWaveOn(waveMesh, null, 0); } catch { }
            waveMesh = null;
            waveVersionSet = -1;
            if (waveBuf != null) { waveBuf.Release(); waveBuf = null; }
        }
    }
}
