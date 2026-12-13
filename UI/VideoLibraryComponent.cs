using System;
using UnityEngine;
using UnityEngine.UIElements;
using Cursor = UnityEngine.Cursor;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// An in-game video library: a hotkey (Ctrl+F9 by default) opens <see cref="VideoLibraryView"/> as a full-screen UI
    /// Toolkit overlay to watch recordings, see their upload status and answer the upload consent question. Optional:
    /// disable or remove the component to turn it off, or build your own screen on <see cref="RecordingLibrary"/>.
    /// </summary>
    [AddComponentMenu("Native Runtime Recorder/Video Library")]
    public sealed class VideoLibraryComponent : MonoBehaviour
    {
        [Tooltip("Where the library can be opened. Disable or remove the component to turn it off.")]
        [SerializeField] Availability availability = Availability.Always;
        [Header("Hotkey")]
        [Tooltip("Opens and closes the library. None disables it.")]
        [SerializeField] KeyCode toggleKey = KeyCode.F9;
        [Tooltip("Modifier keys held with the key, exactly.")]
        [SerializeField] HotkeyModifiers toggleModifiers = HotkeyModifiers.Control;
        [Header("Appearance")]
        [Tooltip("Empty uses Unity's default UI font.")]
        [SerializeField] Font font;
        [Tooltip("Draw order against the game's other UI Toolkit panels.")]
        [SerializeField] float sortingOrder = 1000;
        [Tooltip("Unlock and show the cursor while the library is open, then restore it.")]
        [SerializeField] bool unlockCursor = true;

        GameObject host;
        PanelSettings settings;
        VisualElement backdrop;
        VideoLibraryView view;
        CursorLockMode lockState;
        bool cursorVisible;

        /// <summary>Raised when the library opens or closes, for example to pause game input.</summary>
        public event Action Opened, Closed;
        public Availability Availability { get => availability; set { availability = value; if (!value.Allowed()) Close(); } }
        public KeyCode ToggleKey { get => toggleKey; set => toggleKey = value; }
        public HotkeyModifiers ToggleModifiers { get => toggleModifiers; set => toggleModifiers = value; }
        public bool IsOpen { get; private set; }
        /// <summary>The recordings listed: <see cref="ScreenRecorder.OutputDirectory"/> unless you set its directory.</summary>
        public RecordingLibrary Library { get; } = new();
        /// <summary>The screen, once it has been opened.</summary>
        public VideoLibraryView View => view;

        public void Toggle() { if (IsOpen) Close(); else Open(); }

        public void Open()
        {
            if (IsOpen || !isActiveAndEnabled || !availability.Allowed()) return;
            if (view == null) Create();
            IsOpen = true;
            backdrop.style.display = DisplayStyle.Flex;
            view.Refresh();
            view.Focus();
            if (unlockCursor)
            {
                lockState = Cursor.lockState; cursorVisible = Cursor.visible;
                Cursor.lockState = CursorLockMode.None; Cursor.visible = true;
            }
            Opened?.Invoke();
        }

        public void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            backdrop.style.display = DisplayStyle.None;
            view.Stop();
            if (unlockCursor) { Cursor.lockState = lockState; Cursor.visible = cursorVisible; }
            Closed?.Invoke();
        }

        void Create()
        {
            host = new GameObject("Video Library");
            host.SetActive(false);
            host.transform.SetParent(transform, false);
            settings = ScriptableObject.CreateInstance<PanelSettings>();
            settings.name = "Video Library";
            settings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("NativeRuntimeRecorderTheme");
            // Sized like the system's own UI, following the display's scaling at any resolution; the layout itself is in
            // proportions of the screen.
            settings.scaleMode = PanelScaleMode.ConstantPhysicalSize;
            settings.sortingOrder = sortingOrder;
            var document = host.AddComponent<UIDocument>();
            document.panelSettings = settings;
            var player = host.AddComponent<RecordingPlayer>();
            host.SetActive(true);
            backdrop = new VisualElement();
            backdrop.AddToClassList("nrr-backdrop");
            backdrop.styleSheets.Add(Resources.Load<StyleSheet>(VideoLibraryView.StyleSheetName));
            backdrop.RegisterCallback<PointerDownEvent>(down => { if (down.target == backdrop) Close(); });
            view = new VideoLibraryView(Library, player);
            if (font != null) view.style.unityFontDefinition = FontDefinition.FromFont(font);
            view.EmptyMessage = EmptyMessage();
            view.CloseRequested += Close;
            backdrop.Add(view);
            document.rootVisualElement.Add(backdrop);
        }

        static string EmptyMessage()
        {
            var recorder = FindAnyObjectByType<ScreenRecorderComponent>();
            return recorder == null || recorder.ToggleKey == KeyCode.None ? "No recordings yet."
                : $"No recordings yet. Press {Hotkey(recorder.ToggleKey, recorder.ToggleModifiers)} to record.";
        }

        internal static string Hotkey(KeyCode key, HotkeyModifiers modifiers)
        {
            var text = "";
            if ((modifiers & HotkeyModifiers.Control) != 0) text += "Ctrl+";
            if ((modifiers & HotkeyModifiers.Command) != 0) text += "Cmd+";
            if ((modifiers & HotkeyModifiers.Alt) != 0) text += "Alt+";
            if ((modifiers & HotkeyModifiers.Shift) != 0) text += "Shift+";
            return text + key;
        }

        readonly Hotkey toggleHotkey = new();

        void Update()
        {
            if (availability.Allowed() && toggleHotkey.Down(toggleKey, toggleModifiers)) Toggle();
        }

        void OnDisable() => Close();

        void OnDestroy()
        {
            if (host != null) Destroy(host);
            if (settings != null) Destroy(settings);
        }
    }
}
