using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace NativeRuntimeRecorder.Upload.Editor
{
    /// <summary>
    /// Upload status outside Play Mode. Uploads run only while the game runs, so at edit time the Editor's video library
    /// shows what the game's uploader saved: synced, rejected (and why), not uploadable, or waiting to sync.
    /// </summary>
    sealed class SavedUploadStatus : IRecordingSharing
    {
        static SavedUploadStatus instance;
        RecordingUploader.SavedState state;
        DateTime loaded;
        double nextCheck;

        public bool ConsentPending => false;
        public bool Consent => state != null && state.consent;
        public string ConsentMessage => null;
        public event Action Changed;

        // Consent is the player's answer, given in the game.
        public void SetConsent(bool allowed) { }

        [InitializeOnLoadMethod]
        static void Register()
        {
            RecordingLibrary.SharingChanged += Install;
            EditorApplication.playModeStateChanged += _ => Install();
            EditorApplication.update += () => instance?.Poll();
            Install();
        }

        // The game's own uploader takes over in Play Mode.
        static void Install()
        {
            var editing = !EditorApplication.isPlayingOrWillChangePlaymode;
            if (editing && RecordingLibrary.Sharing == null) RecordingLibrary.Sharing = instance ??= new SavedUploadStatus();
            else if (!editing && instance != null && RecordingLibrary.Sharing == instance) RecordingLibrary.Sharing = null;
        }

        void Poll()
        {
            if (RecordingLibrary.Sharing != this || EditorApplication.timeSinceStartup < nextCheck) return;
            nextCheck = EditorApplication.timeSinceStartup + 2;
            if (Load()) Changed?.Invoke();
        }

        bool Load()
        {
            var path = RecordingUploader.StatePath;
            var written = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
            if (written == loaded) return false;
            loaded = written;
            try { state = written == default ? null : JsonUtility.FromJson<RecordingUploader.SavedState>(File.ReadAllText(path)); }
            // The game may be writing it right now; the next poll reads the finished file.
            catch (IOException) { loaded = default; }
            return true;
        }

        public SharingStatus GetStatus(string path)
        {
            if (state == null) Load();
            if (state == null || state.consentAsked && !state.consent) return default;
            var name = Path.GetFileName(path);
            foreach (var file in state.files)
            {
                if (file.name != name) continue;
                var info = new FileInfo(path);
                if (!info.Exists || file.size != info.Length || file.modified != info.LastWriteTimeUtc.Ticks) break;
                if (file.notUploadable) return new SharingStatus(SharingState.NotUploadable, 0, RecordingUploader.NotUploadableDetail);
                if (string.IsNullOrEmpty(file.hash)) break;
                if (state.synced.Contains(file.hash)) return new SharingStatus(SharingState.Synced, 1);
                if (state.rejected.Contains(file.hash)) return new SharingStatus(SharingState.Rejected, 0, state.RejectionReason(file.hash));
                break;
            }
            return new SharingStatus(SharingState.WaitingToSync);
        }
    }
}
