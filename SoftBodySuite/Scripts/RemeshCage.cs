using System.Collections.Generic;
using UnityEngine;

namespace SoftBodySuite.Jello
{
    // Simulation CAGE: a duplicate mesh of ALL enabled regions, isotropically REMESHED
    // to a uniform edge length so the solver never sees the original mesh's mixed
    // 0.4mm-8mm topology. The cage is "skinned" by barycentric binding to the original
    // surface, physics runs on the cage, and the deformation field is projected back
    // onto the original vertices (barycentric again). Rendered detail is untouched;
    // only the physics sees the clean uniform mesh.
    public class RemeshCage
    {
        public Vector3[] simRest;
        public int[] simTris;
        public float[] simWeight;
        public Vector3[] simBaked, simNormals, simDisp;
        public int SimVertCount { get { return simRest != null ? simRest.Length : 0; } }
        public float usedEdge;                                  // edge length actually used (auto-capped)

        int[] bindA, bindB, bindC; float[] barA, barB, barC;    // cage vert -> original tri (skin binding)
        int[] pV, pA, pB, pC; float[] pwA, pwB, pwC;            // original vert -> cage tri (projection)
        int[][] cageNbr; Vector3[] tmpDisp;                     // cage graph adjacency + scratch for disp smoothing

        // the render verts Project writes (each once), read only
        public int[] ProjVerts { get { return pV; } }

        // The render verts InterpBaked reads (the corners of the original triangle each cage
        // vert is bound to), each once, ascending. Everything else in the arrays handed to
        // InterpBaked is never looked at. Built on first use, read only.
        int[] bindUnion;
        public int[] BindVerts
        {
            get
            {
                if (bindUnion == null && bindA != null)
                {
                    int top = 0;
                    for (int i = 0; i < bindA.Length; i++)
                        top = System.Math.Max(top, System.Math.Max(bindA[i], System.Math.Max(bindB[i], bindC[i])));
                    bool[] seen = new bool[top + 1];
                    int n = 0;
                    for (int i = 0; i < bindA.Length; i++)
                    {
                        int a = bindA[i], b = bindB[i], c = bindC[i];
                        if (a >= 0 && !seen[a]) { seen[a] = true; n++; }
                        if (b >= 0 && !seen[b]) { seen[b] = true; n++; }
                        if (c >= 0 && !seen[c]) { seen[c] = true; n++; }
                    }
                    int[] u = new int[n];
                    for (int v = 0, w = 0; v <= top; v++) if (seen[v]) u[w++] = v;
                    bindUnion = u;
                }
                return bindUnion;
            }
        }

        public string logTag = "[Cage]";
        public Vector3 restMin, restMax;                         // cage rest AABB (source-local)
        TriGrid projGrid;                                        // retained for follower binding
        public volatile bool buildDone;                          // set by the worker thread
        public volatile bool buildOk;
        public volatile string stage = "queued";                 // progress for the MAIN thread to log
        public volatile string note = "";
        public volatile string stats = "";                       // build numbers, logged by main                        // error/warning detail (logged by main)
        public int gateUsed, gateFallback;                       // normal-gate stats (logged by main)
        // Separate pieces of the painted surface (two breasts that only meet through unpainted
        // skin, say) stay separate however close they come: no cage vertex is pulled onto
        // another piece's skin, no vertex rides another piece's cage, and through simPiece no
        // jell-o solver node takes in cage verts of two pieces. With one piece, or with this
        // off, the cage is built exactly as before.
        public bool keepPieces = true;
        public int pieceCount;                                   // separate pieces found (logged by main)
        public int seamJoins;                                    // pieces joined to another across an unwelded seam (logged by main)
        public int[] simPiece;                                   // piece of each cage vert, null = one piece or not kept apart

        // MAIN THREAD ONLY: region lists are mutated by painting, so the paint union
        // must be flattened before the worker thread starts
        public static float[] UnionWeights(int mv, List<SoftBodySuite.SuiteRegion> regions, int[] weldOf)
        {
            float[] wRep = new float[mv];
            bool anyW = false;
            for (int r = 0; r < regions.Count; r++)
            {
                SoftBodySuite.SuiteRegion reg = regions[r];   // paint only, no stage numbers
                if (!reg.enabled) continue;
                for (int i = 0; i < reg.vertIndex.Count; i++)
                {
                    int vi = reg.vertIndex[i];
                    if (vi < 0 || vi >= mv || reg.weight[i] <= 0f) continue;
                    int rp = weldOf[vi];
                    if (reg.weight[i] > wRep[rp]) wRep[rp] = reg.weight[i];
                    anyW = true;
                }
            }
            return anyW ? wRep : null;
        }

        // THREAD-SAFE: math structs and Debug.Log only, no Unity objects.
        public bool Build(Vector3[] mvp, int[] meshTris, int[] weldOf, List<int>[] weldMembers,
                          float[] wRep, Vector3[] mNrm, float targetEdge, int passes)
        {
            int mv = mvp.Length;
            if (wRep == null) return false;
            stage = "submesh";

            // submesh over weld reps: any triangle touching paint (cage extends one ring
            // past the paint boundary so the glue zone is part of the cage)
            int[] repLocal = new int[mv]; for (int i = 0; i < mv; i++) repLocal[i] = -1;
            List<Vector3> P = new List<Vector3>(); List<float> W = new List<float>();
            List<int> repOf = new List<int>();
            List<int> T = new List<int>();
            for (int t = 0; t < meshTris.Length; t += 3)
            {
                int a = weldOf[meshTris[t]], b = weldOf[meshTris[t + 1]], c = weldOf[meshTris[t + 2]];
                if (a == b || b == c || a == c) continue;
                if (wRep[a] <= 0f && wRep[b] <= 0f && wRep[c] <= 0f) continue;
                T.Add(Local(a, repLocal, P, W, repOf, mvp, wRep, weldMembers));
                T.Add(Local(b, repLocal, P, W, repOf, mvp, wRep, weldMembers));
                T.Add(Local(c, repLocal, P, W, repOf, mvp, wRep, weldMembers));
            }
            if (T.Count < 3) return false;
            stage = "grid (" + (T.Count / 3) + " tris)";

            // frozen snapshot of the ORIGINAL region surface (reprojection target)
            Vector3[] oP = P.ToArray(); float[] oW = W.ToArray();
            int[] oT = T.ToArray(); int[] oRep = repOf.ToArray();

            // vert-count safety cap: expected verts ~ 1.16 * area / L^2
            float area = 0f;
            for (int t = 0; t < oT.Length; t += 3)
                area += Vector3.Cross(oP[oT[t + 1]] - oP[oT[t]], oP[oT[t + 2]] - oP[oT[t]]).magnitude * 0.5f;
            float L = Mathf.Max(targetEdge, 0.0005f);
            float est = 1.16f * area / (L * L);
            if (est > 12000f) L = Mathf.Sqrt(1.16f * area / 12000f);
            usedEdge = L;

            // grid cell ~ the ORIGINAL submesh's typical edge (equilateral estimate):
            // sizing it from the target L made every query a near-full scan at coarse L
            float typEdge = Mathf.Sqrt(area * 2.3094f / Mathf.Max(1, oT.Length / 3));
            // which piece every vertex is on, carried through the remesh (null = one piece)
            int[] oPiece = Pieces(oP.Length, oT, out pieceCount);
            seamJoins = 0;
            if (oPiece != null)
                oPiece = JoinSeams(oPiece, ref pieceCount, out seamJoins, oP, oRep, repLocal, meshTris, weldOf, mNrm,
                                   Mathf.Max(0.0002f, 0.25f * typEdge));
            if (!keepPieces) oPiece = null;
            List<int> C = oPiece != null ? new List<int>(oPiece) : null;
            TriGrid grid = new TriGrid(oP, oT, Mathf.Clamp(typEdge * 2f, 0.002f, 0.05f), true);
            if (oPiece != null) grid.triPiece = TriPieces(oT, oPiece);

            // isotropic remesh (Botsch-Kobbelt style): split long, collapse short,
            // flip for valence, relax + reproject onto the original surface
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            const long BUDGET = 9000;
            // hard ceiling on cage size: a correct build lands near `est` verts, so this
            // only trips on a genuine runaway: it guarantees the loop can never hang
            // P keeps collapsed verts until CompactUnused, so the count starts at the painted
            // surface's own size and the splits come on top of it. A large region (breasts plus
            // thighs and butt), or one rebuilt while blendshapes have made it much bigger,
            // used to cross a fixed 16000 in the first pass and keep a render-resolution cage.
            int vertCeiling = Mathf.Max(Mathf.Clamp((int)(est * 2f) + 4000, 16000, 120000),
                                        oP.Length + (int)(est * 2f) + 4000);
            bool budgetHit = false, splitStop = false;
            float srcMax = 0f, srcSum = 0f;
            for (int t = 0; t < oT.Length; t += 3)
                for (int k = 0; k < 3; k++)
                {
                    float el = (oP[oT[t + k]] - oP[oT[t + (k + 1) % 3]]).magnitude;
                    srcSum += el; if (el > srcMax) srcMax = el;
                }
            System.Text.StringBuilder st = new System.Text.StringBuilder();
            st.Append("src ").Append(oP.Length).Append(" verts ").Append(oT.Length / 3).Append(" tris, area ")
              .Append(area.ToString("0.0000")).Append(" m2, est ").Append(est.ToString("0")).Append(", L ")
              .Append(L.ToString("0.0000")).Append(", src edge mean ").Append((srcSum / Mathf.Max(1, oT.Length)).ToString("0.0000"))
              .Append(" max ").Append(srcMax.ToString("0.0000")).Append(", ceiling ").Append(vertCeiling).Append("; verts per pass");
            Remesher rm = new Remesher(P, W, C, T);
            long tSplit = 0, tCollapse = 0, tFlip = 0, tSmooth = 0, tk;
            for (int pass = 0; pass < passes && !budgetHit; pass++)
            {
                stage = "remesh pass " + (pass + 1) + "/" + passes;
                // splits and collapses each need several sweeps to converge when the
                // target is far from the source edge lengths (one sweep only touches
                // each triangle once); iterate until nothing changes
                // Over the ceiling only the SPLITTING stops: the collapses, flips and smoothing
                // still run every pass. Stopping everything left the source's own tiny triangles
                // (0.4 mm nipple detail) in the cage, and nodes that close together were pulled
                // apart by the solve faster than their links could hold them (needles).
                for (int i = 0; i < 8 && !splitStop; i++)
                {
                    if (sw.ElapsedMilliseconds > BUDGET) { budgetHit = true; break; }
                    if (rm.pn > vertCeiling)
                    {
                        splitStop = true;
                        note = "vert ceiling " + vertCeiling + " hit in pass " + (pass + 1) + ", stopped splitting (the cage keeps some long edges)";
                        break;
                    }
                    tk = sw.ElapsedTicks;
                    int did = rm.SplitLong(L * 1.334f, sw, BUDGET);
                    tSplit += sw.ElapsedTicks - tk;
                    if (did == 0) break;
                }
                for (int i = 0; i < 24 && !budgetHit; i++)
                {
                    if (sw.ElapsedMilliseconds > BUDGET) { budgetHit = true; break; }
                    tk = sw.ElapsedTicks;
                    int did = rm.CollapseShort(L * 0.8f, L * 1.334f, sw, BUDGET);
                    tCollapse += sw.ElapsedTicks - tk;
                    if (did == 0) break;
                }
                if (sw.ElapsedMilliseconds > BUDGET) budgetHit = true;
                tk = sw.ElapsedTicks;
                rm.FlipEdges();
                tFlip += sw.ElapsedTicks - tk; tk = sw.ElapsedTicks;
                rm.SmoothProject(grid);
                tSmooth += sw.ElapsedTicks - tk;
                st.Append(' ').Append(rm.pn);
            }
            stats = st.ToString();
            if (budgetHit && note.Length == 0)
                note = "remesh time budget hit, using partially remeshed cage";
            rm.CompactUnused();
            if (rm.pn < 4 || rm.tn < 3) return false;
            stage = "binding (" + rm.pn + " verts)";
            long tBind0 = sw.ElapsedTicks;

            int ns = rm.pn;
            int[] Cf = rm.C;                                     // null when there is one piece
            simRest = new Vector3[ns]; System.Array.Copy(rm.P, simRest, ns);
            simTris = new int[rm.tn]; System.Array.Copy(rm.T, simTris, rm.tn);
            simPiece = Cf != null ? Cf.Clone() as int[] : null;
            simWeight = new float[ns];
            bindA = new int[ns]; bindB = new int[ns]; bindC = new int[ns];
            barA = new float[ns]; barB = new float[ns]; barC = new float[ns];
            for (int i = 0; i < ns; i++)
            {
                int bt; Vector3 cp, bar;
                if (!grid.Nearest(simRest[i], Cf != null ? Cf[i] : -1, out bt, out cp, out bar)
                    && (Cf == null || !grid.Nearest(simRest[i], out bt, out cp, out bar))) return false;
                simRest[i] = cp;                                 // sit exactly on the surface
                bindA[i] = oRep[oT[bt]]; bindB[i] = oRep[oT[bt + 1]]; bindC[i] = oRep[oT[bt + 2]];
                barA[i] = bar.x; barB[i] = bar.y; barC[i] = bar.z;
                simWeight[i] = oW[oT[bt]] * bar.x + oW[oT[bt + 1]] * bar.y + oW[oT[bt + 2]] * bar.z;
            }

            long tProj0 = sw.ElapsedTicks;
            stage = "projection";
            // CAGE FACE NORMALS for the valley gate: raw winding from the remesher is not
            // guaranteed consistent, so canonicalize each face normal against the render
            // normals its verts are bound to (skin binding above).
            int nTri = simTris.Length / 3;
            Vector3[] triN = new Vector3[nTri];
            if (mNrm != null)
                for (int t = 0; t < nTri; t++)
                {
                    int a = simTris[t * 3], b = simTris[t * 3 + 1], c2 = simTris[t * 3 + 2];
                    Vector3 fn = Vector3.Cross(simRest[b] - simRest[a], simRest[c2] - simRest[a]);
                    float fm = fn.magnitude;
                    fn = fm > 1e-12f ? fn / fm : Vector3.up;
                    Vector3 refN = mNrm[bindA[a]] + mNrm[bindA[b]] + mNrm[bindA[c2]];
                    if (Vector3.Dot(fn, refN) < 0f) fn = fn * -1f;
                    triN[t] = fn;
                }
            // projection tables: every painted original vertex rides the nearest cage tri
            // that FACES THE SAME WAY (dot >= 0.35). Across a valley/crack the two walls
            // face opposite directions, so Euclidean-nearest-but-wrong-wall triangles are
            // rejected and each wall rides its OWN side. Falls back to plain nearest when
            // nothing passes (valley floor, degenerate normals): never worse than before.
            TriGrid sgrid = new TriGrid(simRest, simTris, Mathf.Max(L * 2f, 0.01f), true);
            sgrid.triNormals = mNrm != null ? triN : null;
            if (Cf != null)
            {
                int[] sp = new int[nTri];
                for (int t = 0; t < nTri; t++) sp[t] = Cf[simTris[t * 3]];
                sgrid.triPiece = sp;
            }
            projGrid = sgrid;   // kept alive: follower meshes bind against the same gated grid
            restMin = simRest[0]; restMax = simRest[0];
            for (int i = 1; i < ns; i++)
            {
                restMin = Vector3.Min(restMin, simRest[i]);
                restMax = Vector3.Max(restMax, simRest[i]);
            }
            gateUsed = 0; gateFallback = 0;
            List<int> jV = new List<int>(), jA = new List<int>(), jB = new List<int>(), jC = new List<int>();
            List<float> jwA = new List<float>(), jwB = new List<float>(), jwC = new List<float>();
            for (int g = 0; g < weldMembers.Length; g++)
            {
                if (wRep[g] <= 0f) continue;
                List<int> mem = weldMembers[g];
                if (mem == null || mem.Count == 0) continue;
                Vector3 nq = Vector3.zero;
                if (mNrm != null)
                {
                    for (int m = 0; m < mem.Count; m++) nq += mNrm[mem[m]];
                    float nm2 = nq.magnitude;
                    nq = nm2 > 1e-9f ? nq / nm2 : Vector3.zero;
                }
                int bt; Vector3 cp, bar; bool viaGate;
                int pc = oPiece != null && repLocal[g] >= 0 ? oPiece[repLocal[g]] : -1;
                if (!sgrid.NearestGated(mvp[mem[0]], nq, 0.35f, pc, out bt, out cp, out bar, out viaGate)
                    && (pc < 0 || !sgrid.NearestGated(mvp[mem[0]], nq, 0.35f, out bt, out cp, out bar, out viaGate))) continue;
                if (viaGate) gateUsed++; else gateFallback++;
                for (int m = 0; m < mem.Count; m++)
                {
                    jV.Add(mem[m]);
                    jA.Add(simTris[bt]); jB.Add(simTris[bt + 1]); jC.Add(simTris[bt + 2]);
                    jwA.Add(bar.x); jwB.Add(bar.y); jwC.Add(bar.z);
                }
            }
            pV = jV.ToArray(); pA = jA.ToArray(); pB = jB.ToArray(); pC = jC.ToArray();
            pwA = jwA.ToArray(); pwB = jwB.ToArray(); pwC = jwC.ToArray();

            long tAdj0 = sw.ElapsedTicks;
            simBaked = new Vector3[ns]; simNormals = new Vector3[ns]; simDisp = new Vector3[ns];
            // cage graph adjacency for the pre-projection displacement smoothers
            {
                List<int>[] adj = new List<int>[ns];
                for (int i = 0; i < ns; i++) adj[i] = new List<int>(6);
                for (int t = 0; t < simTris.Length; t += 3)
                {
                    int a = simTris[t], b = simTris[t + 1], cc = simTris[t + 2];
                    if (!adj[a].Contains(b)) { adj[a].Add(b); adj[b].Add(a); }
                    if (!adj[b].Contains(cc)) { adj[b].Add(cc); adj[cc].Add(b); }
                    if (!adj[a].Contains(cc)) { adj[a].Add(cc); adj[cc].Add(a); }
                }
                cageNbr = new int[ns][];
                for (int i = 0; i < ns; i++) cageNbr[i] = adj[i].ToArray();
            }
            double msTick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            stats += "; ms: split " + (tSplit * msTick).ToString("0") + ", collapse " + (tCollapse * msTick).ToString("0")
                + ", flip " + (tFlip * msTick).ToString("0") + ", smooth " + (tSmooth * msTick).ToString("0")
                + ", bind " + ((tProj0 - tBind0) * msTick).ToString("0") + ", projection " + ((tAdj0 - tProj0) * msTick).ToString("0")
                + ", adjacency " + ((sw.ElapsedTicks - tAdj0) * msTick).ToString("0")
                + ", total " + sw.ElapsedMilliseconds;
            stage = "done";
            return true;
        }

