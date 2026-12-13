using UnityEngine;

namespace NativeRuntimeRecorder.Upload
{
    /// <summary>
    /// Inspector wrapper for <see cref="RecordingUploader"/>. Uploads are skipped unless <see cref="Endpoint"/> and
    /// <see cref="ApiKey"/> are set. The key ships inside the build: it identifies and can revoke a build, it is not user
    /// authentication.
    /// </summary>
    [AddComponentMenu("Native Runtime Recorder/Recording Uploader")]
    public sealed class RecordingUploaderComponent : MonoBehaviour
    {
        [Tooltip("Service origin, for example https://videos.example.com")]
        public string Endpoint = "";
        [Tooltip("Upload API key issued by the service.")]
        public string ApiKey = "";
        [Tooltip("Identifies this game to the service and is written into each recording's RECORDING_APP tag. " +
            "Use a generated GUID or the Unity project ID. Empty uses the key's app.")]
        public string AppId = "";
        [Tooltip("Wait for the game to call RecordingUploader.SetConsent before uploading anything.")]
        public bool RequireConsent = true;
        [Tooltip("The question the video library asks before uploading anything.")]
        [TextArea(2, 4)] public string ConsentMessage = RecordingUploader.DefaultConsentMessage;

        public bool Configured => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(ApiKey);

        void OnEnable()
        {
            if (!Configured) return;
            var uploader = RecordingUploader.Instance;
            uploader.ConsentMessage = string.IsNullOrWhiteSpace(ConsentMessage) ? RecordingUploader.DefaultConsentMessage : ConsentMessage;
            uploader.Configure(Endpoint, ApiKey, AppId, RequireConsent);
        }
    }
}
