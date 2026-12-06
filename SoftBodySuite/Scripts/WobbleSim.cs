using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Wobble
{
    // this stage keeps its own tuned numbers; the paint is shared
    using SquishRegion = SoftBodySuite.WobbleRegion;

    // A whole skinned mesh used as a collider: baked vertices -> spatial-hashed point cloud.
    public class MeshColliderCloud
    {
        public List<Vector3> pts = new List<Vector3>();
        public float radius = 0.015f;
        Dictionary<long, List<int>> hash = new Dictionary<long, List<int>>();
        float cell;

        public void Build(float rad)
        {
            radius = Mathf.Max(0.004f, rad);
            cell = radius * 2f;
            hash.Clear();
            for (int i = 0; i < pts.Count; i++)
            {
                long k = Key(Mathf.FloorToInt(pts[i].x / cell), Mathf.FloorToInt(pts[i].y / cell), Mathf.FloorToInt(pts[i].z / cell));
                List<int> lst; if (!hash.TryGetValue(k, out lst)) { lst = new List<int>(); hash[k] = lst; }
                lst.Add(i);
            }
        }

        // EXACT deepest push-out in metres (projects p onto the cloud surface)
        public bool TryPush(Vector3 p, out Vector3 push)
        {
            Vector3 pn;
            if (!TryPushNorm(p, out pn)) { push = Vector3.zero; return false; }
            push = pn * radius;
            return true;
        }

        // deepest push-out for p, NORMALISED 0..1 by radius (dir * pen/radius)
        public bool TryPushNorm(Vector3 p, out Vector3 pushNorm)
        {
            pushNorm = Vector3.zero;
            if (pts.Count == 0) return false;
            int cx = Mathf.FloorToInt(p.x / cell), cy = Mathf.FloorToInt(p.y / cell), cz = Mathf.FloorToInt(p.z / cell);
            float best = 0f; Vector3 bestDir = Vector3.zero;
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                List<int> lst; if (!hash.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out lst)) continue;
                for (int j = 0; j < lst.Count; j++)
                {
                    Vector3 d = p - pts[lst[j]];
                    float dist = d.magnitude;
                    if (dist < radius && dist > 1e-6f)
                    {
                        float f = 1f - dist / radius;
                        if (f > best) { best = f; bestDir = d / dist; }
                    }
                }
            }
            if (best <= 0f) return false;
            pushNorm = bestDir * best;
            return true;
        }

        static long Key(int x, int y, int z)
        {
            return ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
        }
    }

    // Per-region soft-body solver on WELDED position nodes (duplicate vertices along UV
    // seams move as one: simulating them independently tears the surface).
    //
    // Two-part update each frame:
    //   StepDynamics (substepped): springs, inertia, gravity, waves, oscillators.
    //   FieldAndWrite (once):      smooth collision field + cohesion + final output.
    public class SquishSim
    {
        public SquishRegion cfg;

        public int[] idx;            // representative mesh vertex per node
        public float[] w;            // node paint weight
        int[][] members;             // all duplicates per node
        int n;
        // the proxy needs every vertex a region can write, to keep its passes to those
        public int[][] Members { get { return members; } }

        Vector3[] offset, vel, prevTarget;
        bool primed;
        bool jiggleWasIdle;
        float[] swayF; float swayFT, swayArm;
        Vector3[] jelloPrev; bool jelloPrevOk;
        Vector3 jelloPrevV, ropePos, ropeVel;
        Vector3[] ropePrev; bool ropePrevOk;
        int[][] nbr;
        float simT;

        // collision: separate smooth non-accumulating layer (UNITLESS field 0..~1,
        // scaled to metres only at output, so dent depth is independent of collider
        // radius AND of the jiggle maxOffset clamp)
        Vector3[] colCur, colTarget;
        Vector3[] colBase;           // per-node adaptive baseline (pose/breathing absorbed)
        float prevPushMag;

        float[] clothH, clothV;
        bool clothDirty;             // clothH may hold ripple heights (cleared once the ripple goes off)
        Vector3 jelloPos, jelloVel;
        float[] jelloF;
        Vector3 jelloC0; float jelloRMax; float jelloFT;   // jell-o randomizer (wandering centre)
        Vector3 swayPos, swayVel;
        float twist, twistVel;
        struct Wave { public Vector3 pos; public float t; public float amp; }
        readonly List<Wave> waves = new List<Wave>();
        float waveCooldown;

        // carried from dynamics to output
        Vector3 lastLocalDown, lastCentroid, lastCentroidVel;

        // coarse RBF clusters for collision smoothing: the contact field is projected onto
        // ~dozens of control points spread over the region and interpolated back, giving
        // big smooth blobby dents REGARDLESS of mesh density (graph diffusion smoothed only
        // a few millimetres on dense meshes, which read as facet-level "jello destruction").
        int K;
        Vector3[] clusterC;
        int[][] ncIdx; float[][] ncW;         // per-node: up to 4 clusters + weights
        int[][] cNbr; float[][] cNbrW;        // cluster-to-cluster smoothing weights
        Vector3[] cAcc, cVec; float[] cWsum;

        public Transform refBone;
        public Quaternion refRest;
        public bool refCaptured;

        public Vector3 boundCenter;
        public float boundRadius;
        public bool wasOn;   // the proxy re-seeds a region that was switched off and back on
        // lines for the log, written while stepping (maybe on the worker) and printed by the
        // proxy on the main thread
        public string pendingLog;
        void Say(string m) { pendingLog = pendingLog == null ? m : pendingLog + "\n" + m; }
        // pass 2 self-check of the spring loop: asked for by the proxy on the main thread, run
        // on the next step that moves the springs, its line printed by the proxy
        public bool p2Due;
        public string p2Log;
        public static int p2SpringChecks;
        // pass 3 self-checks (jell-o falloff, sway hinge, centroid): made due by the proxy once
        // in 600 frames, each run on the next step that does the work it checks, its line
        // printed by the proxy with pendingLog
        bool p3JelloDue, p3SwayDue, p3CenDue;
        static int p3JelloChecks, p3SwayChecks, p3CenChecks;
        public void P3Due()
        {
            if (p3JelloChecks < 8) p3JelloDue = true;
            if (p3SwayChecks < 8) p3SwayDue = true;
            if (p3CenChecks < 8) p3CenDue = true;
        }
        // lastCentroid is the mean of exactly what prevTarget holds (set by a step that ran to
        // the end, cleared at the start of every step)
        bool prevCenOk;

        public Transform[] colTr;
        public SquishCollider[] colCfg;
        public MeshColliderCloud[] clouds;

        public void Build(SquishRegion region, Mesh restMesh, int[] weldOf, List<int>[] weldMembers)
        {
            cfg = region;
            simT = 0f;

            Dictionary<int, int> nodeOfWeld = new Dictionary<int, int>();
            List<int> repList = new List<int>();
            List<float> wList = new List<float>();
            for (int i = 0; i < region.vertIndex.Count; i++)
            {
                int vi = region.vertIndex[i];
                if (vi >= weldOf.Length) continue;
                int wg = weldOf[vi];
                int node;
                if (!nodeOfWeld.TryGetValue(wg, out node))
                {
                    node = repList.Count;
                    nodeOfWeld[wg] = node;
                    repList.Add(weldMembers[wg][0]);
                    wList.Add(region.weight[i]);
                }
                else if (region.weight[i] > wList[node]) wList[node] = region.weight[i];
            }
            n = repList.Count;
            idx = repList.ToArray(); w = wList.ToArray();
            members = new int[n][];
            foreach (KeyValuePair<int, int> kv in nodeOfWeld)
                members[kv.Value] = weldMembers[kv.Key].ToArray();

            offset = new Vector3[n]; vel = new Vector3[n]; prevTarget = new Vector3[n];
            colCur = new Vector3[n]; colTarget = new Vector3[n]; colBase = new Vector3[n];
            prevPushMag = 0f;
            clothH = new float[n]; clothV = new float[n]; jelloF = new float[n];
            jelloPos = Vector3.zero; jelloVel = Vector3.zero;
            swayPos = Vector3.zero; swayVel = Vector3.zero; twist = 0f; twistVel = 0f;
            primed = false; waves.Clear();
            prevCenOk = false;

            List<int>[] adj = new List<int>[n];
            for (int i = 0; i < n; i++) adj[i] = new List<int>(6);
            int[] tris = restMesh.triangles;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int na, nb, nc;
                bool ha = nodeOfWeld.TryGetValue(weldOf[tris[t]], out na);
                bool hb = nodeOfWeld.TryGetValue(weldOf[tris[t + 1]], out nb);
                bool hc = nodeOfWeld.TryGetValue(weldOf[tris[t + 2]], out nc);
                if (ha && hb && na != nb) AddEdge(adj, na, nb);
                if (hb && hc && nb != nc) AddEdge(adj, nb, nc);
                if (ha && hc && na != nc) AddEdge(adj, na, nc);
            }
            nbr = new int[n][];
            for (int i = 0; i < n; i++) nbr[i] = adj[i].ToArray();
        }

        static void AddEdge(List<int>[] adj, int a, int b)
        {
            if (!adj[a].Contains(b)) adj[a].Add(b);
            if (!adj[b].Contains(a)) adj[b].Add(a);
        }

        float diagTimer;

        void BuildClusters(Vector3[] baked, float rMax)
        {
            float cell = Mathf.Max(0.01f, rMax / 3.2f);
            Dictionary<long, int> grid = new Dictionary<long, int>();
            List<Vector3> sums = new List<Vector3>();
            List<int> counts = new List<int>();
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[idx[i]];
                long k = ((long)(Mathf.FloorToInt(p.x / cell) & 0xFFFFF) << 40)
                       | ((long)(Mathf.FloorToInt(p.y / cell) & 0xFFFFF) << 20)
                       | (long)(Mathf.FloorToInt(p.z / cell) & 0xFFFFF);
                int c;
                if (!grid.TryGetValue(k, out c)) { c = sums.Count; grid[k] = c; sums.Add(Vector3.zero); counts.Add(0); }
                sums[c] += p; counts[c]++;
            }
            K = sums.Count;
            clusterC = new Vector3[K];
            for (int c = 0; c < K; c++) clusterC[c] = sums[c] / Mathf.Max(1, counts[c]);
            cAcc = new Vector3[K]; cVec = new Vector3[K]; cWsum = new float[K];

            float sig = cell; float inv2s2 = 1f / (2f * sig * sig);

            // cluster-to-cluster smoothing weights (gaussian by centre distance, incl. self)
            cNbr = new int[K][]; cNbrW = new float[K][];
            for (int a = 0; a < K; a++)
            {
                List<int> ids = new List<int>(); List<float> ws = new List<float>();
                for (int b = 0; b < K; b++)
                {
                    float d2 = (clusterC[a] - clusterC[b]).sqrMagnitude;
                    if (d2 > (2.2f * cell) * (2.2f * cell)) continue;
                    ids.Add(b); ws.Add(Mathf.Exp(-d2 * inv2s2));
                }
                float tot = 0f; for (int j = 0; j < ws.Count; j++) tot += ws[j];
                for (int j = 0; j < ws.Count; j++) ws[j] /= Mathf.Max(1e-6f, tot);
                cNbr[a] = ids.ToArray(); cNbrW[a] = ws.ToArray();
            }

            // per-node: top-4 nearest clusters with gaussian weights (normalised)
            ncIdx = new int[n][]; ncW = new float[n][];
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[idx[i]];
                int[] bi = { -1, -1, -1, -1 }; float[] bw = { 0f, 0f, 0f, 0f };
                for (int c = 0; c < K; c++)
                {
                    float g = Mathf.Exp(-(p - clusterC[c]).sqrMagnitude * inv2s2);
                    for (int s = 0; s < 4; s++)
                        if (g > bw[s])
                        {
                            for (int t = 3; t > s; t--) { bw[t] = bw[t - 1]; bi[t] = bi[t - 1]; }
                            bw[s] = g; bi[s] = c; break;
                        }
                }
                float sum = bw[0] + bw[1] + bw[2] + bw[3];
                int cnt = 0; for (int s = 0; s < 4; s++) if (bi[s] >= 0 && bw[s] > 1e-5f) cnt++;
                ncIdx[i] = new int[cnt]; ncW[i] = new float[cnt];
                int at = 0;
                for (int s = 0; s < 4; s++)
                    if (bi[s] >= 0 && bw[s] > 1e-5f) { ncIdx[i][at] = bi[s]; ncW[i][at] = bw[s] / Mathf.Max(1e-6f, sum); at++; }
            }
        }

        // ==================== dynamics (substepped) ====================
        // Unity Transforms may only be read on the main thread, so a worker-thread step
        // needs its collider geometry captured beforehand. Call this from the main thread
        // each frame; the sim then uses the snapshot whenever `proxy` is null.
        Vector3[] capA, capB; float[] capR; bool capValid;

        public void CaptureFrameInputs(Transform proxy)
        {
            int ncol = colCfg != null ? colCfg.Length : 0;
            if (capA == null || capA.Length != ncol)
            { capA = new Vector3[ncol]; capB = new Vector3[ncol]; capR = new float[ncol]; }
            if (proxy == null) { capValid = false; return; }
            bool handsOut = Handoff.HandsOut;   // another plugin (SoftDent) presses the hands in itself
            for (int c = 0; c < ncol; c++)
            {
                Transform ct = colTr != null && c < colTr.Length ? colTr[c] : null;
                if (ct == null || colCfg[c] == null || (handsOut && Handoff.IsHandBone(ct))) { capR[c] = 0f; continue; }
                capA[c] = proxy.InverseTransformPoint(ct.position);
                capR[c] = colCfg[c].radius / Mathf.Max(0.0001f, proxy.lossyScale.x);
                capB[c] = colCfg[c].length > 0f
                    ? proxy.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length) : capA[c];
            }
            capValid = true;
        }


        // Advance a spring in slices small enough to stay stable. The old one-step update
        // amplified itself whenever omega * dt grew (VNyan running slow in the background),
        // so the wobble only really showed when the window was NOT focused.
        static int SpringSteps(float omega, float dt)
        {
            int steps = Mathf.CeilToInt(omega * dt / 0.25f);
            return Mathf.Clamp(steps, 1, 16);
        }

        public void StepDynamics(Vector3[] baked, Vector3[] normals, float dt, Vector3 localDown, Transform proxy)
        {
            if (n == 0) return;
            bool cenReuse = prevCenOk;
            prevCenOk = false;
            simT += dt;
            lastLocalDown = localDown;

            if (!primed)
            {
                cenReuse = false;
                for (int i = 0; i < n; i++) prevTarget[i] = baked[idx[i]];
                Vector3 c0 = Vector3.zero;
                for (int i = 0; i < n; i++) c0 += baked[idx[i]];
                c0 /= n;
                float rMax = 0.0001f;
                for (int i = 0; i < n; i++)
                { float r = (baked[idx[i]] - c0).magnitude; if (r > rMax) rMax = r; }
                for (int i = 0; i < n; i++)
                {
                    float rr = Mathf.Clamp01((baked[idx[i]] - c0).magnitude / rMax);
                    jelloF[i] = Mathf.Lerp(1f, 0.55f + 0.45f * Mathf.Cos(Mathf.PI * rr), 0.35f);
                }
                jelloC0 = c0; jelloRMax = rMax;
                BuildClusters(baked, rMax);
                primed = true;
            }

            float poseFactor = 1f;
            if (cfg.gravityPoseOnly)
            {
                poseFactor = 0f;
                if (refBone != null && refCaptured)
                    poseFactor = Mathf.Clamp01(Quaternion.Angle(refRest, refBone.localRotation) / 45f);
            }
            Vector3 grav = localDown * (cfg.gravity * 0.6f * poseFactor);

            float stiff = Mathf.Max(0.5f, cfg.stiffness);
            float damp = Mathf.Clamp01(cfg.damping);
            float clothC2 = Mathf.Lerp(40f, 400f, Mathf.Clamp01(cfg.clothSize)) * Mathf.Max(0.05f, cfg.waveSpeed);
            // overall settle time: every decay below runs decayMul times faster (1 = as tuned)
            float dmul = SoftBodySuite.JiggleGlobal.decayMul;
            float clothDampMul = Mathf.Exp(-2.5f * dt * dmul);
            float jelloOmega = 2f * Mathf.PI * Mathf.Lerp(6f, 1.5f, Mathf.Clamp01(cfg.jelloSize)) * Mathf.Max(0.05f, cfg.jelloSpeed);

            // summed per component: the same values the Vector3 sums store, in the same order
            // (CentroidRef keeps that form for the check). Every finished step leaves
            // prevTarget[i] == baked[idx[i]] and lastCentroid their mean, so the previous
            // centroid is last step's own; it is summed again only after a prime, a reset or a
            // step that did not finish.
            float cx = 0f, cy = 0f, cz = 0f;
            int[] IX = idx;
            for (int i = 0; i < n; i++) { Vector3 p = baked[IX[i]]; cx = cx + p.x; cy = cy + p.y; cz = cz + p.z; }
            Vector3 centroid = new Vector3(cx, cy, cz) / n;
            Vector3 prevCentroid;
            if (cenReuse) prevCentroid = lastCentroid;
            else
            {
                float qx = 0f, qy = 0f, qz = 0f;
                Vector3[] PT = prevTarget;
                for (int i = 0; i < n; i++) { Vector3 p = PT[i]; qx = qx + p.x; qy = qy + p.y; qz = qz + p.z; }
                prevCentroid = new Vector3(qx, qy, qz) / n;
            }
            if (p3CenDue) { p3CenDue = false; P3CentroidCheck(baked, centroid, prevCentroid); }
            Vector3 dc = centroid - prevCentroid;
            bool teleport = dc.sqrMagnitude > 0.04f;
            Vector3 centroidVel = teleport ? Vector3.zero : dc / Mathf.Max(dt, 1e-5f);
            lastCentroid = centroid; lastCentroidVel = centroidVel;

            waveCooldown -= dt;
            if (cfg.liquid > 0.001f && waveCooldown <= 0f && centroidVel.magnitude > 0.25f)
            {
                Wave wv; wv.pos = centroid; wv.t = 0f;
                wv.amp = Mathf.Min(0.03f, centroidVel.magnitude * 0.01f) * cfg.liquid;
                waves.Add(wv); if (waves.Count > 6) waves.RemoveAt(0);
                waveCooldown = 0.15f;
            }
            for (int k = waves.Count - 1; k >= 0; k--)
            {
                Wave wv = waves[k]; wv.t += dt * Mathf.Max(0.05f, cfg.waveSpeed); waves[k] = wv;
                if (wv.t > 2.5f) waves.RemoveAt(k);
            }

            if (cfg.jello > 0.001f)
            {
                // RANDOMIZER: slowly wander the wobble centre horizontally (smooth Perlin
                // drift) so the jell-o mode stops looking like a fixed standing wave.
                // Refreshing the falloff field once per frame (simT throttle: StepDynamics
                // is substepped): n cosines, cheap.
                float jrAmt = Mathf.Clamp01(Mathf.Max(cfg.jelloRandomSize, cfg.jelloRandom));
                if (jrAmt > 0.001f && jelloRMax > 1e-4f && simT - jelloFT > 0.014f)
                {
                    jelloFT = simT;
                    float jr = jrAmt;
                    float tt = simT * (0.2f + 0.6f * Mathf.Clamp01(cfg.jelloRandomSpeed) * 2f);
                    Vector3 jdrift = new Vector3(Mathf.PerlinNoise(tt, 13.7f) - 0.5f, 0f,
                                                 Mathf.PerlinNoise(41.3f, tt) - 0.5f) * (1.8f * jr * jelloRMax);
                    Vector3 jcc = jelloC0 + jdrift;
                    JelloFalloff(baked, jcc);
                    if (p3JelloDue) { p3JelloDue = false; P3JelloCheck(baked, jcc); }
                }
                // sampled surface motion: catches rotation, which the centroid does not
                Vector3 surf = Vector3.zero;
                {
                    int step = Mathf.Max(1, n / 48);
                    if (jelloPrev == null || jelloPrev.Length != n) { jelloPrev = new Vector3[n]; jelloPrevOk = false; }
                    int cnt = 0;
                    for (int i = 0; i < n; i += step)
                    {
                        Vector3 pnow = baked[idx[i]];
                        if (jelloPrevOk) surf += pnow - jelloPrev[i];
                        jelloPrev[i] = pnow; cnt++;
                    }
                    if (cnt > 0) surf /= cnt;
                    jelloPrevOk = true;
                    if (surf.sqrMagnitude > 0.04f) surf = Vector3.zero;   // a jump, not motion
                }
                // Two different feels come out of the same motion, so they are driven apart:
                //  ROPE PULL trails the movement itself, which is why steady bouncing used to
                //  look like a weight swinging on a rope.
                //  JELL-O answers CHANGES in movement, so it rings all through a bounce rather
                //  than only when the motion suddenly stops.
                Vector3 mv = dc + surf;
                float idt = 1f / Mathf.Max(1e-4f, dt);
                Vector3 vel = mv * idt;
                Vector3 acc = (vel - jelloPrevV) * idt;
                jelloPrevV = vel;
                if (acc.sqrMagnitude > 40000f) acc = Vector3.zero;   // a jump, not motion

                float jKick = 26f * (jelloOmega / 14f);   // keeps the swing the same size at any speed
                if (!teleport)
                {
                    jelloVel -= mv * (jKick * 0.35f);            // a little of the old follow
                    jelloVel -= acc * (0.0016f * jKick * dt);    // and the real springy part
                }
                int jst = SpringSteps(jelloOmega, dt);
                float jdt = dt / jst;
                for (int q = 0; q < jst; q++)
                {
                    jelloVel += -jelloOmega * jelloOmega * jelloPos * jdt;
                    jelloVel *= Mathf.Exp(-2.0f * jdt * dmul);
                    jelloPos += jelloVel * jdt;
                }
                float jm = jelloPos.magnitude; if (jm > 0.1f) jelloPos *= 0.1f / jm;

            }
            else { jelloPos = Vector3.zero; jelloVel = Vector3.zero; }

            // ROPE PULL: the same trailing swing the jell-o spring gives while you move, but
            // damped right at the edge of wobbling, so it follows the body and then simply
            // settles instead of ringing once the motion stops.
            if (cfg.ropePull > 0.001f)
            {
                Vector3 rmv = dc;
                if (ropePrev == null || ropePrev.Length != n) { ropePrev = new Vector3[n]; ropePrevOk = false; }
                Vector3 rsurf = Vector3.zero;
                int rstep = Mathf.Max(1, n / 48); int rcnt = 0;
                for (int i = 0; i < n; i += rstep)
                {
                    Vector3 pnow = baked[idx[i]];
                    if (ropePrevOk) rsurf += pnow - ropePrev[i];
                    ropePrev[i] = pnow; rcnt++;
                }
                if (rcnt > 0) rsurf /= rcnt;
                ropePrevOk = true;
                if (rsurf.sqrMagnitude > 0.04f) rsurf = Vector3.zero;
                rmv += rsurf;

                // 1.6 puts the default right around the feel that was liked by hand
                // (jell-o size ~0.65, speed ~1.58) with the ease slider left at 1.
                float rOmega = 2f * Mathf.PI * Mathf.Lerp(6f, 1.5f, Mathf.Clamp01(cfg.jelloSize))
                             * 1.6f * Mathf.Max(0.05f, cfg.ropePullEase);
                if (!teleport) ropeVel -= rmv * (26f * (rOmega / 14f));
                int rst = SpringSteps(rOmega, dt);
                float rdt = dt / rst;
                for (int q = 0; q < rst; q++)
                {
                    ropeVel += -rOmega * rOmega * ropePos * rdt;
                    ropeVel *= Mathf.Exp(-2f * rOmega * rdt * dmul);   // critical: settles, never rings
                    ropePos += ropeVel * rdt;
                }
                float rm = ropePos.magnitude; if (rm > 0.12f) ropePos *= 0.12f / rm;
            }
            else { ropePos = Vector3.zero; ropeVel = Vector3.zero; ropePrevOk = false; }

            if (cfg.sway > 0.001f)
            {
                // Hinge at the HIGHEST point of the painted area and let the rest hang from
                // it: every vertex moves sideways in proportion to how far it sits below the
                // hinge, so the whole area swings as one weighted piece instead of sliding.
                if (swayF == null || swayF.Length != n || simT - swayFT > 0.25f)
                {
                    swayFT = simT;
                    if (swayF == null || swayF.Length != n) swayF = new float[n];
                    SwayHinge(baked, localDown);
                    if (p3SwayDue) { p3SwayDue = false; P3SwayCheck(baked, localDown); }
                }
                Vector3 lat = dc - localDown * Vector3.Dot(dc, localDown);
                if (!teleport) swayVel -= lat * 10f;
                float swOmega = 2f * Mathf.PI * 0.9f * Mathf.Max(0.05f, cfg.swaySpeed);
                int sst = SpringSteps(swOmega, dt);
                float sdt = dt / sst;
                for (int q = 0; q < sst; q++)
                {
                    swayVel += -swOmega * swOmega * swayPos * sdt;
                    swayVel *= Mathf.Exp(-Mathf.Max(0.02f, cfg.swayDamp) * 6f * sdt * dmul);
                    swayPos += swayVel * sdt;
                }
                float sm = swayPos.magnitude; if (sm > 0.10f) swayPos *= 0.10f / sm;
            }
            else { swayPos = Vector3.zero; swayVel = Vector3.zero; }

            if (cfg.twistJiggle > 0.001f)
            {
                Vector3 lat = dc - localDown * Vector3.Dot(dc, localDown);
                Vector3 fwd = Vector3.Cross(localDown, Vector3.right);
                if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.Cross(localDown, Vector3.forward);
                if (!teleport) twistVel -= Vector3.Dot(Vector3.Cross(localDown, lat), fwd.normalized) * 40f;
                float twOmega = 2f * Mathf.PI * 1.4f * Mathf.Max(0.05f, cfg.twistSpeed);
                int tst = SpringSteps(twOmega, dt);
                float tdt = dt / tst;
                for (int q = 0; q < tst; q++)
                {
                    twistVel += -twOmega * twOmega * twist * tdt;
                    twistVel *= Mathf.Exp(-Mathf.Max(0.02f, cfg.twistDamp) * 6f * tdt * dmul);
                    twist += twistVel * tdt;
                }
                // clamp the SWING, not the spring: pinning the angle alone used to park it
                // at one end so it never came back the other way
                if (twist > 0.6f) { twist = 0.6f; if (twistVel > 0f) twistVel = 0f; }
                else if (twist < -0.6f) { twist = -0.6f; if (twistVel < 0f) twistVel = 0f; }
            }
            else { twist = 0f; twistVel = 0f; }

            if (cfg.clap > 0.001f) StepClap(baked, normals, dt, localDown, teleport, dmul);
            else if (clapU != null) ClearClap();

            float maxOff = Mathf.Max(0.001f, cfg.maxOffset);
            float dampMul = Mathf.Pow(1f - damp, dt * 30f * dmul);
            float r2max = 0f;

            // JIGGLE AT ZERO = NO DYNAMICS. The spring/inertia integration below feeds
            // offset[], which the output stage multiplies by cfg.jiggle, so with the
            // amplitude at 0 (contact-only setups) every bit of it is discarded. Track
            // the skinned pose so nothing snaps when it is turned back up, and skip.
            bool jiggleIdle = cfg.jiggle <= 0.0001f;
            if (jiggleIdle)
            {
                for (int i = 0; i < n; i++)
                {
                    int vi0 = idx[i];
                    if (vi0 < baked.Length) prevTarget[i] = baked[vi0];
                    if (!jiggleWasIdle) { offset[i] = Vector3.zero; vel[i] = Vector3.zero; }
                }
                // a cloth ripple that was still running dies out here: its heights are only
                // advanced by the node loop below, so without this it froze where it was
                if (clothDirty && clothH != null && clothV != null)
                {
                    float fade = Mathf.Exp(-dt * 10f * dmul);
                    float big = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        clothH[i] *= fade; clothV[i] *= fade;
                        float a = Mathf.Abs(clothH[i]);
                        if (a > big) big = a;
                    }
                    if (big < 1e-5f) { System.Array.Clear(clothH, 0, n); System.Array.Clear(clothV, 0, n); clothDirty = false; }
                }
                jiggleWasIdle = true;
            }
            else jiggleWasIdle = false;

            // The spring step, written out per component: every value the Vector3 version
            // stores is stored here too, in the same order, so Mono rounds at the same points
            // and the numbers match bit for bit (StepRef, run alongside on a few check steps).
            bool stepCheck = !jiggleIdle && cfg.clothRipple <= 0.001f && (++stepCheckTick % 300) == 53 && stepChecks < 8;
            float refR2 = 0f;
            if (stepCheck)
            {
                if (chkOff2 == null || chkOff2.Length != n) { chkOff2 = new Vector3[n]; chkVel2 = new Vector3[n]; chkPrev2 = new Vector3[n]; }
                System.Array.Copy(offset, chkOff2, n); System.Array.Copy(vel, chkVel2, n); System.Array.Copy(prevTarget, chkPrev2, n);
                refR2 = StepRef(baked, chkOff2, chkVel2, chkPrev2, stiff, grav, dt, dampMul, maxOff);
            }
            // the bound sphere is only read by the contact field (compiled out) and by the check
            // above, so it is only tracked when one of them is on
            bool needBound = stepCheck || ContactField;
            // ripple heights are only read while the ripple is on: they are cleared once when it
            // goes off instead of being zeroed node by node on every step (done here, where the
            // node loop used to do it, so an idle region keeps them as it always did)
            bool ripple = cfg.clothRipple > 0.001f;
            if (!jiggleIdle)
            {
                if (!ripple && clothDirty) { System.Array.Clear(clothH, 0, n); clothDirty = false; }
                if (ripple) clothDirty = true;
                if (p2Due) { p2Due = false; P2ClothCheck(ripple); }
            }
            float gx = grav.x, gy = grav.y, gz = grav.z;
            float lcx0 = lastCentroid.x, lcy0 = lastCentroid.y, lcz0 = lastCentroid.z;
            if (!jiggleIdle)
            for (int i = 0; i < n; i++)
            {
                int vi = idx[i];
                if (vi >= baked.Length) continue;
                Vector3 target = baked[vi];
                Vector3 pt = prevTarget[i];
                float dbx = target.x - pt.x, dby = target.y - pt.y, dbz = target.z - pt.z;
                prevTarget[i] = target;
                float dbs = dbx * dbx + dby * dby + dbz * dbz;
                if (dbs > 0.04f) { dbx = 0f; dby = 0f; dbz = 0f; }

                Vector3 v0 = vel[i], o0 = offset[i];
                float kb = cfg.bounce * 18f * w[i];
                float px = dbx * kb, py = dby * kb, pz = dbz * kb;
                float vx = v0.x - px, vy = v0.y - py, vz = v0.z - pz;

                float ns = -stiff;
                float f1x = o0.x * ns, f1y = o0.y * ns, f1z = o0.z * ns;
                float wi = w[i];
                float g1x = gx * wi, g1y = gy * wi, g1z = gz * wi;
                float fx = f1x + g1x, fy = f1y + g1y, fz = f1z + g1z;
                float ix = fx * dt, iy = fy * dt, iz = fz * dt;
                vx = vx + ix; vy = vy + iy; vz = vz + iz;
                vx = vx * dampMul; vy = vy * dampMul; vz = vz * dampMul;
                float sx = vx * dt, sy = vy * dt, sz = vz * dt;
                float ox = o0.x + sx, oy = o0.y + sy, oz = o0.z + sz;

                float m = (float)System.Math.Sqrt(ox * ox + oy * oy + oz * oz);
                if (m > maxOff)
                {
                    float sc = maxOff / m;
                    ox = ox * sc; oy = oy * sc; oz = oz * sc;
                    vx = vx * 0.5f; vy = vy * 0.5f; vz = vz * 0.5f;
                }
                offset[i] = new Vector3(ox, oy, oz);
                vel[i] = new Vector3(vx, vy, vz);
                Vector3 db = new Vector3(dbx, dby, dbz);

                if (ripple && nbr[i].Length > 0)
                {
                    clothV[i] -= Vector3.Dot(db, normals[vi]) * 6f * w[i];
                    float lapH = 0f;
                    int[] nb = nbr[i];
                    for (int j = 0; j < nb.Length; j++) lapH += clothH[nb[j]];
                    lapH = lapH / nb.Length - clothH[i];
                    clothV[i] += (clothC2 * lapH - 30f * clothH[i]) * dt;
                    clothV[i] *= clothDampMul;
                    clothH[i] += clothV[i] * dt;
                    clothH[i] = Mathf.Clamp(clothH[i], -maxOff, maxOff);
                }

                if (needBound)
                {
                    float ax = target.x + ox, ay = target.y + oy, az = target.z + oz;
                    float bx = ax - lcx0, by = ay - lcy0, bz = az - lcz0;
                    float rr = bx * bx + by * by + bz * bz;
                    if (rr > r2max) r2max = rr;
                }
            }
            if (stepCheck)
            {
                int dOff = 0, dVel = 0;
                for (int i = 0; i < n; i++)
                {
                    if (offset[i].x != chkOff2[i].x || offset[i].y != chkOff2[i].y || offset[i].z != chkOff2[i].z) dOff++;
                    if (vel[i].x != chkVel2[i].x || vel[i].y != chkVel2[i].y || vel[i].z != chkVel2[i].z) dVel++;
                }
                stepChecks++;
                Say("[Wobble] self-check '" + cfg.name + "' spring step: " + n + " nodes, offsets " + dOff + " differ, speeds "
                    + dVel + " differ, bound " + (r2max == refR2 ? "same" : "DIFFERS") + "  [checks " + stepChecks + "]");
            }
            if (needBound)
            {
                boundCenter = lastCentroid;
                boundRadius = Mathf.Sqrt(r2max);
            }
            // prevTarget now holds this step's baked[idx[i]] for every node (spring or idle loop)
            prevCenOk = true;
        }

        // The jell-o falloff written out per component: every value the Vector3 / Mathf form
        // stores (the difference, the length, the Clamp01 and Cos arguments, the Lerp target)
        // is stored here too, in the same order. Lerp(1, b, 0.35) is 1 + (b - 1) * 0.35.
        void JelloFalloff(Vector3[] baked, Vector3 jcc)
        {
            float jx = jcc.x, jy = jcc.y, jz = jcc.z, rM = jelloRMax;
            int[] IX = idx; float[] JF = jelloF;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[IX[i]];
                float dx = p.x - jx, dy = p.y - jy, dz = p.z - jz;
                float m = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                float q = m / rM;
                float rr = q < 0f ? 0f : (q > 1f ? 1f : q);
                float a = Mathf.PI * rr;
                float c = (float)System.Math.Cos(a);
                float b = 0.55f + 0.45f * c;
                JF[i] = 1f + (b - 1f) * 0.35f;
            }
        }

        // The sway hinge heights the same way: the dot with -localDown is one expression per
        // node, as in Vector3.Dot, and the negation is exact.
        void SwayHinge(Vector3[] baked, Vector3 localDown)
        {
            float ux = -localDown.x, uy = -localDown.y, uz = -localDown.z;
            int[] IX = idx; float[] SF = swayF;
            float top = float.MinValue, bot = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[IX[i]];
                float h = p.x * ux + p.y * uy + p.z * uz;
                if (h > top) top = h;
                if (h < bot) bot = h;
            }
            float span = Mathf.Max(0.01f, top - bot);
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[IX[i]];
                float h = p.x * ux + p.y * uy + p.z * uz;
                float q = (top - h) / span;
                SF[i] = q < 0f ? 0f : (q > 1f ? 1f : q);
            }
            swayArm = span;
        }

        // ---- pass 3 self-checks: the original forms on copies, compared value by value ----
        float[] chkJelloF, chkSwayF;

        void P3JelloCheck(Vector3[] baked, Vector3 jcc)
        {
            if (System.Threading.Interlocked.Increment(ref p3JelloChecks) > 8) return;
            if (chkJelloF == null || chkJelloF.Length != n) chkJelloF = new float[n];
            JelloFalloffRef(baked, jcc, chkJelloF);
            int diff = 0; float big = 0f;
            for (int i = 0; i < n; i++)
                if (!P2Same(chkJelloF[i], jelloF[i])) { diff++; P2Big(chkJelloF[i] - jelloF[i], ref big); }
            if (SoftBodySuite.Field.FieldDiag.verbose) Say(P3Line("wobble jello falloff", diff, n, big));
            if (p3JelloChecks >= 8) chkJelloF = null;
        }

        void P3SwayCheck(Vector3[] baked, Vector3 localDown)
        {
            if (System.Threading.Interlocked.Increment(ref p3SwayChecks) > 8) return;
            if (chkSwayF == null || chkSwayF.Length != n) chkSwayF = new float[n];
            float span = SwayHingeRef(baked, localDown, chkSwayF);
            int diff = 0; float big = 0f;
            for (int i = 0; i < n; i++)
                if (!P2Same(chkSwayF[i], swayF[i])) { diff++; P2Big(chkSwayF[i] - swayF[i], ref big); }
            if (!P2Same(span, swayArm)) { diff++; P2Big(span - swayArm, ref big); }
            if (SoftBodySuite.Field.FieldDiag.verbose) Say(P3Line("wobble sway hinge", diff, n + 1, big));
            if (p3SwayChecks >= 8) chkSwayF = null;
        }

        // runs before this step overwrites lastCentroid or prevTarget
        void P3CentroidCheck(Vector3[] baked, Vector3 centroid, Vector3 prevCentroid)
        {
            if (System.Threading.Interlocked.Increment(ref p3CenChecks) > 8) return;
            Vector3 rc, rp;
            CentroidRef(baked, out rc, out rp);
            int diff = 0; float big = 0f;
            if (!P2Same(rc, centroid)) { diff++; P2Big(rc, centroid, ref big); }
            if (!P2Same(rp, prevCentroid)) { diff++; P2Big(rp, prevCentroid, ref big); }
            if (SoftBodySuite.Field.FieldDiag.verbose) Say(P3Line("wobble centroid", diff, 2, big));
        }

        internal static string P3Line(string name, int diff, int total, float big)
        {
            return "[SoftBody] pass3 check '" + name + "': " + diff + " of " + total + " differ (largest "
                + big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
        }

        // the original forms, for the checks above
        void JelloFalloffRef(Vector3[] baked, Vector3 jcc, float[] f)
        {
            for (int i = 0; i < n; i++)
            {
                float rr = Mathf.Clamp01((baked[idx[i]] - jcc).magnitude / jelloRMax);
                f[i] = Mathf.Lerp(1f, 0.55f + 0.45f * Mathf.Cos(Mathf.PI * rr), 0.35f);
            }
        }

        float SwayHingeRef(Vector3[] baked, Vector3 localDown, float[] f)
        {
            float top = float.MinValue, bot = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                float h = Vector3.Dot(baked[idx[i]], -localDown);
                if (h > top) top = h;
                if (h < bot) bot = h;
            }
            float span = Mathf.Max(0.01f, top - bot);
            for (int i = 0; i < n; i++)
                f[i] = Mathf.Clamp01((top - Vector3.Dot(baked[idx[i]], -localDown)) / span);
            return span;
        }

        void CentroidRef(Vector3[] baked, out Vector3 centroid, out Vector3 prevCentroid)
        {
            centroid = Vector3.zero; prevCentroid = Vector3.zero;
            for (int i = 0; i < n; i++) { centroid += baked[idx[i]]; prevCentroid += prevTarget[i]; }
            centroid /= n; prevCentroid /= n;
        }

        // The node loop used to store clothH[i] = 0 for every node outside the ripple, on every
        // step. Run those stores on a copy and count the entries they would have changed.
        float[] chkCloth;
        void P2ClothCheck(bool ripple)
        {
            if (System.Threading.Interlocked.Increment(ref p2SpringChecks) > 8) return;
            if (chkCloth == null || chkCloth.Length != n) chkCloth = new float[n];
            System.Array.Copy(clothH, chkCloth, n);
            ClothStoreRef(chkCloth, ripple);
            int diff = 0; float big = 0f;
            for (int i = 0; i < n; i++)
                if (!P2Same(chkCloth[i], clothH[i])) { diff++; P2Big(chkCloth[i] - clothH[i], ref big); }
            p2Log = P2Line("wobble cloth stores", diff, n, big);
            if (p2SpringChecks >= 8) chkCloth = null;
        }

        // the original per-node store, for the check above
        void ClothStoreRef(float[] h, bool ripple)
        {
            for (int i = 0; i < n; i++)
                if (!(ripple && nbr[i].Length > 0)) h[i] = 0f;
        }

        // ---- pass 2 self-check helpers (also used by the proxy) ----
        // float == per component, so -0 matches +0; two NaNs count as the same
        internal static bool P2Same(float a, float b) { return a == b || (float.IsNaN(a) && float.IsNaN(b)); }
        internal static bool P2Same(Vector3 a, Vector3 b) { return P2Same(a.x, b.x) && P2Same(a.y, b.y) && P2Same(a.z, b.z); }
        internal static void P2Big(float d, ref float big)
        {
            float a = Mathf.Abs(d);
            if (float.IsNaN(a)) a = float.PositiveInfinity;   // NaN on one side only
            if (a > big) big = a;
        }
        internal static void P2Big(Vector3 a, Vector3 b, ref float big)
        {
            if (!P2Same(a.x, b.x)) P2Big(a.x - b.x, ref big);
            if (!P2Same(a.y, b.y)) P2Big(a.y - b.y, ref big);
            if (!P2Same(a.z, b.z)) P2Big(a.z - b.z, ref big);
        }
        internal static string P2Line(string name, int diff, int total, float big)
        {
            return "[SoftBody] pass2 check '" + name + "': " + diff + " of " + total + " differ (largest "
                + big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
        }

        // ==================== clap ====================
        // The painted area splits down the middle into two lobes, each a point mass on a
        // springy pendulum. A bounce throws both up along their own axes, which lean in or out
        // (spread) and a little forward, so they squeeze together or fly apart; the slower
        // in/out swing then carries them back across, they meet in the middle, squash against
        // each other and bounce off again. The circle on top makes each lobe go round a loop:
        // its in/out runs about a quarter swing behind its own up/down, so it rises up the
        // middle, goes out over the top, drops down the outside and knocks back in at the bottom.
        Vector3 clapLat, clapFwd, clapMid;
        float[] clapU, clapHangT, clapInner; byte[] clapSide;
        float clapFT = -1f, clapHalf;
        readonly Vector3[] clapQ = new Vector3[2], clapV = new Vector3[2];
        readonly Vector3[] clapAxA = new Vector3[2], clapAxB = new Vector3[2], clapAxC = new Vector3[2];
        Vector3 clapPrevVel, clapLastCen = new Vector3(float.PositiveInfinity, 0f, 0f);
        bool clapPrevOk, clapTouching;
        float clapAccT, clapGapT = 0.033f;
        float clapPen;
        float[] clapHangRest;                   // hang labels from the first (bind) pose, kept for good
        int[] clapAnchor;                       // nodes near the top, where the lobes attach
        // which lobe each node belongs to, found along the mesh in the first pose, and how far
        // along the surface it sits from where the two lobes join inside the region (1e9 when
        // they never do, -1 where no walk got there and the plane distance is used)
        byte[] clapLobe;
        float[] clapSeam;
        float[] clapStrip;                      // distance the middle strip is measured by
        int clapFlip;                           // 1 while the split axis points the other way than when labelled
        readonly bool[] clapSlamOn = new bool[2];
        readonly float[] clapDebt = new float[2];
        public static bool clapTrace;           // one log line per frame per region while testing
        public int clapHits;
        readonly float[] clapCirc = new float[2];          // loop offset per lobe, outward (m)
        readonly Vector3[] clapShow = new Vector3[2];      // where each lobe is drawn
        float clapShowLat;                                 // drawn in/out of both, summed
        bool clapShowTouch;
        // recent up/down of each lobe (mean, spread of position, spread of speed), for how fast
        // it is swinging right now
        readonly float[] clapUMean = new float[2], clapUVar = new float[2], clapVVar = new float[2];
        // flesh wave: per node, how far along the skin it sits from the inner edge of its own
        // half, in widths of a half (cwSize, in bake metres), measured once when first wanted
        float[] cwDist;
        float cwSize, cwEdge, cwHalf0;          // width of a half (m), mean edge in widths, clapHalf then
        bool cwFail, cwWantPrev;                // no inner edge found: off until switched off and on
        const int CwMax = 4;
        // what the output last used, for SoftDent's shader copy of the wave (ClapWaveFeed)
        int cwOutN; float cwOutReach, cwOutFade, cwOutTap, cwOutInv;
        readonly float[] cwAge = new float[CwMax], cwEn = new float[CwMax], cwM = new float[CwMax];
        int cwLive; float cwLastT = -1f, cwLastE, cwLastC, cwPdt;
        readonly float[] cwFront = new float[CwMax], cwScl = new float[CwMax];
        // testing: set it to any new number and each region with the wave on sends one full
        // strength wave on its next clap step
        public static int clapWaveKick;
        int cwKickSeen = clapWaveKick;

        // ---- numbers worked out once, or only when the shape or a slider changes, so the
        // per-node output pass can read them instead of working them out every frame
        float[] clapKc;                         // middle strip x hang x paint: how much of its lobe's motion each node takes
        int clapGeoVer, clapKcVer = -1;         // clapKc is refilled when the geometry refresh or a slider moved on
        float clapKcMid = -1f, clapKcHang = -1f;
        float[] clapH, clapUSpare;              // height along up from the last refresh; clapU kept across a clear
        int[] clapAnchorVi;                     // mesh vertex of each anchor node
        // flesh wave, evaluated only where a wave front is: nodes in order of distance, the sum
        // per node, the finished offset per node (zero outside the fronts), the nodes touched
        // this frame (so only they are cleared), and the fade with distance for the current slider
        int[] cwOrder, cwStamp, cwTouched;
        float[] cwSorted, cwAcc, cwK, cwFadeW;
        int cwTouchedN, cwStampNow;
        float cwFadeKey = -1f;
        // how often the one-time walks along the mesh ran (they must stay at one per region)
        public static int clapLobeRuns, cwDistRuns;
        // true = the ripple and the flesh wave use the library sin and exp again (slower; the table
        // versions differ from them by under a tenth of a micrometre)
        public static bool clapExactMath;
        // where the self-checks print; null = FieldDiag.Check (a test can take them instead)
        internal static System.Action<string> clapCheckSink = null;
        int clapChkTick, clapOutTick; bool clapGeoChkDue;
        static int clapGeoChecks, clapOutChecks;

        void ClearClap()
        {
            // the arrays are kept for the next start
            if (clapU != null) clapUSpare = clapU;
            ClapWaveClear();
            clapU = null; clapQ[0] = clapQ[1] = clapV[0] = clapV[1] = Vector3.zero;
            clapPrevOk = false; clapTouching = false; clapPen = 0f; clapLat = Vector3.zero;
            // the next sample is treated as a jump, so a centre that went stale while this
            // was off never turns into a throw
            clapLastCen = new Vector3(float.PositiveInfinity, 0f, 0f);
            clapAccT = 0f; clapPrevVel = Vector3.zero;
            clapSlamOn[0] = clapSlamOn[1] = false; clapDebt[0] = clapDebt[1] = 0f;
            clapCirc[0] = clapCirc[1] = 0f; clapShow[0] = clapShow[1] = Vector3.zero;
            clapShowLat = 0f; clapShowTouch = false;
            for (int s = 0; s < 2; s++) { clapUMean[s] = 0f; clapUVar[s] = 0f; clapVVar[s] = 0f; }
            for (int k = 0; k < CwMax; k++) { cwAge[k] = 0f; cwEn[k] = 0f; }
            cwLive = 0; cwLastT = -1f;
        }

        // Where the two lobes are: the region's facing direction, its widest sideways spread,
        // and per vertex which lobe it belongs to, how far below its lobe's top it hangs and how
        // close to the inner face it sits. Refreshed with the pose a few times a second.
        void ClapGeometry(Vector3[] baked, Vector3[] normals, Vector3 up)
        {
            if (clapU == null || clapU.Length != n)
                clapU = clapUSpare != null && clapUSpare.Length == n ? clapUSpare : new float[n];
            bool hangNew = clapHangT == null || clapHangT.Length != n;
            if (hangNew) { clapHangT = new float[n]; clapInner = new float[n]; clapSide = new byte[n]; clapStrip = new float[n]; }
            if (clapH == null || clapH.Length != n) clapH = new float[n];
            // the hang is labelled once, in the pose the avatar loads in, so leaning back or
            // bending over later never swaps which end stays pinned; the lobes are found then too
            bool label = clapHangRest == null || clapHangRest.Length != n || clapLobe == null || clapLobe.Length != n;
            bool chk = clapGeoChkDue && !label;
            clapGeoChkDue = false;
            if (chk) ClapGeometryRef(baked, normals, up);

            float ccx = 0f, ccy = 0f, ccz = 0f, nfx = 0f, nfy = 0f, nfz = 0f, wsum = 0f;
            for (int i = 0; i < n; i++)
            {
                int vi = idx[i];
                float wi = w[i];
                if (0.05f > wi) wi = 0.05f;
                Vector3 p = baked[vi], q = normals[vi];
                float t = p.x * wi; ccx = ccx + t; t = p.y * wi; ccy = ccy + t; t = p.z * wi; ccz = ccz + t;
                t = q.x * wi; nfx = nfx + t; t = q.y * wi; nfy = nfy + t; t = q.z * wi; nfz = nfz + t;
                wsum = wsum + wi;
            }
            Vector3 c = new Vector3(ccx, ccy, ccz), nf = new Vector3(nfx, nfy, nfz);
            c /= Mathf.Max(1e-6f, wsum);
            nf -= up * Vector3.Dot(nf, up);
            Vector3 fwd = nf.sqrMagnitude > 1e-10f ? nf.normalized : Vector3.Cross(up, Vector3.right).normalized;
            Vector3 side0 = Vector3.Cross(up, fwd).normalized;
            // the lobes sit side by side, so the widest horizontal spread is the split axis;
            // kept within 35 degrees of square to the facing direction
            float sxx = 0f, sxz = 0f, szz = 0f;
            float s0x = side0.x, s0y = side0.y, s0z = side0.z, f0x = fwd.x, f0y = fwd.y, f0z = fwd.z;
            float cmx = c.x, cmy = c.y, cmz = c.z;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[idx[i]];
                float dx = p.x - cmx, dy = p.y - cmy, dz = p.z - cmz;
                float a = dx * s0x + dy * s0y + dz * s0z, b = dx * f0x + dy * f0y + dz * f0z;
                sxx += a * a; sxz += a * b; szz += b * b;
            }
            float ang = Mathf.Clamp(0.5f * Mathf.Atan2(2f * sxz, sxx - szz), -0.61f, 0.61f);
            Vector3 lat = (side0 * Mathf.Cos(ang) + fwd * Mathf.Sin(ang)).normalized;
            bool fresh = clapLat.sqrMagnitude <= 0.5f;
            if (!fresh && Vector3.Dot(lat, clapLat) < 0f) lat = -lat;
            fwd = (fwd - lat * Vector3.Dot(fwd, lat)).normalized;

            float lx = lat.x, ly = lat.y, lz = lat.z, ux = up.x, uy = up.y, uz = up.z;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = baked[idx[i]];
                float dx = p.x - cmx, dy = p.y - cmy, dz = p.z - cmz;
                clapU[i] = dx * lx + dy * ly + dz * lz;
                clapH[i] = p.x * ux + p.y * uy + p.z * uz;
            }
            if (label) { clapHangRest = new float[n]; ClapLobes(baked); }
            // the lobes keep the names they got in that pose. The split axis only keeps its
            // direction from one refresh to the next, so it can only have turned round when it
            // starts afresh (clap switched off and on again): the names are matched to it then
            // and kept until the next fresh start, so they can never swap mid-motion
            if (fresh || label)
            {
                float m0 = 0f;
                for (int i = 0; i < n; i++) m0 += clapLobe[i] == 0 ? clapU[i] : -clapU[i];
                clapFlip = m0 < 0f ? 1 : 0;
            }
            int flip = clapFlip;
            float top0 = float.MinValue, bot0 = float.MaxValue, top1 = float.MinValue, bot1 = float.MaxValue;
            float abs0 = 0f, abs1 = 0f; int n0 = 0, n1 = 0;
            for (int i = 0; i < n; i++)
            {
                float u = clapU[i], h = clapH[i];
                if ((clapLobe[i] ^ flip) == 0) { clapSide[i] = 0; abs0 += Mathf.Abs(u); n0++; if (h > top0) top0 = h; if (h < bot0) bot0 = h; }
                else { clapSide[i] = 1; abs1 += Mathf.Abs(u); n1++; if (h > top1) top1 = h; if (h < bot1) bot1 = h; }
            }
            float half0 = n0 > 0 ? abs0 / n0 : 0.05f, half1 = n1 > 0 ? abs1 / n1 : 0.05f;
            float hv0 = Mathf.Max(0.005f, half0), hv1 = Mathf.Max(0.005f, half1);
            float dn0 = Mathf.Max(0.01f, top0 - bot0), dn1 = Mathf.Max(0.01f, top1 - bot1);
            for (int i = 0; i < n; i++)
            {
                bool s0 = clapSide[i] == 0;
                float top = s0 ? top0 : top1, half = s0 ? hv0 : hv1;
                if (label)
                {
                    float t = (top - clapH[i]) / (s0 ? dn0 : dn1);
                    clapHangRest[i] = t < 0f ? 0f : (t > 1f ? 1f : t);
                }
                float au = Mathf.Abs(clapU[i]);
                float inr = 1f - au / half;
                clapInner[i] = inr < 0f ? 0f : (inr > 1f ? 1f : inr);
                float sj = clapSeam[i];
                clapStrip[i] = sj < 0f ? au : sj;
            }
            if (label || hangNew) System.Array.Copy(clapHangRest, clapHangT, n);
            if (label)
            {
                // what drives them is the chest they hang from, not their own swing (bone
                // jiggle from other plugins would otherwise feed straight back in): use the
                // top quarter of each half of the split plane, the same nodes as before the
                // lobes were found along the mesh, so the drive does not change
                float pt0 = float.MinValue, pb0 = float.MaxValue, pt1 = float.MinValue, pb1 = float.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    float h = clapH[i];
                    if (clapU[i] >= 0f) { if (h > pt0) pt0 = h; if (h < pb0) pb0 = h; }
                    else { if (h > pt1) pt1 = h; if (h < pb1) pb1 = h; }
                }
                List<int> anc = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    bool p0 = clapU[i] >= 0f;
                    float top = p0 ? pt0 : pt1, bot = p0 ? pb0 : pb1;
                    if (Mathf.Clamp01((top - clapH[i]) / Mathf.Max(0.01f, top - bot)) < 0.25f) anc.Add(i);
                }
                clapAnchor = anc.Count >= 8 ? anc.ToArray() : null;
                clapAnchorVi = null;
                if (clapAnchor != null)
                {
                    clapAnchorVi = new int[clapAnchor.Length];
                    for (int k = 0; k < clapAnchor.Length; k++) clapAnchorVi[k] = idx[clapAnchor[k]];
                }
            }
            clapLat = lat; clapFwd = fwd; clapMid = c; clapHalf = Mathf.Max(0.005f, 0.5f * (half0 + half1));
            clapGeoVer++;
            if (chk) ClapGeometryCompare();
            if (cfg.clapWave > 0.001f && !cwFail && (cwDist == null || cwDist.Length != n)) ClapWaveDist(baked);
        }

        // ---- the geometry refresh as it was before it was written out per component, kept
        // for the self-check: it runs on the same input into spare arrays and the two are compared
        float[] rfU, rfInner, rfStrip; byte[] rfSide; Vector3 rfLat; float rfHalf; int rfFlip;

        void ClapGeometryRef(Vector3[] baked, Vector3[] normals, Vector3 up)
        {
            if (rfU == null || rfU.Length != n) { rfU = new float[n]; rfInner = new float[n]; rfSide = new byte[n]; rfStrip = new float[n]; }
            Vector3 c = Vector3.zero, nf = Vector3.zero; float ws = 0f;
            for (int i = 0; i < n; i++)
            {
                float wi = Mathf.Max(0.05f, w[i]);
                c += baked[idx[i]] * wi; nf += normals[idx[i]] * wi; ws += wi;
            }
            c /= Mathf.Max(1e-6f, ws);
            nf -= up * Vector3.Dot(nf, up);
            Vector3 fwd = nf.sqrMagnitude > 1e-10f ? nf.normalized : Vector3.Cross(up, Vector3.right).normalized;
            Vector3 side0 = Vector3.Cross(up, fwd).normalized;
            float sxx = 0f, sxz = 0f, szz = 0f;
            for (int i = 0; i < n; i++)
            {
                Vector3 d = baked[idx[i]] - c;
                float a = Vector3.Dot(d, side0), b = Vector3.Dot(d, fwd);
                sxx += a * a; sxz += a * b; szz += b * b;
            }
            float ang = Mathf.Clamp(0.5f * Mathf.Atan2(2f * sxz, sxx - szz), -0.61f, 0.61f);
            Vector3 lat = (side0 * Mathf.Cos(ang) + fwd * Mathf.Sin(ang)).normalized;
            bool fresh = clapLat.sqrMagnitude <= 0.5f;
            if (!fresh && Vector3.Dot(lat, clapLat) < 0f) lat = -lat;
            fwd = (fwd - lat * Vector3.Dot(fwd, lat)).normalized;
            for (int i = 0; i < n; i++) rfU[i] = Vector3.Dot(baked[idx[i]] - c, lat);
            int flip = clapFlip;
            if (fresh)
            {
                float m0 = 0f;
                for (int i = 0; i < n; i++) m0 += clapLobe[i] == 0 ? rfU[i] : -rfU[i];
                flip = m0 < 0f ? 1 : 0;
            }
            rfFlip = flip;
            float top0 = float.MinValue, bot0 = float.MaxValue, top1 = float.MinValue, bot1 = float.MaxValue;
            float abs0 = 0f, abs1 = 0f; int n0 = 0, n1 = 0;
            for (int i = 0; i < n; i++)
            {
                float u = rfU[i], h = Vector3.Dot(baked[idx[i]], up);
                if ((clapLobe[i] ^ flip) == 0) { rfSide[i] = 0; abs0 += Mathf.Abs(u); n0++; if (h > top0) top0 = h; if (h < bot0) bot0 = h; }
                else { rfSide[i] = 1; abs1 += Mathf.Abs(u); n1++; if (h > top1) top1 = h; if (h < bot1) bot1 = h; }
            }
            float half0 = n0 > 0 ? abs0 / n0 : 0.05f, half1 = n1 > 0 ? abs1 / n1 : 0.05f;
            for (int i = 0; i < n; i++)
            {
                bool s0 = rfSide[i] == 0;
                float half = Mathf.Max(0.005f, s0 ? half0 : half1);
                rfInner[i] = Mathf.Clamp01(1f - Mathf.Abs(rfU[i]) / half);
                float sj = clapSeam[i];
                rfStrip[i] = sj < 0f ? Mathf.Abs(rfU[i]) : sj;
            }
            rfLat = lat; rfHalf = Mathf.Max(0.005f, 0.5f * (half0 + half1));
        }

        void ClapGeometryCompare()
        {
            int diff = 0; float big = 0f;
            for (int i = 0; i < n; i++)
            {
                bool bad = false;
                if (!P2Same(rfU[i], clapU[i])) { bad = true; P2Big(rfU[i] - clapU[i], ref big); }
                if (rfSide[i] != clapSide[i]) { bad = true; big = float.PositiveInfinity; }
                if (!P2Same(rfInner[i], clapInner[i])) { bad = true; P2Big(rfInner[i] - clapInner[i], ref big); }
                if (!P2Same(rfStrip[i], clapStrip[i])) { bad = true; P2Big(rfStrip[i] - clapStrip[i], ref big); }
                if (bad) diff++;
            }
            if (!P2Same(rfLat, clapLat)) { diff++; P2Big(rfLat, clapLat, ref big); }
            if (!P2Same(rfHalf, clapHalf)) { diff++; P2Big(rfHalf - clapHalf, ref big); }
            if (rfFlip != clapFlip) { diff++; big = float.PositiveInfinity; }
            ClapCheckOut(P2Line("clap geometry", diff, n + 3, big));
        }

        static void ClapCheckOut(string m)
        {
            if (clapCheckSink != null) clapCheckSink(m);
            else SoftBodySuite.Field.FieldDiag.Check(m);
        }
        static bool ClapChecksOn { get { return clapCheckSink != null || SoftBodySuite.Field.FieldDiag.verbose; } }

        // Which lobe each node belongs to, found along the mesh instead of by the side of the
        // split plane. Where the lobes press into each other (a closed cleavage, or inner faces
        // that pass through each other in the model) the plane cuts through each lobe's own
        // inner face, and whatever lies past it would move with the other lobe and tear the face
        // apart. Here every node goes with the lobe it is nearer to along the region's own edges,
        // counted from the nodes well out on either side, and half the difference of the two
        // walks is how far it sits from where the lobes join inside the region, which is where
        // the strip that stays put is measured from. Lobes that never join inside the region
        // need no strip; nodes neither walk reaches keep the plane side and the plane distance.
        void ClapLobes(Vector3[] baked)
        {
            clapLobeRuns++;
            clapLobe = new byte[n]; clapSeam = new float[n];
            float s0 = 0f, s1 = 0f; int c0 = 0, c1 = 0;
            for (int i = 0; i < n; i++)
            {
                float u = clapU[i];
                if (u >= 0f) { s0 += u; c0++; } else { s1 -= u; c1++; }
            }
            // the same distance out on both sides, so the join lands in the middle even when one
            // side is painted wider than the other
            float lim = 0.5f * Mathf.Min(c0 > 0 ? s0 / c0 : float.MaxValue, c1 > 0 ? s1 / c1 : float.MaxValue);
            float[] d0 = ClapWalk(baked, 1f, lim), d1 = ClapWalk(baked, -1f, lim);
            for (int i = 0; i < n; i++)
            {
                float a = d0[i], b = d1[i];
                bool ra = a < float.MaxValue, rb = b < float.MaxValue;
                if (!ra && !rb) { clapLobe[i] = (byte)(clapU[i] >= 0f ? 0 : 1); clapSeam[i] = -1f; }
                else
                {
                    clapLobe[i] = (byte)(a <= b ? 0 : 1);
                    clapSeam[i] = ra && rb ? 0.5f * Mathf.Abs(b - a) : 1e9f;
                }
            }
        }

        // shortest walks along the region's edges from every node at least lim out on one side
        // of the split plane (sgn 1 or -1); float.MaxValue where no walk arrives
        float[] ClapWalk(Vector3[] baked, float sgn, float lim)
        {
            float[] d = new float[n];
            int[] heap = new int[n], pos = new int[n];
            int hn = 0;
            for (int i = 0; i < n; i++)
            {
                // every start is at 0, so the starts in any order already form a heap
                if (clapU[i] * sgn >= lim) { d[i] = 0f; pos[i] = hn; heap[hn++] = i; }
                else { d[i] = float.MaxValue; pos[i] = -1; }
            }
            while (hn > 0)
            {
                int a = heap[0];
                pos[a] = -2;
                hn--;
                if (hn > 0) { heap[0] = heap[hn]; pos[heap[0]] = 0; HeapDown(heap, pos, d, hn, 0); }
                Vector3 pa = baked[idx[a]];
                float da = d[a];
                int[] nb = nbr[a];
                for (int k = 0; k < nb.Length; k++)
                {
                    int b = nb[k];
                    if (pos[b] == -2) continue;
                    float nd = da + (baked[idx[b]] - pa).magnitude;
                    if (nd >= d[b]) continue;
                    d[b] = nd;
                    if (pos[b] < 0) { pos[b] = hn; heap[hn++] = b; }
                    HeapUp(heap, pos, d, pos[b]);
                }
            }
            return d;
        }

        // binary min-heap of node ids keyed by d, pos[] = each node's slot
        static void HeapUp(int[] heap, int[] pos, float[] d, int i)
        {
            int x = heap[i]; float dx = d[x];
            while (i > 0)
            {
                int p = (i - 1) >> 1;
                if (d[heap[p]] <= dx) break;
                heap[i] = heap[p]; pos[heap[i]] = i; i = p;
            }
            heap[i] = x; pos[x] = i;
        }

        static void HeapDown(int[] heap, int[] pos, float[] d, int hn, int i)
        {
            int x = heap[i]; float dx = d[x];
            while (true)
            {
                int ch = 2 * i + 1;
                if (ch >= hn) break;
                if (ch + 1 < hn && d[heap[ch + 1]] < d[heap[ch]]) ch++;
                if (d[heap[ch]] >= dx) break;
                heap[i] = heap[ch]; pos[heap[i]] = i; i = ch;
            }
            heap[i] = x; pos[x] = i;
        }

        // The flesh wave's distances. Every node gets how far it sits along the skin from the
        // inner edge of its own half, walking that half's own edges only, so it never crosses
        // to the other one. The walk starts from the nodes where the halves join (paint in one
        // piece) and from the innermost few nodes of every height band down the inner edge,
        // each started at how far it sits out past its half's innermost line. The whole inner
        // edge sets off together and the fronts roll sideways, out from the middle, on paint in
        // one piece or in two. Run once, in the pose the wave is first wanted in.
        void ClapWaveDist(Vector3[] baked)
        {
            cwDistRuns++;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                const int Bands = 16;
                float[] s = new float[n];
                int[] bin = new int[n];
                float[] sMin = new float[2 * Bands];
                int[] sCnt = new int[2 * Bands];
                for (int b = 0; b < 2 * Bands; b++) sMin[b] = float.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    // how far out from the middle, on its own side
                    float si = clapSide[i] == 0 ? clapU[i] : -clapU[i];
                    float hb = clapHangRest[i] * Bands;
                    int bi = clapLobe[i] * Bands + (hb >= 0f ? Mathf.Min(Bands - 1, (int)hb) : 0);
                    s[i] = si; bin[i] = bi; sCnt[bi]++;
                    if (si < sMin[bi]) sMin[bi] = si;
                }
                // each half's innermost line, from bands with a few nodes in them, so one stray
                // node cannot hold back a whole half
                float[] lMin = { float.MaxValue, float.MaxValue }, lAny = { float.MaxValue, float.MaxValue };
                for (int b = 0; b < 2 * Bands; b++)
                {
                    int l = b / Bands;
                    if (sCnt[b] >= 3 && sMin[b] < lMin[l]) lMin[l] = sMin[b];
                    if (sCnt[b] >= 1 && sMin[b] < lAny[l]) lAny[l] = sMin[b];
                }
                for (int l = 0; l < 2; l++) if (lMin[l] == float.MaxValue) lMin[l] = lAny[l];

                double eSum = 0.0; int eCnt = 0;
                for (int a = 0; a < n; a++)
                {
                    int[] nb = nbr[a];
                    for (int k = 0; k < nb.Length; k++)
                    {
                        int b = nb[k];
                        if (b <= a || clapLobe[b] != clapLobe[a]) continue;
                        eSum += (baked[idx[b]] - baked[idx[a]]).magnitude; eCnt++;
                    }
                }
                float edge = eCnt > 0 ? (float)(eSum / eCnt) : 0f;

                float[] d = new float[n];
                int[] heap = new int[n], pos = new int[n];
                int hn = 0, join = 0;
                int[] seeds = new int[2];
                for (int i = 0; i < n; i++) { d[i] = float.MaxValue; pos[i] = -1; }
                for (int i = 0; i < n; i++)
                {
                    int l = clapLobe[i];
                    float key = float.MaxValue;
                    int[] nb = nbr[i];
                    for (int k = 0; k < nb.Length; k++)
                        if (clapLobe[nb[k]] != l) { key = 0f; join++; break; }
                    if (key > 0f && s[i] <= sMin[bin[i]] + 2f * edge) key = Mathf.Max(0f, s[i] - lMin[l]);
                    if (!(key < float.MaxValue)) continue;
                    // the starts are not all at 0, so each is sifted into place
                    d[i] = key; pos[i] = hn; heap[hn++] = i; HeapUp(heap, pos, d, hn - 1);
                    seeds[l]++;
                }
                ClapWaveWalk(baked, d, heap, pos, hn);

                // one width for both halves (the 95th percentile of each, averaged), so a stray
                // painted tail on one side does not change the speed on that side
                float[] lw = new float[2]; int[] got = new int[2];
                float[] tmp = new float[n];
                for (int l = 0; l < 2; l++)
                {
                    int c = 0;
                    for (int i = 0; i < n; i++) if (clapLobe[i] == l && d[i] < float.MaxValue) tmp[c++] = d[i];
                    got[l] = c;
                    if (c >= 16) { System.Array.Sort(tmp, 0, c); lw[l] = tmp[(int)(0.95f * (c - 1))]; }
                }
                float size = got[0] >= 16 && got[1] >= 16 ? 0.5f * (lw[0] + lw[1]) : got[0] >= 16 ? lw[0] : got[1] >= 16 ? lw[1] : 0f;
                if (!(edge > 0f) || !(size >= 4f * edge))
                {
                    cwFail = true; cwDist = null;
                    Say("[Wobble] clap flesh wave '" + cfg.name + "': no inner edge found, the wave stays off");
                    return;
                }

                // pieces the walk never got to (a loose nipple or areola piece, say). Their nodes
                // within a few edges of skin it did get to on the same half start from that
                // skin's distance plus the gap, and the walk carries on across the piece from them,
                // so the wave crosses it as if it were joined. A piece standing further off takes
                // its nearest skin's distance, and one with no skin of its half nearby how far out
                // it sits
                int unr = 0, left = 0, near = 0;
                for (int i = 0; i < n; i++) if (!(d[i] < float.MaxValue)) unr++;
                int[] from = null;
                if (unr > 0)
                {
                    from = ClapWaveNearest(baked, d, 2f * edge, 1);
                    hn = 0;
                    for (int i = 0; i < n; i++)
                    {
                        int j = from[i];
                        if (j < 0) continue;
                        d[i] = d[j] + (baked[idx[i]] - baked[idx[j]]).magnitude;
                        pos[i] = hn; heap[hn++] = i; HeapUp(heap, pos, d, hn - 1);
                    }
                    ClapWaveWalk(baked, d, heap, pos, hn);
                    for (int i = 0; i < n; i++) if (!(d[i] < float.MaxValue)) left++;
                    from = left > 0 ? ClapWaveNearest(baked, d, 4f * edge, 8) : null;
                }
                float[] cw = new float[n];
                float inv = 1f / size;
                for (int i = 0; i < n; i++)
                {
                    float di = d[i];
                    if (!(di < float.MaxValue))
                    {
                        int j = from[i];
                        if (j >= 0) { di = d[j]; near++; }
                        else { float pl = s[i] - lMin[clapLobe[i]]; di = pl > 0f ? pl : 0f; }
                    }
                    cw[i] = di * inv;
                }
                cwDist = cw; cwSize = size; cwEdge = edge * inv; cwHalf0 = clapHalf;
                ClapWaveOrder();
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Say("[Wobble] clap flesh wave '" + cfg.name + "': inner edge " + seeds[0] + "/" + seeds[1] + " nodes (" + join
                    + " where the halves join), size " + (size * 1000f).ToString("0.0") + " mm, edge " + (edge * 1000f).ToString("0.00")
                    + " mm, " + unr + " not reached (" + (unr - left) + " carried across, " + near + " from the nearest skin, "
                    + (left - near) + " by how far out), " + ms.ToString("0.0") + " ms");
            }
            catch (System.Exception ex)
            {
                cwFail = true; cwDist = null;
                Say("[Wobble] clap flesh wave '" + cfg.name + "': could not measure (" + ex.GetType().Name + "), the wave stays off");
            }
        }

        // shortest walks along the region's edges from the nodes already in the heap, never onto
        // a node of the other half or one an earlier walk finished
        void ClapWaveWalk(Vector3[] baked, float[] d, int[] heap, int[] pos, int hn)
        {
            while (hn > 0)
            {
                int a = heap[0];
                pos[a] = -2;
                hn--;
                if (hn > 0) { heap[0] = heap[hn]; pos[heap[0]] = 0; HeapDown(heap, pos, d, hn, 0); }
                Vector3 pa = baked[idx[a]];
                float da = d[a]; int la = clapLobe[a];
                int[] nb = nbr[a];
                for (int k = 0; k < nb.Length; k++)
                {
                    int b = nb[k];
                    if (pos[b] == -2 || clapLobe[b] != la) continue;
                    float nd = da + (baked[idx[b]] - pa).magnitude;
                    if (!(nd < d[b])) continue;
                    d[b] = nd;
                    if (pos[b] < 0) { pos[b] = hn; heap[hn++] = b; }
                    HeapUp(heap, pos, d, pos[b]);
                }
            }
        }

        // for every node no walk has reached, the nearest node on the same half that one did,
        // looked up on a grid of those: -1 when there is none within maxRing cells, and for the
        // rest once the work passes a cap (a few tens of milliseconds) that only large loose
        // pieces standing well off the skin could reach
        int[] ClapWaveNearest(Vector3[] baked, float[] d, float cell, int maxRing)
        {
            Dictionary<long, int> head = new Dictionary<long, int>();
            int[] next = new int[n], from = new int[n];
            for (int i = 0; i < n; i++)
            {
                from[i] = -1;
                if (!(d[i] < float.MaxValue)) continue;
                long key = CwCell(baked[idx[i]], cell, 0, 0, 0, clapLobe[i]);
                int h;
                next[i] = head.TryGetValue(key, out h) ? h : -1;
                head[key] = i;
            }
            int looks = 0;
            for (int i = 0; i < n && looks < 1000000; i++)
            {
                if (d[i] < float.MaxValue) continue;
                Vector3 p = baked[idx[i]];
                int l = clapLobe[i], best = -1;
                float bd = float.MaxValue;
                for (int r = 0; r <= maxRing; r++)
                {
                    for (int dx = -r; dx <= r; dx++)
                        for (int dy = -r; dy <= r; dy++)
                            for (int dz = -r; dz <= r; dz++)
                            {
                                // only the shell r cells out; the inside was looked at already
                                if (dx != -r && dx != r && dy != -r && dy != r && dz != -r && dz != r) continue;
                                looks++;
                                int h;
                                if (!head.TryGetValue(CwCell(p, cell, dx, dy, dz, l), out h)) continue;
                                for (int j = h; j >= 0; j = next[j])
                                {
                                    looks++;
                                    if (clapLobe[j] != l) continue;
                                    float q2 = (baked[idx[j]] - p).sqrMagnitude;
                                    if (q2 < bd) { bd = q2; best = j; }
                                }
                            }
                    // anything further out is at least r cells away
                    float rr = r * cell;
                    if (best >= 0 && bd <= rr * rr) break;
                }
                from[i] = best;
            }
            return from;
        }

        static long CwCell(Vector3 p, float cell, int dx, int dy, int dz, int lobe)
        {
            long x = Mathf.FloorToInt(p.x / cell) + dx + 1048576, y = Mathf.FloorToInt(p.y / cell) + dy + 1048576;
            long z = Mathf.FloorToInt(p.z / cell) + dz + 1048576;
            return ((x * 2097152L + y) * 2097152L + z) * 2L + lobe;
        }

        // the wave's width, in widths of a half: never under three edges, or the mesh shows
        // through it, and never so narrow that one computed frame moves it more than about two
        // thirds of its width, or it flickers from frame to frame instead of rolling
        float ClapWaveWidth(float sp)
        {
            return Mathf.Max(Mathf.Max(cfg.clapWaveWidth, 3f * cwEdge), 1.5f * sp * cwPdt);
        }

        // a width of a half in metres right now: follows a change of scale from the next knock
        float ClapWaveScale()
        {
            return cwSize * Mathf.Clamp(clapHalf / cwHalf0, 0.25f, 4f);
        }

        // ---- per-node numbers for the output pass

        float[] rpx, rpy, rpz;

        // The ripple waves (the clap's knock ripple and the liquid mode share them): what they
        // add along each node's normal, summed over the live waves, in a pass of its own.
        //
        // Every wave is sin(2 pi (r / lambda - 8 t)) exp(-6 r) for a node r from its centre. The
        // library sin and exp were nearly all of the cost, and only r differs from node to
        // node: sin(a - b) = sin a cos b - cos a sin b with a = 2 pi r / lambda, so
        // S(r) = sin(a) exp(-6 r) and C(r) = cos(a) exp(-6 r) are tabulated once for the current
        // lambda (about 500 steps to a wavelength, linear between, good to a few 1e-5 of the
        // wave's height) and each wave only turns them by its own cos b and sin b.
        void RipplePass(Vector3[] baked, Vector3[] normals, float liqLambda, int nw)
        {
            if (rpx == null || rpx.Length != n) { rpx = new float[n]; rpy = new float[n]; rpz = new float[n]; }
            if (rpAE == null || rpAE.Length < nw) { rpAE = new float[Mathf.Max(8, nw)]; rpCb = new float[rpAE.Length]; rpSb = new float[rpAE.Length]; }
            for (int k = 0; k < nw; k++)
            {
                rpAE[k] = wvAmp[k] * wvEnv[k];
                double b = 2.0 * System.Math.PI * (double)(wvT[k] * 8f);
                rpCb[k] = (float)System.Math.Cos(b); rpSb[k] = (float)System.Math.Sin(b);
            }
            RippleProfile(liqLambda);
            rpBaked = baked; rpNormals = normals; rpLam = liqLambda; rpNw = nw;
            if (rpBody == null) rpBody = new System.Action<int, int>(RippleRange);
            // every node writes only its own slot, so wide or not the numbers are the same
            SoftBodySuite.Field.ParallelLoop.For(n, 2048, rpBody);
            rpBaked = null; rpNormals = null;
        }

        Vector3[] rpBaked, rpNormals; float rpLam; int rpNw; float[] rpAE, rpCb, rpSb;
        System.Action<int, int> rpBody;
        float[] rpProf; float rpProfLam = -1f, rpInvDr; int rpProfN;
        const float RipReach = 1.2f;            // metres from a wave's centre the table covers

        // S(r), C(r) side by side, built by stepping the angle and the decay (in double, so
        // thirty thousand steps drift by under 1e-11)
        void RippleProfile(float lambda)
        {
            if (rpProf != null && rpProfLam == lambda) return;
            // a wavelength that is not a sane number gets no table: every node then uses the formula
            if (!(lambda >= 1e-3f && lambda <= 10f)) { rpProfN = 0; rpProfLam = lambda; return; }
            double dr = System.Math.Max(lambda / 512.0, RipReach / 16384.0);
            int cnt = (int)(RipReach / dr) + 2;
            if (rpProf == null || rpProf.Length < 2 * (cnt + 1)) rpProf = new float[2 * (cnt + 1)];
            double ds = System.Math.Sin(2.0 * System.Math.PI * dr / lambda), dc = System.Math.Cos(2.0 * System.Math.PI * dr / lambda), de = System.Math.Exp(-6.0 * dr);
            double sn = 0.0, cs = 1.0, ex = 1.0;
            for (int i = 0; i <= cnt; i++)
            {
                rpProf[2 * i] = (float)(sn * ex); rpProf[2 * i + 1] = (float)(cs * ex);
                double s2 = sn * dc + cs * ds, c2 = cs * dc - sn * ds;
                sn = s2; cs = c2; ex *= de;
            }
            rpProfN = cnt; rpInvDr = (float)(1.0 / dr); rpProfLam = lambda;
        }

        void RippleRange(int lo, int hi)
        {
            Vector3[] baked = rpBaked, normals = rpNormals;
            float liqLambda = rpLam; int nw = rpNw;
            float[] pX = wvPx, pY = wvPy, pZ = wvPz, tT = wvT, aE = rpAE, cB = rpCb, sB = rpSb;
            float[] pf = rpProf; float idr = rpInvDr; int pn = rpProfN;
            bool exact = clapExactMath;
            for (int i = lo; i < hi; i++)
            {
                int vi = idx[i];
                if (vi >= baked.Length) continue;
                Vector3 target = baked[vi];
                float tx = target.x, ty = target.y, tz = target.z;
                float wi = w[i];
                float sum = 0f;
                for (int kk = 0; kk < nw; kk++)
                {
                    float dx = tx - pX[kk], dy = ty - pY[kk], dz = tz - pZ[kk];
                    float r = (float)System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    float u = r * idr;
                    if (u < pn && !exact)
                    {
                        int q = (int)u, j = 2 * q;
                        float f = u - q;
                        float sv = pf[j] + (pf[j + 2] - pf[j]) * f, cv = pf[j + 1] + (pf[j + 3] - pf[j + 1]) * f;
                        sum = sum + (sv * cB[kk] - cv * sB[kk]) * aE[kk];
                    }
                    else
                    {
                        // beyond the table (or not a number): the formula itself
                        float phase = (r / liqLambda) - tT[kk] * 8f;
                        sum = sum + Mathf.Sin(phase * Mathf.PI * 2f) * Mathf.Exp(-r * 6f) * aE[kk];
                    }
                }
                sum = sum * wi;
                Vector3 nrm = normals[vi];
                rpx[i] = nrm.x * sum; rpy[i] = nrm.y * sum; rpz[i] = nrm.z * sum;
            }
        }

        static readonly float[] RipExp = MakeRipExp();
        static float[] MakeRipExp() { float[] t = new float[2306]; for (int k = 0; k < t.Length; k++) t[k] = (float)System.Math.Exp(-k / 256.0); return t; }

        // how much of its lobe's motion each node takes (middle strip x hang x paint). Worked
        // out again only when the geometry refresh or one of the two sliders behind it changed
        void ClapKcEnsure(float midW, float hang)
        {
            if (clapKc != null && clapKc.Length == n && clapKcVer == clapGeoVer && clapKcMid == midW && clapKcHang == hang) return;
            if (clapKc == null || clapKc.Length != n) clapKc = new float[n];
            for (int i = 0; i < n; i++)
            {
                float mu = Mathf.Clamp01(clapStrip[i] / midW);
                clapKc[i] = mu * mu * (3f - 2f * mu) * Mathf.Lerp(1f, clapHangT[i], hang) * w[i];
            }
            clapKcVer = clapGeoVer; clapKcMid = midW; clapKcHang = hang;
        }

        // the nodes in order of their distance along the skin, so a wave front is a stretch of them
        void ClapWaveOrder()
        {
            cwOrder = new int[n]; cwSorted = (float[])cwDist.Clone();
            for (int i = 0; i < n; i++) cwOrder[i] = i;
            System.Array.Sort(cwSorted, cwOrder);
            cwAcc = new float[n]; cwK = new float[n]; cwFadeW = new float[n]; cwStamp = new int[n]; cwTouched = new int[n];
            cwTouchedN = 0; cwStampNow = 0; cwFadeKey = -1f;
        }

        // leaves cwK all zero again (the nodes the last sparse frame touched, or all of it after
        // a dense one)
        void ClapWaveClear()
        {
            if (cwK == null) return;
            if (cwDense) { System.Array.Clear(cwK, 0, n); cwDense = false; }
            else for (int t = 0; t < cwTouchedN; t++) cwK[cwTouched[t]] = 0f;
            cwTouchedN = 0;
        }

        // first slot of a sorted array holding x or more
        static int CwLower(float[] a, float x)
        {
            int lo = 0, hi = a.Length;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (a[mid] < x) lo = mid + 1; else hi = mid; }
            return lo;
        }

        // This frame's flesh wave: cwK[i] becomes what the output adds along node i's normal.
        // A front covers a stretch of the distance order. When the fronts together cover a third
        // of the nodes or fewer, only those are visited (and only they cleared next frame); past
        // that it is cheaper to run every node in order, split over the cores like the ripple.
        // Either way each node adds its waves in the same order and with the same tests the
        // original per-node loop used.
        void ClapWaveBand(int ncw, float reach, float tap, float inv, float fade)
        {
            if (cwFadeKey != fade)
            {
                for (int i = 0; i < n; i++) cwFadeW[i] = Mathf.Exp(-cwDist[i] * fade);
                cwFadeKey = fade;
            }
            float hw = 3f / inv, pad = hw * 0.01f + 1e-4f;
            int cover = 0;
            for (int ev = 0; ev < ncw; ev++)
            {
                cwJ0[ev] = CwLower(cwSorted, cwFront[ev] - hw - pad); cwJ1[ev] = CwLower(cwSorted, cwFront[ev] + hw + pad);
                cover += cwJ1[ev] - cwJ0[ev];
            }
            if (cover > n / 3)
            {
                cwBN = ncw; cwBReach = reach; cwBTap = tap; cwBInv = inv;
                if (cwDenseBody == null) cwDenseBody = new System.Action<int, int>(ClapWaveDense);
                SoftBodySuite.Field.ParallelLoop.For(n, 2048, cwDenseBody);
                cwDense = true; cwTouchedN = 0;
                return;
            }
            ClapWaveClear();
            cwStampNow++;
            float[] eT = RipExp;
            for (int ev = 0; ev < ncw; ev++)
            {
                float front = cwFront[ev], scl = cwScl[ev];
                for (int j = cwJ0[ev]; j < cwJ1[ev]; j++)
                {
                    float cwd = cwSorted[j];
                    if (!(cwd < reach)) break;
                    float cwu = (front - cwd) * inv;
                    if (cwu > 3f || cwu < -3f) continue;
                    int i = cwOrder[j];
                    float cwu2 = cwu * cwu;
                    // exp(-cwu2) from the table (cwu2 is never over 9 here)
                    float cwr;
                    if (cwu2 <= 9f && !clapExactMath) { float es = cwu2 * 256f; int eq = (int)es; cwr = (2f * cwu2 - 1f) * (eT[eq] + (eT[eq + 1] - eT[eq]) * (es - eq)); }
                    else cwr = (2f * cwu2 - 1f) * Mathf.Exp(-cwu2);
                    if (cwStamp[i] != cwStampNow) { cwStamp[i] = cwStampNow; cwAcc[i] = 0f; cwTouched[cwTouchedN++] = i; }
                    cwAcc[i] = cwAcc[i] + cwr * scl;
                }
            }
            for (int t = 0; t < cwTouchedN; t++)
            {
                int i = cwTouched[t];
                float cwt = (reach - cwDist[i]) * tap;
                cwt = cwt < 0f ? 0f : (cwt > 1f ? 1f : cwt);
                float cwf = cwFadeW[i] * (cwt * cwt * (3f - 2f * cwt));
                cwK[i] = cwAcc[i] * cwf * clapKc[i];
            }
        }

        int[] cwJ0 = new int[CwMax], cwJ1 = new int[CwMax];
        int cwBN; float cwBReach, cwBTap, cwBInv;
        bool cwDense;
        System.Action<int, int> cwDenseBody;

        // every node in order: the same sums and tests as the original loop, with the table exp
        void ClapWaveDense(int lo, int hi)
        {
            float[] eT = RipExp;
            int ncw = cwBN; float reach = cwBReach, tap = cwBTap, inv = cwBInv;
            bool exact = clapExactMath;
            for (int i = lo; i < hi; i++)
            {
                float kc = clapKc[i], cwd = cwDist[i], res = 0f;
                if (kc != 0f && cwd < reach)
                {
                    float cws = 0f; bool hit = false;
                    for (int ev = 0; ev < ncw; ev++)
                    {
                        float cwu = (cwFront[ev] - cwd) * inv;
                        if (cwu > 3f || cwu < -3f) continue;
                        float cwu2 = cwu * cwu, cwr;
                        if (cwu2 <= 9f && !exact) { float es = cwu2 * 256f; int eq = (int)es; cwr = (2f * cwu2 - 1f) * (eT[eq] + (eT[eq + 1] - eT[eq]) * (es - eq)); }
                        else cwr = (2f * cwu2 - 1f) * Mathf.Exp(-cwu2);
                        cws = cws + cwr * cwScl[ev];
                        hit = true;
                    }
                    if (hit)
                    {
                        float cwt = (reach - cwd) * tap;
                        cwt = cwt < 0f ? 0f : (cwt > 1f ? 1f : cwt);
                        float cwf = cwFadeW[i] * (cwt * cwt * (3f - 2f * cwt));
                        res = cws * cwf * kc;
                    }
                }
                cwK[i] = res;
            }
        }

        // ---- the flesh wave, shared with SoftDent's shader (ClapWaveFeed). Main thread, worker idle.

        public bool ClapWaveShareable
        {
            get
            {
                return cwDist != null && cwDist.Length == n && clapStrip != null && clapStrip.Length == n
                    && clapHangT != null && clapHangT.Length == n && clapSide != null && clapSide.Length == n
                    && members != null && clapLat.sqrMagnitude > 0.5f;
            }
        }

        /// <summary>
        /// Two per mesh vertex into <paramref name="dst"/>: distance from the inner edge in widths
        /// of a half, then the wave's weight there (the output's, from the middle strip, the hang
        /// and the paint), negative on the second half. Vertices outside the region are left alone.
        /// </summary>
        public void ClapWaveVerts(float[] dst)
        {
            float hang = Mathf.Clamp01(cfg.clapHang);
            float midW = Mathf.Max(1e-4f, Mathf.Clamp01(cfg.clapMid) * clapHalf);
            ClapKcEnsure(midW, hang);
            for (int i = 0; i < n; i++)
            {
                float kc = clapKc[i];
                float sgn = clapSide[i] == 0 ? 1f : -1f;
                int[] mem = members[i];
                for (int k = 0; k < mem.Length; k++)
                {
                    int v = mem[k];
                    if (v < 0 || 2 * v + 1 >= dst.Length) continue;
                    dst[2 * v] = cwDist[i];
                    dst[2 * v + 1] = kc * sgn;
                }
            }
        }

        /// <summary>This frame's waves in world units, in the ClapWaveFeed.frame layout.</summary>
        public void ClapWaveFrame(float[] f, Transform tr)
        {
            float ws = tr != null ? Mathf.Max(1e-6f, tr.lossyScale.x) : 1f;
            int nn = Mathf.Min(cwOutN, Mathf.Min(CwMax, 4));
            f[0] = nn; f[1] = cwOutReach; f[2] = cwOutFade; f[3] = cwOutTap; f[4] = cwOutInv;
            f[5] = ClapWaveScale() * ws;
            Vector3 ax = tr != null ? tr.TransformDirection(clapLat) : clapLat;
            ax = ax.sqrMagnitude > 1e-12f ? ax.normalized : Vector3.right;
            f[6] = ax.x; f[7] = ax.y; f[8] = ax.z;
            for (int k = 0; k < 4; k++)
            {
                f[9 + k] = k < nn ? cwFront[k] : 0f;
                f[13 + k] = k < nn ? cwScl[k] * ws : 0f;
            }
        }

        void ClapWaveAge(float dt)
        {
            float sp = Mathf.Max(0.05f, cfg.clapWaveSpeed);
            // gone once its back edge has passed the reach
            float life = Mathf.Min(8f, (Mathf.Max(0.05f, cfg.clapWaveReach) + 3f * ClapWaveWidth(sp)) / sp);
            int live = 0;
            for (int k = 0; k < CwMax; k++)
            {
                if (cwEn[k] <= 0f) continue;
                cwAge[k] += dt;
                if (cwAge[k] > life) { cwEn[k] = 0f; cwAge[k] = 0f; } else live++;
            }
            cwLive = live;
        }

        // a knock: the harder they come together, the deeper the wave. vRef is the closing speed,
        // in widths of a half per second, that makes a full one. How fast they meet depends far
        // more on the other clap settings than on the clap itself (a wide gap with the circle on
        // meets about twenty times faster than touching halves with it off), so the wave follows
        // the square root of it: harder still means deeper, and it shows at any settings
        void ClapWaveKnock(float closing, float age0, float vRef)
        {
            if (cwDist == null || cwDist.Length != n) return;
            float m = ClapWaveScale();
            if (!(m > 0f)) return;
            cwLastC = closing;
            ClapWavePush(Mathf.Min(1.5f, Mathf.Sqrt(Mathf.Max(0f, -closing / (vRef * m)))), age0, m);
        }

        void ClapWavePush(float e, float age0, float m)
        {
            cwLastE = e;
            if (!(e > 1e-3f)) return;
            int slot = -1;
            if (cwLive > 0 && simT - cwLastT < 0.1f)
            {
                // the same knock seen again a moment later adds nothing. A harder one is a knock of
                // its own and gets its own wave from the middle: moving the running one back there
                // would make it jump
                float young = float.MaxValue;
                for (int k = 0; k < CwMax; k++) if (cwEn[k] > 0f && cwAge[k] < young) { young = cwAge[k]; slot = k; }
                if (slot >= 0 && !(e > cwEn[slot])) return;
                slot = -1;
            }
            // a new knock always gets in: into a free slot, or else over the one that has faded most
            float sp = Mathf.Max(0.05f, cfg.clapWaveSpeed), reach = Mathf.Max(0.05f, cfg.clapWaveReach), fade = Mathf.Max(0f, cfg.clapWaveFade);
            float weak = float.MaxValue;
            for (int k = 0; k < CwMax; k++)
            {
                if (cwEn[k] <= 0f) { slot = k; break; }
                float now = cwEn[k] * Mathf.Exp(-fade * Mathf.Min(sp * cwAge[k], reach));
                if (now < weak) { weak = now; slot = k; }
            }
            if (slot < 0) slot = 0;
            cwAge[slot] = age0; cwEn[slot] = e; cwM[slot] = m; cwLastT = simT;
            int live = 0;
            for (int k = 0; k < CwMax; k++) if (cwEn[k] > 0f) live++;
            cwLive = live;
        }

        void StepClap(Vector3[] baked, Vector3[] normals, float dt, Vector3 localDown, bool teleport, float dmul)
        {
            Vector3 up = -localDown;
            // a flesh wave that could not be measured is tried again once it is switched off and on
            bool cwWant = cfg.clapWave > 0.001f;
            if (cwWant && !cwWantPrev) cwFail = false;
            cwWantPrev = cwWant;
            // a few early refreshes are checked against the original (every 600th step, the first 8)
            if (ClapChecksOn && clapGeoChecks < 8 && (++clapChkTick % 600) == 41) { clapGeoChecks++; clapGeoChkDue = true; }
            if (clapU == null || clapU.Length != n || simT - clapFT > 0.25f) { clapFT = simT; ClapGeometry(baked, normals, up); }
            if (cwLive > 0) ClapWaveAge(dt);
            if (clapWaveKick != cwKickSeen)
            {
                cwKickSeen = clapWaveKick;
                if (cwWant && cwDist != null && cwDist.Length == n) ClapWavePush(1f, 0f, ClapWaveScale());
            }

            // inertia: the lobes lag behind every change in how fast the chest moves. Speed is
            // taken over the time since the skinned pose last changed, so substeps that see
            // the same frame again add nothing, and lightly smoothed, because tracking and
            // keyframed motion arrive in steps that would otherwise rattle them.
            Vector3 dv = Vector3.zero;
            clapAccT += dt;
            Vector3 cen = lastCentroid;
            if (clapAnchor != null)
            {
                // summed per component, in the same order the Vector3 sum took
                float cax = 0f, cay = 0f, caz = 0f;
                int[] av = clapAnchorVi;
                for (int k = 0; k < av.Length; k++) { Vector3 p = baked[av[k]]; cax = cax + p.x; cay = cay + p.y; caz = caz + p.z; }
                cen = new Vector3(cax, cay, caz);
                cen /= clapAnchor.Length;
            }
            float sm = Mathf.Max(0f, cfg.clapSmooth);
            if (cen != clapLastCen)
            {
                bool jump = teleport || (cen - clapLastCen).sqrMagnitude > 0.04f;
                Vector3 vel = jump ? Vector3.zero : (cen - clapLastCen) / Mathf.Max(1e-4f, clapAccT);
                if (sm > 1e-4f && clapPrevOk) vel = Vector3.Lerp(clapPrevVel, vel, 1f - Mathf.Exp(-clapAccT / sm));
                if (!jump && clapPrevOk)
                {
                    dv = vel - clapPrevVel;
                    // a pose pop, not motion: start over from it instead of leaking it out later
                    if (dv.sqrMagnitude > 9f) { dv = Vector3.zero; vel = Vector3.zero; jump = true; }
                }
                if (!jump) clapGapT = Mathf.Min(clapAccT, 0.3f);
                clapPrevVel = vel; clapPrevOk = !jump;
                clapLastCen = cen; clapAccT = 0f;
            }
            else if (clapPrevOk && clapAccT > Mathf.Max(0.1f, 3f * clapGapT))
            {
                // the pose has held perfectly still for a while: that is a stop, so it lands
                // now instead of whenever the next movement comes
                Vector3 vel = sm > 1e-4f ? clapPrevVel * Mathf.Exp(-clapAccT / sm) : Vector3.zero;
                dv = vel - clapPrevVel;
                if (dv.sqrMagnitude > 9f) dv = Vector3.zero;
                clapPrevVel = vel; clapAccT = 0f;
            }
            // the clap amount scales how hard the body throws them, so the meeting point
            // stays where the skin really is at any setting
            float lift = Mathf.Max(0f, cfg.clapLift);
            Vector3 kick = -Mathf.Max(0f, cfg.clap) * (up * (Vector3.Dot(dv, up) * lift)
                           + clapLat * (Vector3.Dot(dv, clapLat) * Mathf.Max(0f, cfg.clapSide))
                           + clapFwd * (Vector3.Dot(dv, clapFwd) * lift * 0.5f));
            // real pairs never move as exact mirror images: one side throws a little harder
            // and swings a little faster, so they drift out of step and meet off the beat
            float ue = Mathf.Clamp01(cfg.clapUneven);
            clapV[0] += kick * (1f + 0.12f * ue); clapV[1] += kick * (1f - 0.12f * ue);

            // each lobe's own axes: A is the throw, up and leaning outward (spread above 0) or
            // inward (below 0) and a little forward; B is the in/out swing across it; C is what
            // is left over (front to back), sprung like A
            float beta = Mathf.Clamp(cfg.clapSpread, -1f, 1f) * 60f * Mathf.Deg2Rad;
            float sinB = Mathf.Sin(beta), cosB = Mathf.Cos(beta);
            Vector3 tilt = clapFwd * (Mathf.Clamp01(cfg.clapForward) * 0.6f);
            for (int s = 0; s < 2; s++)
            {
                Vector3 outw = s == 0 ? clapLat : -clapLat;
                Vector3 a = (up * cosB + outw * sinB + tilt).normalized;
                Vector3 b = outw * cosB - up * sinB;
                b = (b - a * Vector3.Dot(b, a)).normalized;
                clapAxA[s] = a; clapAxB[s] = b; clapAxC[s] = Vector3.Cross(a, b).normalized;
            }
            // with the circle on, the loop carries the in/out. The part of an up/down kick that
            // the leaning throw hands to the in/out swing would splay them at the bottom, right
            // where the loop brings them back in, so it is cut: half at circle 1, all at 2
            float circ = Mathf.Max(0f, cfg.clapCircle);
            bool circOn = circ > 0.001f;
            if (circOn)
            {
                float cut = Mathf.Min(1f, 0.5f * circ);
                Vector3 kUp = up * (-Mathf.Max(0f, cfg.clap) * Vector3.Dot(dv, up) * lift);
                for (int s = 0; s < 2; s++)
                {
                    float kb = Vector3.Dot(kUp, clapAxB[s]) * (s == 0 ? 1f + 0.12f * ue : 1f - 0.12f * ue);
                    clapV[s] -= clapAxB[s] * (kb * cut);
                }
            }

            float wl = 2f * Mathf.PI * 1.5f * Mathf.Max(0.05f, cfg.clapLiftSpeed);
            float wsw = 2f * Mathf.PI * 1.3f * Mathf.Max(0.05f, cfg.clapSwingSpeed);
            float wc = 2f * Mathf.PI * Mathf.Lerp(22f, 6f, Mathf.Clamp01(cfg.clapSquash));
            float cDamp = (1f - Mathf.Clamp01(cfg.clapBounce)) * 2f * wc;   // 1 = springs straight back, 0 = stops dead
            float gap = Mathf.Max(0f, cfg.clapGap) * 0.01f;
            // the throw piles up against soft stops at the top and bottom and holds there, which
            // is what gives the snap-and-hold look instead of a smooth sine
            float top = Mathf.Max(0.005f, cfg.clapReach), bottom = Mathf.Max(0.005f, cfg.clapDrop);
            float wStop = 2f * Mathf.PI * Mathf.Lerp(3f, 18f, Mathf.Clamp01(cfg.clapSnap));
            float slam = Mathf.Clamp(cfg.clapSlam, 1f, 3f);
            float limit = 2f * Mathf.Max(top, bottom) + 0.05f;
            int st = SpringSteps(Mathf.Max(Mathf.Max(wl * slam, wsw), Mathf.Max(wc, wStop)), dt);
            float h = dt / st;
            float da = Mathf.Exp(-Mathf.Max(0.02f, cfg.clapLiftDamp) * 6f * h * dmul);
            float db = Mathf.Exp(-Mathf.Max(0.02f, cfg.clapSwingDamp) * 6f * h * dmul);
            // circle: each lobe's in/out follows its own up/down shifted by up to about a
            // quarter swing (65 degrees at direction 1), worked out from where it is and how
            // fast it moves, so the loop turns the same way at any tempo and dies with the swing.
            // The speed is scaled by how fast that lobe has been swinging lately, not by the
            // lift spring's own rate, which can be far off the body's tempo: scaled by that, the
            // shift is many times too big at a low lift speed and next to nothing at a high one
            float cPh = Mathf.Clamp(cfg.clapCircleDir, -1f, 1f) * 65f * Mathf.Deg2Rad;
            float cPos = 0.9f * circ * Mathf.Cos(cPh), cVel = 0.9f * circ * Mathf.Sin(cPh);
            float cEase = 1f - Mathf.Exp(-h / 0.03f), cAvg = 1f - Mathf.Exp(-h / 0.6f);
            for (int q = 0; q < st; q++)
            {
                for (int s = 0; s < 2; s++)
                {
                    Vector3 x = clapQ[s], v = clapV[s], a = clapAxA[s], b = clapAxB[s], c = clapAxC[s];
                    float fm = s == 0 ? 1f + 0.1f * ue : 1f - 0.1f * ue;
                    float kl = wl * wl * fm * fm, ks = wsw * wsw * fm * fm;
                    float xa = Vector3.Dot(x, a), va = Vector3.Dot(v, a);
                    // coming back down from a throw is quicker than the throw went up. The
                    // stiffer spring hands the lobe extra energy, which is paid back in one go
                    // when the slam ends, or every bounce would come back bigger than the last
                    bool slamNow = xa > 0f && va < 0f;
                    if (slamNow != clapSlamOn[s])
                    {
                        float jumpE = 0.5f * (slam * slam - 1f) * kl * xa * xa;
                        if (slamNow) clapDebt[s] = jumpE;
                        else
                        {
                            // turned back up above rest: the softer spring already gave some back
                            if (xa > 0f) clapDebt[s] -= jumpE;
                            if (clapDebt[s] > 0f)
                            {
                                float vaa = Vector3.Dot(v, a), ke = 0.5f * vaa * vaa;
                                if (ke > 1e-12f) { float take = Mathf.Min(clapDebt[s], ke); v -= a * (vaa * (1f - Mathf.Sqrt(1f - take / ke))); clapDebt[s] -= take; }
                                float ke2 = 0.5f * v.sqrMagnitude;
                                if (clapDebt[s] > 0f && ke2 > 1e-12f) v *= Mathf.Sqrt(1f - Mathf.Min(clapDebt[s], ke2) / ke2);
                            }
                            clapDebt[s] = 0f;
                        }
                        clapSlamOn[s] = slamNow;
                    }
                    float ka = slamNow ? kl * slam * slam : kl;
                    v -= (a * (ka * xa) + b * (ks * Vector3.Dot(x, b)) + c * (kl * Vector3.Dot(x, c))) * h;
                    if (xa > top) v -= a * ((wStop * wStop * (xa - top) + wStop * Mathf.Max(0f, va)) * h);
                    else if (xa < -bottom) v -= a * ((wStop * wStop * (xa + bottom) + wStop * Mathf.Min(0f, va)) * h);
                    // and they can only swing out so far
                    Vector3 outw = s == 0 ? clapLat : -clapLat;
                    float xo = Vector3.Dot(x, outw);
                    if (xo > top) v -= outw * ((wStop * wStop * (xo - top) + wStop * Mathf.Max(0f, Vector3.Dot(v, outw))) * h);
                    v = a * (Vector3.Dot(v, a) * da) + b * (Vector3.Dot(v, b) * db) + c * (Vector3.Dot(v, c) * da);
                    clapDebt[s] *= da * da;
                    clapV[s] = v;
                }
                // soft contact between the inner faces
                float pen = -gap - (Vector3.Dot(clapQ[0], clapLat) - Vector3.Dot(clapQ[1], clapLat));
                if (pen > 0f)
                {
                    float closing = Vector3.Dot(clapV[0], clapLat) - Vector3.Dot(clapV[1], clapLat);   // < 0 = coming together
                    // with the circle on, the knock is counted where they are drawn meeting
                    if (!clapTouching && closing < -0.05f && !circOn)
                    {
                        clapHits++;
                        if (cfg.clapRipple > 0.001f)
                        {
                            Wave wv; wv.pos = clapMid; wv.t = 0f;
                            wv.amp = Mathf.Min(0.03f, -closing * 0.05f) * cfg.clapRipple * Mathf.Min(1f, cfg.clap);
                            waves.Add(wv); if (waves.Count > 6) waves.RemoveAt(0);
                        }
                        // the wave starts from the moment of the knock, the rest of this step ago
                        if (cfg.clapWave > 0.001f) ClapWaveKnock(closing, (st - 1 - q) * h, 1.75f);
                    }
                    float f = (wc * wc * pen - cDamp * closing) * 0.5f * h;
                    if (f > 0f) { clapV[0] += clapLat * f; clapV[1] -= clapLat * f; }
                    clapTouching = true;
                }
                else clapTouching = false;
                for (int s = 0; s < 2; s++)
                {
                    clapQ[s] += clapV[s] * h;
                    float m = clapQ[s].magnitude;
                    if (m > limit)
                    {
                        Vector3 dir = clapQ[s] / m;
                        clapQ[s] = dir * limit;
                        float vr = Vector3.Dot(clapV[s], dir);
                        if (vr > 0f) clapV[s] -= dir * vr;
                    }
                }
                if (circOn)
                    for (int s = 0; s < 2; s++)
                    {
                        float u = Vector3.Dot(clapQ[s], up), vu = Vector3.Dot(clapV[s], up);
                        clapUMean[s] += (u - clapUMean[s]) * cAvg;
                        float du = u - clapUMean[s];
                        clapUVar[s] += (du * du - clapUVar[s]) * cAvg;
                        clapVVar[s] += (vu * vu - clapVVar[s]) * cAvg;
                        // swing rate (rad/s); with no swing yet it reads as the lift spring's
                        float om = Mathf.Sqrt((clapVVar[s] + 1e-6f * wl * wl) / (clapUVar[s] + 1e-6f));
                        float aim = cPos * u - cVel * vu / Mathf.Clamp(om, 3f, 60f);
                        clapCirc[s] += (aim - clapCirc[s]) * cEase;
                    }
            }
            // whatever has decayed to nothing becomes an exact zero: left to decay on, the numbers
            // turn denormal and every multiply the output pass does with them takes ~100 cycles
            for (int s = 0; s < 2; s++)
            {
                clapQ[s] = ClapZero(clapQ[s]); clapV[s] = ClapZero(clapV[s]);
                clapCirc[s] = ClapZero(clapCirc[s]); clapDebt[s] = ClapZero(clapDebt[s]);
                clapUMean[s] = ClapZero(clapUMean[s]); clapUVar[s] = ClapZero(clapUVar[s]); clapVVar[s] = ClapZero(clapVVar[s]);
            }
            clapPrevVel = ClapZero(clapPrevVel);
            clapPen = Mathf.Max(0f, -gap - (Vector3.Dot(clapQ[0], clapLat) - Vector3.Dot(clapQ[1], clapLat)));
            if (circOn) ClapShowCircle(gap, top, dt);
            else
            {
                clapShow[0] = clapQ[0]; clapShow[1] = clapQ[1];
                clapCirc[0] = clapCirc[1] = 0f;
                clapShowLat = Vector3.Dot(clapQ[0], clapLat) - Vector3.Dot(clapQ[1], clapLat); clapShowTouch = clapPen > 0f;
            }
            if (clapTrace)
                Say("[Clap] '" + cfg.name + "' t=" + simT.ToString("0.000")
                    + " out " + (Vector3.Dot(clapQ[0], clapLat) * 100f).ToString("0.0") + "/" + (-Vector3.Dot(clapQ[1], clapLat) * 100f).ToString("0.0")
                    + " up " + (Vector3.Dot(clapQ[0], up) * 100f).ToString("0.0") + "/" + (Vector3.Dot(clapQ[1], up) * 100f).ToString("0.0")
                    + " pen " + (clapPen * 100f).ToString("0.00") + " hits " + clapHits + " dvUp " + Vector3.Dot(dv, up).ToString("0.000")
                    + (circOn ? " shown " + (Vector3.Dot(clapShow[0], clapLat) * 100f).ToString("0.0") + "/" + (-Vector3.Dot(clapShow[1], clapLat) * 100f).ToString("0.0") : "")
                    + (cfg.clapWave > 0.001f ? " wave " + cwLive + " e " + cwLastE.ToString("0.00") + " closing " + cwLastC.ToString("0.00") : ""));
        }

        static bool ClapTiny(float x) { return x < 1e-9f && x > -1e-9f; }
        static float ClapZero(float x) { return x > -1e-20f && x < 1e-20f ? 0f : x; }
        static Vector3 ClapZero(Vector3 v) { return new Vector3(ClapZero(v.x), ClapZero(v.y), ClapZero(v.z)); }

        // Where the lobes are drawn with the circle on. The outward half of the loop is free up
        // to the reach. The inward half presses them into each other instead of through: the
        // room between them is shared (one swinging out makes room for the other coming in, and
        // when both have moved to one side the space is wherever the other one is now, not the
        // middle), and once it is used up they give only a little more together, which the
        // output shows as the inner faces squashing flat.
        void ClapShowCircle(float gap, float top, float dt)
        {
            float press = 0.003f + 0.006f * Mathf.Clamp01(cfg.clapSquash);
            float knee = 0.6f * top, soft = top - knee;
            float lat0 = Vector3.Dot(clapQ[0], clapLat), lat1 = Vector3.Dot(clapQ[1], -clapLat);
            float c0 = clapCirc[0], c1 = clapCirc[1];
            if (c0 > knee) c0 = knee + soft * (1f - Mathf.Exp(-(c0 - knee) / soft));
            if (c1 > knee) c1 = knee + soft * (1f - Mathf.Exp(-(c1 - knee) / soft));
            float want = Mathf.Max(0f, -c0) + Mathf.Max(0f, -c1);
            if (want > 0f)
            {
                float room = Mathf.Max(0f, gap + lat0 + lat1 + Mathf.Max(0f, c0) + Mathf.Max(0f, c1));
                if (want > room)
                {
                    float give = 2f * press;
                    float k = (room + give * (1f - Mathf.Exp(-(want - room) / give))) / want;
                    if (c0 < 0f) c0 *= k;
                    if (c1 < 0f) c1 *= k;
                }
            }
            clapShow[0] = clapQ[0] + clapLat * c0;
            clapShow[1] = clapQ[1] + (-clapLat) * c1;
            float sum = (lat0 + c0) + (lat1 + c1);
            float pen = Mathf.Max(0f, -gap - sum);
            // a knock (hit count and ripple) when the drawn lobes come together
            float closing = (sum - clapShowLat) / Mathf.Max(1e-4f, dt);
            if (pen > 0f && !clapShowTouch && closing < -0.05f)
            {
                clapHits++;
                if (cfg.clapRipple > 0.001f)
                {
                    Wave wv; wv.pos = clapMid; wv.t = 0f;
                    wv.amp = Mathf.Min(0.03f, -closing * 0.05f) * cfg.clapRipple * Mathf.Min(1f, cfg.clap);
                    waves.Add(wv); if (waves.Count > 6) waves.RemoveAt(0);
                }
                // the drawn lobes meet faster than the springs under them, so a full wave takes more
                if (cfg.clapWave > 0.001f) ClapWaveKnock(closing, 0f, 3.5f);
            }
            clapShowTouch = pen > 0f; clapShowLat = sum;
            clapPen = pen;
        }

        // ==================== collision field + output (once per frame) ====================
        public void FieldAndWrite(Vector3[] baked, Vector3[] normals, Vector3[] disp,
                                  float dt, List<SquishSim> others, Transform proxy)
        {
            if (n == 0 || !primed) return;
            Vector3 localDown = lastLocalDown;
            float maxOff = Mathf.Max(0.001f, cfg.maxOffset);

            // cohesion on the jiggle offsets (keeps the blob connected). Written out per
            // component with the same operations and float roundings as the Vector3 version
            // (CohesionRef), which a few check frames per session run alongside and compare.
            wobCheckTick++;
            bool check = (wobCheckTick % 300) == 37 && wobChecks < 8;
            if (check)
            {
                if (chkOffset == null || chkOffset.Length != n) chkOffset = new Vector3[n];
                System.Array.Copy(offset, chkOffset, n);
                CohesionRef(chkOffset);
            }
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i];
                    if (nb.Length == 0) continue;
                    float ax = 0f, ay = 0f, az = 0f;
                    for (int j = 0; j < nb.Length; j++) { Vector3 o = offset[nb[j]]; ax += o.x; ay += o.y; az += o.z; }
                    float d = nb.Length;
                    ax /= d; ay /= d; az /= d;
                    Vector3 c0 = offset[i];
                    offset[i] = new Vector3(c0.x + (ax - c0.x) * 0.22f, c0.y + (ay - c0.y) * 0.22f, c0.z + (az - c0.z) * 0.22f);
                }
            int cohDiff = 0;
            if (check)
                for (int i = 0; i < n; i++)
                    if (offset[i].x != chkOffset[i].x || offset[i].y != chkOffset[i].y || offset[i].z != chkOffset[i].z) cohDiff++;

            // The contact field below needs colliders, and this stage never has any (contact
            // lives in the squish stage), so every array it builds stays zero and colCur stays
            // at its zero start. Building it anyway was about ten full passes per step.
            if (ContactField)
            {
            // ---- raw UNITLESS penetration field (0..1 per collider, dir * pen/radius) ----
            System.Array.Clear(colTarget, 0, colTarget.Length);
            int ncol = 0; // collision lives in Squish Studio: this plugin is jiggle-only
            for (int c = 0; c < ncol; c++)
            {
                if (!colCfg[c].enabled) continue;
                bool isMesh = !string.IsNullOrEmpty(colCfg[c].mesh);
                MeshColliderCloud cl = (isMesh && clouds != null && c < clouds.Length) ? clouds[c] : null;
                Transform ct = colTr != null ? colTr[c] : null;
                if (isMesh && cl == null) continue;
                if (!isMesh && ct == null) continue;

                Vector3 cp0 = Vector3.zero, cp1 = Vector3.zero; float rad = 0f;
                if (!isMesh)
                {
                    if (proxy != null)
                    {
                        cp0 = proxy.InverseTransformPoint(ct.position);
                        rad = colCfg[c].radius / Mathf.Max(0.0001f, proxy.lossyScale.x);
                        cp1 = colCfg[c].length > 0f
                            ? proxy.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length) : cp0;
                    }
                    else if (capValid && capR != null && c < capR.Length)
                    { cp0 = capA[c]; cp1 = capB[c]; rad = capR[c]; }
                    else continue;   // off-thread with no snapshot: skip rather than touch a Transform
                }

                for (int i = 0; i < n; i++)
                {
                    Vector3 p = baked[idx[i]];
                    if (isMesh)
                    {
                        Vector3 pn;
                        if (cl.TryPushNorm(p, out pn)) colTarget[i] += pn;
                    }
                    else
                    {
                        Vector3 cp = colCfg[c].length > 0f ? ClosestOnSegment(cp0, cp1, p) : cp0;
                        Vector3 d = p - cp; float dist = d.magnitude;
                        if (dist < rad && dist > 1e-6f) colTarget[i] += d / dist * (1f - dist / rad);
                    }
                }
            }

            // region-vs-region (breasts pressing together), unitless
            if (false && cfg.selfSquish > 0.001f && others != null)
            {
                float lvl = Mathf.Clamp(cfg.selfSquish, 0f, 2f) * 0.5f;
                for (int o = 0; o < others.Count; o++)
                {
                    SquishSim os = others[o];
                    if (os == this || os.boundRadius <= 0f || boundRadius <= 0f) continue;
                    Vector3 dC = boundCenter - os.boundCenter;
                    float dist = dC.magnitude;
                    float span = (boundRadius + os.boundRadius) * 0.8f;
                    float overlap = span - dist;
                    if (overlap <= 0f || dist < 1e-5f) continue;
                    Vector3 dir = dC / dist;
                    float inv2s2 = 1f / (2f * os.boundRadius * os.boundRadius + 1e-6f);
                    float ovNorm = Mathf.Clamp01(overlap / Mathf.Max(0.02f, span * 0.5f));
                    for (int i = 0; i < n; i++)
                    {
                        float d2 = (baked[idx[i]] - os.boundCenter).sqrMagnitude;
                        colTarget[i] += dir * (ovNorm * lvl * Mathf.Exp(-d2 * inv2s2));
                    }
                }
            }

            float dbgRaw = 0f;
            for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > dbgRaw) dbgRaw = m2; }

            // per-node cap + ADAPTIVE baseline (sustained pose/breathing contact absorbed
            // slowly; new pokes act instantly; released contact recovers fast)
            float upA = 1f - Mathf.Exp(-dt / 6f);
            float dnA = 1f - Mathf.Exp(-dt / 0.5f);
            for (int i = 0; i < n; i++)
            {
                Vector3 raw = colTarget[i];
                float rm = raw.magnitude;
                if (rm > 1.5f) { raw *= 1.5f / rm; rm = 1.5f; }
                bool rising = rm * rm > colBase[i].sqrMagnitude;
                colBase[i] = Vector3.Lerp(colBase[i], raw, rising ? upA : dnA);
                float effM = Mathf.Max(0f, rm - colBase[i].magnitude);
                colTarget[i] = rm > 1e-6f ? raw * (effM / rm) : Vector3.zero;
            }

            float dbgEff = 0f;
            for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > dbgEff) dbgEff = m2; }

            // ---- cluster RBF smoothing: project the contact field onto coarse control
            // points and interpolate back: a big soft blobby dent at ANY mesh density,
            // peak-preserved so smoothing widens the dent without flattening it.
            if (K > 0 && ncIdx != null)
            {
                float peakBefore = 0f;
                for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > peakBefore) peakBefore = m2; }

                // MAX-projection: each cluster takes its strongest contact (an averaging
                // projection diluted sparse contact ~15x: measured raw 0.96 -> rbf 0.05)
                System.Array.Clear(cVec, 0, K);
                for (int i = 0; i < n; i++)
                {
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    for (int j = 0; j < ci.Length; j++)
                    {
                        Vector3 cand = colTarget[i] * cw[j];
                        if (cand.sqrMagnitude > cVec[ci[j]].sqrMagnitude) cVec[ci[j]] = cand;
                    }
                }
                // one smoothing pass across clusters
                for (int c = 0; c < K; c++)
                {
                    Vector3 s = Vector3.zero;
                    int[] ids = cNbr[c]; float[] ws = cNbrW[c];
                    for (int j = 0; j < ids.Length; j++) s += cVec[ids[j]] * ws[j];
                    cAcc[c] = s;
                }
                for (int i = 0; i < n; i++)
                {
                    int[] ci = ncIdx[i]; float[] cw = ncW[i];
                    Vector3 v = Vector3.zero;
                    for (int j = 0; j < ci.Length; j++) v += cAcc[ci[j]] * cw[j];
                    colTarget[i] = v;
                }

                if (peakBefore > 1e-10f)
                {
                    float peakAfter = 0f;
                    for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > peakAfter) peakAfter = m2; }
                    float boost = Mathf.Min(6f, Mathf.Sqrt(peakBefore) / Mathf.Max(1e-5f, Mathf.Sqrt(peakAfter)));
                    for (int i = 0; i < n; i++) colTarget[i] *= boost;
                }
            }

            float dbgRbf = 0f;
            for (int i = 0; i < n; i++) { float m2 = colTarget[i].sqrMagnitude; if (m2 > dbgRbf) dbgRbf = m2; }

            // depth scale: user override, else proportional to the REGION SIZE
            float dentMax = cfg.squishDepth > 0.001f
                ? cfg.squishDepth
                : Mathf.Clamp(boundRadius * 0.4f, 0.02f, 0.08f);
            float squishS = Mathf.Clamp(cfg.squish, 0f, 2f);
            float rigidS = Mathf.Clamp(cfg.bulge, 0f, 2f);

            Vector3 meanPush = Vector3.zero;
            for (int i = 0; i < n; i++) meanPush += colTarget[i];
            meanPush /= n;
            float pushMag = meanPush.magnitude;
            if (pushMag - prevPushMag > 0.005f && pushMag > 1e-5f)
            {
                Vector3 kd = meanPush / pushMag;
                for (int i = 0; i < n; i++) vel[i] += kd * ((pushMag - prevPushMag) * dentMax * 25f * w[i]);
            }
            prevPushMag = pushMag;

            // sideways volume bulge: flesh displaced by the contact flows outward around it
            Vector3 contactC = Vector3.zero; float contactW = 0f;
            for (int i = 0; i < n; i++)
            {
                float m = colTarget[i].magnitude;
                contactC += baked[idx[i]] * m; contactW += m;
            }
            if (contactW > 1e-5f) contactC /= contactW;
            Vector3 meanDir = pushMag > 1e-6f ? meanPush / pushMag : Vector3.zero;
            if (contactW > 1e-5f && pushMag > 0.01f && cfg.bulge > 0.001f)
            {
                float sigma = Mathf.Max(0.03f, boundRadius * 0.8f);
                float inv2s2 = 1f / (2f * sigma * sigma);
                for (int i = 0; i < n; i++)
                {
                    Vector3 radial = baked[idx[i]] - contactC;
                    radial -= meanDir * Vector3.Dot(radial, meanDir);   // sideways only
                    float rl = radial.magnitude;
                    if (rl < 1e-5f) continue;
                    float g = Mathf.Exp(-rl * rl * inv2s2);
                    colTarget[i] += radial / rl * (pushMag * rigidS * 0.9f * g);
                }
            }

            float ease = 1f - Mathf.Exp(-14f * dt);
            float colCap = dentMax * 1.3f;
            for (int i = 0; i < n; i++)
            {
                // soft layer: dimple (squish) + whole-blob shift (bulge shares with sideways flow)
                Vector3 tgtC = colTarget[i] * (dentMax * squishS * 0.5f * w[i]) + meanPush * (dentMax * rigidS * 0.5f * w[i]);
                float cm = tgtC.magnitude;
                if (cm > colCap) tgtC *= colCap / cm;
                colCur[i] = Vector3.Lerp(colCur[i], tgtC, ease);
            }

            // ---- HARD non-penetration: the skin never lets the collider through. After the
            // soft layer, any vertex still inside a collider is projected EXACTLY onto its
            // surface (applied instantly, un-eased, so fast hands can't tunnel).
            float amp0 = Mathf.Max(0f, cfg.jiggle);
            float dbgCur = 0f;
            for (int iter = 0; iter < 2; iter++)
                for (int i = 0; i < n; i++)
                {
                    Vector3 p = baked[idx[i]] + offset[i] * amp0 + colCur[i];
                    for (int c = 0; c < ncol; c++)
                    {
                        if (!colCfg[c].enabled) continue;
                        bool isMesh = !string.IsNullOrEmpty(colCfg[c].mesh);
                        if (isMesh)
                        {
                            MeshColliderCloud cl = (clouds != null && c < clouds.Length) ? clouds[c] : null;
                            if (cl == null) continue;
                            Vector3 push;
                            if (cl.TryPush(p, out push)) { colCur[i] += push; p += push; }
                        }
                        else
                        {
                            Transform ct = colTr != null ? colTr[c] : null;
                            Vector3 cp0; float rad; Vector3 seg;
                            if (proxy != null)
                            {
                                if (ct == null || (Handoff.HandsOut && Handoff.IsHandBone(ct))) continue;
                                cp0 = proxy.InverseTransformPoint(ct.position);
                                rad = colCfg[c].radius / Mathf.Max(0.0001f, proxy.lossyScale.x);
                                seg = colCfg[c].length > 0f
                                    ? proxy.InverseTransformPoint(ct.position + ct.forward * colCfg[c].length) : cp0;
                            }
                            else
                            {
                                if (!capValid || capR == null || c >= capR.Length || capR[c] <= 0f) continue;
                                cp0 = capA[c]; rad = capR[c]; seg = capB[c];
                            }
                            Vector3 cp = cp0;
                            if (colCfg[c].length > 0f) cp = ClosestOnSegment(cp0, seg, p);
                            Vector3 d = p - cp; float dist = d.magnitude;
                            if (dist < rad && dist > 1e-6f)
                            { Vector3 push = d / dist * (rad - dist); colCur[i] += push; p += push; }
                        }
                    }
                    float c2 = colCur[i].sqrMagnitude; if (c2 > dbgCur) dbgCur = c2;
                }

            // pipeline diagnostics every ~2 s: raw contact -> after baseline -> after RBF -> final metres
            diagTimer += dt;
            if (global::SoftBodySuite.Squish.MeshProxy.debugDraw && diagTimer > 2f)   // F10 only
            {
                diagTimer = 0f;
                int cloudPts = 0;
                if (clouds != null)
                    for (int c = 0; c < clouds.Length; c++) if (clouds[c] != null) cloudPts += clouds[c].pts.Count;
                Debug.Log("[Wobble] dbg '" + cfg.name + "' raw=" + Mathf.Sqrt(dbgRaw).ToString("0.000")
                    + " eff=" + Mathf.Sqrt(dbgEff).ToString("0.000")
                    + " rbf=" + Mathf.Sqrt(dbgRbf).ToString("0.000")
                    + " curM=" + Mathf.Sqrt(dbgCur).ToString("0.000")
                    + " K=" + K + " cloud=" + cloudPts + " dentMax=" + dentMax.ToString("0.00"));
            }

            }

            // ---- output: jiggle + collision + all the styled modes, written to every duplicate ----
            float amp = Mathf.Max(0f, cfg.jiggle);
            float liqLambda = Mathf.Lerp(0.02f, 0.25f, Mathf.Clamp01(cfg.liquidSize));
            float pulseHz = Mathf.Lerp(0.15f, 2.2f, Mathf.Clamp01(cfg.pulseRate));
            float pulseS = Mathf.Sin(simT * 2f * Mathf.PI * pulseHz);
            Vector3 stretchDir = Vector3.zero; float stretchAmt = 0f;
            if (cfg.stretch > 0.001f)
            {
                float spd = lastCentroidVel.magnitude;
                if (spd > 0.01f) { stretchDir = lastCentroidVel / spd; stretchAmt = Mathf.Min(spd * cfg.stretch * 0.6f, 1.2f); }
            }
            float turbF = Mathf.Lerp(60f, 8f, Mathf.Clamp01(cfg.turbSize));

            bool clapOn = cfg.clap > 0.001f && clapU != null && clapU.Length == n;
            float clapHang = Mathf.Clamp01(cfg.clapHang), clapBulge = 0.6f + 2.4f * Mathf.Clamp01(cfg.clapSquash);
            float clapMidW = Mathf.Max(1e-4f, Mathf.Clamp01(cfg.clapMid) * clapHalf);
            // flesh wave: the live waves' fronts and depths, the same for every node
            cwPdt = dt;
            bool cwOn = clapOn && cwLive > 0 && cfg.clapWave > 0.001f && cwDist != null && cwDist.Length == n;
            int ncw = 0; float cwReach = 0f, cwFade = 0f, cwTap = 0f, cwInv = 0f;
            if (cwOn)
            {
                float cwSp = Mathf.Max(0.05f, cfg.clapWaveSpeed), cwW = ClapWaveWidth(cwSp);
                cwReach = Mathf.Max(0.05f, cfg.clapWaveReach); cwFade = Mathf.Max(0f, cfg.clapWaveFade);
                // it eases out over the last stretch before the reach, never over less than its own width
                cwTap = 1f / Mathf.Max(0.15f * cwReach, 1.5f * cwW);
                cwInv = 1f / cwW;
                // a soft limit on the depth, at half the width, so even a hard knock never folds the skin
                float cap = 0.5f * cwW;
                for (int ev = 0; ev < CwMax; ev++)
                {
                    if (cwEn[ev] <= 0f) continue;
                    float fr = cwSp * cwAge[ev];
                    if (fr - cwReach > 3f * cwW) continue;
                    float raw = cfg.clapWave * 0.1f * cwEn[ev];
                    cwFront[ncw] = fr;
                    cwScl[ncw] = cap * (1f - Mathf.Exp(-raw / cap)) * cwM[ev];
                    ncw++;
                }
                cwOn = ncw > 0;
            }
            // kept for the shader copy of the wave (copies only, nothing above changes)
            cwOutN = cwOn ? ncw : 0; cwOutReach = cwReach; cwOutFade = cwFade; cwOutTap = cwTap; cwOutInv = cwInv;
            // per-node numbers for the clap block below: the strip weights, and the wave worked
            // out over the stretch of nodes its fronts are on (what the last frame left is cleared)
            if (!cwOn && (cwTouchedN > 0 || cwDense)) ClapWaveClear();
            if (clapOn) ClapKcEnsure(clapMidW, clapHang);
            if (cwOn) ClapWaveBand(ncw, cwReach, cwTap, cwInv, cwFade);
            // lobes that have settled to under a nanometre add nothing worth the pass over the nodes
            // (a touch, or a wave, still does)
            float csx0 = clapShow[0].x, csy0 = clapShow[0].y, csz0 = clapShow[0].z, csx1 = clapShow[1].x, csy1 = clapShow[1].y, csz1 = clapShow[1].z;
            bool clapShowOn = clapOn && (clapPen > 0f || !(ClapTiny(csx0) && ClapTiny(csy0) && ClapTiny(csz0) && ClapTiny(csx1) && ClapTiny(csy1) && ClapTiny(csz1)));
            // self-check of the clap numbers against the original formulas, on a few frames
            // with a ripple or a wave running (every 600th such frame, the first 8)
            bool cchk = false;
            if (clapOn && ClapChecksOn && clapOutChecks < 8 && (waves.Count > 0 || cwOn) && (++clapOutTick % 600) == 211) { clapOutChecks++; cchk = true; }

            // per-wave numbers that do not depend on the vertex
            int nw = waves.Count;
            if (wvPx == null || wvPx.Length < nw)
            { int c = Mathf.Max(8, nw); wvPx = new float[c]; wvPy = new float[c]; wvPz = new float[c]; wvT = new float[c]; wvEnv = new float[c]; wvAmp = new float[c]; }
            for (int k = 0; k < nw; k++)
            {
                Wave wv = waves[k];
                wvPx[k] = wv.pos.x; wvPy[k] = wv.pos.y; wvPz[k] = wv.pos.z;
                wvT[k] = wv.t;
                wvEnv[k] = Mathf.Exp(-wv.t * 2.2f * SoftBodySuite.JiggleGlobal.decayMul);
                wvAmp[k] = wv.amp;
            }
            if (nw > 0) RipplePass(baked, normals, liqLambda, nw);
            OutCtx ctx = new OutCtx();
            ctx.amp = amp; ctx.liqLambda = liqLambda; ctx.pulseS = pulseS; ctx.stretchDir = stretchDir; ctx.stretchAmt = stretchAmt;
            ctx.turbF = turbF; ctx.clapOn = clapOn; ctx.clapHang = clapHang; ctx.clapBulge = clapBulge; ctx.clapMidW = clapMidW;
            ctx.localDown = localDown;
            ctx.cwOn = cwOn; ctx.ncw = ncw; ctx.cwReach = cwReach; ctx.cwFade = cwFade; ctx.cwTap = cwTap; ctx.cwInv = cwInv;
            if (check && (chkOut == null || chkOut.Length != n)) chkOut = new Vector3[n];
            int outDiff = 0; float outDiffMax = 0f, outDiffAt = 0f;
            // the ripple and the wave use a table exp and sin (a few float roundings off), so a
            // frame running either allows that much against the exact original
            int cBad = 0; float cBig = 0f;
            float ctol = (nw > 0 || cwOn) ? 1e-6f : 0f;

            // Every value the Vector3 version stores (an operator's result, a call's argument
            // or return) is stored here too, in the same order: Mono rounds to float exactly at
            // those points, so the results match bit for bit.
            bool doCloth = cfg.clothRipple > 0.001f, doJello = cfg.jello > 0.001f, doRope = cfg.ropePull > 0.001f, doSway = cfg.sway > 0.001f;
            bool doTwist = cfg.twistJiggle > 0.001f, doPulse = cfg.pulse > 0.001f, doTurb = cfg.turbulence > 0.001f;
            bool swayHinge = swayF != null;
            float lcx = lastCentroid.x, lcy = lastCentroid.y, lcz = lastCentroid.z;
            float ldx = localDown.x, ldy = localDown.y, ldz = localDown.z;

            bool blewUp = false;
            for (int i = 0; i < n; i++)
            {
                int vi = idx[i];
                if (vi >= baked.Length) continue;
                Vector3 target = baked[vi];
                Vector3 nrm = normals[vi];
                float tx = target.x, ty = target.y, tz = target.z, nx = nrm.x, ny = nrm.y, nz = nrm.z;

                Vector3 o0 = offset[i], c0 = colCur[i];
                float ox = o0.x * amp, oy = o0.y * amp, oz = o0.z * amp;
                ox = ox + c0.x; oy = oy + c0.y; oz = oz + c0.z;
                float k, mx, my, mz;

                if (doCloth)
                { k = clothH[i] * cfg.clothRipple * 1.5f * w[i]; mx = nx * k; my = ny * k; mz = nz * k; ox = ox + mx; oy = oy + my; oz = oz + mz; }
                if (doJello)
                { k = cfg.jello * 1.6f * jelloF[i] * w[i]; mx = jelloPos.x * k; my = jelloPos.y * k; mz = jelloPos.z * k; ox = ox + mx; oy = oy + my; oz = oz + mz; }
                if (doRope)
                { k = cfg.ropePull * 1.4f * jelloF[i] * w[i]; mx = ropePos.x * k; my = ropePos.y * k; mz = ropePos.z * k; ox = ox + mx; oy = oy + my; oz = oz + mz; }
                if (doSway)
                {
                    k = cfg.sway * 1.8f * w[i] * (swayHinge && i < swayF.Length ? swayF[i] : 1f);
                    mx = swayPos.x * k; my = swayPos.y * k; mz = swayPos.z * k; ox = ox + mx; oy = oy + my; oz = oz + mz;
                }
                if (doTwist)
                {
                    float dx = tx - lcx, dy = ty - lcy, dz = tz - lcz;
                    float cx = ldy * dz - ldz * dy, cy = ldz * dx - ldx * dz, cz = ldx * dy - ldy * dx;
                    k = twist * cfg.twistJiggle * w[i];
                    mx = cx * k; my = cy * k; mz = cz * k; ox = ox + mx; oy = oy + my; oz = oz + mz;
                }
                if (clapOn)
                {
                    float kc = clapKc[i];
                    if (kc != 0f && clapShowOn)
                    {
                        int sd = clapSide[i];
                        float qx = sd == 0 ? csx0 : csx1, qy = sd == 0 ? csy0 : csy1, qz = sd == 0 ? csz0 : csz1;
                        mx = qx * kc; my = qy * kc; mz = qz * kc; ox = ox + mx; oy = oy + my; oz = oz + mz;
                        if (clapPen > 0f)
                        {
                            float inner = clapInner[i];
                            float wx = sd == 0 ? clapLat.x : -clapLat.x, wy = sd == 0 ? clapLat.y : -clapLat.y, wz = sd == 0 ? clapLat.z : -clapLat.z;
                            float tl = nx * wx + ny * wy + nz * wz;
                            float bx = nx, by = ny, bz = nz;
                            if (tl < 0f)
                            {
                                float sx = wx * tl, sy = wy * tl, sz = wz * tl;
                                bx = nx - sx; by = ny - sy; bz = nz - sz;
                            }
                            float ka = clapPen * 0.5f * inner * inner * kc;
                            float ax2 = wx * ka, ay2 = wy * ka, az2 = wz * ka;
                            float kb = clapPen * clapBulge * inner * (1f - inner) * kc;
                            float bx2 = bx * kb, by2 = by * kb, bz2 = bz * kb;
                            mx = ax2 + bx2; my = ay2 + by2; mz = az2 + bz2;
                            ox = ox + mx; oy = oy + my; oz = oz + mz;
                        }
                    }
                    if (cwOn)
                    {
                        // flesh wave: a dip with a smaller rise either side, rolling out along the
                        // skin (worked out per node by ClapWaveBand, zero outside the fronts)
                        k = cwK[i];
                        if (k != 0f) { mx = nx * k; my = ny * k; mz = nz * k; ox = ox + mx; oy = oy + my; oz = oz + mz; }
                    }
                }
                if (doPulse)
                { k = pulseS * cfg.pulse * 0.008f * w[i]; mx = nx * k; my = ny * k; mz = nz * k; ox = ox + mx; oy = oy + my; oz = oz + mz; }
                if (stretchAmt > 0f)
                {
                    float dx = tx - lcx, dy = ty - lcy, dz = tz - lcz;
                    float dd = dx * stretchDir.x + dy * stretchDir.y + dz * stretchDir.z;
                    k = dd * stretchAmt * w[i];
                    mx = stretchDir.x * k; my = stretchDir.y * k; mz = stretchDir.z * k; ox = ox + mx; oy = oy + my; oz = oz + mz;
                }
                if (doTurb)
                {
                    float t1 = Mathf.PerlinNoise(tx * turbF + simT * 1.7f, ty * turbF) - 0.5f;
                    k = t1 * cfg.turbulence * 0.02f * w[i];
                    mx = nx * k; my = ny * k; mz = nz * k; ox = ox + mx; oy = oy + my; oz = oz + mz;
                }
                if (nw > 0) { ox = ox + rpx[i]; oy = oy + rpy[i]; oz = oz + rpz[i]; }

                Vector3 outOff = new Vector3(ox, oy, oz);
                if (check || cchk)
                {
                    Vector3 rf = OutOffRef(i, baked, normals, ctx);
                    if (rf.x != ox || rf.y != oy || rf.z != oz)
                    {
                        float dm = Mathf.Max(Mathf.Abs(rf.x - ox), Mathf.Max(Mathf.Abs(rf.y - oy), Mathf.Abs(rf.z - oz)));
                        if (check && !(dm <= ctol))
                        {
                            outDiff++;
                            if (dm > outDiffMax) { outDiffMax = dm; outDiffAt = rf.magnitude; }
                        }
                        if (cchk)
                        {
                            if (!(dm <= 1e-6f)) cBad++;
                            if (!(dm <= cBig)) cBig = dm;
                        }
                    }
                }
                float om = outOff.sqrMagnitude;
                if (float.IsNaN(om) || om > 1f) { outOff = Vector3.zero; blewUp = true; }

                int[] mem = members[i];
                for (int mIdx = 0; mIdx < mem.Length; mIdx++)
                    if (mem[mIdx] < disp.Length) disp[mem[mIdx]] += outOff;
            }
            if (check)
            {
                wobChecks++;
                Say("[Wobble] self-check '" + cfg.name + "': " + n + " nodes, cohesion " + cohDiff + " differ, output "
                    + outDiff + " differ from the Vector3 original (largest " + (outDiffMax * 1e9f).ToString("0.###") + " nm on a "
                    + (outDiffAt * 1000f).ToString("0.###") + " mm offset)  [checks " + wobChecks + "]");
            }
            if (cchk) ClapCheckOut(P2Line("clap output", cBad, n, cBig));
            if (blewUp)
            {
                Debug.LogWarning("[Wobble] region '" + cfg.name + "' destabilised (NaN/huge offset): state reset");
                ResetState();
            }
        }

        // ---- the original Vector3 forms, kept for the self-check ----
        static int stepChecks;
        int stepCheckTick;
        Vector3[] chkOff2, chkVel2, chkPrev2;

        float StepRef(Vector3[] baked, Vector3[] off, Vector3[] vl, Vector3[] prev, float stiff, Vector3 grav, float dt, float dampMul, float maxOff)
        {
            float r2max = 0f;
            for (int i = 0; i < n; i++)
            {
                int vi = idx[i];
                if (vi >= baked.Length) continue;
                Vector3 target = baked[vi];
                Vector3 db = target - prev[i];
                prev[i] = target;
                if (db.sqrMagnitude > 0.04f) db = Vector3.zero;
                vl[i] -= db * (cfg.bounce * 18f * w[i]);
                Vector3 F = off[i] * (-stiff) + grav * w[i];
                vl[i] += F * dt;
                vl[i] *= dampMul;
                off[i] += vl[i] * dt;
                float m = off[i].magnitude;
                if (m > maxOff) { off[i] *= maxOff / m; vl[i] *= 0.5f; }
                float rr = (target + off[i] - lastCentroid).sqrMagnitude;
                if (rr > r2max) r2max = rr;
            }
            return r2max;
        }
        public const bool ContactField = false;
        static int wobChecks;
        int wobCheckTick;
        Vector3[] chkOffset, chkOut;
        float[] wvPx, wvPy, wvPz, wvT, wvEnv, wvAmp;

        struct OutCtx
        {
            public float amp, liqLambda, pulseS, stretchAmt, turbF, clapHang, clapBulge, clapMidW;
            public Vector3 stretchDir, localDown;
            public bool clapOn;
            public float cwReach, cwFade, cwTap, cwInv;
            public int ncw;
            public bool cwOn;
        }

        void CohesionRef(Vector3[] off)
        {
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    int[] nb = nbr[i];
                    if (nb.Length == 0) continue;
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += off[nb[j]];
                    avg /= nb.Length;
                    off[i] = Vector3.Lerp(off[i], avg, 0.22f);
                }
        }

        Vector3 OutOffRef(int i, Vector3[] baked, Vector3[] normals, OutCtx x)
        {
            int vi = idx[i];
            Vector3 target = baked[vi];
            Vector3 nrm = normals[vi];
            Vector3 outOff = offset[i] * x.amp + colCur[i];
            if (cfg.clothRipple > 0.001f)
                outOff += nrm * (clothH[i] * cfg.clothRipple * 1.5f * w[i]);
            if (cfg.jello > 0.001f)
                outOff += jelloPos * (cfg.jello * 1.6f * jelloF[i] * w[i]);
            if (cfg.ropePull > 0.001f)
                outOff += ropePos * (cfg.ropePull * 1.4f * jelloF[i] * w[i]);
            if (cfg.sway > 0.001f)
                outOff += swayPos * (cfg.sway * 1.8f * w[i] * (swayF != null && i < swayF.Length ? swayF[i] : 1f));
            if (cfg.twistJiggle > 0.001f)
                outOff += Vector3.Cross(x.localDown, target - lastCentroid) * (twist * cfg.twistJiggle * w[i]);
            if (x.clapOn)
            {
                int s = clapSide[i];
                // worked out again from the labels, so the self-check also covers clapStrip
                float sj = clapSeam[i];
                float mu = Mathf.Clamp01((sj < 0f ? Mathf.Abs(clapU[i]) : sj) / x.clapMidW);
                float kc = mu * mu * (3f - 2f * mu) * Mathf.Lerp(1f, clapHangT[i], x.clapHang) * w[i];
                outOff += clapShow[s] * kc;
                if (clapPen > 0f)
                {
                    float inner = clapInner[i];
                    Vector3 outw = s == 0 ? clapLat : -clapLat;
                    float tl = Vector3.Dot(nrm, outw);
                    Vector3 nb = tl < 0f ? nrm - outw * tl : nrm;
                    outOff += outw * (clapPen * 0.5f * inner * inner * kc)
                            + nb * (clapPen * x.clapBulge * inner * (1f - inner) * kc);
                }
                if (x.cwOn)
                {
                    float cwd = cwDist[i];
                    if (cwd < x.cwReach)
                    {
                        float cws = 0f; bool cwHit = false;
                        for (int ev = 0; ev < x.ncw; ev++)
                        {
                            float cwu = (cwFront[ev] - cwd) * x.cwInv;
                            if (cwu > 3f || cwu < -3f) continue;
                            float cwu2 = cwu * cwu;
                            float cwr = (2f * cwu2 - 1f) * Mathf.Exp(-cwu2);
                            cws = cws + cwr * cwScl[ev];
                            cwHit = true;
                        }
                        if (cwHit)
                        {
                            float cwt = Mathf.Clamp01((x.cwReach - cwd) * x.cwTap);
                            float cwf = Mathf.Exp(-cwd * x.cwFade) * (cwt * cwt * (3f - 2f * cwt));
                            outOff += nrm * (cws * cwf * kc);
                        }
                    }
                }
            }
            if (cfg.pulse > 0.001f)
                outOff += nrm * (x.pulseS * cfg.pulse * 0.008f * w[i]);
            if (x.stretchAmt > 0f)
                outOff += x.stretchDir * (Vector3.Dot(target - lastCentroid, x.stretchDir) * x.stretchAmt * w[i]);
            if (cfg.turbulence > 0.001f)
            {
                float t1 = Mathf.PerlinNoise(target.x * x.turbF + simT * 1.7f, target.y * x.turbF) - 0.5f;
                outOff += nrm * (t1 * cfg.turbulence * 0.02f * w[i]);
            }
            for (int k = 0; k < waves.Count; k++)
            {
                Wave wv = waves[k];
                float r = (target - wv.pos).magnitude;
                float phase = (r / x.liqLambda) - wv.t * 8f;
                float env = Mathf.Exp(-wv.t * 2.2f * SoftBodySuite.JiggleGlobal.decayMul) * Mathf.Exp(-r * 6f);
                outOff += nrm * (Mathf.Sin(phase * Mathf.PI * 2f) * wv.amp * env * w[i]);
            }
            return outOff;
        }

        static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = Vector3.Dot(p - a, ab) / Mathf.Max(1e-8f, ab.sqrMagnitude);
            return a + ab * Mathf.Clamp01(t);
        }

        public void ResetState()
        {
            if (offset == null) return;
            for (int i = 0; i < offset.Length; i++)
            {
                offset[i] = Vector3.zero; vel[i] = Vector3.zero;
                if (clothH != null) { clothH[i] = 0f; clothV[i] = 0f; }
                if (colCur != null) { colCur[i] = Vector3.zero; colTarget[i] = Vector3.zero; colBase[i] = Vector3.zero; }
            }
            jelloPos = Vector3.zero; jelloVel = Vector3.zero;
            swayPos = Vector3.zero; swayVel = Vector3.zero; twist = 0f; twistVel = 0f;
            prevPushMag = 0f;
            primed = false; waves.Clear(); prevCenOk = false;
            jelloPrevOk = false; ropePrevOk = false; jelloPrevV = Vector3.zero;
            ropePos = Vector3.zero; ropeVel = Vector3.zero;
            ClearClap();
        }
    }
}
