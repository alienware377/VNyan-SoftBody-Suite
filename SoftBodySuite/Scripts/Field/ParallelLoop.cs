using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoftBodySuite.Field
{
    // Splits a per-node loop across CPU cores. Only for loops where every node writes its
    // own output slot and reads nothing another node writes in the same loop; then the
    // result is bit-identical to the plain loop, just faster. Small loops stay on one
    // thread: below a few thousand nodes the hand-off costs more than it saves.
    public static class ParallelLoop
    {
        public static bool Enabled = true;
        // persistent helper threads instead of a Parallel.For per call (see LoopPool)
        public static bool UsePool = true;
        public static float MinScale = 1f;   // multiplies every loop's go-wide threshold
        public static int ChunkItems = 0;    // > 0: at least this many items per pool chunk
        public static bool PassJobs = true;  // false: ForPasses hands out one job per pass
        const int MinNodes = 4096;
        static readonly int Chunks = Math.Max(1, Math.Min(Environment.ProcessorCount, 16));

        // perf probe: how many loops really went wide this window (read and reset by the
        // plugin's perf line). Interlocked because the field solve runs off the main thread.
        public static int ParCalls;
        public static int SerialCalls;
        public static int PoolCalls;

        // One-off: the bare cost of a hand-off with an empty body, in microseconds.
        public static double MeasureDispatchUs(int reps)
        {
            if (Chunks <= 1 || reps <= 0) return 0;
            Action<int, int> nop = delegate (int a, int b) { };
            For(Chunks * 64, 1, nop);   // warm the pool
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < reps; i++) For(Chunks * 64, 1, nop);
            return sw.Elapsed.TotalMilliseconds * 1000.0 / reps;
        }

        // One-off check of ForPasses against the plain pass-by-pass loop: a ring of values
        // smoothed over and over with two buffers taking turns. Returns the number of runs
        // whose result differed in any bit (0 expected).
        public static int SelfTestPasses(int runs)
        {
            const int n = 6000, passes = 10;
            float[] init = new float[n];
            for (int i = 0; i < n; i++) init[i] = (float)Math.Sin(i * 0.37) * 3f + (i % 7) * 0.25f;
            float[] ra = (float[])init.Clone(), rb = new float[n];
            for (int p = 0; p < passes; p++)
            {
                float[] src = (p & 1) == 0 ? ra : rb, dst = (p & 1) == 0 ? rb : ra;
                for (int i = 0; i < n; i++) dst[i] = (src[(i + n - 1) % n] + src[i] * 2f + src[(i + 1) % n]) * 0.25f;
            }
            float[] want = (passes & 1) == 0 ? ra : rb;
            int bad = 0;
            for (int r = 0; r < runs; r++)
            {
                float[] a = (float[])init.Clone(), b = new float[n];
                ForPasses(passes, n, 1, delegate (int p, int lo, int hi)
                {
                    float[] src = (p & 1) == 0 ? a : b, dst = (p & 1) == 0 ? b : a;
                    for (int i = lo; i < hi; i++) dst[i] = (src[(i + n - 1) % n] + src[i] * 2f + src[(i + 1) % n]) * 0.25f;
                });
                float[] got = (passes & 1) == 0 ? a : b;
                for (int i = 0; i < n; i++) if (got[i] != want[i]) { bad++; break; }
            }
            return bad;
        }

        // Periodic check of the pool against the plain loops (the plugin runs it every 600
        // frames, the first 8 times): a one-pass job, a ten-pass job and a job with fewer
        // items than chunks, each compared value by value with the serial result. Exact
        // compares; NaN counts as equal to NaN. Returns how many values differ.
        public static int CheckPool(out int total, out float largest)
        {
            const int n = 6000, passes = 10, small = 3;
            float[] init = new float[n];
            for (int i = 0; i < n; i++) init[i] = (float)Math.Sin(i * 0.53) * 2f + (i % 5) * 0.3f;
            int bad = 0;
            largest = 0f; total = 0;

            // one pass
            float[] want = new float[n], got = new float[n];
            for (int i = 0; i < n; i++) want[i] = (init[(i + n - 1) % n] + init[i] * 2f + init[(i + 1) % n]) * 0.25f;
            For(n, 1, delegate (int lo, int hi)
            {
                for (int i = lo; i < hi; i++) got[i] = (init[(i + n - 1) % n] + init[i] * 2f + init[(i + 1) % n]) * 0.25f;
            });
            bad += CountDiff(want, got, n, ref largest); total += n;

            // several passes, two buffers taking turns
            float[] ra = (float[])init.Clone(), rb = new float[n];
            for (int p = 0; p < passes; p++)
            {
                float[] src = (p & 1) == 0 ? ra : rb, dst = (p & 1) == 0 ? rb : ra;
                for (int i = 0; i < n; i++) dst[i] = (src[(i + n - 1) % n] + src[i] * 2f + src[(i + 1) % n]) * 0.25f;
            }
            float[] a = (float[])init.Clone(), b = new float[n];
            ForPasses(passes, n, 1, delegate (int p, int lo, int hi)
            {
                float[] src = (p & 1) == 0 ? a : b, dst = (p & 1) == 0 ? b : a;
                for (int i = lo; i < hi; i++) dst[i] = (src[(i + n - 1) % n] + src[i] * 2f + src[(i + 1) % n]) * 0.25f;
            });
            bad += CountDiff((passes & 1) == 0 ? ra : rb, (passes & 1) == 0 ? a : b, n, ref largest); total += n;

            // fewer items than chunks
            float[] ws = new float[small], gs = new float[small];
            for (int i = 0; i < small; i++) ws[i] = init[i] * 3f - init[i + 1];
            For(small, 1, delegate (int lo, int hi)
            {
                for (int i = lo; i < hi; i++) gs[i] = init[i] * 3f - init[i + 1];
            });
            bad += CountDiff(ws, gs, small, ref largest); total += small;

            // the hand-off used when the pool is busy: one pass, then ten, each pass as its own
            // job, and ten again with the barrier-less loop
            float[] fg = new float[n];
            ForFallback(n, delegate (int lo, int hi)
            {
                for (int i = lo; i < hi; i++) fg[i] = (init[(i + n - 1) % n] + init[i] * 2f + init[(i + 1) % n]) * 0.25f;
            });
            bad += CountDiff(want, fg, n, ref largest); total += n;

            float[] fa = (float[])init.Clone(), fb = new float[n];
            ForPassesFallback(passes, n, delegate (int p, int lo, int hi)
            {
                float[] src = (p & 1) == 0 ? fa : fb, dst = (p & 1) == 0 ? fb : fa;
                for (int i = lo; i < hi; i++) dst[i] = (src[(i + n - 1) % n] + src[i] * 2f + src[(i + 1) % n]) * 0.25f;
            });
            bad += CountDiff((passes & 1) == 0 ? ra : rb, (passes & 1) == 0 ? fa : fb, n, ref largest); total += n;

            float[] ea = (float[])init.Clone(), eb = new float[n];
            ForPassesEach(passes, n, 1, delegate (int p, int lo, int hi)
            {
                float[] src = (p & 1) == 0 ? ea : eb, dst = (p & 1) == 0 ? eb : ea;
                for (int i = lo; i < hi; i++) dst[i] = (src[(i + n - 1) % n] + src[i] * 2f + src[(i + 1) % n]) * 0.25f;
            });
            bad += CountDiff((passes & 1) == 0 ? ra : rb, (passes & 1) == 0 ? ea : eb, n, ref largest); total += n;
            return bad;
        }

        static int CountDiff(float[] want, float[] got, int n, ref float largest)
        {
            int bad = 0;
            for (int i = 0; i < n; i++)
            {
                float w = want[i], g = got[i];
                if (w == g || (float.IsNaN(w) && float.IsNaN(g))) continue;
                bad++;
                float d = Math.Abs(w - g);
                if (d > largest || float.IsNaN(d)) largest = d;
            }
            return bad;
        }

        public static void For(int n, Action<int, int> body) { For(n, MinNodes, body); }

        static int PoolChunks(int n)
        {
            int c = Math.Max(1, Math.Min(Environment.ProcessorCount, LoopPool.Helpers + 1) * 4);
            if (ChunkItems > 0) c = Math.Max(2, Math.Min(c, n / ChunkItems));
            // never more chunks than items: past that, every item was a chunk of its own
            // already and the rest were empty claims (n * k / c steps by at most 1)
            return Math.Max(1, Math.Min(c, n));
        }

        // minN: below this many items the loop stays on one thread. The clothes pass uses a
        // lower bar than the field: its per-item work (a triangle frame, a neighbour average
        // of 6) is heavier than one blur tap, and garments have 2-5k groups, not 30k nodes.
        public static void For(int n, int minN, Action<int, int> body)
        {
            // inside a pool chunk (a garment's own chain): its loops stay on this thread.
            // Every index is independent, so one call over [0, n) is the same result.
            if (!Enabled || n < minN * MinScale || Chunks <= 1 || LoopPool.InChunk || LoopPool.StayOnCaller()) { Interlocked.Increment(ref SerialCalls); body(0, n); return; }
            Interlocked.Increment(ref ParCalls);
            // Same chunk boundaries either way, and every index writes only its own slot,
            // so which thread runs a chunk never changes a single bit of the result.
            // The pool cuts finer than the helper count: hybrid CPUs mix fast and slow
            // cores, and with one chunk per thread every loop waited on the slowest one.
            // Indices are independent, so where the cuts fall changes nothing.
            if (UsePool && LoopPool.TryRun(n, PoolChunks(n), 1, body, null)) { Interlocked.Increment(ref PoolCalls); return; }
            // pool taken by another caller: on a CPU the guard found too busy, Parallel.For
            // would only queue more threads onto it, so this caller does the loop itself
            if (LoopPool.BackingOff) { body(0, n); return; }
            ForFallback(n, body);
        }

        // The plain Parallel.For hand-off, for when the pool is busy or off. It is a method of
        // its own on purpose: a lambda that captures n and body makes the compiler allocate its
        // closure at the TOP of whatever method holds it, and that put 32 bytes of garbage on
        // every For call, serial and pool ones included.
        static void ForFallback(int n, Action<int, int> body)
        {
            int chunks = Chunks;
            Parallel.For(0, chunks, delegate (int c)
            {
                int a = (int)((long)n * c / chunks), b = (int)((long)n * (c + 1) / chunks);
                if (b > a) body(a, b);
            });
        }

        // Several passes over the same range, each reading what the pass before it wrote
        // (smoothing rounds). body(pass, lo, hi). All the passes go out as ONE hand-off and
        // the helpers wait at a short barrier between passes, instead of being woken and put
        // back to sleep once per pass: pass p+1 starts only when every chunk of pass p is
        // done, so the result is exactly that of the pass-by-pass loop.
        public static void ForPasses(int passes, int n, int minN, Action<int, int, int> body)
        {
            if (passes <= 0 || n <= 0) return;
            if (!Enabled || n < minN * MinScale || Chunks <= 1 || LoopPool.InChunk || LoopPool.StayOnCaller())
            {
                Interlocked.Increment(ref SerialCalls);
                for (int p = 0; p < passes; p++) body(p, 0, n);
                return;
            }
            if (!PassJobs) { ForPassesEach(passes, n, minN, body); return; }
            Interlocked.Increment(ref ParCalls);
            if (UsePool && LoopPool.TryRun(n, PoolChunks(n), passes, null, body)) { Interlocked.Increment(ref PoolCalls); return; }
            if (LoopPool.BackingOff) { for (int p = 0; p < passes; p++) body(p, 0, n); return; }
            ForPassesFallback(passes, n, body);
        }

        // one job per pass (PassJobs off); a method of its own for the reason given at ForFallback
        static void ForPassesEach(int passes, int n, int minN, Action<int, int, int> body)
        {
            for (int p = 0; p < passes; p++) { int pass = p; For(n, minN, delegate (int lo, int hi) { body(pass, lo, hi); }); }
        }

        static void ForPassesFallback(int passes, int n, Action<int, int, int> body)
        {
            int chunks = Chunks;
            for (int p = 0; p < passes; p++)
            {
                int pass = p;
                Parallel.For(0, chunks, delegate (int c)
                {
                    int a = (int)((long)n * c / chunks), b = (int)((long)n * (c + 1) / chunks);
                    if (b > a) body(pass, a, b);
                });
            }
        }
    }

    // A fixed set of background threads that stay ready between loops. Parallel.For set
    // up its tasks, range manager and wait handles on every call (~2 KB of garbage and a
    // thread-pool wake each), and the cloth pass alone makes ~100 such calls a frame.
    //
    // One job at a time: whoever claims `busy` owns the pool; a second caller (the field's
    // async solve, or a loop nested inside a chunk) simply uses Parallel.For as before.
    // The caller runs chunks too, so a job always finishes even if no helper wakes up.
    static class LoopPool
    {
        static Thread[] workers;
        static readonly object initLock = new object();
        static int busy;                     // 1 while a job is in flight
        // The ticket: (job generation << 32) | next chunk index, written by every claim. It
        // sits alone in the middle of its own array (64 bytes either side): as a plain
        // static it shared a cache line with the job fields below, so every claim pulled
        // that line away from every thread about to read them.
        static readonly long[] tk = new long[16];
        const int TK = 8;
        static int gen;                      // written only by the pool's current owner
        static Action<int, int> jBody;       // job fields: stable while any chunk is pending
        static Action<int, int, int> jBodyP; // the same for a job of several passes
        static int jN, jChunks, jTotal;      // chunks per pass; chunks over all passes
        static int jPasses;
        // Chunks of each pass not finished yet, one cache line per pass: pass p is at
        // (p + 1) * PassPad. The last pass reaching 0 is the end of the job, because a
        // chunk of pass p only starts once pass p - 1 has reached 0.
        const int PassPad = 16;
        static int[] passLeft = new int[(16 + 2) * PassPad];
        static Exception jErr;
        static readonly ManualResetEventSlim wake = new ManualResetEventSlim(false, 0);
        static readonly ManualResetEventSlim done = new ManualResetEventSlim(false, 0);
        [ThreadStatic] static bool isWorker;
        static long ownerPassWait;           // the owner's time at pass barriers this job (owner only)
        [ThreadStatic] static int inChunk;
        public static bool InChunk { get { return inChunk > 0; } }
        // how long an idle helper keeps watching for the next job before it sleeps: the
        // loops come in bursts (9 seam passes, 10 smoothing passes back to back)
        public static long spinTicks = System.Diagnostics.Stopwatch.Frequency / 50000;   // 20 us
        // helpers beyond this many sleep straight away between jobs instead of watching:
        // a crowd of spinners steals the main thread's hyperthread twin and boost clock
        public static int Watchers = 2;
        // how many helpers take part (any above this stay parked). Four plus the caller
        // still holds 60 fps on the heaviest setup tested, at about 0.2 cores less than eight:
        // the loops are short, so extra helpers mostly add hand-off and waiting
        public static int Helpers = 4;
        // true: the thread that claims a job's last chunk puts `wake` down at once, so
        // helpers that come back empty-handed sleep through the tail instead of circling
        // until the caller's own reset. Off by default: on a bench of 40 jobs a frame it
        // only paid off with 15 us or more of serial work between jobs (helpers about 5%
        // less CPU); with jobs closer together the sleepers missed the next job and the
        // caller did more of it (caller +10 to +25%, whole process +4 to +8%).
        public static bool TailSleep = false;
        const int MaxWorkers = 8;
        static bool failed;

        // ---- busy-CPU guard ----
        // A helper that the OS puts aside in the middle of a chunk holds the whole job up until
        // it gets a core back, and on a small CPU shared with a game and an encoder that is
        // several ms each time. Measured on six slow cores with three busy processes beside
        // VNyan: 60 fps with the plugin paused, 3 to 12 fps with four helpers, 49 with one.
        // So the caller times how long it is left waiting for others after its own share;
        // when that keeps happening, one helper fewer takes part, down to none (every loop on
        // the calling thread). After a quiet spell one more is tried again, and every try that
        // fails doubles the next quiet spell. Which thread runs a chunk never changes a value,
        // so none of this changes a result, only who does the work.
        public static bool Guard = true;
        public static int Active = -1;          // helpers taking part now; -1 until the pool starts
        public static double StallMs = 1.0;     // a wait longer than this after our own share is a stall
        public static int StallsToDrop = 3;     // stalls within one second that cost a helper
        // A single wait this long costs a helper at once: on a CPU shared with a game a helper
        // that loses its core can be gone for a whole scheduler turn (100 ms and more were
        // seen), and those come too rarely to reach StallsToDrop yet ruin every one of them.
        public static double BigStallMs = 8.0;
        public static int QuietSecs = 4;        // first quiet spell before a helper is tried again
        public const int MaxQuietSecs = 128;
        public static int Stalls, BigStalls, Drops, Raises; // perf line: read and reset by the plugin
        static int quietSecs = 4;
        static int winStalls;
        static long winStart, lastStall;
        // when the last helper was let back in, and whether the owner has seen that yet: a try
        // is judged only on the jobs that came after it (the helper may still be napping
        // for up to 100 ms when it is let in, so two seconds are needed to call it good)
        static long raiseAt;
        static int raiseFresh;
        static int gcAtStart;
        static long stallTicks, bigStallTicks;
        static readonly long Freq = System.Diagnostics.Stopwatch.Frequency;

        // helpers that may claim chunks right now
        static int Allowed { get { int a = Volatile.Read(ref Active); return a < 0 || !Guard ? Helpers : Math.Min(a, Helpers); } }

        // true while the guard has dropped below the set helper count
        public static bool BackingOff { get { int a = Volatile.Read(ref Active); return Guard && a >= 0 && a < Cap; } }

        // the most helpers that can take part: the set count, or fewer if fewer were started
        static int Cap { get { Thread[] ws = workers; return ws != null ? Math.Min(Helpers, ws.Length) : Helpers; } }

        // Called by every loop before it goes wide. With no helper allowed the loop runs on the
        // caller, except that once the quiet spell is over one helper is let back in to try.
        public static bool StayOnCaller()
        {
            if (!Guard || Volatile.Read(ref Active) != 0 || Helpers <= 0) return false;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - Volatile.Read(ref lastStall) < quietSecs * Freq) return true;
            if (Interlocked.CompareExchange(ref Active, 1, 0) == 0)
            {
                Interlocked.Increment(ref Raises);
                raisedTo = 1;
                Volatile.Write(ref lastStall, now);
                Volatile.Write(ref raiseAt, now);
                Volatile.Write(ref raiseFresh, 1);
            }
            return false;
        }

        // The owner's bookkeeping after each job (only the pool owner runs this, one at a time).
        static void AfterJob(long waitedTicks)
        {
            if (!Guard) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (stallTicks == 0) { stallTicks = (long)(StallMs * Freq / 1000.0); bigStallTicks = (long)(BigStallMs * Freq / 1000.0); }
            if (Volatile.Read(ref Active) < 0)
            {
                // start from the helpers that really exist (fewer on a CPU with few threads)
                Thread[] ws = workers;
                Volatile.Write(ref Active, Math.Min(Helpers, ws != null ? ws.Length : Helpers));
                winStart = now; lastStall = now; quietSecs = QuietSecs;
            }
            if (Interlocked.Exchange(ref raiseFresh, 0) == 1) { winStart = now; winStalls = 0; }
            // a collection stops every thread, the owner included, and its pause lands in the
            // wait: that is not a helper losing its core, so it is not counted
            if (System.GC.CollectionCount(0) != gcAtStart) waitedTicks = 0;
            bool big = false;
            if (waitedTicks > stallTicks)
            {
                Interlocked.Increment(ref Stalls);
                winStalls++;
                Volatile.Write(ref lastStall, now);
                big = waitedTicks > bigStallTicks;
                if (big) Interlocked.Increment(ref BigStalls);
            }
            if (big || now - winStart >= Freq)
            {
                int a = Volatile.Read(ref Active);
                if ((big || winStalls >= StallsToDrop) && a > 0)
                {
                    Volatile.Write(ref Active, a - 1);
                    Interlocked.Increment(ref Drops);
                    // the helper given back last time did not hold: wait longer before the next try
                    if (RaiseFailed(a)) quietSecs = Math.Min(MaxQuietSecs, quietSecs * 2);
                }
                else if (winStalls == 0 && raisedTo >= 0 && a >= raisedTo && now - Volatile.Read(ref raiseAt) >= 2 * Freq)
                {
                    // the helper given back held through a whole clean second: that try did
                    // not fail, so a later drop is not blamed on it, and the next try may come
                    // sooner again
                    raisedTo = -1;
                    quietSecs = Math.Max(QuietSecs, quietSecs / 2);
                }
                winStart = now;
                winStalls = 0;
            }
            int act = Volatile.Read(ref Active);
            int cap = Cap;
            if (act > 0 && act < cap && now - Volatile.Read(ref lastStall) >= quietSecs * Freq)
            {
                Volatile.Write(ref Active, act + 1);
                Interlocked.Increment(ref Raises);
                raisedTo = act + 1;
                Volatile.Write(ref lastStall, now);
                Volatile.Write(ref raiseAt, now);
                winStart = now; winStalls = 0;
            }
            // a level that held for a long time earns the short quiet spell back
            if (now - Volatile.Read(ref lastStall) >= MaxQuietSecs * Freq) quietSecs = QuietSecs;
        }
        static int raisedTo = -1;
        static bool RaiseFailed(int levelDropped)
        {
            bool failedTry = raisedTo == levelDropped;
            raisedTo = -1;
            return failedTry;
        }

        // One job: `passes` rounds of `chunks` chunks over [0, n). Exactly one of body / bodyP.
        public static bool TryRun(int n, int chunks, int passes, Action<int, int> body, Action<int, int, int> bodyP)
        {
            if (isWorker || failed) return false;
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return false;
            try
            {
                // never more threads than cores: a helper waiting at a pass barrier must not
                // hold a core the thread it waits for needs. Not tied to this job's chunk
                // count: the threads are started once, by whichever job comes first.
                if (!EnsureStarted(Math.Min(Helpers, Math.Max(1, Environment.ProcessorCount - 1)))) return false;
                int need = (passes + 2) * PassPad;
                if (passLeft.Length < need) passLeft = new int[Math.Max(need, passLeft.Length * 2)];
                int[] left = passLeft;
                for (int p = 0; p < passes; p++) left[(p + 1) * PassPad] = chunks;
                jBody = body; jBodyP = bodyP; jN = n; jChunks = chunks; jTotal = chunks * passes; jPasses = passes; jErr = null;
                done.Reset();
                int g = gen + 1; if (g <= 0) g = 1; gen = g;
                Interlocked.Exchange(ref tk[TK], (long)g << 32);   // publish (full fence)
                wake.Set();
                ownerPassWait = 0;
                gcAtStart = System.GC.CollectionCount(0);
                RunChunks(g);                                      // the caller works too
                // every chunk is claimed now: idle helpers may go back to sleep instead of
                // spinning through the tail of the job (stragglers are already running).
                // With TailSleep the last claimer has reset it already; this one also covers
                // a job whose chunks were all taken before our own Set above.
                wake.Reset();
                int last = passes * PassPad;   // the last pass's slot
                long waited = ownerPassWait;
                if (Volatile.Read(ref left[last]) > 0)
                {
                    long w0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    // the last chunks are usually a few microseconds away
                    long until = System.Diagnostics.Stopwatch.GetTimestamp() + spinTicks;
                    while (Volatile.Read(ref left[last]) > 0 && System.Diagnostics.Stopwatch.GetTimestamp() < until)
                        Thread.SpinWait(20);
                    while (Volatile.Read(ref left[last]) > 0) { done.Wait(); done.Reset(); }
                    waited += System.Diagnostics.Stopwatch.GetTimestamp() - w0;
                }
                AfterJob(waited);
                Exception e = jErr;
                jBody = null; jBodyP = null; jErr = null;
                if (e != null) throw new AggregateException(e);
                return true;
            }
            finally
            {
                wake.Reset();
                // close this job's ticket before the next owner can write new job fields: a
                // helper still holding (gen, last index) then fails its claim instead of
                // reading the next job's bigger total and taking a chunk of it unpublished
                Interlocked.Exchange(ref tk[TK], ((long)gen << 32) | 0x7fffffffL);
                Volatile.Write(ref busy, 0);
            }
        }

        static void RunChunks(int g)
        {
            while (true)
            {
                long t = Volatile.Read(ref tk[TK]);
                if ((int)(t >> 32) != g) return;
                int c = (int)(t & 0xffffffffL);
                int total = Volatile.Read(ref jTotal);
                if (c >= total) return;
                if (Interlocked.CompareExchange(ref tk[TK], t + 1, t) != t) continue;
                // chunk c of job g is ours; the job cannot change until it is counted off
                // (so `total` above was this job's). TailSleep: if it is the last one, put
                // `wake` down now. This happens before the chunk is counted off, so before
                // the job can end and the next job raise `wake` again.
                if (c == total - 1 && TailSleep) wake.Reset();
                // Chunks are handed out in order, so every chunk of an earlier pass already
                // has a thread working on it: waiting for them can never stall.
                int n = jN, chunks = jChunks, lastPass = jPasses - 1;
                int pass = c / chunks, k = c - pass * chunks;
                Action<int, int> body = jBody;
                Action<int, int, int> bodyP = jBodyP;
                int[] left = passLeft;
                int a = (int)((long)n * k / chunks), b = (int)((long)n * (k + 1) / chunks);
                inChunk++;
                try
                {
                    if (pass > 0) WaitPass(left, pass - 1);
                    if (b > a)
                    {
                        if (bodyP != null) bodyP(pass, a, b);
                        else if (body != null) body(a, b);
                    }
                }
                catch (Exception ex) { Interlocked.CompareExchange(ref jErr, ex, null); }
                finally
                {
                    inChunk--;
                    // the last pass reaching 0 ends the job; nothing of it is touched after
                    // this (a late Set lands on the next job, whose wait loop re-checks)
                    if (Interlocked.Decrement(ref left[(pass + 1) * PassPad]) == 0 && pass == lastPass) done.Set();
                }
            }
        }

        // The barrier between passes. A pass is a few microseconds of work, so this spins,
        // and only yields the core if a pass ever runs long.
        static void WaitPass(int[] left, int pass)
        {
            int slot = (pass + 1) * PassPad;
            int spins = 0;
            long t0 = 0;
            while (Volatile.Read(ref left[slot]) > 0)
            {
                if (++spins < 200) Thread.SpinWait(20);
                else
                {
                    if (t0 == 0) t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    Thread.Yield();
                }
            }
            // the pool owner's own waits at the barriers count towards its stall check
            if (t0 != 0 && !isWorker) ownerPassWait += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }

        static void WorkerLoop(object idxObj)
        {
            isWorker = true;
            int idx = (int)idxObj;
            int seen = (int)(Volatile.Read(ref tk[TK]) >> 32);
            while (true)
            {
                try
                {
                    if (prioSet != HelperPrio) ApplyPrio();
                    if (idx >= Allowed) { Thread.Sleep(100); seen = (int)(Volatile.Read(ref tk[TK]) >> 32); continue; }
                    bool watcher = idx < Watchers;
                    long t = Volatile.Read(ref tk[TK]);
                    int g = (int)(t >> 32);
                    if (g != seen) { seen = g; RunChunks(g); continue; }
                    // idle: watch briefly for the next job of a burst, then sleep
                    long until = watcher ? System.Diagnostics.Stopwatch.GetTimestamp() + spinTicks : 0;
                    bool got = false;
                    while (watcher && System.Diagnostics.Stopwatch.GetTimestamp() < until)
                    {
                        if ((int)(Volatile.Read(ref tk[TK]) >> 32) != seen) { got = true; break; }
                        Thread.SpinWait(20);
                    }
                    if (!got) wake.Wait();
                }
                catch (ThreadAbortException) { return; }
                catch (Exception) { }
            }
        }

        // Helper thread priority: 0 normal, 1 above normal, 2 highest. Only for trying out how
        // helpers fare against other programs' threads; normal unless set.
        public static int HelperPrio = 0;
        [ThreadStatic] static int prioSet;
        static void ApplyPrio()
        {
            int want = HelperPrio;
            try
            {
                Thread.CurrentThread.Priority = want >= 2 ? ThreadPriority.Highest
                    : want == 1 ? ThreadPriority.AboveNormal : ThreadPriority.Normal;
            }
            catch (Exception) { }
            prioSet = want;
        }

        static bool EnsureStarted(int count)
        {
            if (workers != null) return true;
            lock (initLock)
            {
                if (workers != null) return true;
                try
                {
                    Thread[] ws = new Thread[Math.Max(1, Math.Min(count, MaxWorkers))];
                    for (int i = 0; i < ws.Length; i++)
                    {
                        ws[i] = new Thread(WorkerLoop);
                        ws[i].IsBackground = true;
                        ws[i].Name = "SoftFleshField loop " + i;
                        ws[i].Start(i);
                    }
                    workers = ws;
                    return true;
                }
                catch (Exception) { failed = true; return false; }
            }
        }
    }
}
