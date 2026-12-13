using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;

namespace NativeRuntimeRecorder.Editor
{
    /// <summary>
    /// The video library at edit time (Window › Native Runtime Recorder › Video Library, Ctrl+F9). In Play Mode the same
    /// shortcut toggles the game's <see cref="VideoLibraryComponent"/> instead, if it has one.
    /// </summary>
    public sealed class VideoLibraryWindow : EditorWindow
    {
        GameObject host;
        RecordingPlayer player;
        VideoLibraryView view;

        [MenuItem("Window/Native Runtime Recorder/Video Library")]
        public static void Open() => GetWindow<VideoLibraryWindow>("Video Library").minSize = new Vector2(420, 360);

        [Shortcut("Native Runtime Recorder/Video Library", KeyCode.F9, ShortcutModifiers.Action)]
        static void Toggle()
        {
            if (EditorApplication.isPlaying)
            {
                // A focused Game view hands the key to the game, which toggles its own library.
                if (focusedWindow != null && focusedWindow.GetType().Name == "GameView") return;
                var game = FindAnyObjectByType<VideoLibraryComponent>();
                if (game != null && game.isActiveAndEnabled && game.Availability.Allowed()) { game.Toggle(); return; }
            }
            if (HasOpenInstances<VideoLibraryWindow>()) GetWindow<VideoLibraryWindow>().Close();
            else Open();
        }

        void OnEnable()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += PlayModeChanged;
        }

        void OnDisable()
        {
            EditorApplication.update -= Tick;
            EditorApplication.playModeStateChanged -= PlayModeChanged;
            Release();
        }

        void CreateGUI()
        {
            rootVisualElement.Clear();
            Release();
            // Awake and Update do not run in edit mode, so this window drives a hidden player itself.
            host = new GameObject("Video Library Preview") { hideFlags = HideFlags.HideAndDontSave };
            player = host.AddComponent<RecordingPlayer>();
            player.Initialize();
            view = new VideoLibraryView(new RecordingLibrary(SceneViewRecorder.OutputDirectory), player)
            {
                ShowCloseButton = false,
                EmptyMessage = "No recordings yet. Press F9 in the Scene view or in Play Mode to record.",
            };
            rootVisualElement.Add(view);
        }

        void Tick()
        {
            if (player == null) return;
            if (!EditorApplication.isPlaying) player.Tick();
            if (player.Playing) Repaint();
        }

        // Without a domain reload the window survives Play Mode changes; start over with a player for the new mode.
        void PlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.ExitingPlayMode) Release();
            else if (change == PlayModeStateChange.EnteredEditMode || change == PlayModeStateChange.EnteredPlayMode) CreateGUI();
        }

        void Release()
        {
            if (host == null) return;
            view?.RemoveFromHierarchy();
            view = null;
            player.Release();
            DestroyImmediate(host);
            host = null; player = null;
        }
    }
}
