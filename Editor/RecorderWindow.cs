using UnityEditor;
using UnityEngine;

namespace NativeRuntimeRecorder.Editor
{
    // Manual controls for the game recorder (Play Mode) and the Scene view recorder (Edit Mode).
    sealed class RecorderWindow : EditorWindow
    {
        [MenuItem("Window/Native Runtime Recorder")]
        static void Open() => GetWindow<RecorderWindow>("Recorder");

        void OnInspectorUpdate() => Repaint();

        void OnGUI()
        {
            if (!ScreenRecorder.IsSupported(out var error)) EditorGUILayout.HelpBox(error, MessageType.Error);
            EditorGUILayout.LabelField("Game (Play Mode)", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(!Application.isPlaying))
            {
                var recorder = Application.isPlaying ? ScreenRecorder.Instance : null;
                var always = EditorGUILayout.Toggle("Always recording", recorder != null && recorder.AlwaysRecording);
                if (recorder != null) recorder.AlwaysRecording = always;
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button(recorder != null && recorder.IsRecording ? "Stop" : "Record")) recorder.ToggleRecording();
                    if (GUILayout.Button("Save recent")) recorder.SaveRecent();
                }
                if (recorder != null && recorder.Status.Text != null) EditorGUILayout.LabelField(recorder.Status.Text);
            }
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Scene view (Edit Mode)", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("F9 over a Scene view starts/stops recording; F10 saves the recent history.", MessageType.None);
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode || SceneView.lastActiveSceneView == null))
            {
                SceneViewRecorder.AlwaysRecording = EditorGUILayout.Toggle("Always recording", SceneViewRecorder.AlwaysRecording);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button(SceneViewRecorder.IsRecording ? "Stop" : "Record")) SceneViewRecorder.Toggle(SceneView.lastActiveSceneView);
                    if (GUILayout.Button("Save recent")) SceneViewRecorder.SaveRecent();
                }
            }
            EditorGUILayout.Space();
            if (GUILayout.Button("Open recordings folder"))
            {
                var directory = Application.isPlaying ? ScreenRecorder.Instance.OutputDirectory : ScreenRecorder.DefaultOutputDirectory();
                System.IO.Directory.CreateDirectory(directory);
                EditorUtility.RevealInFinder(directory);
            }
        }
    }
}
