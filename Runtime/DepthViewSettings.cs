using System;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// How <see cref="RecordingPlayer"/> shows a recording with a depth video in 3D. The web player (Web~ in this package) takes
    /// the same settings as attributes, with the same defaults, and renders identically.
    /// </summary>
    [Serializable]
    public sealed class DepthViewSettings
    {
        [Range(0, 30), Tooltip("Degrees the view turns at full tilt (the pointer at the picture's edge).")]
        public float MaxAngle = Defaults.MaxAngle;
        [Range(0, 3), Tooltip("Thickness of the scene, in frame heights, between the nearest and farthest recorded depth. 0 is flat.")]
        public float DepthScale = Defaults.DepthScale;
        [Range(0, 1), Tooltip("The depth that stays still while turning: 0 is the far distance, 1 the near one.")]
        public float Focus = Defaults.Focus;
        [Range(0, 2), Tooltip("Seconds the view takes to settle on the pointer (an exponential time constant). 0 follows instantly.")]
        public float Smoothing = Defaults.Smoothing;
        [Range(0, 10), Tooltip("Blur beyond the frame's edge, as a multiple of the distance outside it.")]
        public float EdgeBlur = Defaults.EdgeBlur;
        [Range(0, 4), Tooltip("Spacing, in depth video pixels, of the color-guided filter that cleans up depth compression. 0 turns it off.")]
        public float FilterRadius = Defaults.FilterRadius;
        [Range(0, 500), Tooltip("How strongly color differences keep depth from blending across edges. 0 blurs depth evenly.")]
        public float ColorWeight = Defaults.ColorWeight;
        [Range(2, 64), Tooltip("Most depth steps searched for each pixel; more is sharper at large angles and costs more.")]
        public int MaxSteps = Defaults.MaxSteps;

        /// <summary>The defaults, shared with the web player.</summary>
        public static class Defaults
        {
            public const float MaxAngle = 4, DepthScale = .5f, Focus = .5f, Smoothing = .12f, EdgeBlur = 2, FilterRadius = 1, ColorWeight = 50;
            public const int MaxSteps = 24;
        }

        // The uv movement (bottom-left origin) of a point one unit of depth in front of the focus, for a tilt from -1 to 1 on each
        // axis (+x: the viewer moves right, +y: up). Nearer points move against the viewer.
        internal Vector2 Offset(Vector2 tilt, float aspect) => new(
            -DepthScale * Mathf.Sin(tilt.x * MaxAngle * Mathf.Deg2Rad) / aspect,
            -DepthScale * Mathf.Sin(tilt.y * MaxAngle * Mathf.Deg2Rad));

        // Enough steps to move at most about two pixels per step, the hit between steps being interpolated.
        internal int Steps(Vector2 offset, int width, int height) =>
            Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(Mathf.Abs(offset.x) * width, Mathf.Abs(offset.y) * height) / 2) + 2, 2, Mathf.Max(2, MaxSteps));
    }
}
