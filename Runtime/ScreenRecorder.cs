using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Unity.Profiling;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// Records the game screen and the active AudioListener mix to VP9/Opus WebM files.
    /// The main thread only issues a GPU colour conversion and an asynchronous readback per frame;
    /// encoding, muxing and file IO run on background threads. Works with any render pipeline.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ScreenRecorder : MonoBehaviour
    {
        static ScreenRecorder instance;
        static readonly WaitForEndOfFrame EndOfFrame = new();
        RecordingSession session;
        RecordingCapture capture;
        readonly RecordingCursor cursor = new();
        RecordingAudioTap audioTap;
        AudioListener listener;
        float nextListenerSearch;
        bool quitPending;
        bool captureFailed;

        /// <summary>Raised from Awake when a recorder is created, before it records, so add-ons can configure it.</summary>
        public static event Action<ScreenRecorder> Created;

        /// <summary>The persistent recorder, created on first access (play mode only).</summary>
        public static ScreenRecorder Instance
        {
            get
            {
                if (instance == null) new GameObject("Screen Recorder").AddComponent<ScreenRecorder>();
                return instance;
            }
        }
        /// <summary>The recorder if one exists, without creating it.</summary>
        public static ScreenRecorder Existing => instance;

        /// <summary>False when this platform, graphics backend or build lacks what recording needs.</summary>
        public static bool IsSupported(out string error) => RecordingCapture.IsSupported(out error);

        /// <summary>The OS Videos folder (XDG on Linux) plus the product name; persistent data elsewhere.</summary>
        public static string DefaultOutputDirectory()
        {
            var directory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
            var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "user-dirs.dirs");
            if (File.Exists(config))
                foreach (var line in File.ReadLines(config))
                    if (line.StartsWith("XDG_VIDEOS_DIR=", StringComparison.Ordinal))
                        directory = line.Substring(15).Trim('"').Replace("$HOME", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
#endif
            if (string.IsNullOrEmpty(directory)) directory = Application.persistentDataPath;
            return Path.Combine(directory, Application.productName);
        }

        /// <summary>Raised on the main thread with the path of each completed file.</summary>
        public event Action<string> Saved;
        /// <summary>Raised on the main thread with the error of a failed recording or save.</summary>
        public event Action<string> Failed;
        /// <summary>Raised when a manual recording starts; its file grows progressively (see <see cref="ProgressiveRecording"/>).</summary>
        public event Action<ProgressiveRecording> RecordingStarted;
        /// <summary>Metadata tags (such as an app identifier) written into recordings. Changes apply when the next buffer starts.</summary>
        public Dictionary<string, string> Tags { get; } = new();

        /// <summary>Recording time and saved/failed messages for an on-screen indicator.</summary>
        public RecordingStatus Status { get; } = new();
        /// <summary>Shows <see cref="Status"/> after each capture; replace it to use your own UI, or set null to hide it.</summary>
        public IRecordingIndicator Indicator { get; set; } = new ScreenIndicator();

        /// <summary>
        /// Keeps encoding a rolling history of <see cref="RecentSeconds"/> so <see cref="SaveRecent()"/> can save
        /// what just happened. Manual recordings also start instantly from this buffer.
        /// </summary>
        public bool AlwaysRecording { get; set; }
        // Settings apply when the encoder starts: on the next recording, or after AlwaysRecording restarts.
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public int FrameRate { get; set; } = 30;
        public int VideoKbps { get; set; } = RecordingSession.DefaultVideoKbps;
        /// <summary>libvpx threads; defaults to a quarter of the logical CPUs, 1-8.</summary>
        public int EncoderThreads { get; set; }
        public int RecentSeconds { get; set; } = RecordingSession.DefaultRecentSeconds;
        public string OutputDirectory { get; set; }
        public string FilePrefix { get; set; }

        /// <summary>Draws an arrow at the pointer while the cursor is visible and unlocked.</summary>
        public bool RecordCursor { get; set; } = true;
        public int CursorSize { get => cursor.Size; set => cursor.Size = Mathf.Clamp(value, 8, 256); }
        /// <summary>Overrides the pointer position (screen pixels, bottom-left origin); null hides it.</summary>
        public Func<Vector2?> CursorPosition { get; set; }

        public bool IsBusy => session != null;
        public bool IsRecording => session != null && session.ManualRecording && !session.Stopping && !session.Finished;
        public bool IsFinalizing => session != null && (session.PendingExports > 0 || session.Stopping) && !session.Finished;
        public bool IsBuffering => session != null && !session.Stopping && !session.Finished;
        public string LastPath { get; private set; }
        public string LastError { get; private set; }
        /// <summary>Frames lost because the GPU readback or encoder fell behind.</summary>
        public int DroppedFrames { get; private set; }
        /// <summary>Capture slots the game itself missed (frames slower than <see cref="FrameRate"/>); the video holds the previous image.</summary>
        public int SkippedFrames { get; private set; }
        public int EncodedFrames { get; private set; }
        public int AudioOverruns { get; private set; }
        public int ReadbackErrors { get; private set; }
        public double MeanEncodeMilliseconds { get; private set; }
        public double MaxEncodeMilliseconds { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => instance = null;

        void Awake()
        {
            if (instance != null) throw new InvalidOperationException("Only one ScreenRecorder is allowed.");
            instance = this;
            EncoderThreads = Mathf.Clamp(SystemInfo.processorCount / 4, 1, 8);
            OutputDirectory = DefaultOutputDirectory();
            FilePrefix = Application.productName;
            DontDestroyOnLoad(gameObject);
            Application.wantsToQuit += WantsToQuit;
            StartCoroutine(CaptureFrames());
            Created?.Invoke(this);
        }

        /// <summary>Starts a recording in <see cref="OutputDirectory"/>.</summary>
        public bool StartRecording() => StartRecordingTo(Path.Combine(OutputDirectory, $"{FilePrefix}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.webm"));

        public bool StartRecordingTo(string path)
        {
            if (IsRecording || session != null && (session.Stopping || session.Finished)) return false;
            if (session == null && !StartBuffer()) return false;
            LastPath = Path.GetFullPath(path);
            var recording = session.BeginRecording(LastPath);
            if (recording == null) return false;
            Status.Begin();
            RecordingStarted?.Invoke(recording);
            return true;
        }

        bool StartBuffer()
        {
            LastError = null;
            DroppedFrames = SkippedFrames = EncodedFrames = AudioOverruns = ReadbackErrors = 0;
            MeanEncodeMilliseconds = MaxEncodeMilliseconds = 0;
            if (!RecordingCapture.IsSupported(out var error))
            {
                captureFailed = true;
                Fail(error);
                return false;
            }
            RecordingCapture.ValidateSettings(Width, Height, FrameRate, VideoKbps, EncoderThreads);
            capture = new RecordingCapture(Width, Height, FrameRate);
            var scratch = Path.Combine(Application.temporaryCachePath, "NativeRuntimeRecorder");
            session = new RecordingSession(Path.Combine(scratch, $"buffer-{Guid.NewGuid():N}"), scratch, Width, Height, FrameRate, VideoKbps, EncoderThreads,
                AudioSettings.outputSampleRate, AudioSettings.dspTime, true, RecentSeconds, new List<KeyValuePair<string, string>>(Tags).ToArray());
            nextListenerSearch = 0;
            return true;
        }

        /// <summary>Ends the current recording; the file is finalized in the background, then <see cref="Saved"/> is raised.</summary>
        public void StopRecording()
        {
            if (session == null) return;
            session.EndRecording();
            if (!AlwaysRecording) session.Stop();
        }

        public void ToggleRecording()
        {
            if (IsRecording) StopRecording();
            else StartRecording();
        }

        /// <summary>Saves the last <see cref="RecentSeconds"/> of the <see cref="AlwaysRecording"/> buffer without interrupting it.</summary>
        public bool SaveRecent() => SaveRecentTo(Path.Combine(OutputDirectory, $"{FilePrefix}-Recent-{DateTime.Now:yyyyMMdd-HHmmss-fff}.webm"));

        public bool SaveRecentTo(string path) => session != null && session.SaveRecent(Path.GetFullPath(path));

        /// <summary>Records this listener's mix. The active listener is otherwise found automatically.</summary>
        public void AttachAudioListener(AudioListener target)
        {
            if (session == null || session.Stopping || !target.isActiveAndEnabled) return;
            listener = target;
            RecordingAudioTap tap = null;
            // An audio filter beside an AudioSource would filter that source instead of the listener mix.
            if (target.TryGetComponent<AudioSource>(out _))
                Debug.LogWarning($"Recording without audio: move the AudioSource off '{target.name}' so its AudioListener mix can be recorded.", target);
            else if (!target.TryGetComponent(out tap)) tap = target.gameObject.AddComponent<RecordingAudioTap>();
            if (audioTap == tap && (tap == null || tap.Session == session)) return;
            if (audioTap != null) audioTap.Session = null;
            audioTap = tap;
            if (tap != null) tap.Session = session;
        }

        void Update()
        {
            if (!AlwaysRecording) captureFailed = false;
            if (session == null && AlwaysRecording && !captureFailed) StartBuffer();
            if (session == null) return;
            // Scene changes replace cameras/listeners; look for the new one at most once a second.
            if ((listener == null || !listener.isActiveAndEnabled) && Time.unscaledTime >= nextListenerSearch)
            {
                nextListenerSearch = Time.unscaledTime + 1;
                foreach (var candidate in FindObjectsByType<AudioListener>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (candidate.isActiveAndEnabled) { AttachAudioListener(candidate); break; }
            }
            if (!AlwaysRecording && !session.ManualRecording) session.Stop();
            var finished = session.Finished && session.ReadbacksComplete;
            while (session.Saved.TryDequeue(out var saved))
            {
                LastPath = saved.Path; LastError = saved.Error;
                if (saved.Error != null) Fail(saved.Error);
                else
                {
                    Status.ShowSaved(saved.Path, Time.realtimeSinceStartupAsDouble);
                    Debug.Log($"Recording saved: {saved.Path}");
                    Saved?.Invoke(saved.Path);
                }
            }
            DroppedFrames = session.DroppedFrames;
            SkippedFrames = session.SkippedFrames;
            EncodedFrames = session.EncodedFrames;
            AudioOverruns = session.AudioOverruns;
            ReadbackErrors = session.ReadbackErrors;
            MeanEncodeMilliseconds = EncodedFrames == 0 ? 0 : session.EncodeMilliseconds / EncodedFrames;
            MaxEncodeMilliseconds = session.MaxEncodeMilliseconds;
            if (!finished) return;
            if (session.Error != null)
            {
                captureFailed = true;
                Fail(session.Error);
            }
            ReleaseSession();
            if (quitPending) Application.Quit();
        }

        void Fail(string error)
        {
            LastError = error;
            Status.ShowError(Time.realtimeSinceStartupAsDouble);
            Debug.LogWarning($"Recording failed: {error}");
            Failed?.Invoke(error);
        }

        Vector2? Pointer()
        {
            if (!RecordCursor || !RecordingCursor.IsVisible || !Application.isFocused) return null;
            var pointer = CursorPosition != null ? CursorPosition() : RecordingCursor.MousePosition();
            return pointer is { x: >= 0, y: >= 0 } p && p.x < Screen.width && p.y < Screen.height ? p : null;
        }

        static readonly ProfilerMarker IndicatorMarker = new("NativeRuntimeRecorder.Indicator");

        IEnumerator CaptureFrames()
        {
            while (true)
            {
                yield return EndOfFrame;
                if (session != null) capture.Capture(session, cursor: cursor, pointer: Pointer());
                using var scope = IndicatorMarker.Auto();
                Status.Update(session, Time.realtimeSinceStartupAsDouble);
                Indicator?.Present(Status);
            }
        }

        // Quitting waits for the background workers to finalize open files.
        bool WantsToQuit()
        {
            if (session == null) return true;
            quitPending = true;
            session.Stop();
            return false;
        }

        void ReleaseSession()
        {
            if (audioTap != null) audioTap.Session = null;
            session.Dispose();
            session = null;
            capture.Dispose();
            capture = null;
        }

        void OnDestroy()
        {
            Application.wantsToQuit -= WantsToQuit;
            if (session != null) ReleaseSession();
            cursor.Dispose();
            if (instance == this) instance = null;
        }
    }
}
