using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>One recording file in a <see cref="RecordingLibrary"/>.</summary>
    public sealed class RecordingFile
    {
        public string Path { get; internal set; }
        public string Name { get; internal set; }
        public long Size { get; internal set; }
        public DateTime Modified { get; internal set; }
        /// <summary>The file is still being written by a recording in progress.</summary>
        public bool InProgress { get; internal set; }
        /// <summary>Its depth video (see <see cref="DepthVideo"/>), or null when it has none.</summary>
        public string DepthPath { get; internal set; }
    }

    /// <summary>Where a recording is in cloud sharing.</summary>
    public enum SharingState
    {
        /// <summary>Not shared: no consent yet, or not a recording the uploader tracks.</summary>
        Private,
        /// <summary>Still being recorded; finished parts upload while it grows.</summary>
        Recording,
        WaitingToSync,
        Preparing,
        Uploading,
        /// <summary>Uploaded; the service is checking it.</summary>
        Validating,
        Synced,
        /// <summary>The service refused it; <see cref="SharingStatus.Detail"/> says why.</summary>
        Rejected,
        /// <summary>A transfer failed and will be retried.</summary>
        Retrying,
        /// <summary>Uploads are paused, for example while the game asks for no network use.</summary>
        Paused,
        /// <summary>The file lacks this app's upload tags (for example, it was recorded before uploads were set up), so it is never sent.</summary>
        NotUploadable,
    }

    /// <summary>A recording's sharing state, as a library shows it.</summary>
    public readonly struct SharingStatus
    {
        public readonly SharingState State;
        /// <summary>Upload progress, 0-1.</summary>
        public readonly float Progress;
        /// <summary>Why, for a rejected or unsendable recording; otherwise usually null.</summary>
        public readonly string Detail;

        public SharingStatus(SharingState state, float progress = 0, string detail = null)
        {
            State = state; Progress = progress; Detail = detail;
        }

        /// <summary>A short label such as "Synced" or "Uploading 42%"; null when the recording is private.</summary>
        public string Label => State switch
        {
            SharingState.Recording => "Recording",
            SharingState.WaitingToSync => "Waiting to sync",
            SharingState.Preparing => "Preparing",
            SharingState.Uploading => $"Uploading {(int)(Progress * 100)}%",
            SharingState.Validating => "Validating",
            SharingState.Synced => "Synced",
            SharingState.Rejected => "Rejected",
            SharingState.Retrying => "Waiting to retry",
            SharingState.Paused => "Paused",
            SharingState.NotUploadable => "Not uploadable",
            _ => null,
        };
    }

    /// <summary>
    /// Cloud sharing as the library sees it. The optional upload module provides this through
    /// <see cref="RecordingLibrary.Sharing"/>; it is null when nothing is shared.
    /// </summary>
    public interface IRecordingSharing
    {
        /// <summary>Uploads need the player's permission and they have not answered yet.</summary>
        bool ConsentPending { get; }
        bool Consent { get; }
        /// <summary>The question to show when asking for consent.</summary>
        string ConsentMessage { get; }
        void SetConsent(bool allowed);
        /// <summary>The recording's sharing state; <see cref="SharingState.Private"/> for one that is not shared.</summary>
        SharingStatus GetStatus(string path);
        /// <summary>Raised when consent or any recording's status changes.</summary>
        event Action Changed;
    }

    /// <summary>
    /// The recordings in a folder, newest first: the data behind a video library screen. Main thread only. The default
    /// UI (<c>VideoLibraryView</c>) is built on this, <see cref="RecordingPlayer"/> and <see cref="Sharing"/>, so a game can
    /// build its own screen from the same pieces.
    /// </summary>
    public sealed class RecordingLibrary
    {
        static IRecordingSharing sharing;
        readonly List<RecordingFile> recordings = new();

        /// <summary>Upload state and consent, when the upload module is configured; otherwise null.</summary>
        public static IRecordingSharing Sharing
        {
            get => sharing;
            set { if (sharing == value) return; sharing = value; SharingChanged?.Invoke(); }
        }
        /// <summary>Raised when <see cref="Sharing"/> is set or cleared.</summary>
        public static event Action SharingChanged;

        /// <param name="directory">The folder to list; defaults to the screen recorder's output folder.</param>
        public RecordingLibrary(string directory = null) => Directory = directory;

        /// <summary>The folder listed. Null means <see cref="ScreenRecorder.OutputDirectory"/>, or the default folder before a recorder exists.</summary>
        public string Directory { get; set; }
        public string ResolvedDirectory => Directory ?? ScreenRecorder.Existing?.OutputDirectory ?? ScreenRecorder.DefaultOutputDirectory();
        public IReadOnlyList<RecordingFile> Recordings => recordings;
        /// <summary>Raised after <see cref="Refresh"/> finds a different set of files, sizes or dates.</summary>
        public event Action Changed;

        /// <summary>Lists the folder's .webm recordings again, newest first.</summary>
        public void Refresh()
        {
            var directory = ResolvedDirectory;
            var found = new List<RecordingFile>();
            if (System.IO.Directory.Exists(directory))
            {
                var recorder = ScreenRecorder.Existing;
                var recording = recorder != null && recorder.IsRecording ? recorder.LastPath : null;
                foreach (var path in System.IO.Directory.GetFiles(directory, "*.webm"))
                {
                    // A depth video belongs to the recording beside it.
                    if (DepthVideo.IsDepthPath(path)) continue;
                    var info = new FileInfo(path);
                    found.Add(new RecordingFile
                    {
                        Path = info.FullName, Name = info.Name, Size = info.Length, Modified = info.LastWriteTime,
                        InProgress = string.Equals(info.FullName, recording, StringComparison.OrdinalIgnoreCase),
                        DepthPath = DepthVideo.Find(info.FullName),
                    });
                }
                found.Sort((a, b) => b.Modified != a.Modified ? b.Modified.CompareTo(a.Modified) : string.CompareOrdinal(a.Name, b.Name));
            }
            if (Same(found)) return;
            recordings.Clear();
            recordings.AddRange(found);
            Changed?.Invoke();
        }

        bool Same(List<RecordingFile> found)
        {
            if (found.Count != recordings.Count) return false;
            for (var i = 0; i < found.Count; ++i)
                if (found[i].Path != recordings[i].Path || found[i].Size != recordings[i].Size ||
                    found[i].Modified != recordings[i].Modified || found[i].InProgress != recordings[i].InProgress ||
                    found[i].DepthPath != recordings[i].DepthPath) return false;
            return true;
        }

        /// <summary>Opens the folder in the system file browser.</summary>
        public void OpenFolder()
        {
            var directory = ResolvedDirectory;
            System.IO.Directory.CreateDirectory(directory);
            Application.OpenURL(new Uri(directory).AbsoluteUri);
        }
    }
}
