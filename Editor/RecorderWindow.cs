using UnityEditor;
using UnityEngine;

namespace NativeRuntimeRecorder.Editor
{
    // Manual controls for the game recorder (Play Mode) and the Scene view recorder (Edit Mode).
    sealed class RecorderWindow : EditorWindow
    {
        [MenuItem("Window/Native Runtime Recorder")]
        static void Open() => GetWindow<RecorderWindow>("Recorder");

        SceneViewOptionsHolder holder;
        SerializedObject serialized;
        bool showOptions;
        Vector2 scroll;

        void OnInspectorUpdate() => Repaint();

        void OnEnable()
        {
            holder = CreateInstance<SceneViewOptionsHolder>();
            holder.hideFlags = HideFlags.DontSave;
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(SceneViewRecorder.Options), holder.Options);
            serialized = new SerializedObject(holder);
        }

        void OnDisable() => DestroyImmediate(holder);

        void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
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
            SceneViewRecorder.AlwaysRefresh = EditorGUILayout.Toggle(new GUIContent("Always refresh while recording",
                "Turns on the Scene view's Always Refresh while recording, so animated materials and effects move."), SceneViewRecorder.AlwaysRefresh);
            showOptions = EditorGUILayout.Foldout(showOptions, "Scene view options", true);
            if (showOptions)
            {
                serialized.Update();
                var property = serialized.FindProperty(nameof(SceneViewOptionsHolder.Options));
                var end = property.GetEndProperty();
                for (var enter = true; property.NextVisible(enter) && !SerializedProperty.EqualContents(property, end); enter = false)
                    EditorGUILayout.PropertyField(property, true);
                if (serialized.ApplyModifiedProperties())
                {
                    JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(holder.Options), SceneViewRecorder.Options);
                    SceneViewRecorder.SaveOptions();
                }
            }
            EditorGUILayout.Space();
            if (GUILayout.Button("Open recordings folder"))
            {
                var directory = Application.isPlaying ? ScreenRecorder.Instance.OutputDirectory : ScreenRecorder.DefaultOutputDirectory();
                System.IO.Directory.CreateDirectory(directory);
                EditorUtility.RevealInFinder(directory);
            }
            EditorGUILayout.EndScrollView();
        }
    }
}
