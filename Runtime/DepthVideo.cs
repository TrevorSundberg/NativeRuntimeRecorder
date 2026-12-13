using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// The depth video a recording can carry (see <see cref="ScreenRecorder.RecordDepth"/>): a grayscale VP9 WebM beside the
    /// recording, named <c>Name.depth.webm</c> for <c>Name.webm</c>, with the same frames and timestamps. Its luma is
    /// <see cref="NoDepthLuma"/> where there is no depth (blanked frames) and otherwise runs from <see cref="FarLuma"/> at the
    /// far distance to <see cref="NearLuma"/> at the near one, logarithmic in distance, so nearer is brighter and every
    /// doubling of distance gets the same number of levels. The distances are in the <see cref="NearTag"/> and
    /// <see cref="FarTag"/> tags.
    /// </summary>
    public static class DepthVideo
    {
        public const string Suffix = ".depth.webm";
        public const string FormatTag = "DEPTH_FORMAT", NearTag = "DEPTH_NEAR", FarTag = "DEPTH_FAR";
        /// <summary>The <see cref="FormatTag"/> value of the encoding described above.</summary>
        public const string Format = "log-distance-v1";
        public const int NoDepthLuma = 16, FarLuma = 32, NearLuma = 235;

        /// <summary>The depth video's path for a recording's path: <c>Name.webm</c> becomes <c>Name.depth.webm</c>.</summary>
        public static string PathFor(string videoPath)
        {
            if (videoPath == null) throw new ArgumentNullException(nameof(videoPath));
            return (videoPath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? videoPath.Substring(0, videoPath.Length - 5) : videoPath) + Suffix;
        }

        /// <summary>Whether a path names a depth video rather than a recording.</summary>
        public static bool IsDepthPath(string path) => path != null && path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

        /// <summary>The depth video beside a recording, or null when it has none.</summary>
        public static string Find(string videoPath)
        {
            if (videoPath == null || IsDepthPath(videoPath)) return null;
            var path = PathFor(videoPath);
            return File.Exists(path) ? path : null;
        }
    }

    // One buffer's depth video: its encoded size, bitrate and distance range.
    internal sealed class DepthFormat
    {
        internal int Width, Height, Kbps;
        internal float Near, Far;

        internal KeyValuePair<string, string>[] Tags => new[]
        {
            new KeyValuePair<string, string>(DepthVideo.FormatTag, DepthVideo.Format),
            new KeyValuePair<string, string>(DepthVideo.NearTag, Near.ToString("R", CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>(DepthVideo.FarTag, Far.ToString("R", CultureInfo.InvariantCulture)),
        };
    }

    // Defaults shared by RecorderOptions and ScreenRecorder.
    internal static class DepthDefaults
    {
        internal const float ResolutionScale = .5f, BitsPerPixel = .08f, Near = .5f, Far = 1000;
    }
}
