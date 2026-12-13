using System.Runtime.InteropServices;

namespace NativeRuntimeRecorder
{
    // Mirrors the native EncoderSettings struct.
    [StructLayout(LayoutKind.Sequential)]
    internal struct EncoderSettings
    {
        internal const int DefaultQuality = 28, DefaultMinQuantizer = 4, DefaultMaxQuantizer = 63, DefaultSpeed = 9, DefaultAudioKbps = 128, DefaultAudioComplexity = 3;
        internal const float DefaultKeyframeSeconds = 2;
        internal int RateControl, Quality, MinQuantizer, MaxQuantizer, Speed, KeyframeMilliseconds, AudioKbps, AudioComplexity;

        internal static EncoderSettings Default => new()
        {
            Quality = DefaultQuality, MinQuantizer = DefaultMinQuantizer, MaxQuantizer = DefaultMaxQuantizer, Speed = DefaultSpeed,
            KeyframeMilliseconds = (int)(DefaultKeyframeSeconds * 1000), AudioKbps = DefaultAudioKbps, AudioComplexity = DefaultAudioComplexity,
        };

        internal void Validate()
        {
            if (RateControl < 0 || RateControl > 2 || Quality < 0 || Quality > 63 || MinQuantizer < 0 || MaxQuantizer > 63 || MinQuantizer > MaxQuantizer ||
                Speed < 5 || Speed > 9 || KeyframeMilliseconds < 100 || AudioKbps < 6 || AudioKbps > 510 || AudioComplexity < 0 || AudioComplexity > 10)
                throw new System.ArgumentOutOfRangeException(nameof(EncoderSettings),
                    "Use quality and quantizers 0-63 (min <= max), speed 5-9, keyframes every 0.1 s or more, audio 6-510 kbps and complexity 0-10.");
        }
    }
}
