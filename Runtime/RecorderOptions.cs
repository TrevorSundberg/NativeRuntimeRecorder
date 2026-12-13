using System;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    public enum VideoRateControl
    {
        /// <summary>Steady bitrate; best for uploads and streaming. Uses <see cref="RecorderOptions.VideoKbps"/>.</summary>
        ConstantBitrate,
        /// <summary>Spends bits where the picture needs them, averaging <see cref="RecorderOptions.VideoKbps"/>.</summary>
        VariableBitrate,
        /// <summary>Targets <see cref="RecorderOptions.VideoQuality"/>, never exceeding <see cref="RecorderOptions.VideoKbps"/>.</summary>
        ConstrainedQuality,
    }

    /// <summary>
    /// Every recorder setting as plain serializable data, for <see cref="ScreenRecorder.Apply"/>, <see cref="ScreenRecorderComponent"/>
    /// and the Scene view recorder. Encoder settings take effect when the next buffer starts.
    /// </summary>
    [Serializable]
    public sealed class RecorderOptions
    {
        [Header("Capture")]
        [Tooltip("Keep a rolling history so the last Recent Seconds can be saved at any time.")]
        public bool AlwaysRecording;
        [Min(16), Tooltip("Output width; a multiple of 8. The screen is scaled to fit.")]
        public int Width = 1920;
        [Min(16), Tooltip("Output height; even.")]
        public int Height = 1080;
        [Range(1, 120)] public int FrameRate = 30;
        [Range(1, 120), Tooltip("Game stalls longer than one frame at this rate are cut from the video and its audio.")]
        public int MinimumFrameRate = RecordingSession.DefaultMinimumFrameRate;
        [Min(1), Tooltip("Seconds of history kept for Save Recent.")]
        public int RecentSeconds = RecordingSession.DefaultRecentSeconds;
        [Tooltip("Empty uses the user's Videos folder.")]
        public string OutputDirectory = "";
        [Tooltip("Empty uses the product name.")]
        public string FilePrefix = "";
        public bool RecordCursor = true;
        [Range(8, 256)] public int CursorSize = 28;

        [Header("Compression")]
        public VideoRateControl VideoRateControl = VideoRateControl.ConstantBitrate;
        [Min(1), Tooltip("Target (or, for constrained quality, maximum) video bitrate.")]
        public int VideoKbps = RecordingSession.DefaultVideoKbps;
        [Range(0, 63), Tooltip("Constrained quality level; lower is better quality and larger files.")]
        public int VideoQuality = EncoderSettings.DefaultQuality;
        [Range(0, 63)] public int VideoMinQuantizer = EncoderSettings.DefaultMinQuantizer;
        [Range(0, 63)] public int VideoMaxQuantizer = EncoderSettings.DefaultMaxQuantizer;
        [Range(5, 9), Tooltip("libvpx realtime speed: 9 is fastest; lower spends more CPU for better quality.")]
        public int EncoderSpeed = EncoderSettings.DefaultSpeed;
        [Min(0), Tooltip("libvpx threads; 0 uses a quarter of the logical CPUs (1-8).")]
        public int EncoderThreads;
        [Range(.1f, 10), Tooltip("Maximum seconds between keyframes. Shorter makes saved ranges start closer to the request.")]
        public float KeyframeIntervalSeconds = EncoderSettings.DefaultKeyframeSeconds;
        [Range(6, 510)] public int AudioKbps = EncoderSettings.DefaultAudioKbps;
        [Range(0, 10), Tooltip("Opus complexity: higher is better quality for more CPU.")]
        public int AudioComplexity = EncoderSettings.DefaultAudioComplexity;

        [Header("Frame pacing (off by default; project settings are restored afterwards)")]
        [Min(0), Tooltip("While recording, set Application.targetFrameRate to this. 0 leaves the project's setting alone.")]
        public int TargetFrameRate;
        [Tooltip("While recording, turn vSync off (targetFrameRate is ignored while vSync is on).")]
        public bool DisableVSync;
        [Tooltip("While recording, keep the game running when its window loses focus.")]
        public bool RunInBackground;

        internal static int DefaultThreads => Mathf.Clamp(SystemInfo.processorCount / 4, 1, 8);

        internal EncoderSettings Encoding => new()
        {
            RateControl = (int)VideoRateControl, Quality = VideoQuality, MinQuantizer = VideoMinQuantizer, MaxQuantizer = VideoMaxQuantizer,
            Speed = EncoderSpeed, KeyframeMilliseconds = (int)(KeyframeIntervalSeconds * 1000), AudioKbps = AudioKbps, AudioComplexity = AudioComplexity,
        };
    }
}