        // MAIN THREAD, after Build: which of several paint layers (indexed by each weld group's representative render vertex, as bindA holds)
        // each cage vert sits in most strongly, by simWeight's barycentric sum. Ties go to the
        // lower index; verts no layer reaches take a labelled neighbour's label, else 0.
        // where every cage vert sits on another shape of the same render mesh (same binding)
        public Vector3[] PointsOn(Vector3[] v)
        {
            if (bindA == null || v == null) return null;
            Vector3[] o = new Vector3[bindA.Length];
            for (int i = 0; i < o.Length; i++)
                o[i] = v[bindA[i]] * barA[i] + v[bindB[i]] * barB[i] + v[bindC[i]] * barC[i];
            return o;
        }

        public int[] LabelVerts(float[][] gw)
        {
            int ns = SimVertCount;
            int[] lab = new int[ns];
            List<int> q = new List<int>(ns);
            for (int i = 0; i < ns; i++)
            {
                int best = -1; float bw = 0f;
                for (int k = 0; k < gw.Length; k++)
                {
                    float[] g = gw[k];
                    float s = g[bindA[i]] * barA[i] + g[bindB[i]] * barB[i] + g[bindC[i]] * barC[i];
                    if (s > bw) { bw = s; best = k; }
                }
                lab[i] = best;
                if (best >= 0) q.Add(i);
            }
            for (int h = 0; h < q.Count; h++)
            {
                int[] nb = cageNbr[q[h]];
                for (int j = 0; j < nb.Length; j++)
                    if (lab[nb[j]] < 0) { lab[nb[j]] = lab[q[h]]; q.Add(nb[j]); }
            }
            for (int i = 0; i < ns; i++) if (lab[i] < 0) lab[i] = 0;
            return lab;
        }

        // Bind an arbitrary point (source-local space, e.g. a clothing vert) to the cage:
        // same normal-gated nearest-triangle query the source mesh's projection uses.
        // Returns the tri's three CAGE VERT indices + barycentric weights + surface point.
        // Plain math on retained arrays: safe to call from a worker thread.
        public bool BindPoint(Vector3 q, Vector3 nq, float maxDist, out int a, out int b, out int c,
                              out Vector3 bar, out Vector3 cp)
        {
            a = b = c = 0; bar = Vector3.zero; cp = Vector3.zero;
            if (projGrid == null || simTris == null) return false;
            int bt; bool viaGate;
            if (!projGrid.NearestGatedWithin(q, nq, 0.35f, maxDist, out bt, out cp, out bar, out viaGate)) return false;
            a = simTris[bt]; b = simTris[bt + 1]; c = simTris[bt + 2];
            return true;
        }

        // -------- per frame --------
        // Sample an arbitrary per-render-vertex field onto the cage with the same binding
        // used for the skinned surface. Used to carry a DOWNSTREAM stage's contribution
        // (Squish's contact dents) onto the cage the cloth followers ride.
        // below this many cage nodes a loop stays on the calling thread. Measured: with the
        // loop pool's cheap hand-off even a ~1.4k-node cage pass is faster split (6000 made
        // the 5 projection-smoothing passes 0.10 -> 0.29 ms)
        const int CAGE_PAR_MIN = 512;
        // InterpBaked only: it runs alone between long serial stretches, so every split wakes
        // sleeping helpers for ~10 us of work. The jell-o cage (~600 nodes) stays on the
        // calling thread; the field's (~3k) still splits.
        const int CAGE_INTERP_MIN = 1024;

        public void InterpDelta(Vector3[] delta, Vector3[] outArr)
        {
            if (delta == null || outArr == null || outArr.Length != simBaked.Length) return;
            // every cage node writes only its own slot: split across cores, same numbers
            bool ck = CkDue(CK_DELTA);
            idDelta = delta; idOut = outArr;
            if (idBody == null) idBody = InterpDeltaRange;
            SoftBodySuite.Field.ParallelLoop.For(simBaked.Length, CAGE_PAR_MIN, idBody);
            if (ck)
            {
                int n = outArr.Length;
                CkSize(ref ckA, n);
                for (int i = 0; i < n; i++)
                    ckA[i] = delta[bindA[i]] * barA[i] + delta[bindB[i]] * barB[i] + delta[bindC[i]] * barC[i];
                int diff = 0; float big = 0f;
                CkCompare(outArr, ckA, n, ref diff, ref big);
                CkPost(CK_DELTA, diff, n, big);
            }
        }
        // the loop bodies below are made once per cage and read their inputs from fields, so a
        // frame's calls allocate no closure or delegate (a cage is driven by one thread at a time)
        Vector3[] idDelta, idOut;
        System.Action<int, int> idBody;
        void InterpDeltaRange(int lo, int hi)
        {
            Vector3[] delta = idDelta, outArr = idOut;
            for (int i = lo; i < hi; i++)
                outArr[i] = delta[bindA[i]] * barA[i] + delta[bindB[i]] * barB[i] + delta[bindC[i]] * barC[i];
        }

