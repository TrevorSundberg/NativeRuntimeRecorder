using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;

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
        // Stopped buffers still writing their files while a new recording runs.
        readonly List<(RecordingSession session, RecordingCapture capture)> finalizing = new();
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
        /// <summary>Draws <see cref="Status"/> after each capture, so it never appears in the video. Null (the default) draws nothing;
        /// ScreenRecorderComponent installs the default ScreenIndicator from the UI assembly, or set your own.</summary>
        public IRecordingIndicator Indicator { get; set; }

        /// <summary>
        /// Keeps encoding a rolling history of <see cref="RecentSeconds"/> so <see cref="SaveRecent()"/> can save
        /// what just happened. Manual recordings also start instantly from this buffer.
        /// </summary>
        public bool AlwaysRecording { get; set; }
        /// <summary>
        /// The current recording's resolution, 0 when idle. Recordings are always at the screen's own resolution: when the
        /// screen is resized, the rolling buffer restarts at the new size once it settles, and a manual recording in
        /// progress keeps its size (fitting the screen into it) until it ends.
        /// </summary>
        public int Width { get; private set; }
        public int Height { get; private set; }
        // Settings apply when the encoder starts: on the next recording, or after AlwaysRecording restarts.
        public int FrameRate { get; set; } = 30;
        /// <summary>Game stalls longer than one frame at this rate are cut from the video (and its audio), keeping recordings watchable.</summary>
        public int MinimumFrameRate { get; set; } = RecordingSession.DefaultMinimumFrameRate;
        /// <summary>
        /// Video bits for each pixel of each frame (for constrained quality, the most). The bitrate is this times the
        /// recorded width, height and <see cref="FrameRate"/>, so quality is the same at any resolution.
        /// </summary>
        public float VideoBitsPerPixel { get; set; } = RecordingSession.DefaultVideoBitsPerPixel;
        /// <summary>The current recording's video bitrate, from <see cref="VideoBitsPerPixel"/>; 0 when idle.</summary>
        public int VideoKbps { get; private set; }
        /// <summary>libvpx threads; defaults to a quarter of the logical CPUs, 1-8.</summary>
        public int EncoderThreads { get; set; }
        public int RecentSeconds { get; set; } = RecordingSession.DefaultRecentSeconds;
        public VideoRateControl VideoRateControl { get; set; }
        /// <summary>Constrained quality level, 0-63; lower is better.</summary>
        public int VideoQuality { get; set; } = EncoderSettings.DefaultQuality;
        public int VideoMinQuantizer { get; set; } = EncoderSettings.DefaultMinQuantizer;
        public int VideoMaxQuantizer { get; set; } = EncoderSettings.DefaultMaxQuantizer;
        /// <summary>libvpx realtime speed, 5-9; 9 is fastest.</summary>
        public int EncoderSpeed { get; set; } = EncoderSettings.DefaultSpeed;
        public float KeyframeIntervalSeconds { get; set; } = EncoderSettings.DefaultKeyframeSeconds;
        public int AudioKbps { get; set; } = EncoderSettings.DefaultAudioKbps;
        /// <summary>Opus complexity, 0-10.</summary>
        public int AudioComplexity { get; set; } = EncoderSettings.DefaultAudioComplexity;

        // Frame pacing is opt-in. Each value the recorder changes is restored when the buffer stops,
        // unless the game changed it in the meantime.
        /// <summary>While buffering, sets <see cref="Application.targetFrameRate"/>; 0 leaves the project's setting alone.</summary>
        public int TargetFrameRate { get; set; }
        /// <summary>While buffering, sets <see cref="QualitySettings.vSyncCount"/> to 0 so <see cref="TargetFrameRate"/> applies.</summary>
        public bool DisableVSync { get; set; }
        /// <summary>While buffering, sets <see cref="Application.runInBackground"/>.</summary>
        public bool RunInBackground { get; set; }
        public string OutputDirectory { get; set; }
        public string FilePrefix { get; set; }

        /// <summary>Draws an arrow at the pointer while the cursor is visible and unlocked.</summary>
        public bool RecordCursor { get; set; } = true;
        public int CursorSize { get => cursor.Size; set => cursor.Size = Mathf.Clamp(value, 8, 256); }
        /// <summary>Overrides the pointer position (screen pixels, bottom-left origin); null hides it.</summary>
        public Func<Vector2?> CursorPosition { get; set; }

        /// <summary>
        /// Also records <see cref="DepthCamera"/>'s depth buffer as a depth video beside each recording (see <see cref="DepthVideo"/>),
        /// for 3D playback. Off by default; applies when the next buffer starts. The depth is converted by one small compute
        /// dispatch at the end of the camera's rendering and shares the color frame's readback; URP cameras get their depth
        /// texture turned on, built-in cameras their depth texture mode.
        /// </summary>
        public bool RecordDepth { get; set; }
        /// <summary>Depth video size relative to the recording, 0.1-1.</summary>
        public float DepthResolutionScale { get; set; } = DepthDefaults.ResolutionScale;
        /// <summary>Depth video bits for each of its pixels in each frame.</summary>
        public float DepthBitsPerPixel { get; set; } = DepthDefaults.BitsPerPixel;
        /// <summary>The distances (world units) recorded as nearest and farthest; see <see cref="DepthVideo"/>.</summary>
        public float DepthNear { get; set; } = DepthDefaults.Near;
        public float DepthFar { get; set; } = DepthDefaults.Far;
        /// <summary>The camera whose depth is recorded; null uses <see cref="Camera.main"/>. It should fill the screen.</summary>
        public Camera DepthCamera { get; set; }
        /// <summary>
        /// While true, frames are recorded with no depth (players show them flat) without interrupting the recording: for views
        /// whose picture does not match the camera's depth, such as a full-screen menu or a camera feed with its own effects.
        /// </summary>
        public bool DepthBlanked { get; set; }
        /// <summary>
        /// For a picture distorted after rendering (such as a fisheye lens post effect): a texture (two channels, such as RGHalf)
        /// holding, for each picture UV, the depth camera UV it shows. Bilinear filtering applies, so a small texture suffices.
        /// Values outside 0-1 record no depth. Null records the depth buffer as is. Build it once whenever the lens changes;
        /// recording samples it once per depth pixel, with no extra render pass.
        /// </summary>
        public Texture DepthRemap { get; set; }
        /// <summary>The current depth video's size, 0 when idle or not recording depth.</summary>
        public int DepthWidth { get; private set; }
        public int DepthHeight { get; private set; }

        public bool IsBusy => session != null || finalizing.Count > 0;
        public bool IsRecording => session != null && session.ManualRecording && !session.Stopping && !session.Finished;
        public bool IsFinalizing => finalizing.Count > 0 || session != null && (session.PendingExports > 0 || session.Stopping) && !session.Finished;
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
            EncoderThreads = RecorderOptions.DefaultThreads;
            OutputDirectory = DefaultOutputDirectory();
            FilePrefix = Application.productName;
            DontDestroyOnLoad(gameObject);
            Application.wantsToQuit += WantsToQuit;
            RenderPipelineManager.endCameraRendering += CameraRendered;
            Camera.onPreCull += CameraPreCull;
            StartCoroutine(CaptureFrames());
            Created?.Invoke(this);
        }

        /// <summary>Starts a recording in <see cref="OutputDirectory"/>.</summary>
        public bool StartRecording() => StartRecordingTo(Path.Combine(OutputDirectory, $"{FilePrefix}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.webm"));

        /// <summary>Applies every option. Encoder settings take effect when the next buffer starts.</summary>
        public void Apply(RecorderOptions settings)
        {
            AlwaysRecording = settings.AlwaysRecording;
            FrameRate = settings.FrameRate; MinimumFrameRate = settings.MinimumFrameRate;
            VideoBitsPerPixel = settings.VideoBitsPerPixel; RecentSeconds = settings.RecentSeconds;
            EncoderThreads = settings.EncoderThreads > 0 ? settings.EncoderThreads : RecorderOptions.DefaultThreads;
            OutputDirectory = string.IsNullOrWhiteSpace(settings.OutputDirectory) ? DefaultOutputDirectory() : settings.OutputDirectory;
            FilePrefix = string.IsNullOrWhiteSpace(settings.FilePrefix) ? Application.productName : settings.FilePrefix;
            RecordCursor = settings.RecordCursor; CursorSize = settings.CursorSize;
            VideoRateControl = settings.VideoRateControl; VideoQuality = settings.VideoQuality;
            VideoMinQuantizer = settings.VideoMinQuantizer; VideoMaxQuantizer = settings.VideoMaxQuantizer;
            EncoderSpeed = settings.EncoderSpeed; KeyframeIntervalSeconds = settings.KeyframeIntervalSeconds;
            AudioKbps = settings.AudioKbps; AudioComplexity = settings.AudioComplexity;
            RecordDepth = settings.RecordDepth; DepthResolutionScale = settings.DepthResolutionScale; DepthBitsPerPixel = settings.DepthBitsPerPixel;
            DepthNear = settings.DepthNear; DepthFar = settings.DepthFar;
            TargetFrameRate = settings.TargetFrameRate; DisableVSync = settings.DisableVSync; RunInBackground = settings.RunInBackground;
        }

        EncoderSettings Encoding => new()
        {
            RateControl = (int)VideoRateControl, Quality = VideoQuality, MinQuantizer = VideoMinQuantizer, MaxQuantizer = VideoMaxQuantizer,
            Speed = EncoderSpeed, KeyframeMilliseconds = (int)(KeyframeIntervalSeconds * 1000), AudioKbps = AudioKbps, AudioComplexity = AudioComplexity,
        };

        int setFrameRate = -2, previousFrameRate, setVSync = -1, previousVSync;
        bool setRunInBackground, previousRunInBackground;

        void ApplyPacing()
        {
            if (TargetFrameRate > 0)
            {
                previousFrameRate = Application.targetFrameRate;
                Application.targetFrameRate = setFrameRate = TargetFrameRate;
            }
            if (DisableVSync)
            {
                previousVSync = QualitySettings.vSyncCount;
                QualitySettings.vSyncCount = setVSync = 0;
            }
            if (RunInBackground)
            {
                previousRunInBackground = Application.runInBackground;
                Application.runInBackground = setRunInBackground = true;
            }
        }

        void RestorePacing()
        {
            if (setFrameRate != -2 && Application.targetFrameRate == setFrameRate) Application.targetFrameRate = previousFrameRate;
            if (setVSync != -1 && QualitySettings.vSyncCount == setVSync) QualitySettings.vSyncCount = previousVSync;
            if (setRunInBackground && Application.runInBackground) Application.runInBackground = previousRunInBackground;
            setFrameRate = -2; setVSync = -1; setRunInBackground = false;
        }

        public bool StartRecordingTo(string path)
        {
            if (IsRecording) return false;
            if (session != null && (session.Stopping || session.Finished))
            {
                // The previous recording keeps finalizing in the background; start a fresh buffer now.
                finalizing.Add((session, capture));
                session = null; capture = null;
            }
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
            lastScreen = (Screen.width, Screen.height);
            if (!RecordingCapture.IsRecordableSize(Screen.width, Screen.height, out error)) { LastError = error; return false; }
            var kbps = RecordingSession.Kbps(VideoBitsPerPixel, Screen.width, Screen.height, FrameRate);
            RecordingCapture.ValidateSettings(Screen.width, Screen.height, FrameRate, kbps, EncoderThreads, MinimumFrameRate);
            Width = Screen.width; Height = Screen.height; VideoKbps = kbps;
            var encoding = Encoding;
            encoding.Validate();
            var depth = RecordDepth ? DepthFormat(Width, Height) : null;
            DepthWidth = depth?.Width ?? 0; DepthHeight = depth?.Height ?? 0;
            capture = new RecordingCapture(Width, Height, FrameRate, depth);
            var scratch = Path.Combine(Application.temporaryCachePath, "NativeRuntimeRecorder");
            bufferTags = new List<KeyValuePair<string, string>>(Tags).ToArray();
            session = new RecordingSession(Path.Combine(scratch, $"buffer-{Guid.NewGuid():N}"), scratch, Width, Height, FrameRate, kbps, EncoderThreads,
                AudioSettings.outputSampleRate, AudioSettings.dspTime, true, RecentSeconds, bufferTags, MinimumFrameRate, encoding, depth);
            RestorePacing();
            ApplyPacing();
            // Search again so the listener's tap feeds this buffer.
            listener = null;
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
            for (var i = finalizing.Count - 1; i >= 0; --i)
            {
                var (stopped, stoppedCapture) = finalizing[i];
                Drain(stopped);
                if (!stopped.Finished || !stopped.ReadbacksComplete) continue;
                if (stopped.Error != null) Fail(stopped.Error);
                stopped.Dispose(); stoppedCapture.Dispose();
                finalizing.RemoveAt(i);
            }
            if (quitPending && session == null && finalizing.Count == 0) { Application.Quit(); return; }
            if (!AlwaysRecording) captureFailed = false;
            if (session == null && AlwaysRecording && !captureFailed) StartBuffer();
            if (session == null) return;
            // Scene changes replace cameras/listeners; look for the new one at most once a second.
            if ((listener == null || !listener.isActiveAndEnabled) && Time.unscaledTime >= nextListenerSearch)
            {
                nextListenerSearch = Time.unscaledTime + 1;
#if UNITY_6000_4_OR_NEWER
                foreach (var candidate in FindObjectsByType<AudioListener>(FindObjectsInactive.Exclude))
#else
                foreach (var candidate in FindObjectsByType<AudioListener>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
#endif
                    if (candidate.isActiveAndEnabled) { AttachAudioListener(candidate); break; }
            }
            // Restart the rolling buffer at a resized screen's resolution once the size settles; the old buffer
            // finalizes in the background. A manual recording keeps its size until it ends.
            var screen = (Screen.width, Screen.height);
            if (screen != lastScreen) { lastScreen = screen; screenChangedAt = Time.realtimeSinceStartupAsDouble; }
            if (AlwaysRecording && screen != (Width, Height) && !session.ManualRecording && !session.Stopping &&
                Time.realtimeSinceStartupAsDouble - screenChangedAt >= .5)
            {
                session.Stop();
                finalizing.Add((session, capture));
                session = null; capture = null;
                StartBuffer();
                return;
            }
            if (!AlwaysRecording && !session.ManualRecording) session.Stop();
            var finished = session.Finished && session.ReadbacksComplete;
            Drain(session);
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
            if (quitPending && finalizing.Count == 0) Application.Quit();
        }

        void Drain(RecordingSession source)
        {
            while (source.Saved.TryDequeue(out var saved))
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
            var pointer = CursorPosition != null ? CursorPosition() : RecorderInput.PointerPosition();
            return pointer is { x: >= 0, y: >= 0 } p && p.x < Screen.width && p.y < Screen.height ? p : null;
        }

        static readonly ProfilerMarker IndicatorMarker = new("NativeRuntimeRecorder.Indicator");

        IEnumerator CaptureFrames()
        {
            while (true)
            {
                yield return EndOfFrame;
                var pointer = Pointer();
                if (session != null) capture.Capture(session, cursor: cursor, pointer: pointer);
                // A recording stopped before its first frame keeps capturing until it has one.
                foreach (var (stopped, stoppedCapture) in finalizing)
                    if (!stopped.CaptureEnded) stoppedCapture.Capture(stopped, cursor: cursor, pointer: pointer);
                using var scope = IndicatorMarker.Auto();
                Status.Update(session, Time.realtimeSinceStartupAsDouble);
                Indicator?.Present(Status);
            }
        }

        // Quitting waits for the background workers to finalize open files.
        bool WantsToQuit()
        {
            if (session == null && finalizing.Count == 0) return true;
            quitPending = true;
            session?.Stop();
            return false;
        }

        DepthFormat DepthFormat(int width, int height)
        {
            if (!(DepthResolutionScale >= .1f && DepthResolutionScale <= 1) || !(DepthNear > 0 && DepthFar > DepthNear * 1.01f))
                throw new ArgumentOutOfRangeException(nameof(DepthResolutionScale), "Use a depth resolution scale from 0.1 to 1 and 0 < DepthNear < DepthFar.");
            int depthWidth = Math.Max(16, Mathf.RoundToInt(width * DepthResolutionScale)), depthHeight = Math.Max(16, Mathf.RoundToInt(height * DepthResolutionScale));
            return new DepthFormat
            {
                Width = depthWidth, Height = depthHeight, Near = DepthNear, Far = DepthFar,
                Kbps = RecordingSession.Kbps(DepthBitsPerPixel, depthWidth, depthHeight, FrameRate),
            };
        }

        static readonly int CameraDepthTextureId = Shader.PropertyToID("_CameraDepthTexture");

        // Set by a render pipeline integration that converts depth inside the camera's own rendering (URP's, in
        // NativeRuntimeRecorder.URP): its pipeline's cameras then skip the end-of-camera conversion.
        internal static bool PipelineConvertsDepth;

        // Seconds the current recording has encoded (tests time their actions by the recording's own clock).
        internal double EncodedSeconds => session != null ? System.Threading.Interlocked.Read(ref session.EncodedMicroseconds) / 1e6 : 0;

        // The depth camera, on frames that will be captured (call once per render of a camera: it notes the depth camera rendered).
        internal bool WantsDepthFrom(Camera camera) =>
            session != null && capture != null && capture.HasDepth && camera.cameraType == CameraType.Game &&
            camera == (DepthCamera != null ? DepthCamera : Camera.main) && capture.WantsDepth(session);

        // For a pipeline integration: converts the depth texture with the camera's other rendering commands.
        internal void ConvertDepth(CommandBuffer commands, Camera camera, RenderTargetIdentifier depthTexture, bool array)
        {
            if (capture != null && capture.HasDepth) capture.RecordDepth(commands, camera, depthTexture, array, false, DepthRemap, DepthBlanked);
        }

        // Scriptable pipelines without their own integration (HDRP): each camera reports here after it renders, and the depth
        // camera, on frames that will be captured, converts the depth texture the pipeline left bound.
        void CameraRendered(ScriptableRenderContext context, Camera camera)
        {
            if (PipelineConvertsDepth || !WantsDepthFrom(camera)) return;
            var texture = Shader.GetGlobalTexture(CameraDepthTextureId);
            if (texture != null && texture.dimension != TextureDimension.Tex2D && texture.dimension != TextureDimension.Tex2DArray) texture = null;
            capture.ConvertDepth(camera, texture, false, DepthRemap, DepthBlanked, context);
        }

        CommandBuffer builtinDepth;
        Camera builtinDepthCamera;

        // The built-in pipeline: the depth camera's own command buffer, run after everything it renders, holds the conversion
        // on frames that will be captured and nothing on others. The camera makes its depth texture once asked to.
        void CameraPreCull(Camera camera)
        {
            if (!WantsDepthFrom(camera))
            {
                if (camera == builtinDepthCamera) builtinDepth.Clear();
                return;
            }
            if (builtinDepthCamera != camera)
            {
                DetachBuiltinDepth();
                builtinDepth ??= new CommandBuffer { name = "Record depth" };
                camera.AddCommandBuffer(CameraEvent.AfterEverything, builtinDepth);
                builtinDepthCamera = camera;
            }
            camera.depthTextureMode |= DepthTextureMode.Depth;
            builtinDepth.Clear();
            capture.RecordDepth(builtinDepth, camera, new RenderTargetIdentifier(BuiltinRenderTextureType.Depth), false, false, DepthRemap, DepthBlanked);
        }

        void DetachBuiltinDepth()
        {
            if (builtinDepthCamera != null) builtinDepthCamera.RemoveCommandBuffer(CameraEvent.AfterEverything, builtinDepth);
            builtinDepthCamera = null;
            builtinDepth?.Clear();
        }

        (int, int) lastScreen;
        double screenChangedAt;
        KeyValuePair<string, string>[] bufferTags;

        /// <summary>
        /// Makes changed <see cref="Tags"/> apply now: an idle rolling buffer restarts with them (its history is dropped). A manual
        /// recording in progress keeps the tags it started with.
        /// </summary>
        public void ApplyTags()
        {
            if (session == null || session.ManualRecording || session.Stopping || session.Finished || SameTags()) return;
            session.Stop();
            finalizing.Add((session, capture));
            session = null; capture = null;
        }

        bool SameTags()
        {
            if (bufferTags.Length != Tags.Count) return false;
            foreach (var tag in bufferTags)
                if (!Tags.TryGetValue(tag.Key, out var value) || value != tag.Value) return false;
            return true;
        }

        void ReleaseSession()
        {
            RestorePacing();
            DetachBuiltinDepth();
            Width = Height = VideoKbps = DepthWidth = DepthHeight = 0;
            if (audioTap != null) audioTap.Session = null;
            session.Dispose();
            session = null;
            capture.Dispose();
            capture = null;
        }

        void OnDestroy()
        {
            Application.wantsToQuit -= WantsToQuit;
            RenderPipelineManager.endCameraRendering -= CameraRendered;
            Camera.onPreCull -= CameraPreCull;
            DetachBuiltinDepth();
            builtinDepth?.Release(); builtinDepth = null;
            if (session != null) ReleaseSession();
            foreach (var (stopped, stoppedCapture) in finalizing) { stopped.Dispose(); stoppedCapture.Dispose(); }
            finalizing.Clear();
            cursor.Dispose();
            if (instance == this) instance = null;
        }
    }
}
