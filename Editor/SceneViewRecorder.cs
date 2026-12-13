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
        /// <summary>The Scene view being recorded, or the last one recorded.</summary>
        public static SceneView View => view;
        /// <summary>Shows the recording state over the Scene view; replace it to use your own UI, or set null to hide it.</summary>
        public static IRecordingIndicator Indicator { get; set; } = new SceneViewIndicator();
        /// <summary>Keeps a rolling two-minute Scene view history while in Edit Mode (saved per user).</summary>
        public static bool AlwaysRecording
        {
            get => EditorPrefs.GetBool(AlwaysRecordingKey, false);
            set => EditorPrefs.SetBool(AlwaysRecordingKey, value);
        }

        static SceneViewRecorder()
        {
            EditorApplication.update += Update;
            SceneView.duringSceneGui += SceneGui;
            RenderPipelineManager.endCameraRendering += CameraRendered;
            AssemblyReloadEvents.beforeAssemblyReload += Cleanup;
            EditorApplication.quitting += Cleanup;
            EditorApplication.playModeStateChanged += PlayModeChanged;
        }

        [Shortcut("Native Runtime Recorder/Record Scene View", typeof(SceneView), KeyCode.F9)]
        static void ToggleShortcut(ShortcutArguments arguments) => Toggle(arguments.context as SceneView);

        [Shortcut("Native Runtime Recorder/Save Recent Scene View", typeof(SceneView), KeyCode.F10)]
        static void SaveShortcut() => SaveRecent();

        public static bool SaveRecent() => session != null && session.SaveRecent(Path.Combine(ScreenRecorder.DefaultOutputDirectory(), $"{Application.productName}-Editor-Recent-{DateTime.Now:yyyyMMdd-HHmmss-fff}.webm"));

        public static void Toggle(SceneView target)
        {
            if (IsRecording) { session.EndRecording(); if (!AlwaysRecording) session.Stop(); return; }
            if (target == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
            Start(target, Path.Combine(ScreenRecorder.DefaultOutputDirectory(), $"{Application.productName}-Editor-{DateTime.Now:yyyyMMdd-HHmmss-fff}.webm"));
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
            LastError = null;
            EncodedFrames = 0;
            capture = new RecordingCapture(1920, 1080, 30);
            cursor = new RecordingCursor();
            var scratch = Path.Combine(Application.temporaryCachePath, "NativeRuntimeRecorder");
            session = new RecordingSession(Path.Combine(scratch, $"editor-buffer-{Guid.NewGuid():N}"), scratch, 1920, 1080, 30, RecordingSession.DefaultVideoKbps,
                Mathf.Clamp(SystemInfo.processorCount / 4, 1, 8), AudioSettings.outputSampleRate, AudioSettings.dspTime, true);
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
                RecordingCursor.IsVisible && EditorWindow.mouseOverWindow == view ? pointer : null);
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

        static void Release()
        {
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
