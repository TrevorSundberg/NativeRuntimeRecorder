using System;
using System.IO;
using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace NativeRuntimeRecorder.Editor
{
    /// <summary>
    /// Records a Scene view in Edit Mode with the same GPU conversion and native encoder as the runtime.
    /// F9 over a Scene view toggles recording; F10 saves the recent history when <see cref="AlwaysRecording"/> is on.
    /// Captures at the end of the Scene camera's render (URP/HDRP), before editor handles and toolbars.
    /// </summary>
    [InitializeOnLoad]
    public static class SceneViewRecorder
    {
        const string AlwaysRecordingKey = "NativeRuntimeRecorder.SceneViewAlwaysRecording";
        const string OptionsKey = "NativeRuntimeRecorder.SceneViewOptions";
        const string AlwaysRefreshKey = "NativeRuntimeRecorder.SceneViewAlwaysRefresh";
        static RecorderOptions options;
        static SceneView refreshedView;
        static RecordingSession session;
        static RecordingCapture capture;
        static RecordingCursor cursor;
        static readonly RecordingStatus Status = new();
        static SceneView view;
        static Vector2? pointer;
        static double nextRepaint;
        static bool captureFailed;
        public static bool IsRecording => session != null && session.ManualRecording;
        public static bool IsBusy => session != null;
        public static string LastPath { get; private set; }
        public static string LastError { get; private set; }
        public static int EncodedFrames { get; private set; }
        /// <summary>The current recording's resolution: always the Scene view's own pixel size when the buffer started.</summary>
        public static int Width { get; private set; }
        public static int Height { get; private set; }
        static (int, int) lastViewSize;
        static double viewResizedAt;
        /// <summary>The Scene view being recorded, or the last one recorded.</summary>
        public static SceneView View => view;
        /// <summary>Shows the recording state over the Scene view; replace it to use your own UI, or set null to hide it.</summary>
        public static IRecordingIndicator Indicator { get; set; } = new SceneViewIndicator();
        /// <summary>
        /// Scene view recording options, saved per user. Frame pacing options do not apply in Edit Mode.
        /// Call <see cref="SaveOptions"/> after changing them; encoder settings apply when the next buffer starts.
        /// </summary>
        public static RecorderOptions Options
        {
            get
            {
                if (options != null) return options;
                options = new RecorderOptions { AlwaysRecording = EditorPrefs.GetBool(AlwaysRecordingKey, false) };
                var json = EditorPrefs.GetString(OptionsKey, "");
                if (json.Length > 0) JsonUtility.FromJsonOverwrite(json, options);
                return options;
            }
        }
        public static void SaveOptions() => EditorPrefs.SetString(OptionsKey, JsonUtility.ToJson(Options));
        /// <summary>Keeps a rolling history of the Scene view while in Edit Mode (saved per user).</summary>
        public static bool AlwaysRecording
        {
            get => Options.AlwaysRecording;
            set { Options.AlwaysRecording = value; SaveOptions(); }
        }
        /// <summary>Turns on the Scene view's Always Refresh while recording, so animated materials and effects move (saved per user).</summary>
        public static bool AlwaysRefresh
        {
            get => EditorPrefs.GetBool(AlwaysRefreshKey, true);
            set => EditorPrefs.SetBool(AlwaysRefreshKey, value);
        }
        /// <summary>Where Scene view recordings are saved: the options folder, or the same default folder as the game.</summary>
        public static string OutputDirectory => string.IsNullOrWhiteSpace(Options.OutputDirectory) ? ScreenRecorder.DefaultOutputDirectory() : Options.OutputDirectory;
        static string FilePrefix => string.IsNullOrWhiteSpace(Options.FilePrefix) ? Application.productName : Options.FilePrefix;

        static SceneViewRecorder()
        {
            EditorApplication.update += Update;
            SceneView.duringSceneGui += SceneGui;
            RenderPipelineManager.endCameraRendering += CameraRendered;
            // The built-in pipeline raises Camera.onPostRender instead; scriptable pipelines never do.
            Camera.onPostRender += camera => CameraRendered(default, camera);
            AssemblyReloadEvents.beforeAssemblyReload += Cleanup;
            EditorApplication.quitting += Cleanup;
            EditorApplication.playModeStateChanged += PlayModeChanged;
        }

        [Shortcut("Native Runtime Recorder/Record Scene View", typeof(SceneView), KeyCode.F9)]
        static void ToggleShortcut(ShortcutArguments arguments) => Toggle(arguments.context as SceneView);

        [Shortcut("Native Runtime Recorder/Save Recent Scene View", typeof(SceneView), KeyCode.F10)]
        static void SaveShortcut() => SaveRecent();

        public static bool SaveRecent() => session != null && session.SaveRecent(Path.Combine(OutputDirectory, $"{FilePrefix}-Editor-Recent-{DateTime.Now:yyyyMMdd-HHmmss-fff}.webm"));

        public static void Toggle(SceneView target)
        {
            if (IsRecording) { session.EndRecording(); if (!AlwaysRecording) session.Stop(); return; }
            if (target == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
            Start(target, Path.Combine(OutputDirectory, $"{FilePrefix}-Editor-{DateTime.Now:yyyyMMdd-HHmmss-fff}.webm"));
        }

        public static bool Start(SceneView target, string path)
        {
            if (IsRecording || EditorApplication.isPlayingOrWillChangePlaymode) return false;
            if (session == null && !StartBuffer(target)) return false;
            LastPath = Path.GetFullPath(path);
            Status.Begin();
            return session.BeginRecording(LastPath) != null;
        }

        static bool StartBuffer(SceneView target)
        {
            view = target;
            pointer = null;
            if (!RecordingCapture.IsSupported(out var error))
            {
                LastError = error;
                captureFailed = true;
                Status.ShowError(EditorApplication.timeSinceStartup);
                Debug.LogWarning($"Recording unavailable: {LastError}");
                return false;
            }
            // Always record at the Scene view's own resolution.
            lastViewSize = (view.camera.pixelWidth, view.camera.pixelHeight);
            if (!RecordingCapture.IsRecordableSize(view.camera.pixelWidth, view.camera.pixelHeight, out error)) { LastError = error; return false; }
            LastError = null;
            EncodedFrames = 0;
            var o = Options;
            var threads = o.EncoderThreads > 0 ? o.EncoderThreads : RecorderOptions.DefaultThreads;
            Width = view.camera.pixelWidth; Height = view.camera.pixelHeight;
            var kbps = RecordingSession.Kbps(o.VideoBitsPerPixel, Width, Height, o.FrameRate);
            RecordingCapture.ValidateSettings(Width, Height, o.FrameRate, kbps, threads, o.MinimumFrameRate);
            var encoding = o.Encoding;
            encoding.Validate();
            capture = new RecordingCapture(Width, Height, o.FrameRate);
            cursor = new RecordingCursor { Size = o.CursorSize };
            var scratch = Path.Combine(Application.temporaryCachePath, "NativeRuntimeRecorder");
            session = new RecordingSession(Path.Combine(scratch, $"editor-buffer-{Guid.NewGuid():N}"), scratch, Width, Height, o.FrameRate, kbps,
                threads, AudioSettings.outputSampleRate, AudioSettings.dspTime, true, o.RecentSeconds, null, o.MinimumFrameRate, encoding);
            if (AlwaysRefresh && !view.sceneViewState.alwaysRefresh)
            {
                view.sceneViewState.alwaysRefresh = true;
                refreshedView = view;
            }
            view.Repaint();
            return true;
        }

        static void SceneGui(SceneView scene)
        {
            if (scene != view || session == null) return;
            var position = Event.current.mousePosition * EditorGUIUtility.pixelsPerPoint;
            var camera = scene.camera;
            // Scene navigation uses mouse jumping instead of the runtime cursor lock.
            pointer = RecordingCursor.IsVisible && !(Tools.viewToolActive && GUIUtility.hotControl != 0)
                && EditorWindow.mouseOverWindow == scene
                && position.x >= 0 && position.y >= 0 && position.x < camera.pixelWidth && position.y < camera.pixelHeight
                ? new Vector2(position.x, camera.pixelHeight - position.y) : null;
        }

        static void CameraRendered(ScriptableRenderContext context, Camera camera)
        {
            if (session == null || view == null || camera != view.camera) return;
            // The pipeline has submitted the completed camera here. SceneView later clears this texture
            // to draw editor handles, so duringSceneGui is too late to capture the scene itself.
            capture.Capture(session, camera.targetTexture, cursor,
                Options.RecordCursor && RecordingCursor.IsVisible && EditorWindow.mouseOverWindow == view ? pointer : null);
        }

        static void Update()
        {
            var alwaysRecording = AlwaysRecording;
            if (!alwaysRecording) captureFailed = false;
            if (session == null && alwaysRecording && !captureFailed && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling && SceneView.lastActiveSceneView != null)
                StartBuffer(SceneView.lastActiveSceneView);
            if (session != null)
            {
                if (view == null || !alwaysRecording && !session.ManualRecording) session.Stop();
                else if (!session.ManualRecording && !session.Stopping)
                {
                    // Restart the rolling buffer at a resized view's resolution once the size settles.
                    var size = (view.camera.pixelWidth, view.camera.pixelHeight);
                    if (size != lastViewSize) { lastViewSize = size; viewResizedAt = EditorApplication.timeSinceStartup; }
                    if (size != (Width, Height) && EditorApplication.timeSinceStartup - viewResizedAt >= .5) session.Stop();
                }
                var finished = session.Finished && session.ReadbacksComplete;
                while (session.Saved.TryDequeue(out var saved))
                {
                    LastPath = saved.Path; LastError = saved.Error;
                    if (saved.Error == null)
                    {
                        Status.ShowSaved(saved.Path, EditorApplication.timeSinceStartup);
                        Debug.Log($"Recording saved: {saved.Path}");
                    }
                    else
                    {
                        Status.ShowError(EditorApplication.timeSinceStartup);
                        Debug.LogWarning($"Recording failed: {saved.Error}");
                    }
                }
                EncodedFrames = session.EncodedFrames;
                Status.Update(session, EditorApplication.timeSinceStartup);
                if (finished)
                {
                    if (session.Error != null) { LastError = session.Error; captureFailed = true; Debug.LogWarning($"Recording failed: {LastError}"); }
                    Release();
                }
                else if (view != null && EditorApplication.timeSinceStartup >= nextRepaint)
                {
                    nextRepaint = EditorApplication.timeSinceStartup + 1.0 / 30;
                    view.Repaint();
                }
            }
            else Status.Update(null, EditorApplication.timeSinceStartup);

            Indicator?.Present(Status);
        }

        static void PlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.ExitingPlayMode) Cleanup();
        }

        static void RestoreRefresh()
        {
            if (refreshedView != null) refreshedView.sceneViewState.alwaysRefresh = false;
            refreshedView = null;
        }

        static void Release()
        {
            RestoreRefresh();
            session.Dispose();
            session = null;
            capture.Dispose();
            capture = null;
            cursor.Dispose();
            cursor = null;
        }

        static void Cleanup()
        {
            if (session != null)
            {
                RestoreRefresh();
                session.Stop();
                // Domain teardown must drain before its callbacks and native buffers disappear.
                session.Dispose();
                LastError = session.Error;
                EncodedFrames = session.EncodedFrames;
                while (session.Saved.TryDequeue(out var saved))
                    if (saved.Error == null) Debug.Log($"Recording saved: {saved.Path}");
                session = null;
                capture.Dispose(); capture = null;
                cursor.Dispose(); cursor = null;
                if (LastError != null) Debug.LogWarning($"Recording failed: {LastError}");
            }
        }
    }
}
