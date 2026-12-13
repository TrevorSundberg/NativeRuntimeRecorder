using System;
using UnityEditor;
using UnityEngine;

namespace NativeRuntimeRecorder.Upload.Editor
{
    [CustomEditor(typeof(RecordingUploaderComponent))]
    sealed class RecordingUploaderComponentEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            var component = (RecordingUploaderComponent)target;
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Generate App ID")) SetAppId(component, Guid.NewGuid().ToString("N"));
                using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(CloudProjectSettings.projectId)))
                    if (GUILayout.Button("Use Unity Project ID")) SetAppId(component, CloudProjectSettings.projectId);
            }
            if (!component.Configured) EditorGUILayout.HelpBox("Uploads are off until an endpoint and API key are set.", MessageType.Info);
        }

        static void SetAppId(RecordingUploaderComponent component, string value)
        {
            Undo.RecordObject(component, "Set App ID");
            component.AppId = value;
            EditorUtility.SetDirty(component);
        }
    }
}
