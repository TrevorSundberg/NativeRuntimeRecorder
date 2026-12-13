using System;
using UnityEditor;
using UnityEngine;

namespace NativeRuntimeRecorder.Upload.Editor
{
    [CustomEditor(typeof(RecordingUploadSettings))]
    sealed class RecordingUploadSettingsEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            var settings = (RecordingUploadSettings)target;
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Generate App ID")) SetAppId(settings, Guid.NewGuid().ToString("N"));
                using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(CloudProjectSettings.projectId)))
                    if (GUILayout.Button("Use Unity Project ID")) SetAppId(settings, CloudProjectSettings.projectId);
            }
            if (!settings.Configured) EditorGUILayout.HelpBox("Uploads are off until an endpoint and API key are set.", MessageType.Info);
            if (AssetDatabase.GetAssetPath(settings).IndexOf("/Resources/", StringComparison.Ordinal) < 0 ||
                settings.name != RecordingUploadSettings.ResourceName)
                EditorGUILayout.HelpBox($"Name this asset {RecordingUploadSettings.ResourceName} and keep it in a Resources folder so builds load it.", MessageType.Warning);
        }

        static void SetAppId(RecordingUploadSettings settings, string value)
        {
            Undo.RecordObject(settings, "Set App ID");
            settings.AppId = value;
            EditorUtility.SetDirty(settings);
        }
    }
}
