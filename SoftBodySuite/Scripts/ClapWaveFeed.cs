using UnityEngine;

namespace SoftBodySuite
{
    /// <summary>
    /// The wobble stage's clap flesh wave, shared with SoftDent so its shader can draw the same
    /// wave at the same moment, with its own lighting. Filled only while a reader keeps renewing
    /// Want(seconds), so without one it costs nothing. Written on the main thread by the wobble
    /// stage (when its worker is idle) and read on the main thread; nothing here changes what
    /// the suite itself does.
    /// </summary>
    public static class ClapWaveFeed
    {
        static float wantedUntil = -1f;

        /// <summary>Keep the feed filled for the next <paramref name="seconds"/> (at most 5).</summary>
        public static void Want(float seconds)
        {
            wantedUntil = Time.realtimeSinceStartup + Mathf.Clamp(seconds, 0f, 5f);
        }

        public static bool Wanted
        {
            get { return wantedUntil > 0f && Time.realtimeSinceStartup < wantedUntil; }
        }

        /// <summary>The region's mesh renderer. <see cref="vert"/> follows its vertex order, which a soft-body proxy keeps.</summary>
        public static SkinnedMeshRenderer mesh;

        /// <summary>
        /// Two per mesh vertex: distance from the inner edge in widths of a half (-1 = the wave
        /// never gets there), then the wave's weight there, negative on the second half.
        /// </summary>
        public static float[] vert;

        /// <summary>Goes up every time <see cref="vert"/> is refilled.</summary>
        public static int vertVersion;

        /// <summary>
        /// This frame's waves: count, reach, fade, taper, 1/width, metres per width, the first
        /// half's outward axis (world, xyz), then 4 fronts (widths) and 4 depths (m).
        /// </summary>
        public static readonly float[] frame = new float[17];

        /// <summary>Time.frameCount when <see cref="frame"/> was written.</summary>
        public static int frameAt = -1;
    }
}