        // The jell-o stage's two cage samples in one pass, taken BEFORE its body pass scales
        // disp and adds it to the verts: what the clothes ride (disp, times js when `scale`,
        // the same rounding as scaling disp in place first) and the clean surface (bv - ud).
        // Same operators in the same order as InterpDelta, so the same numbers. Either
        // output may be null; one of the wrong length is skipped, as InterpDelta does.
        public void InterpShownAndClean(Vector3[] disp, bool scale, float js, Vector3[] outArr,
                                        Vector3[] bv, Vector3[] ud, Vector3[] cleanArr)
        {
            Vector3[] oa, ca;
            if (!InterpShownTargets(disp, outArr, bv, ud, cleanArr, out oa, out ca)) return;
            isDisp = disp; isScale = scale; isJs = js; isOa = oa; isBv = bv; isUd = ud; isCa = ca;
            if (isBody == null) isBody = InterpShownBody;
            SoftBodySuite.Field.ParallelLoop.For(simBaked.Length, CAGE_PAR_MIN, isBody);
        }
        Vector3[] isDisp, isOa, isBv, isUd, isCa; bool isScale; float isJs;
        System.Action<int, int> isBody;
        void InterpShownBody(int lo, int hi) { InterpShownRange(isDisp, isScale, isJs, isOa, isBv, isUd, isCa, lo, hi); }

        // The outputs InterpShownAndClean writes (null = skipped); false = it writes none.
        public bool InterpShownTargets(Vector3[] disp, Vector3[] outArr, Vector3[] bv, Vector3[] ud, Vector3[] cleanArr,
                                       out Vector3[] oa, out Vector3[] ca)
        {
            oa = null; ca = null;
            if (simBaked == null) return false;
            int ns = simBaked.Length;
            oa = (disp != null && outArr != null && outArr.Length == ns) ? outArr : null;
            ca = (bv != null && ud != null && cleanArr != null && cleanArr.Length == ns) ? cleanArr : null;
            return oa != null || ca != null;
        }

        // InterpShownAndClean's loop over the cage nodes [lo, hi), each its own slot
        public void InterpShownRange(Vector3[] disp, bool scale, float js, Vector3[] oa,
                                     Vector3[] bv, Vector3[] ud, Vector3[] ca, int lo, int hi)
        {
            for (int i = lo; i < hi; i++)
            {
                int a = bindA[i], b = bindB[i], c = bindC[i];
                if (oa != null)
                {
                    Vector3 da = disp[a], db = disp[b], dc = disp[c];
                    if (scale) { da = da * js; db = db * js; dc = dc * js; }
                    oa[i] = da * barA[i] + db * barB[i] + dc * barC[i];
                }
                if (ca != null)
                    ca[i] = (bv[a] - ud[a]) * barA[i] + (bv[b] - ud[b]) * barB[i] + (bv[c] - ud[c]) * barC[i];
            }
        }

        // Written out per component: every Vector3 operator result is a float local here, in
        // the order the operators ran (InterpBakedRef), so the numbers are the same.
        public void InterpBaked(Vector3[] baked, Vector3[] normals)
        {
            bool ck = CkDue(CK_INTERP);
            ibBaked = baked; ibNormals = normals;
            if (ibBody == null) ibBody = InterpBakedRange;
            SoftBodySuite.Field.ParallelLoop.For(simBaked.Length, CAGE_INTERP_MIN, ibBody);
            if (ck) InterpBakedCheck(baked, normals);
        }

        Vector3[] ibBaked, ibNormals;
        System.Action<int, int> ibBody;
        void InterpBakedRange(int lo, int hi)
        {
            Vector3[] baked = ibBaked, normals = ibNormals;
            for (int i = lo; i < hi; i++)
            {
                int ia = bindA[i], ib = bindB[i], ic = bindC[i];
                float wa = barA[i], wb = barB[i], wc = barC[i];
                Vector3 pa = baked[ia], pb = baked[ib], pc = baked[ic];
                float t1x = pa.x * wa, t1y = pa.y * wa, t1z = pa.z * wa;
                float t2x = pb.x * wb, t2y = pb.y * wb, t2z = pb.z * wb;
                float s1x = t1x + t2x, s1y = t1y + t2y, s1z = t1z + t2z;
                float t3x = pc.x * wc, t3y = pc.y * wc, t3z = pc.z * wc;
                simBaked[i] = new Vector3(s1x + t3x, s1y + t3y, s1z + t3z);
                Vector3 na = normals[ia], nb = normals[ib], nc = normals[ic];
                float u1x = na.x * wa, u1y = na.y * wa, u1z = na.z * wa;
                float u2x = nb.x * wb, u2y = nb.y * wb, u2z = nb.z * wb;
                float v1x = u1x + u2x, v1y = u1y + u2y, v1z = u1z + u2z;
                float u3x = nc.x * wc, u3y = nc.y * wc, u3z = nc.z * wc;
                float nx = v1x + u3x, ny = v1y + u3y, nz = v1z + u3z;
                float m = (float)System.Math.Sqrt(nx * nx + ny * ny + nz * nz);
                simNormals[i] = m > 1e-9f ? new Vector3(nx / m, ny / m, nz / m) : Vector3.up;
            }
        }

        // (public for the jell-o stage's own check of a worker-side InterpBaked)
        public void InterpBakedRef(Vector3[] baked, Vector3[] normals, Vector3[] outB, Vector3[] outN)
        {
            for (int i = 0; i < outB.Length; i++)
            {
                outB[i] = baked[bindA[i]] * barA[i] + baked[bindB[i]] * barB[i] + baked[bindC[i]] * barC[i];
                Vector3 nn = normals[bindA[i]] * barA[i] + normals[bindB[i]] * barB[i] + normals[bindC[i]] * barC[i];
                float m = nn.magnitude;
                outN[i] = m > 1e-9f ? nn / m : Vector3.up;
            }
        }

        void InterpBakedCheck(Vector3[] baked, Vector3[] normals)
        {
            int n = simBaked.Length;
            CkSize(ref ckA, n); CkSize(ref ckB, n);
            InterpBakedRef(baked, normals, ckA, ckB);
            int diff = 0; float big = 0f;
            CkCompare(simBaked, ckA, n, ref diff, ref big);
            CkCompare(simNormals, ckB, n, ref diff, ref big);
            CkPost(CK_INTERP, diff, 2 * n, big);
        }

        // per component as in InterpBaked (ProjectRef is the operator version)
        public void Project(Vector3[] disp)
        {
            // pV lists every projected render vert once (weld groups are disjoint), so
            // each k owns its own disp slot
            Vector3[] sd = simDisp;
            bool ck = CkDue(CK_PROJECT);
            if (ck) { CkSize(ref ckP, disp.Length); System.Array.Copy(disp, ckP, disp.Length); }
            prDisp = disp; prSd = sd;
            if (prBody == null) prBody = ProjectBody;
            SoftBodySuite.Field.ParallelLoop.For(pV.Length, 2048, prBody);
            if (ck)
            {
                ProjectRef(ckP, sd);
                int diff = 0; float big = 0f;
                CkCompare(disp, ckP, disp.Length, ref diff, ref big);
                CkPost(CK_PROJECT, diff, disp.Length, big);
            }
        }

        Vector3[] prDisp, prSd;
        System.Action<int, int> prBody;
        void ProjectBody(int lo, int hi) { ProjectRange(prDisp, prSd, lo, hi); }

        // Project's loop over the projected verts [lo, hi) of pV, reading the cage field sd
        public void ProjectRange(Vector3[] disp, Vector3[] sd, int lo, int hi)
        {
            for (int k = lo; k < hi; k++)
            {
                Vector3 sa = sd[pA[k]], sb = sd[pB[k]], sc = sd[pC[k]];
                float wa = pwA[k], wb = pwB[k], wc = pwC[k];
                float t1x = sa.x * wa, t1y = sa.y * wa, t1z = sa.z * wa;
                float t2x = sb.x * wb, t2y = sb.y * wb, t2z = sb.z * wb;
                float s1x = t1x + t2x, s1y = t1y + t2y, s1z = t1z + t2z;
                float t3x = sc.x * wc, t3y = sc.y * wc, t3z = sc.z * wc;
                float s2x = s1x + t3x, s2y = s1y + t3y, s2z = s1z + t3z;
                int v = pV[k];
                Vector3 d = disp[v];
                disp[v] = new Vector3(d.x + s2x, d.y + s2y, d.z + s2z);
            }
        }

        void ProjectRef(Vector3[] disp, Vector3[] sd)
        {
            for (int k = 0; k < pV.Length; k++)
                disp[pV[k]] += sd[pA[k]] * pwA[k] + sd[pB[k]] * pwB[k] + sd[pC[k]] * pwC[k];
        }

        // Smooth the CAGE displacement field before it is projected onto the mesh.
        // taubinPasses: shrink-free peak/sharp-edge removal (keeps overall shape).
        // avgPasses: plain diffusion, which widens each cage node's influence = the
        // "projection averaging range". Both run on the uniform cage graph, so they
        // are stable and live-adjustable with no rebuild.
        // Diffusion passes on an ARBITRARY cage-indexed field (the follower field gets its
        // own, lighter smoothing than the body's projection averaging).
        public void SmoothArray(Vector3[] arr, int passes)
        {
            if (cageNbr == null || arr == null || arr.Length != cageNbr.Length) return;
            int n = arr.Length;
            if (tmpDisp2 == null || tmpDisp2.Length != n) tmpDisp2 = new Vector3[n];
            Vector3[] tmp = tmpDisp2;
            bool ck = passes > 0 && CkDue(CK_ARRAY);
            if (ck) { CkSize(ref ckA, n); System.Array.Copy(arr, ckA, n); }
            // Jacobi passes as one job: even passes read arr and write tmp, odd ones the other
            // way round, each node its own slot. An odd count ends in tmp: copied back once.
            saArr = arr; saTmp = tmp;
            if (saBody == null) saBody = SmoothArrayPass;
            SoftBodySuite.Field.ParallelLoop.ForPasses(passes, n, CAGE_PAR_MIN, saBody);
            if (passes > 0 && (passes & 1) == 1) System.Array.Copy(tmp, arr, n);
            if (ck)
            {
                CkSize(ref ckB, n);
                SmoothArrayRef(ckA, ckB, passes);
                int diff = 0; float big = 0f;
                CkCompare(arr, ckA, n, ref diff, ref big);
                CkPost(CK_ARRAY, diff, n, big);
            }
        }
        Vector3[] tmpDisp2;
        Vector3[] saArr, saTmp;
        System.Action<int, int, int> saBody;
        void SmoothArrayPass(int pass, int lo, int hi)
        {
            Vector3[] arr = saArr, tmp = saTmp;
            int[][] nbr = cageNbr;
            Vector3[] src = (pass & 1) == 0 ? arr : tmp, dst = (pass & 1) == 0 ? tmp : arr;
            for (int i = lo; i < hi; i++)
            {
                int[] nb = nbr[i];
                if (nb.Length < 2) { dst[i] = src[i]; continue; }
                float ax = 0f, ay = 0f, az = 0f;
                for (int j = 0; j < nb.Length; j++) { Vector3 v = src[nb[j]]; ax = ax + v.x; ay = ay + v.y; az = az + v.z; }
                float dn = nb.Length;
                ax = ax / dn; ay = ay / dn; az = az / dn;
                Vector3 s = src[i];
                float dx = ax - s.x, dy = ay - s.y, dz = az - s.z;
                float ex = dx * 0.5f, ey = dy * 0.5f, ez = dz * 0.5f;
                dst[i] = new Vector3(s.x + ex, s.y + ey, s.z + ez);
            }
        }

        // the old SmoothArray, serial (every node writes its own slot, so the same numbers)
        void SmoothArrayRef(Vector3[] arr, Vector3[] tmp, int passes)
        {
            int n = arr.Length;
            for (int pass = 0; pass < passes; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    int[] nb = cageNbr[i];
                    if (nb.Length < 2) { tmp[i] = arr[i]; continue; }
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += arr[nb[j]];
                    avg /= nb.Length;
                    tmp[i] = arr[i] + (avg - arr[i]) * 0.5f;
                }
                System.Array.Copy(tmp, arr, n);
            }
        }

