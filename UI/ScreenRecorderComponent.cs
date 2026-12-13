using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// Inspector wrapper for <see cref="ScreenRecorder"/>: applies <see cref="Options"/> when enabled, handles hotkeys
    /// (Rewired, the Input System or the legacy Input Manager), and shows the default indicator. Everything here is also
    /// available from code on <see cref="ScreenRecorder"/>. Disabling the component turns recording off.
    /// </summary>
    [AddComponentMenu("Native Runtime Recorder/Screen Recorder")]
    public sealed class ScreenRecorderComponent : MonoBehaviour
    {
        [Tooltip("Where recording works. Disable or remove the component to turn it off.")]
        [SerializeField] Availability availability = Availability.Always;
        [SerializeField] RecorderOptions options = new();
        [Tooltip("With Record Depth: the camera whose depth is recorded. Empty uses the main camera.")]
        [SerializeField] Camera depthCamera;
        [Header("Hotkeys")]
        [Tooltip("Starts and stops a recording. None disables it.")]
        [SerializeField] KeyCode toggleKey = KeyCode.F9;
        [Tooltip("Modifier keys held with the toggle key, exactly.")]
        [SerializeField] HotkeyModifiers toggleModifiers;
        [Tooltip("Saves the recent history (with Always Recording). None disables it.")]
        [SerializeField] KeyCode saveRecentKey = KeyCode.F10;
        [Tooltip("Modifier keys held with the save key, exactly.")]
        [SerializeField] HotkeyModifiers saveRecentModifiers;
        [Header("Indicator (drawn after capture, never in the video)")]
        [SerializeField] bool showIndicator = true;
        [Tooltip("Empty uses Unity's built-in font.")]
        [SerializeField] Font indicatorFont;
        ScreenIndicator indicator;

        public Availability Availability { get => availability; set => availability = value; }
        /// <summary>The options this component applies. Call <see cref="ApplyOptions"/> after changing them at runtime.</summary>
        public RecorderOptions Options => options;
        public Camera DepthCamera { get => depthCamera; set { depthCamera = value; if (ScreenRecorder.Existing != null && isActiveAndEnabled) ScreenRecorder.Existing.DepthCamera = value; } }
        public KeyCode ToggleKey { get => toggleKey; set => toggleKey = value; }
        public HotkeyModifiers ToggleModifiers { get => toggleModifiers; set => toggleModifiers = value; }
        public KeyCode SaveRecentKey { get => saveRecentKey; set => saveRecentKey = value; }
        public HotkeyModifiers SaveRecentModifiers { get => saveRecentModifiers; set => saveRecentModifiers = value; }

        void OnEnable() => ApplyOptions();

        public void ApplyOptions()
        {
            if (!isActiveAndEnabled || !availability.Allowed()) return;
            var recorder = ScreenRecorder.Instance;
            recorder.Apply(options);
            if (depthCamera != null) recorder.DepthCamera = depthCamera;
            indicator = showIndicator ? new ScreenIndicator { Font = indicatorFont } : null;
            recorder.Indicator = indicator;
        }

        void OnDisable()
        {
            var recorder = ScreenRecorder.Existing;
            if (recorder == null || !availability.Allowed()) return;
            recorder.AlwaysRecording = false;
            if (recorder.Indicator == indicator) recorder.Indicator = null;
        }

        readonly Hotkey toggleHotkey = new(), saveRecentHotkey = new();

        void Update()
        {
            if (!availability.Allowed()) return;
            if (toggleHotkey.Down(toggleKey, toggleModifiers)) ScreenRecorder.Instance.ToggleRecording();
            if (saveRecentHotkey.Down(saveRecentKey, saveRecentModifiers)) ScreenRecorder.Instance.SaveRecent();
        }
    }
}
