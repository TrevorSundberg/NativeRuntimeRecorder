using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// Inspector wrapper for <see cref="ScreenRecorder"/>: applies <see cref="Options"/> when enabled, handles hotkeys
    /// (Rewired, the Input System or the legacy Input Manager), and styles the default indicator. Everything here is also available from code on <see cref="ScreenRecorder"/>.
    /// </summary>
    [AddComponentMenu("Native Runtime Recorder/Screen Recorder")]
    public sealed class ScreenRecorderComponent : MonoBehaviour
    {
        [SerializeField] RecorderOptions options = new();
        [Header("Hotkeys")]
        [Tooltip("Starts and stops a recording. None disables it.")]
        [SerializeField] KeyCode toggleKey = KeyCode.F9;
        [Tooltip("Saves the recent history (with Always Recording). None disables it.")]
        [SerializeField] KeyCode saveRecentKey = KeyCode.F10;
        [Header("Indicator (drawn after capture, never in the video)")]
        [SerializeField] bool showIndicator = true;
        [Tooltip("Empty uses Unity's built-in font.")]
        [SerializeField] Font indicatorFont;

        /// <summary>The options this component applies. Call <see cref="ApplyOptions"/> after changing them at runtime.</summary>
        public RecorderOptions Options => options;
        public KeyCode ToggleKey { get => toggleKey; set => toggleKey = value; }
        public KeyCode SaveRecentKey { get => saveRecentKey; set => saveRecentKey = value; }

        void OnEnable() => ApplyOptions();

        public void ApplyOptions()
        {
            var recorder = ScreenRecorder.Instance;
            recorder.Apply(options);
            recorder.Indicator = showIndicator ? new ScreenIndicator { Font = indicatorFont } : null;
        }

        void Update()
        {
            if (RecorderInput.KeyDown(toggleKey)) ScreenRecorder.Instance.ToggleRecording();
            if (RecorderInput.KeyDown(saveRecentKey)) ScreenRecorder.Instance.SaveRecent();
        }
    }
}