        public void SmoothDisp(int taubinPasses, int avgPasses)
        {
            if (cageNbr == null || simDisp == null) return;
            int n = simDisp.Length;
            if (tmpDisp == null || tmpDisp.Length != n) tmpDisp = new Vector3[n];
            int P = taubinPasses + avgPasses;
            bool ck = P > 0 && CkDue(CK_SMOOTH);
            if (ck) { CkSize(ref ckA, n); System.Array.Copy(simDisp, ckA, n); }
            // Jacobi passes as one job: even passes read A and write B, odd ones the other way
            // round, each node its own slot (fewer than 2 neighbours copies). Ending on the
            // buffer the old swap after every pass ended on gives the same numbers.
            Vector3[] A = simDisp, B = tmpDisp;
            sdA = A; sdB = B; sdTp = taubinPasses;
            if (sdBody == null) sdBody = SmoothDispPass;
            SoftBodySuite.Field.ParallelLoop.ForPasses(P, n, CAGE_PAR_MIN, sdBody);
            if (P > 0 && (P & 1) == 1) { simDisp = B; tmpDisp = A; }
            if (ck)
            {
                CkSize(ref ckB, n);
                Vector3[] want = SmoothDispRef(ckA, ckB, taubinPasses, avgPasses);
                int diff = 0; float big = 0f;
                CkCompare(simDisp, want, n, ref diff, ref big);
                CkPost(CK_SMOOTH, diff, n, big);
            }
        }

        Vector3[] sdA, sdB; int sdTp;
        System.Action<int, int, int> sdBody;
        void SmoothDispPass(int pass, int lo, int hi) { SmoothRange(sdA, sdB, sdTp, pass, lo, hi); }

        // Pass `pass` of SmoothDisp's job over the nodes [lo, hi) (tp = its Taubin passes)
        public void SmoothRange(Vector3[] A, Vector3[] B, int tp, int pass, int lo, int hi)
        {
            int[][] nbr = cageNbr;
            float lam = pass >= tp ? 0.5f : ((pass & 1) == 0 ? 0.5f : -0.53f);
            Vector3[] src = (pass & 1) == 0 ? A : B, dst = (pass & 1) == 0 ? B : A;
            for (int i = lo; i < hi; i++)
            {
                int[] nb = nbr[i];
                if (nb.Length < 2) { dst[i] = src[i]; continue; }
                float ax = 0f, ay = 0f, az = 0f;
                for (int j = 0; j < nb.Length; j++) { Vector3 v = src[nb[j]]; ax = ax + v.x; ay = ay + v.y; az = az + v.z; }
                float dn = nb.Length;
                ax = ax / dn; ay = ay / dn; az = az / dn;
                Vector3 s = src[i];
                float dx = ax - s.x, dy = ay - s.y, dz = az - s.z;
                float ex = dx * lam, ey = dy * lam, ez = dz * lam;
                dst[i] = new Vector3(s.x + ex, s.y + ey, s.z + ez);
            }
        }

        // ---- SmoothDisp and Project run as passes of someone else's job (the jell-o
        // stage's post-solve tail) ----
        // SmoothDisp's two buffers (A = simDisp); false when SmoothDisp would return at once
        public bool SmoothBuffers(out Vector3[] A, out Vector3[] B)
        {
            A = simDisp; B = null;
            if (cageNbr == null || simDisp == null) return false;
            int n = simDisp.Length;
            if (tmpDisp == null || tmpDisp.Length != n) tmpDisp = new Vector3[n];
            B = tmpDisp;
            return true;
        }

        // after P passes on those buffers: the swap SmoothDisp makes at its end
        public void SmoothDone(int P)
        {
            if (P > 0 && (P & 1) == 1) { Vector3[] a = simDisp; simDisp = tmpDisp; tmpDisp = a; }
        }

        // true when the next SmoothDisp with passes (smooth) or the next Project would run its
        // self-check; the caller then makes those calls itself
        public bool TailCheckDue(bool smooth)
        {
            return (smooth && ckTick[CK_SMOOTH] + 1 >= 600) || ckTick[CK_PROJECT] + 1 >= 600;
        }

        // what those calls do to the check counters when no check is due
        public void TailCheckSkip(bool smooth)
        {
            if (smooth) ckTick[CK_SMOOTH]++;
            ckTick[CK_PROJECT]++;
        }

        // the old SmoothDisp, serial, on the caller's buffers; returns the one holding the result
        Vector3[] SmoothDispRef(Vector3[] cur, Vector3[] tmp, int taubinPasses, int avgPasses)
        {
            int n = cur.Length;
            for (int pass = 0; pass < taubinPasses + avgPasses; pass++)
            {
                float lam = pass >= taubinPasses ? 0.5f : ((pass & 1) == 0 ? 0.5f : -0.53f);
                Vector3[] src = cur, dst = tmp;
                for (int i = 0; i < n; i++)
                {
                    int[] nb = cageNbr[i];
                    if (nb.Length < 2) { dst[i] = src[i]; continue; }
                    Vector3 avg = Vector3.zero;
                    for (int j = 0; j < nb.Length; j++) avg += src[nb[j]];
                    avg /= nb.Length;
                    dst[i] = src[i] + (avg - src[i]) * lam;
                }
                cur = dst; tmp = src;
            }
            return cur;
        }

        // ---- self-checks of the per-component and single-job versions above. Every 600th
        // call (the first 8 of a session for each) the old code runs on copies of the same
        // inputs and every value must match exactly: float ==, so -0 equals +0, and two NaNs
        // count as equal. The field can call these on its solve thread, so the line is
        // queued here and the jell-o stage logs it on the main thread (TakeCheckLog).
        const int CK_SMOOTH = 0, CK_ARRAY = 1, CK_PROJECT = 2, CK_INTERP = 3, CK_DELTA = 4, CK_N = 5;
        static readonly string[] CkNames = { "cage smooth", "cage smooth array", "cage project", "cage interp", "cage interp delta" };
        static readonly int[] ckClaims = new int[CK_N];
        readonly int[] ckTick = new int[CK_N];
        Vector3[] ckA, ckB, ckP;
        static readonly List<string> ckLines = new List<string>();
        static volatile int ckQueued;

        bool CkDue(int c)
        {
            if (++ckTick[c] < 600) return false;
            ckTick[c] = 0;
            return System.Threading.Interlocked.Increment(ref ckClaims[c]) <= 8;
        }

        static void CkSize(ref Vector3[] a, int n) { if (a == null || a.Length != n) a = new Vector3[n]; }

        static bool CkSame(float a, float b) { return a == b || (float.IsNaN(a) && float.IsNaN(b)); }

        static float CkGap(float a, float b)
        {
            if (CkSame(a, b)) return 0f;
            float d = System.Math.Abs(a - b);
            return float.IsNaN(d) ? float.PositiveInfinity : d;
        }

