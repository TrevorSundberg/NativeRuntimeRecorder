using UnityEngine;

namespace NativeRuntimeRecorder
{
    // Attached to the active AudioListener, so this receives the Unity mix, not one source.
    [RequireComponent(typeof(AudioListener)), DisallowMultipleComponent, AddComponentMenu("")]
    internal sealed class RecordingAudioTap : MonoBehaviour
    {
        internal volatile RecordingSession Session;
        volatile int sampleRate;

        void Awake()
        {
            sampleRate = AudioSettings.outputSampleRate;
            AudioSettings.OnAudioConfigurationChanged += ConfigurationChanged;
        }

        void OnDestroy() => AudioSettings.OnAudioConfigurationChanged -= ConfigurationChanged;

        void ConfigurationChanged(bool deviceChanged) => sampleRate = AudioSettings.outputSampleRate;

        void OnAudioFilterRead(float[] data, int channels)
        {
            var session = Session;
            if (session != null) session.PushAudioAt(data, channels, AudioSettings.dspTime, sampleRate, session.Elapsed);
        }
    }
}
