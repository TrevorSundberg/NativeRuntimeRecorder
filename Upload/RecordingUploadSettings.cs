using UnityEngine;

namespace NativeRuntimeRecorder.Upload
{
    /// <summary>
    /// Cloud upload configuration, loaded from <c>Resources/NativeRuntimeRecorderUpload</c>. Uploads are skipped unless
    /// <see cref="Endpoint"/> and <see cref="ApiKey"/> are set. The key ships inside the build: it identifies and can revoke
    /// a build, it is not user authentication.
    /// </summary>
    [CreateAssetMenu(fileName = ResourceName, menuName = "Native Runtime Recorder/Upload Settings")]
    public sealed class RecordingUploadSettings : ScriptableObject
    {
        public const string ResourceName = "NativeRuntimeRecorderUpload";
        [Tooltip("Service origin, for example https://videos.example.com")]
        public string Endpoint = "";
        [Tooltip("Upload API key issued by the service.")]
        public string ApiKey = "";
        [Tooltip("Identifies this game to the service and is written into each recording's RECORDING_APP tag. " +
            "Use a generated GUID or the Unity project ID. Empty uses the key's app.")]
        public string AppId = "";
        [Tooltip("Wait for the game to call RecordingUploader.SetConsent before uploading anything.")]
        public bool RequireConsent = true;

        public bool Configured => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(ApiKey);
        public static RecordingUploadSettings Load() => Resources.Load<RecordingUploadSettings>(ResourceName);
    }
}
