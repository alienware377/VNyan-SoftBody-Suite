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
        // the feed read without boxing: typed getters for its two static ints, its frame array (the
        // field is readonly, so one reference is enough), one reused argument array for Want, and the
        // "waves rolling" texts made once per count. The getters and the array go with feedType.
        Func<int> getFrameAt, getVertVersion;
        float[] feedFrame;
        readonly object[] wantArgs = new object[] { 2f };
        readonly string[] waveRollTexts = new string[8];
        // the wave buffer as last uploaded (as 64-bit words of its bits), so an unchanged re-share skips the upload;
        // waveScratch takes the bits of the array being offered and swaps in when it was uploaded
        long[] waveLast, waveScratch;
        bool waveLastValid;
        float waveUploadAt;     // last real upload: unchanged data is still sent again every 10 s, so a lost GPU buffer heals
        // assemblies loaded so far (counted from the AssemblyLoad event), so a failed scan for the
        // Suite or Material Studio is only repeated once something new has loaded
        int asmLoads, feedMissLoads = -1;
        bool asmWatching;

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
            if (asmWatching) { AppDomain.CurrentDomain.AssemblyLoad -= OnAsmLoad; asmWatching = false; }
            try { Shader.SetGlobalVector(sid_W0, Vector4.zero); } catch { }
            ClearWaveBuffer();
            waveLast = waveScratch = null;
            if (waveDummy != null) { waveDummy.Release(); waveDummy = null; }
        }

        void OnAsmLoad(object sender, AssemblyLoadEventArgs e) { System.Threading.Interlocked.Increment(ref asmLoads); }

        // how many assemblies have loaded since watching began; the first call starts the watch
        int AsmLoads()
        {
            if (!asmWatching) { AppDomain.CurrentDomain.AssemblyLoad += OnAsmLoad; asmWatching = true; }
            return System.Threading.Interlocked.CompareExchange(ref asmLoads, 0, 0);
        }

        bool FindFeed()
        {
            if (feedType != null) return true;
            float now = Time.realtimeSinceStartup;
            if (feedLooked && now < nextFeedLook) return false;
            feedLooked = true;
            nextFeedLook = now + 10f;
            int loads = AsmLoads();
            if (feedMissLoads == loads) return false;   // nothing new has loaded since the last miss
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = a.GetType("SoftBodySuite.ClapWaveFeed", false); } catch { }
                if (t == null) continue;
                BindingFlags bf = BindingFlags.Public | BindingFlags.Static;
                fMesh = t.GetField("mesh", bf); fVert = t.GetField("vert", bf); fVertVersion = t.GetField("vertVersion", bf);
                fFrame = t.GetField("frame", bf); fFrameAt = t.GetField("frameAt", bf);
                mWant = t.GetMethod("Want", bf, null, new[] { typeof(float) }, null);
                if (fMesh != null && fVert != null && fVertVersion != null && fFrame != null && fFrameAt != null && mWant != null)
                {
                    getFrameAt = StaticIntGetter(fFrameAt);
                    getVertVersion = StaticIntGetter(fVertVersion);
                    feedFrame = null;
                    try { if (fFrame.IsInitOnly) feedFrame = fFrame.GetValue(null) as float[]; } catch { feedFrame = null; }
                    feedType = t;
                    feedMissLoads = -1;
                    return true;
                }
            }
            feedMissLoads = loads;
            return false;
        }

        void DropFeed()
        {
            feedType = null;
            getFrameAt = null; getVertVersion = null;
            feedFrame = null;
        }

        // a getter that reads a public static int field without boxing; null when it cannot be built
        // (the caller then reads the field with FieldInfo.GetValue as before)
        static Func<int> StaticIntGetter(FieldInfo fi)
        {
            if (fi == null || !fi.IsStatic || fi.FieldType != typeof(int)) return null;
            try
            {
                var dm = new System.Reflection.Emit.DynamicMethod("sdGet", typeof(int), Type.EmptyTypes, typeof(SoftDentPlugin).Module, true);
                var il = dm.GetILGenerator();
                il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fi);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
                return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
            }
            catch { }
            try
            {
                return System.Linq.Expressions.Expression.Lambda<Func<int>>(System.Linq.Expressions.Expression.Field(null, fi)).Compile();
            }
            catch { }
            return null;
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
                try { mWant.Invoke(null, wantArgs); } catch { DropFeed(); }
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
            int at = on ? (getFrameAt != null ? getFrameAt() : (int)fFrameAt.GetValue(null)) : -1;
            if (!on || at < Time.frameCount - 2)
            {
                Shader.SetGlobalVector(sid_W0, Vector4.zero);
                if (on) waveState = "waiting for a clap (Clap flesh wave in the suite's Wobble)";
                return;
            }
            var mesh = fMesh.GetValue(null) as SkinnedMeshRenderer;
            int version = getVertVersion != null ? getVertVersion() : (int)fVertVersion.GetValue(null);
            if (mesh != waveMesh || version != waveVersionSet)
            {
                var vert = fVert.GetValue(null) as float[];
                UploadWave(mesh, vert);
                waveVersionSet = version;
            }
            var f = feedFrame != null ? feedFrame : (float[])fFrame.GetValue(null);
            Shader.SetGlobalVector(sid_W0, new Vector4(f[0], f[1], f[2], f[3]));
            Shader.SetGlobalVector(sid_W1, new Vector4(f[4], f[5], cfg.clapWave, 0f));
            Shader.SetGlobalVector(sid_W2, new Vector4(f[6], f[7], f[8], 0f));
            Shader.SetGlobalVector(sid_WF, new Vector4(f[9], f[10], f[11], f[12]));
            Shader.SetGlobalVector(sid_WS, new Vector4(f[13], f[14], f[15], f[16]));
            if (f[0] > 0.5f)
            {
                int n = (int)f[0];
                if (n >= 0 && n < waveRollTexts.Length)
                    waveState = waveRollTexts[n] ?? (waveRollTexts[n] = "waves rolling: " + n);
                else
                    waveState = "waves rolling: " + n;
            }
            else waveState = "in step with the suite";
        }

        // the per-vertex distances and weights onto the region's mesh and the proxies drawing it
        void UploadWave(SkinnedMeshRenderer mesh, float[] vert)
        {
            if (mesh == null || vert == null || vert.Length < 2) { ClearWaveBuffer(); return; }
            int nv = vert.Length / 2;
            // the Suite re-shares the same array twice a second: upload only when its bits changed
            int len = vert.Length;
            int words = (len + 1) / 2;
            if (waveScratch == null || waveScratch.Length != words) waveScratch = new long[words];
            if (waveLast == null || waveLast.Length != words) { waveLast = new long[words]; waveLastValid = false; }
            waveScratch[words - 1] = 0;
            Buffer.BlockCopy(vert, 0, waveScratch, 0, len * 4);
            bool same = waveLastValid && Time.realtimeSinceStartup - waveUploadAt < 10f && mesh == waveMesh && waveBuf != null && waveBuf.count == nv
                && waveLast != null && waveLast.Length == words && SameBits(waveLast, waveScratch);
            if (!same)
            {
                if (waveBuf == null || waveBuf.count != nv)
                {
                    ClearWaveBuffer();
                    waveBuf = new ComputeBuffer(nv, 8);
                }
                waveLastValid = false;
                waveBuf.SetData(vert);
                waveUploadAt = Time.realtimeSinceStartup;
                long[] t = waveLast; waveLast = waveScratch; waveScratch = t;
                waveLastValid = true;
            }
            if (mesh != waveMesh && waveMesh != null) SetWaveOn(waveMesh, null, 0);
            waveMesh = mesh;
            SetWaveOn(mesh, waveBuf, nv);
        }

        static bool SameBits(long[] a, long[] b)
        {
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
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
            waveLastValid = false;
            if (waveBuf != null) { waveBuf.Release(); waveBuf = null; }
        }
    }
}