        static void CkCompare(Vector3[] got, Vector3[] want, int n, ref int diff, ref float big)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 a = got[i], b = want[i];
                if (CkSame(a.x, b.x) && CkSame(a.y, b.y) && CkSame(a.z, b.z)) continue;
                diff++;
                float g = Mathf.Max(CkGap(a.x, b.x), Mathf.Max(CkGap(a.y, b.y), CkGap(a.z, b.z)));
                if (g > big) big = g;
            }
        }

        void CkPost(int c, int diff, int all, float big)
        {
            string s = "[SoftBody] pass2 check '" + CkNames[c] + "': " + diff + " of " + all + " differ (largest "
                + big.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + " m)";
            lock (ckLines) { ckLines.Add(s); ckQueued = ckLines.Count; }
            // the render-sized copy is only needed while project checks are left
            if (c == CK_PROJECT && ckClaims[CK_PROJECT] >= 8) ckP = null;
        }

        // MAIN THREAD: the next queued check line, or null (one int test when none)
        public static string TakeCheckLog()
        {
            if (ckQueued == 0) return null;
            lock (ckLines)
            {
                string s = null;
                if (ckLines.Count > 0) { s = ckLines[0]; ckLines.RemoveAt(0); }
                ckQueued = ckLines.Count;
                return s;
            }
        }

        // -------- viz --------
        // The cage as two submeshes: translucent faces and the edges as lines. Colours run
        // from lo (no paint) to hi (full paint).
        public Mesh MakeVizMesh(Color lo, Color hi)
        {
            Mesh m = new Mesh();
            m.name = "cage_view";
            if (simRest.Length > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m.vertices = simRest;
            Color[] cols = new Color[simRest.Length];
            for (int i = 0; i < cols.Length; i++)
                cols[i] = Color.Lerp(lo, hi, simWeight[i]);
            m.colors = cols;
            m.subMeshCount = 2;
            m.SetTriangles(simTris, 0);
            HashSet<long> seen = new HashSet<long>();
            List<int> lines = new List<int>(simTris.Length * 2);
            for (int t = 0; t + 2 < simTris.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = simTris[t + e], b = simTris[t + (e + 1) % 3];
                    if (seen.Add(EKey(a, b))) { lines.Add(a); lines.Add(b); }
                }
            m.SetIndices(lines.ToArray(), MeshTopology.Lines, 1);
            m.RecalculateBounds(); m.MarkDynamic();
            return m;
        }

        // Fill and line materials for the cage view. Sprites/Default is the shader the paint
        // overlay and the collider view already draw with inside VNyan (vertex colours, both
        // sides, alpha), so it is tried first.
        public static Material[] MakeVizMaterials()
        {
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null) sh = Shader.Find("Hidden/Internal-Colored");
            if (sh == null) return null;
            Material fill = new Material(sh);
            fill.color = new Color(1f, 1f, 1f, 0.3f);
            Material line = new Material(sh);
            line.color = Color.white;
            line.renderQueue = fill.renderQueue + 1;
            return new Material[] { fill, line };
        }

        static readonly List<Vector3> vizScratch = new List<Vector3>();
        // Puts each cage point on the finished body: the body triangle it is bound to, read from
        // the stage's output arrays, then pushed lift metres along the surface normal so it
        // sits just above the skin. Reads only the bind data and the arrays given, so it is the
        // same on frames that skip the solve and safe next to a worker thread.
        public void UpdateViz(Mesh m, Vector3[] baked, Vector3[] normals, float lift)
        {
            if (m == null || baked == null || normals == null || bindA == null || baked.Length != normals.Length) return;
            int n = simRest.Length, nb = baked.Length;
            vizScratch.Clear();
            for (int i = 0; i < n; i++)
            {
                int ia = bindA[i], ib = bindB[i], ic = bindC[i];
                if (ia < 0 || ib < 0 || ic < 0 || ia >= nb || ib >= nb || ic >= nb) { vizScratch.Add(simRest[i]); continue; }
                Vector3 p = baked[ia] * barA[i] + baked[ib] * barB[i] + baked[ic] * barC[i];
                Vector3 nn = normals[ia] * barA[i] + normals[ib] * barB[i] + normals[ic] * barC[i];
                float mg = nn.magnitude;
                if (mg > 1e-9f) p += nn * (lift / mg);
                vizScratch.Add(p);
            }
            m.SetVertices(vizScratch);
            m.RecalculateBounds();
        }

        // ==================== remesh operators ====================
        // rep is a WELD-GROUP ORDINAL, not a render vertex index. mvp/baked are
        // render-indexed, so we must resolve the group's representative RENDER vertex
        // (weldMembers[rep][0]) before sampling position: using the ordinal directly
        // scrambles positions the moment welding shifts ordinals below render indices,
        // which manufactures giant fake edges and makes the remesher run away.
        static int Local(int rep, int[] repLocal, List<Vector3> P, List<float> W, List<int> repOf, Vector3[] mvp, float[] wRep, List<int>[] weldMembers)
        {
            int l = repLocal[rep];
            if (l >= 0) return l;
            l = P.Count; repLocal[rep] = l;
            int rv = (weldMembers[rep] != null && weldMembers[rep].Count > 0) ? weldMembers[rep][0] : rep;
            P.Add(mvp[rv]); W.Add(wRep[rep]); repOf.Add(rv);   // repOf stores a RENDER index (for baked[] binding)
            return l;
        }
        static long EKey(int a, int b) { return a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a; }
        static float MaxEdge(Vector3[] P, int[] T)
        {
            float mx = 0.001f;
            for (int t = 0; t < T.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    float d = (P[T[t + e]] - P[T[t + (e + 1) % 3]]).magnitude;
                    if (d > mx) mx = d;
                }
            return mx;
        }
        // Which piece of the surface each vertex is on, pieces being joined by triangles;
        // null when it is all one piece.
        static int[] Pieces(int nv, int[] T, out int count)
        {
            int[] par = new int[nv];
            for (int i = 0; i < nv; i++) par[i] = i;
            for (int t = 0; t < T.Length; t += 3)
            {
                Join(par, T[t], T[t + 1]);
                Join(par, T[t + 1], T[t + 2]);
            }
            int[] id = new int[nv], piece = new int[nv];
            for (int i = 0; i < nv; i++) id[i] = -1;
            count = 0;
            for (int i = 0; i < nv; i++)
            {
                int r = Root(par, i);
                if (id[r] < 0) id[r] = count++;
                piece[i] = id[r];
            }
            return count > 1 ? piece : null;
        }
        static int Root(int[] par, int i)
        {
            while (par[i] != i) { par[i] = par[par[i]]; i = par[i]; }
            return i;
        }
        static void Join(int[] par, int a, int b)
        {
            a = Root(par, a); b = Root(par, b);
            if (a != b) par[a] = b;
        }
        // Pieces that only look separate because the mesh is not welded between them (an unwelded
        // seam, a part stitched on with vertices of its own) are one surface and stay joined: two
        // pieces are one where an open edge of the whole mesh on one lies within tol of an open
        // edge of the whole mesh on the other, with the skin on both sides facing the same way.
        // The walls of a closed cleavage never join: they are not open edges of the mesh, and
        // they face each other. Returns null when everything ends up as one piece.
        static int[] JoinSeams(int[] piece, ref int count, out int joins, Vector3[] oP, int[] oRep, int[] repLocal,
                               int[] meshTris, int[] weldOf, Vector3[] mNrm, float tol)
        {
            joins = 0;
            // how many triangles of the whole mesh use each edge between two cage-source vertices,
            // kept at the edge's lower vertex (a few neighbours each, so a plain list search)
            int nl = oP.Length;
            List<int>[] eTo = new List<int>[nl], eUse = new List<int>[nl];
            for (int t = 0; t + 2 < meshTris.Length; t += 3)
            {
                int ga = weldOf[meshTris[t]], gb = weldOf[meshTris[t + 1]], gc = weldOf[meshTris[t + 2]];
                if (ga == gb || gb == gc || ga == gc) continue;
                int a = repLocal[ga], b = repLocal[gb], c = repLocal[gc];
                CountUse(eTo, eUse, a, b); CountUse(eTo, eUse, b, c); CountUse(eTo, eUse, c, a);
            }
            List<int> ea = new List<int>(), eb = new List<int>();
            float mean = 0f;
            for (int a = 0; a < nl; a++)
            {
                if (eTo[a] == null) continue;
                for (int k = 0; k < eTo[a].Count; k++)
                {
                    if (eUse[a][k] != 1) continue;
                    int b = eTo[a][k];
                    if (piece[a] != piece[b]) continue;   // on an unpainted triangle between two pieces: not a seam edge
                    ea.Add(a); eb.Add(b);
                    mean += (oP[a] - oP[b]).magnitude;
                }
            }
            if (ea.Count == 0) return piece;
            float cs = Mathf.Max(tol, mean / ea.Count);
            Vector3 pad = new Vector3(tol, tol, tol);
            Dictionary<long, List<int>> cells = new Dictionary<long, List<int>>();
            for (int k = 0; k < ea.Count; k++)
            {
                Vector3 mn = Vector3.Min(oP[ea[k]], oP[eb[k]]) - pad, mx = Vector3.Max(oP[ea[k]], oP[eb[k]]) + pad;
                int x0 = Mathf.FloorToInt(mn.x / cs), x1 = Mathf.FloorToInt(mx.x / cs);
                int y0 = Mathf.FloorToInt(mn.y / cs), y1 = Mathf.FloorToInt(mx.y / cs);
                int z0 = Mathf.FloorToInt(mn.z / cs), z1 = Mathf.FloorToInt(mx.z / cs);
                if ((long)x1 - x0 > 16 || (long)y1 - y0 > 16 || (long)z1 - z0 > 16) continue;   // degenerate/NaN
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            long key = SeamKey(x, y, z);
                            List<int> l;
                            if (!cells.TryGetValue(key, out l)) { l = new List<int>(4); cells[key] = l; }
                            l.Add(k);
                        }
            }
            int[] par = new int[count];
            for (int i = 0; i < count; i++) par[i] = i;
            float tol2 = tol * tol;
            for (int k = 0; k < ea.Count; k++)
                for (int e = 0; e < 2; e++)
                {
                    int v = e == 0 ? ea[k] : eb[k];
                    Vector3 p = oP[v];
                    List<int> l;
                    if (!cells.TryGetValue(SeamKey(Mathf.FloorToInt(p.x / cs), Mathf.FloorToInt(p.y / cs), Mathf.FloorToInt(p.z / cs)), out l)) continue;
                    for (int j = 0; j < l.Count; j++)
                    {
                        int o = l[j];
                        int pa = Root(par, piece[v]), pb = Root(par, piece[ea[o]]);
                        if (pa == pb) continue;
                        Vector3 a2 = oP[ea[o]], b2 = oP[eb[o]];
                        if ((p - OnSegment(a2, b2, p)).sqrMagnitude > tol2) continue;
                        int rv = oRep[v], ra = oRep[ea[o]], rb = oRep[eb[o]];
                        if (mNrm != null && rv < mNrm.Length && ra < mNrm.Length && rb < mNrm.Length
                            && Vector3.Dot(mNrm[rv], mNrm[ra] + mNrm[rb]) <= 0f) continue;
                        par[pa] = pb;
                        joins++;
                    }
                }
            if (joins == 0) return piece;
            int[] id = new int[count];
            for (int i = 0; i < count; i++) id[i] = -1;
            int nc = 0;
            for (int i = 0; i < count; i++)
            {
                int r = Root(par, i);
                if (id[r] < 0) id[r] = nc++;
            }
            count = nc;
            if (nc <= 1) return null;
            int[] np = new int[piece.Length];
            for (int i = 0; i < piece.Length; i++) np[i] = id[Root(par, piece[i])];
            return np;
        }
        static void CountUse(List<int>[] eTo, List<int>[] eUse, int a, int b)
        {
            if (a < 0 || b < 0) return;
            int lo = a < b ? a : b, hi = a < b ? b : a;
            if (eTo[lo] == null) { eTo[lo] = new List<int>(6); eUse[lo] = new List<int>(6); }
            int k = eTo[lo].IndexOf(hi);
            if (k < 0) { eTo[lo].Add(hi); eUse[lo].Add(1); }
            else eUse[lo][k]++;
        }
        static long SeamKey(int x, int y, int z)
        { return ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF); }
        static Vector3 OnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float d = ab.sqrMagnitude;
            if (d < 1e-20f) return a;
            return a + ab * Mathf.Clamp01(Vector3.Dot(p - a, ab) / d);
        }
        static int[] TriPieces(int[] T, int[] piece)
        {
            int[] tp = new int[T.Length / 3];
            for (int t = 0; t < tp.Length; t++) tp[t] = piece[T[t * 3]];
            return tp;
        }

        // ==================== remesh operators ====================
        // The remesher works on flat arrays. Every sweep numbers the mesh's edges in the order
        // their first triangle meets them (the order a dictionary keyed by edge would list
        // them) and chains the triangles of each edge in ascending order, so every loop below
        // visits edges and triangles in the sequence the dictionary version did and the
        // cage comes out the same. All scratch is kept between sweeps.
        sealed class Remesher
        {
            public Vector3[] P; public float[] W; public int[] C; public int pn;   // vertices (C: piece of each, or null)
            public int[] T; public int tn;                                          // triangle corners, -1 in the first corner = dead

            // edge table of the current sweep
            long[] hKey; int[] hVal; int hMask;       // open addressing, value = edge id + 1
            int[] eLo, eHi, eCount, eHead, eTail;     // per edge id: end vertices (lo < hi), triangle count, first / last half-edge
            int[] nextH;                              // per half-edge (a corner index of T): the next one on the same edge, or -1
            int ne;

            // scratch for the operators
            int[] adjStart, adj, vtStart, vt, fill, val;
            bool[] boundary, touched;
            bool[] triTouched;
            int[] longs;
            Vector3[] cen; int[] cnt;
            float[] sKey; int[] sVal; int sn;         // the short edges of a sweep: length, edge id

            Remesher() { }

            public Remesher(List<Vector3> p, List<float> w, List<int> c, List<int> t)
            {
                pn = p.Count; tn = t.Count;
                int pc = System.Math.Max(pn * 2, 1024), tc = System.Math.Max(tn * 2, 4096);
                P = new Vector3[pc]; W = new float[pc]; C = c != null ? new int[pc] : null; T = new int[tc];
                p.CopyTo(P); w.CopyTo(W); if (c != null) c.CopyTo(C); t.CopyTo(T);
            }

            void EnsureP(int need)
            {
                if (need <= P.Length) return;
                int n = System.Math.Max(need, P.Length * 2);
                System.Array.Resize(ref P, n); System.Array.Resize(ref W, n);
                if (C != null) System.Array.Resize(ref C, n);
            }
            void EnsureT(int need)
            {
                if (need <= T.Length) return;
                System.Array.Resize(ref T, System.Math.Max(need, T.Length * 2));
            }
            static void Size<A>(ref A[] a, int n)
            {
                if (a == null || a.Length < n) a = new A[System.Math.Max(n, a == null ? 0 : a.Length * 2)];
            }

            // ---- edge table
            static int Mix(long key) { return (int)((ulong)key * 11400714819323198485UL >> 32); }

            void BuildEdges()
            {
                int slots = tn;
                int want = 64; while (want < slots * 2) want <<= 1;
                if (hKey == null || hKey.Length < want) { hKey = new long[want]; hVal = new int[want]; }
                else System.Array.Clear(hVal, 0, want);
                hMask = want - 1;
                Size(ref eLo, slots); Size(ref eHi, slots); Size(ref eCount, slots); Size(ref eHead, slots); Size(ref eTail, slots);
                Size(ref nextH, slots);
                ne = 0;
                for (int t = 0; t < tn; t += 3)
                {
                    if (T[t] < 0) continue;
                    for (int e = 0; e < 3; e++)
                    {
                        int a = T[t + e], b = T[t + (e + 1) % 3];
                        int lo = a < b ? a : b, hi = a < b ? b : a;
                        long key = ((long)lo << 32) | (uint)hi;
                        int h = t + e;
                        int s = Mix(key) & hMask;
                        for (; ; )
                        {
                            int v = hVal[s];
                            if (v == 0)
                            {
                                int id = ne++;
                                hKey[s] = key; hVal[s] = id + 1;
                                eLo[id] = lo; eHi[id] = hi; eCount[id] = 1; eHead[id] = h; eTail[id] = h;
                                nextH[h] = -1;
                                break;
                            }
                            if (hKey[s] == key)
                            {
                                int id = v - 1;
                                nextH[eTail[id]] = h; eTail[id] = h; nextH[h] = -1; eCount[id]++;
                                break;
                            }
                            s = (s + 1) & hMask;
                        }
                    }
                }
            }

            // id of the edge a-b in the table of the last BuildEdges, or -1
            int FindEdge(int a, int b)
            {
                int lo = a < b ? a : b, hi = a < b ? b : a;
                long key = ((long)lo << 32) | (uint)hi;
                int s = Mix(key) & hMask;
                for (; ; )
                {
                    int v = hVal[s];
                    if (v == 0) return -1;
                    if (hKey[s] == key) return v - 1;
                    s = (s + 1) & hMask;
                }
            }

            // drop the dead triangles, keep the order of the rest
            void CompactTris()
            {
                int w = 0;
                for (int t = 0; t < tn; t += 3)
                {
                    if (T[t] < 0) continue;
                    T[w] = T[t]; T[w + 1] = T[t + 1]; T[w + 2] = T[t + 2]; w += 3;
                }
                tn = w;
            }

            // Drop the vertices no triangle uses, numbering the rest by first use.
            public void CompactUnused()
            {
                int n = pn;
                int[] map = new int[n]; for (int i = 0; i < n; i++) map[i] = -1;
                Vector3[] nP = new Vector3[n]; float[] nW = new float[n];
                int[] nC = C != null ? new int[n] : null;
                int k = 0;
                for (int t = 0; t < tn; t++)
                {
                    int v = T[t];
                    if (map[v] < 0) { map[v] = k; nP[k] = P[v]; nW[k] = W[v]; if (nC != null) nC[k] = C[v]; k++; }
                    T[t] = map[v];
                }
                System.Array.Resize(ref nP, k); System.Array.Resize(ref nW, k);
                if (nC != null) System.Array.Resize(ref nC, k);
                P = nP; W = nW; C = nC; pn = k;
            }

            // ---- split
            public int SplitLong(float hi, System.Diagnostics.Stopwatch sw, long budget)
            {
                int changed = 0;
                BuildEdges();
                Size(ref longs, ne);
                int nl = 0;
                for (int e = 0; e < ne; e++)
                    if ((P[eLo[e]] - P[eHi[e]]).magnitude > hi) longs[nl++] = e;
                for (int i = 0; i < nl; i++)
                {
                    if ((i & 1023) == 0 && sw.ElapsedMilliseconds > budget) break;
                    int e = longs[i];
                    int u = eLo[e], v = eHi[e];
                    bool bad = false;
                    for (int h = eHead[e]; h >= 0; h = nextH[h])
                        if (T[h - h % 3] < 0) { bad = true; break; }
                    if (bad) continue;
                    int mid = pn;
                    EnsureP(pn + 1);
                    P[mid] = (P[u] + P[v]) * 0.5f; W[mid] = (W[u] + W[v]) * 0.5f;
                    if (C != null) C[mid] = C[u];
                    pn++;
                    changed++;
                    EnsureT(tn + 3 * 2 * eCount[e]);
                    for (int h = eHead[e]; h >= 0; h = nextH[h])
                    {
                        int t = h - h % 3;
                        int i0 = T[t], i1 = T[t + 1], i2 = T[t + 2];
                        T[t] = -1;
                        for (int k = 0; k < 3; k++)
                        {
                            int a = k == 0 ? i0 : (k == 1 ? i1 : i2);
                            int b = k == 0 ? i1 : (k == 1 ? i2 : i0);
                            int c = k == 0 ? i2 : (k == 1 ? i0 : i1);
                            if ((a == u && b == v) || (a == v && b == u))
                            {
                                T[tn] = a; T[tn + 1] = mid; T[tn + 2] = c;
                                T[tn + 3] = mid; T[tn + 4] = b; T[tn + 5] = c;
                                tn += 6;
                                break;
                            }
                        }
                    }
                }
                CompactTris();
                return changed;
            }

            // ---- collapse
            static int CmpLen(KeyValuePair<float, int> a, KeyValuePair<float, int> b) { return a.Key.CompareTo(b.Key); }

            // the short interior edges in edge order, unsorted
            void FillShorts(float lo)
            {
                Size(ref sKey, ne); Size(ref sVal, ne);
                sn = 0;
                for (int e = 0; e < ne; e++)
                {
                    int a2 = eLo[e], b2 = eHi[e];
                    float len = (P[a2] - P[b2]).magnitude;
                    if (len < lo && !boundary[a2] && !boundary[b2]) { sKey[sn] = len; sVal[sn] = e; sn++; }
                }
            }

            // Order the short edges by length. Equal lengths keep whatever order List.Sort leaves
            // them in, and that order decides which of two equally short edges collapses first, so
            // the sort below repeats List.Sort's own steps (introsort, median of three, insertion
            // sort under 17 items) on the two arrays and is checked against List.Sort itself once
            // (SortMatches). If that check fails, or a sweep runs out of recursion depth, the
            // framework sort does the work instead.
            void SortShorts(float lo)
            {
                if (sn < 2) return;
                if (SortMatches() && IntroSort(0, sn - 1, 2 * FloorLog2(sn))) return;
                FillShorts(lo);
                List<KeyValuePair<float, int>> l = new List<KeyValuePair<float, int>>();
                for (int i = 0; i < sn; i++) l.Add(new KeyValuePair<float, int>(sKey[i], sVal[i]));
                l.Sort(CmpLen);
                for (int i = 0; i < sn; i++) { sKey[i] = l[i].Key; sVal[i] = l[i].Value; }
            }

            static int FloorLog2(int n) { int r = 0; while (n > 1) { r++; n >>= 1; } return r; }

            bool IntroSort(int lo, int hi, int depth)
            {
                while (hi > lo)
                {
                    int size = hi - lo + 1;
                    if (size <= 16)
                    {
                        if (size == 2) { SwapIfGreater(lo, hi); return true; }
                        if (size == 3) { SwapIfGreater(lo, hi - 1); SwapIfGreater(lo, hi); SwapIfGreater(hi - 1, hi); return true; }
                        for (int i = lo; i < hi; i++)
                        {
                            int j = i; float tk = sKey[i + 1]; int tv = sVal[i + 1];
                            while (j >= lo && tk < sKey[j]) { sKey[j + 1] = sKey[j]; sVal[j + 1] = sVal[j]; j--; }
                            sKey[j + 1] = tk; sVal[j + 1] = tv;
                        }
                        return true;
                    }
                    if (depth == 0) return false;
                    depth--;
                    int mid = lo + ((hi - lo) / 2);
                    SwapIfGreater(lo, mid); SwapIfGreater(lo, hi); SwapIfGreater(mid, hi);
                    float pk = sKey[mid]; int pv = sVal[mid];
                    Swap(mid, hi - 1);
                    int left = lo, right = hi - 1;
                    while (left < right)
                    {
                        while (sKey[++left] < pk) { }
                        while (pk < sKey[--right]) { }
                        if (left >= right) break;
                        Swap(left, right);
                    }
                    Swap(left, hi - 1);
                    if (!IntroSort(left + 1, hi, depth)) return false;
                    hi = left - 1;
                }
                return true;
            }
            void SwapIfGreater(int a, int b)
            {
                if (a != b && sKey[a] > sKey[b]) Swap(a, b);
            }
            void Swap(int a, int b)
            {
                float k = sKey[a]; sKey[a] = sKey[b]; sKey[b] = k;
                int v = sVal[a]; sVal[a] = sVal[b]; sVal[b] = v;
            }

            static int sortState;   // 0 not checked, 1 matches List.Sort, 2 does not
            static bool SortMatches()
            {
                if (sortState != 0) return sortState == 1;
                bool ok = true;
                Remesher t = new Remesher();
                int[] sizes = { 3, 9, 16, 17, 40, 300, 2000, 9000 };
                for (int si = 0; si < sizes.Length && ok; si++)
                    for (int pat = 0; pat < 5 && ok; pat++)
                    {
                        int n = sizes[si];
                        t.sKey = new float[n]; t.sVal = new int[n]; t.sn = n;
                        List<KeyValuePair<float, int>> l = new List<KeyValuePair<float, int>>();
                        uint r = 12345u + (uint)(n * 7 + pat);
                        for (int i = 0; i < n; i++)
                        {
                            r = r * 1664525u + 1013904223u;
                            float k;
                            if (pat == 0) k = (float)((r >> 8) % 7);
                            else if (pat == 1) k = (float)((r >> 8) % 1000) * 0.001f;
                            else if (pat == 2) k = (float)(n - i);
                            else if (pat == 3) k = (float)(i / 3);
                            else k = (float)((r >> 8) % 100000) * 1e-5f;
                            t.sKey[i] = k; t.sVal[i] = i;
                            l.Add(new KeyValuePair<float, int>(k, i));
                        }
                        l.Sort(CmpLen);
                        if (!t.IntroSort(0, n - 1, 2 * FloorLog2(n))) { ok = false; break; }
                        for (int i = 0; i < n; i++) if (t.sVal[i] != l[i].Value) { ok = false; break; }
                    }
                sortState = ok ? 1 : 2;
                return ok;
            }

            public int CollapseShort(float lo, float hi, System.Diagnostics.Stopwatch sw, long budget)
            {
                int changed = 0;
                BuildEdges();
                int n = pn;
                Size(ref adjStart, n + 1); Size(ref vtStart, n + 1); Size(ref fill, n);
                Size(ref boundary, n); Size(ref touched, n);
                System.Array.Clear(adjStart, 0, n + 1); System.Array.Clear(vtStart, 0, n + 1);
                System.Array.Clear(boundary, 0, n); System.Array.Clear(touched, 0, n);
                // neighbours of each vertex (CSR), boundary flags
                for (int e = 0; e < ne; e++)
                {
                    int a = eLo[e], b = eHi[e];
                    adjStart[a + 1]++; adjStart[b + 1]++;
                    if (eCount[e] < 2) { boundary[a] = true; boundary[b] = true; }
                }
                for (int i = 0; i < n; i++) adjStart[i + 1] += adjStart[i];
                Size(ref adj, adjStart[n]);
                for (int i = 0; i < n; i++) fill[i] = adjStart[i];
                for (int e = 0; e < ne; e++)
                {
                    int a = eLo[e], b = eHi[e];
                    adj[fill[a]++] = b; adj[fill[b]++] = a;
                }
                // triangles of each vertex (CSR)
                for (int t = 0; t < tn; t += 3)
                {
                    if (T[t] < 0) continue;
                    vtStart[T[t] + 1]++; vtStart[T[t + 1] + 1]++; vtStart[T[t + 2] + 1]++;
                }
                for (int i = 0; i < n; i++) vtStart[i + 1] += vtStart[i];
                Size(ref vt, vtStart[n]);
                for (int i = 0; i < n; i++) fill[i] = vtStart[i];
                for (int t = 0; t < tn; t += 3)
                {
                    if (T[t] < 0) continue;
                    vt[fill[T[t]]++] = t; vt[fill[T[t + 1]]++] = t; vt[fill[T[t + 2]]++] = t;
                }
                // shortest edges first: they are the instability we exist to remove, and
                // collapsing them first frees their neighbourhoods for the next sweep
                FillShorts(lo);
                SortShorts(lo);
                for (int si = 0; si < sn; si++)
                {
                    if ((si & 1023) == 0 && sw.ElapsedMilliseconds > budget) break;
                    int e = sVal[si];
                    int u = eLo[e], v = eHi[e];
                    if (touched[u] || touched[v]) continue;
                    Vector3 mid = (P[u] + P[v]) * 0.5f;
                    bool ok = true;
                    for (int j = adjStart[u]; j < adjStart[u + 1] && ok; j++) { int q = adj[j]; if (q != v && (mid - P[q]).magnitude > hi) ok = false; }
                    for (int j = adjStart[v]; j < adjStart[v + 1] && ok; j++) { int q = adj[j]; if (q != u && (mid - P[q]).magnitude > hi) ok = false; }
                    if (!ok) continue;
                    P[u] = mid; W[u] = (W[u] + W[v]) * 0.5f;
                    for (int j = vtStart[v]; j < vtStart[v + 1]; j++)
                    {
                        int t = vt[j];
                        if (T[t] < 0) continue;
                        bool hasU = (T[t] == u || T[t + 1] == u || T[t + 2] == u);
                        if (hasU) { T[t] = -1; continue; }
                        for (int k = 0; k < 3; k++) if (T[t + k] == v) T[t + k] = u;
                    }
                    touched[u] = true; touched[v] = true;
                    for (int j = adjStart[u]; j < adjStart[u + 1]; j++) touched[adj[j]] = true;
                    for (int j = adjStart[v]; j < adjStart[v + 1]; j++) touched[adj[j]] = true;
                    changed++;
                }
                CompactTris();
                return changed;
            }

            // ---- flip
            static int Third(int[] T, int t, int u, int v)
            {
                for (int e = 0; e < 3; e++) { int x = T[t + e]; if (x != u && x != v) return x; }
                return -1;
            }
            static int Dev(int valence, bool bnd) { int d = valence - (bnd ? 4 : 6); return d < 0 ? -d : d; }

            public void FlipEdges()
            {
                BuildEdges();
                int n = pn;
                Size(ref val, n); Size(ref boundary, n); Size(ref triTouched, tn / 3 + 1);
                System.Array.Clear(val, 0, n); System.Array.Clear(boundary, 0, n);
                System.Array.Clear(triTouched, 0, tn / 3 + 1);
                for (int e = 0; e < ne; e++)
                {
                    int a = eLo[e], b = eHi[e];
                    val[a]++; val[b]++;
                    if (eCount[e] < 2) { boundary[a] = true; boundary[b] = true; }
                }
                for (int e = 0; e < ne; e++)
                {
                    if (eCount[e] != 2) continue;
                    int h1 = eHead[e], h2 = nextH[h1];
                    int t1 = h1 - h1 % 3, t2 = h2 - h2 % 3;
                    if (T[t1] < 0 || T[t2] < 0 || triTouched[t1 / 3] || triTouched[t2 / 3]) continue;
                    int u = eLo[e], v = eHi[e];
                    int a = Third(T, t1, u, v), b = Third(T, t2, u, v);
                    if (a < 0 || b < 0 || a == b) continue;
                    if (FindEdge(a, b) >= 0) continue;
                    if (val[u] <= 3 || val[v] <= 3) continue;
                    int before = Dev(val[u], boundary[u]) + Dev(val[v], boundary[v]) + Dev(val[a], boundary[a]) + Dev(val[b], boundary[b]);
                    int after = Dev(val[u] - 1, boundary[u]) + Dev(val[v] - 1, boundary[v]) + Dev(val[a] + 1, boundary[a]) + Dev(val[b] + 1, boundary[b]);
                    if (after >= before) continue;
                    int du = u, dv = v;
                    bool fwd = false;
                    for (int k = 0; k < 3 && !fwd; k++)
                        if (T[t1 + k] == u && T[t1 + (k + 1) % 3] == v) fwd = true;
                    if (!fwd) { du = v; dv = u; }
                    // t1=(du,dv,a), t2=(dv,du,b)  ->  (du,b,a) and (dv,a,b)
                    T[t1] = du; T[t1 + 1] = b; T[t1 + 2] = a;
                    T[t2] = dv; T[t2 + 1] = a; T[t2 + 2] = b;
                    val[du]--; val[dv]--; val[a]++; val[b]++;
                    triTouched[t1 / 3] = true; triTouched[t2 / 3] = true;
                }
            }

            // ---- relax towards the neighbour centroid, then back onto the source surface
            public void SmoothProject(TriGrid grid)
            {
                BuildEdges();
                int n = pn;
                Size(ref boundary, n); Size(ref cen, n); Size(ref cnt, n);
                System.Array.Clear(boundary, 0, n); System.Array.Clear(cen, 0, n); System.Array.Clear(cnt, 0, n);
                for (int e = 0; e < ne; e++)
                {
                    int a = eLo[e], b = eHi[e];
                    cen[a] += P[b]; cnt[a]++; cen[b] += P[a]; cnt[b]++;
                    if (eCount[e] < 2) { boundary[a] = true; boundary[b] = true; }
                }
                for (int i = 0; i < n; i++)
                {
                    if (boundary[i] || cnt[i] < 3) continue;
                    Vector3 target = P[i] + (cen[i] / cnt[i] - P[i]) * 0.5f;
                    int bt; Vector3 cp, bar;
                    P[i] = grid.Nearest(target, C != null ? C[i] : -1, out bt, out cp, out bar) ? cp : target;
                }
            }
        }

        // ==================== triangle spatial hash ====================
        // Cells are looked up through an open-addressing table on the packed cell key and
        // their triangle lists live in one flat array, each list in ascending triangle order.
        // Queries walk the cells ring by ring in the same order as ever, so ties between
        // equally near triangles are still settled the same way.
        public class TriGrid
        {
            readonly Vector3[] P; readonly int[] T; readonly float cell;
            long[] cKey; int[] cSlot; int cMask;        // table: slot holds cell id + 1
            int[] cStart;                                // cell id -> first entry in cTris (length cells + 1)
            int[] cTris;                                 // triangle corner indices, grouped by cell
            int cells;
            float[] eBox;                                // per entry of cTris: min xyz, max xyz of its triangle (frozen grids only)

            public TriGrid(Vector3[] p, int[] t, float cellSize) : this(p, t, cellSize, false) { }

            // frozen: the caller promises not to move the points after this call, so each
            // triangle's bounding box is kept next to its cell entry and the queries can reject
            // far candidates from it (the points are otherwise read live on every query).
            public TriGrid(Vector3[] p, int[] t, float cellSize, bool frozen)
            {
                P = p; T = t; cell = Mathf.Max(cellSize, 0.001f);
                int nt = T.Length / 3;
                int size = 64; while (size < nt * 2) size <<= 1;
                cKey = new long[size]; cSlot = new int[size]; cMask = size - 1;
                long[] ids = new long[System.Math.Max(64, nt)];            // key of each cell id
                int[] pairCell = new int[System.Math.Max(64, nt * 3)];     // (cell id, triangle) in insertion order
                int[] pairTri = new int[pairCell.Length];
                int np = 0;
                for (int i = 0; i + 2 < T.Length; i += 3)
                {
                    Vector3 a = P[T[i]], b = P[T[i + 1]], c = P[T[i + 2]];
                    Vector3 mn = Vector3.Min(a, Vector3.Min(b, c)), mx = Vector3.Max(a, Vector3.Max(b, c));
                    int x0 = Mathf.FloorToInt(mn.x / cell), x1 = Mathf.FloorToInt(mx.x / cell);
                    int y0 = Mathf.FloorToInt(mn.y / cell), y1 = Mathf.FloorToInt(mx.y / cell);
                    int z0 = Mathf.FloorToInt(mn.z / cell), z1 = Mathf.FloorToInt(mx.z / cell);
                    if ((long)x1 - x0 > 96 || (long)y1 - y0 > 96 || (long)z1 - z0 > 96) continue;   // degenerate/NaN
                    for (int x = x0; x <= x1; x++)
                        for (int y = y0; y <= y1; y++)
                            for (int z = z0; z <= z1; z++)
                            {
                                long k = CKey(x, y, z);
                                int s = Slot(k) ;
                                int id = cSlot[s] - 1;
                                if (id < 0)
                                {
                                    if (cells == ids.Length) System.Array.Resize(ref ids, cells * 2);
                                    id = cells++; ids[id] = k; cKey[s] = k; cSlot[s] = id + 1;
                                    if (cells * 2 > cMask) Rehash(ids);
                                }
                                if (np == pairCell.Length)
                                {
                                    System.Array.Resize(ref pairCell, np * 2); System.Array.Resize(ref pairTri, np * 2);
                                }
                                pairCell[np] = id; pairTri[np] = i; np++;
                            }
                }
                cStart = new int[cells + 1];
                for (int q = 0; q < np; q++) cStart[pairCell[q] + 1]++;
                for (int c = 0; c < cells; c++) cStart[c + 1] += cStart[c];
                cTris = new int[np];
                int[] fillAt = new int[cells];
                for (int c = 0; c < cells; c++) fillAt[c] = cStart[c];
                for (int q = 0; q < np; q++) cTris[fillAt[pairCell[q]]++] = pairTri[q];
                if (frozen)
                {
                    eBox = new float[np * 6];
                    for (int j = 0; j < np; j++)
                    {
                        int tt = cTris[j];
                        Vector3 a = P[T[tt]], b = P[T[tt + 1]], c = P[T[tt + 2]];
                        int o = j * 6;
                        eBox[o] = Mathf.Min(a.x, Mathf.Min(b.x, c.x)); eBox[o + 1] = Mathf.Min(a.y, Mathf.Min(b.y, c.y)); eBox[o + 2] = Mathf.Min(a.z, Mathf.Min(b.z, c.z));
                        eBox[o + 3] = Mathf.Max(a.x, Mathf.Max(b.x, c.x)); eBox[o + 4] = Mathf.Max(a.y, Mathf.Max(b.y, c.y)); eBox[o + 5] = Mathf.Max(a.z, Mathf.Max(b.z, c.z));
                    }
                }
            }
            static long CKey(int x, int y, int z)
            { return ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF); }

            // slot of key k: the one holding it, or the empty one it would go in
            int Slot(long k)
            {
                int s = (int)((ulong)k * 11400714819323198485UL >> 32) & cMask;
                while (cSlot[s] != 0 && cKey[s] != k) s = (s + 1) & cMask;
                return s;
            }
            void Rehash(long[] ids)
            {
                int size = (cMask + 1) * 2;
                cKey = new long[size]; cSlot = new int[size]; cMask = size - 1;
                for (int id = 0; id < cells; id++)
                {
                    int s = Slot(ids[id]);
                    cKey[s] = ids[id]; cSlot[s] = id + 1;
                }
            }
            // triangle list of cell (x,y,z): range [from, to) in cTris, empty when there is none
            bool CellRange(int x, int y, int z, out int from, out int to)
            {
                long k = CKey(x, y, z);
                int s = (int)((ulong)k * 11400714819323198485UL >> 32) & cMask;
                for (; ; )
                {
                    int v = cSlot[s];
                    if (v == 0) { from = to = 0; return false; }
                    if (cKey[s] == k) { from = cStart[v - 1]; to = cStart[v]; return true; }
                    s = (s + 1) & cMask;
                }
            }

            public Vector3[] triNormals;   // optional, indexed by tri/3; enables the valley gate
            public int[] triPiece;         // optional, indexed by tri/3: the piece of surface it is on

            public bool NearestGated(Vector3 q, Vector3 nq, float tau, out int tri, out Vector3 cp, out Vector3 bar, out bool viaGate)
            {
                return NearestGated(q, nq, tau, -1, out tri, out cp, out bar, out viaGate);
            }

            // Nearest with a FACING gate: only triangles with dot(nq, faceNormal) >= tau
            // are eligible; tracks the plain nearest as a fallback so a query never fails
            // harder than the ungated version. viaGate reports which path won. A piece of 0 or
            // more only looks at the triangles on that piece (triPiece).
            public bool NearestGated(Vector3 q, Vector3 nq, float tau, int piece, out int tri, out Vector3 cp, out Vector3 bar, out bool viaGate)
            {
                viaGate = false;
                if (triNormals == null || nq.sqrMagnitude < 0.5f)
                    return Nearest(q, piece, out tri, out cp, out bar);
                bool all = piece < 0 || triPiece == null;
                tri = -1; cp = q; bar = new Vector3(1f, 0f, 0f);
                int triAny = -1; Vector3 cpAny = q;
                float best = float.MaxValue, bestAny = float.MaxValue;
                float xl = float.MinValue, xh = float.MaxValue, yl = xl, yh = xh, zl = xl, zh = xh;   // frozen grids: boxes missing this window cannot win
                int cx = Mathf.FloorToInt(q.x / cell), cy = Mathf.FloorToInt(q.y / cell), cz = Mathf.FloorToInt(q.z / cell);
                for (int ring = 0; ring <= 24; ring++)
                {
                    // the cells whose largest offset is `ring`, in x, y, z order
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        bool fx = dx == -ring || dx == ring;
                        for (int dy = -ring; dy <= ring; dy++)
                        {
                            int step = (fx || dy == -ring || dy == ring) ? 1 : 2 * ring;
                            for (int dz = -ring; dz <= ring; dz += step)
                            {
                                int from, to;
                                if (!CellRange(cx + dx, cy + dy, cz + dz, out from, out to)) continue;
                                for (int j = from; j < to; j++)
                                {
                                    int t = cTris[j];
                                    if (!all && triPiece[t / 3] != piece) continue;
                                    if (eBox != null)
                                    {
                                        int o = j * 6;
                                        if (eBox[o + 3] < xl || eBox[o] > xh || eBox[o + 4] < yl || eBox[o + 1] > yh || eBox[o + 5] < zl || eBox[o + 2] > zh) continue;
                                    }
                                    else
                                    {
                                        float bx = BoxD2(q, t);
                                        if (bx > bestAny * PruneRel + PruneAbs && bx > best * PruneRel + PruneAbs) continue;
                                    }
                                    Vector3 c2 = ClosestPointTriangle(q, P[T[t]], P[T[t + 1]], P[T[t + 2]]);
                                    float d = (q - c2).sqrMagnitude;
                                    if (d < bestAny) { bestAny = d; triAny = t; cpAny = c2; }
                                    if (d < best && Vector3.Dot(nq, triNormals[t / 3]) >= tau)
                                    {
                                        best = d; tri = t; cp = c2;
                                        float lim = Lim(best);
                                        xl = q.x - lim; xh = q.x + lim; yl = q.y - lim; yh = q.y + lim; zl = q.z - lim; zh = q.z + lim;
                                    }
                                }
                            }
                        }
                    }
                    // stop only once the GATED best is provably nearest: stopping on the
                    // ungated best would end the scan before a same-side triangle is found
                    if (tri >= 0 && best <= (ring * cell) * (ring * cell)) break;
                }
                if (tri >= 0) { viaGate = true; bar = Bary(cp, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]]); return true; }
                if (triAny < 0) return false;
                tri = triAny; cp = cpAny;
                bar = Bary(cp, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]]);
                return true;   // fallback: plain nearest (old behaviour)
            }

            // Range-limited gated query: never expands past the rings that can contain
            // maxDist and rejects anything beyond it. Bounds the worst case for gate-
            // failing queries (inner faces of double-sided cloth would otherwise force
            // a full 24-ring scan PER VERT and hitch for seconds on bind).
            public bool NearestGatedWithin(Vector3 q, Vector3 nq, float tau, float maxDist,
                                           out int tri, out Vector3 cp, out Vector3 bar, out bool viaGate)
            {
                viaGate = false;
                tri = -1; cp = q; bar = new Vector3(1f, 0f, 0f);
                bool gate = triNormals != null && nq.sqrMagnitude >= 0.5f;
                int triAny = -1; Vector3 cpAny = q;
                float best = float.MaxValue, bestAny = float.MaxValue;
                float maxD2 = maxDist * maxDist;
                float limMax = Lim(maxD2), lim0 = limMax;
                float xl = q.x - lim0, xh = q.x + lim0, yl = q.y - lim0, yh = q.y + lim0, zl = q.z - lim0, zh = q.z + lim0;
                int maxRing = Mathf.Clamp(Mathf.CeilToInt(maxDist / cell) + 1, 1, 24);
                int cx = Mathf.FloorToInt(q.x / cell), cy = Mathf.FloorToInt(q.y / cell), cz = Mathf.FloorToInt(q.z / cell);
                for (int ring = 0; ring <= maxRing; ring++)
                {
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        bool fx = dx == -ring || dx == ring;
                        for (int dy = -ring; dy <= ring; dy++)
                        {
                            int step = (fx || dy == -ring || dy == ring) ? 1 : 2 * ring;
                            for (int dz = -ring; dz <= ring; dz += step)
                            {
                                int from, to;
                                if (!CellRange(cx + dx, cy + dy, cz + dz, out from, out to)) continue;
                                for (int j = from; j < to; j++)
                                {
                                    int t = cTris[j];
                                    if (eBox != null)
                                    {
                                        int o = j * 6;
                                        if (eBox[o + 3] < xl || eBox[o] > xh || eBox[o + 4] < yl || eBox[o + 1] > yh || eBox[o + 5] < zl || eBox[o + 2] > zh) continue;
                                    }
                                    else
                                    {
                                        float bx = BoxD2(q, t);
                                        if (bx > bestAny * PruneRel + PruneAbs && (!gate || bx > best * PruneRel + PruneAbs)) continue;
                                    }
                                    Vector3 c2 = ClosestPointTriangle(q, P[T[t]], P[T[t + 1]], P[T[t + 2]]);
                                    float d = (q - c2).sqrMagnitude;
                                    if (d > maxD2) continue;   // beyond range: caller rejects anyway
                                    if (d < bestAny)
                                    {
                                        bestAny = d; triAny = t; cpAny = c2;
                                        if (!gate)
                                        {
                                            float lim = Mathf.Min(limMax, Lim(bestAny));
                                            xl = q.x - lim; xh = q.x + lim; yl = q.y - lim; yh = q.y + lim; zl = q.z - lim; zh = q.z + lim;
                                        }
                                    }
                                    if (gate && d < best && Vector3.Dot(nq, triNormals[t / 3]) >= tau)
                                    {
                                        best = d; tri = t; cp = c2;
                                        float lim = Mathf.Min(limMax, Lim(best));
                                        xl = q.x - lim; xh = q.x + lim; yl = q.y - lim; yh = q.y + lim; zl = q.z - lim; zh = q.z + lim;
                                    }
                                }
                            }
                        }
                    }
                    if (tri >= 0 && best <= (ring * cell) * (ring * cell)) break;
                    if (!gate && triAny >= 0 && bestAny <= (ring * cell) * (ring * cell)) break;
                }
                if (tri >= 0) { viaGate = true; bar = Bary(cp, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]]); return true; }
                if (triAny < 0) return false;
                tri = triAny; cp = cpAny;
                bar = Bary(cp, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]]);
                return true;
            }

            public bool Nearest(Vector3 q, out int tri, out Vector3 cp, out Vector3 bar)
            {
                return Nearest(q, -1, out tri, out cp, out bar);
            }

            public bool Nearest(Vector3 q, int piece, out int tri, out Vector3 cp, out Vector3 bar)
            {
                tri = -1; cp = q; bar = new Vector3(1f, 0f, 0f);
                float best = float.MaxValue;
                float xl = float.MinValue, xh = float.MaxValue, yl = xl, yh = xh, zl = xl, zh = xh;   // frozen grids: boxes missing this window cannot win
                bool all = piece < 0 || triPiece == null;
                int cx = Mathf.FloorToInt(q.x / cell), cy = Mathf.FloorToInt(q.y / cell), cz = Mathf.FloorToInt(q.z / cell);
                for (int ring = 0; ring <= 24; ring++)
                {
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        bool fx = dx == -ring || dx == ring;
                        for (int dy = -ring; dy <= ring; dy++)
                        {
                            int step = (fx || dy == -ring || dy == ring) ? 1 : 2 * ring;
                            for (int dz = -ring; dz <= ring; dz += step)
                            {
                                int from, to;
                                if (!CellRange(cx + dx, cy + dy, cz + dz, out from, out to)) continue;
                                for (int j = from; j < to; j++)
                                {
                                    int t = cTris[j];
                                    if (!all && triPiece[t / 3] != piece) continue;
                                    if (eBox != null)
                                    {
                                        int o = j * 6;
                                        if (eBox[o + 3] < xl || eBox[o] > xh || eBox[o + 4] < yl || eBox[o + 1] > yh || eBox[o + 5] < zl || eBox[o + 2] > zh) continue;
                                    }
                                    else if (BoxD2(q, t) > best * PruneRel + PruneAbs) continue;
                                    float was = best;
                                    Test(q, t, ref tri, ref cp, ref best);
                                    if (best != was)
                                    {
                                        float lim = Lim(best);
                                        xl = q.x - lim; xh = q.x + lim; yl = q.y - lim; yh = q.y + lim; zl = q.z - lim; zh = q.z + lim;
                                    }
                                }
                            }
                        }
                    }
                    if (tri >= 0 && best <= (ring * cell) * (ring * cell)) break;
                }
                if (tri < 0) return false;   // nothing within 24 rings: caller handles it
                bar = Bary(cp, P[T[tri]], P[T[tri + 1]], P[T[tri + 2]]);
                return true;
            }
            void Test(Vector3 q, int t, ref int tri, ref Vector3 cp, ref float best)
            {
                Vector3 c2 = ClosestPointTriangle(q, P[T[t]], P[T[t + 1]], P[T[t + 2]]);
                float d = (q - c2).sqrMagnitude;
                if (d < best) { best = d; tri = t; cp = c2; }
            }

            // Squared distance from q to the bounding box of triangle t. A candidate whose box is
            // clearly farther than the current best cannot beat it, so it is skipped without
            // the exact closest-point test. The margin (1% plus 0.1 mm squared) is far above
            // the rounding of the exact test, so nothing the exact test would have taken is ever
            // skipped. Read from the live arrays: callers may move the points under the grid.
            float BoxD2(Vector3 q, int t)
            {
                Vector3 a = P[T[t]], b = P[T[t + 1]], c = P[T[t + 2]];
                float d, s = 0f;
                float lo = a.x < b.x ? a.x : b.x; if (c.x < lo) lo = c.x;
                if (q.x < lo) { d = lo - q.x; s += d * d; }
                else { float hi = a.x > b.x ? a.x : b.x; if (c.x > hi) hi = c.x; if (q.x > hi) { d = q.x - hi; s += d * d; } }
                lo = a.y < b.y ? a.y : b.y; if (c.y < lo) lo = c.y;
                if (q.y < lo) { d = lo - q.y; s += d * d; }
                else { float hi = a.y > b.y ? a.y : b.y; if (c.y > hi) hi = c.y; if (q.y > hi) { d = q.y - hi; s += d * d; } }
                lo = a.z < b.z ? a.z : b.z; if (c.z < lo) lo = c.z;
                if (q.z < lo) { d = lo - q.z; s += d * d; }
                else { float hi = a.z > b.z ? a.z : b.z; if (c.z > hi) hi = c.z; if (q.z > hi) { d = q.z - hi; s += d * d; } }
                return s;
            }
            // Half-width of the window around the query that anything still able to win must touch,
            // for a current best squared distance (the same margin as above, as a distance).
            static float Lim(float bestD2)
            {
                return bestD2 >= 1e30f ? float.MaxValue : Mathf.Sqrt(bestD2 * PruneRel + PruneAbs);
            }
            const float PruneRel = 1.01f, PruneAbs = 1e-8f;

            static Vector3 Bary(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 v0 = b - a, v1 = c - a, v2 = p - a;
                float d00 = Vector3.Dot(v0, v0), d01 = Vector3.Dot(v0, v1), d11 = Vector3.Dot(v1, v1);
                float d20 = Vector3.Dot(v2, v0), d21 = Vector3.Dot(v2, v1);
                float den = d00 * d11 - d01 * d01;
                if (den < 1e-12f) return new Vector3(1f, 0f, 0f);
                float v = Mathf.Clamp01((d11 * d20 - d01 * d21) / den);
                float w = Mathf.Clamp01((d00 * d21 - d01 * d20) / den);
                float u = Mathf.Clamp01(1f - v - w);
                float s = u + v + w;
                return s < 1e-9f ? new Vector3(1f, 0f, 0f) : new Vector3(u / s, v / s, w / s);
            }
            // Ericson, Real-Time Collision Detection 5.1.5
            static Vector3 ClosestPointTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 ab = b - a, ac = c - a, ap = p - a;
                float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
                if (d1 <= 0f && d2 <= 0f) return a;
                Vector3 bp = p - b;
                float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
                if (d3 >= 0f && d4 <= d3) return b;
                float vc = d1 * d4 - d3 * d2;
                if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
                Vector3 cp2 = p - c;
                float d5 = Vector3.Dot(ab, cp2), d6 = Vector3.Dot(ac, cp2);
                if (d6 >= 0f && d5 <= d6) return c;
                float vb = d5 * d2 - d1 * d6;
                if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
                float va = d3 * d6 - d5 * d4;
                if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
                    return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
                float den = 1f / (va + vb + vc);
                return a + ab * (vb * den) + ac * (vc * den);
            }
        }
    }
}
