using System;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// How <see cref="RecordingPlayer"/> shows a recording with a depth video in 3D. The web player (Web~ in this package) takes
    /// the same settings as attributes, with the same defaults and math (Web~/src/settings.ts), and renders identically.
    /// </summary>
    [Serializable]
    public sealed class DepthViewSettings
    {
        [Range(0, 30), Tooltip("Degrees the picture turns at full tilt (the pointer at the picture's edge), around the point at the focus depth.")]
        public float MaxAngle = Defaults.MaxAngle;
        [Range(1, 120), Tooltip("Vertical field of view, in degrees, the picture is seen with: wider turns with stronger perspective.")]
        public float FieldOfView = Defaults.FieldOfView;
        [Range(0, 3), Tooltip("Thickness of the scene, in frame heights, between the nearest and farthest recorded depth. 0 is flat.")]
        public float DepthScale = Defaults.DepthScale;
        [Range(0, 1), Tooltip("The depth that stays in place while turning: 0 is the far distance, 1 the near one.")]
        public float Focus = Defaults.Focus;
        [Range(0, 2), Tooltip("Seconds the view takes to settle on the pointer (an exponential time constant). 0 follows instantly.")]
        public float Smoothing = Defaults.Smoothing;
        [Range(0, 10), Tooltip("Blur beyond the frame's edge, as a multiple of the distance outside it.")]
        public float EdgeBlur = Defaults.EdgeBlur;
        [Range(0, 4), Tooltip("Spacing, in depth video pixels, of the color-guided filter that cleans up depth compression. 0 turns it off.")]
        public float FilterRadius = Defaults.FilterRadius;
        [Range(0, 500), Tooltip("How strongly color differences keep depth from blending across edges. 0 blurs depth evenly.")]
        public float ColorWeight = Defaults.ColorWeight;
        [Range(0, 1), Tooltip("Depth difference (0-1) within a few pixels that separates a nearer surface from the one behind it. The nearer one " +
            "keeps a sharp edge, and what it uncovers when turned is filled from the surface behind. Smaller differences stretch smoothly, " +
            "as do steep but continuous surfaces.")]
        public float EdgeThreshold = Defaults.EdgeThreshold;
        /// <summary>Ignored: the view is drawn as a mesh, with no steps to search.</summary>
        [Obsolete("Ignored: the view is drawn as a mesh, with no steps to search."), HideInInspector]
        public int MaxSteps = 24;

        /// <summary>The defaults, shared with the web player.</summary>
        public static class Defaults
        {
            public const float MaxAngle = 10, FieldOfView = 40, DepthScale = .5f, Focus = .5f, Smoothing = .12f, EdgeBlur = 2, FilterRadius = 1,
                ColorWeight = 50, EdgeThreshold = .05f;
            [Obsolete("Ignored: the view is drawn as a mesh, with no steps to search.")]
            public const int MaxSteps = 24;
        }

        // The camera the picture is seen through, turned by a tilt from -1 to 1 on each axis (+x: as if the viewer moved right,
        // +y: up). Each pixel is a point at its recorded distance along its own ray, so straight on every point lands on its own
        // pixel; turning orbits the camera around the point at the focus depth in the middle of the picture, so the whole picture
        // turns in perspective and nearer points move against the viewer.
        internal readonly struct Camera
        {
            // Width over height; distance to the focus depth in frame heights (the frame there is exactly one high).
            public readonly float Aspect, Focal, DepthScale, Focus, CosYaw, SinYaw, CosPitch, SinPitch;
            public Camera(DepthViewSettings settings, Vector2 tilt, float aspect)
            {
                var radians = settings.MaxAngle * Mathf.Deg2Rad;
                var fov = Mathf.Clamp(settings.FieldOfView, 1, 150) * Mathf.Deg2Rad;
                Aspect = aspect; Focal = .5f / Mathf.Tan(fov / 2); DepthScale = settings.DepthScale; Focus = settings.Focus;
                CosYaw = Mathf.Cos(tilt.x * radians); SinYaw = Mathf.Sin(tilt.x * radians);
                CosPitch = Mathf.Cos(tilt.y * radians); SinPitch = Mathf.Sin(tilt.y * radians);
            }

            // Where a point of the picture appears when turned: uv its texture coordinates (top-left origin, as the web player's)
            // and depth its recorded depth (0 far, 1 near). Returns its texture coordinates on screen, and in z its distance from
            // the camera. The shader does the same.
            public Vector3 Project(Vector2 uv, float depth)
            {
                float f = Focal, z = Mathf.Max(f + (Focus - depth) * DepthScale, .1f * f);
                float x = (uv.x - .5f) * Aspect * z / f, y = (.5f - uv.y) * z / f, w = z - f;
                (x, w) = (x * CosYaw + w * SinYaw, w * CosYaw - x * SinYaw);
                (y, w) = (y * CosPitch + w * SinPitch, w * CosPitch - y * SinPitch);
                var distance = Mathf.Max(w + f, .05f * f);
                return new Vector3(x * f / distance / Aspect + .5f, .5f - y * f / distance, distance);
            }
        }

        static readonly Vector2[] Probes = { new(0, 0), new(1, 0), new(0, 1), new(1, 1), new(.5f, .5f) };

        // The most any point of the picture moves, in frame heights, for a tilt: below a fraction of a pixel it is straight on.
        internal float Motion(Vector2 tilt, float aspect)
        {
            var view = new Camera(this, tilt, aspect);
            var most = 0f;
            foreach (var uv in Probes)
                for (var depth = 0; depth <= 1; ++depth)
                {
                    var p = view.Project(uv, depth);
                    most = Mathf.Max(most, Mathf.Abs(p.x - uv.x) * aspect, Mathf.Abs(p.y - uv.y));
                }
            return most;
        }

        // How far, in frame heights, a surface may uncover what is behind it at full tilt: how far to look for it.
        internal float Reach(float aspect)
        {
            var view = new Camera(this, Vector2.one, aspect);
            var near = view.Project(new Vector2(.5f, .5f), 1);
            var far = view.Project(new Vector2(.5f, .5f), 0);
            return new Vector2((near.x - far.x) * aspect, near.y - far.y).magnitude;
        }
    }
}
