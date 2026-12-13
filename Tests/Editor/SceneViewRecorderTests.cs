using System;
using System.Collections;
using System.IO;
using NativeRuntimeRecorder.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace NativeRuntimeRecorder.Tests
{
    // Records a real Scene view, so it covers whichever render pipeline the project uses.
    public sealed class SceneViewRecorderTests
    {
        LogGuard log;

        [SetUp]
        public void SetUp() => log = new LogGuard();

        [TearDown]
        public void TearDown() => log.AssertClean();

        [UnityTest, Timeout(60000)]
        public IEnumerator RecordsTheSceneViewWithTheActivePipeline()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            if (Application.isBatchMode) Assert.Ignore("Scene views do not render in batch mode.");
            var view = SceneView.lastActiveSceneView != null ? SceneView.lastActiveSceneView : EditorWindow.GetWindow<SceneView>();
            view.Focus();
            var path = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", $"scene-{Guid.NewGuid():N}.webm");
            Assert.That(SceneViewRecorder.Start(view, path), Is.True, SceneViewRecorder.LastError);
            var size = (view.camera.pixelWidth, view.camera.pixelHeight);
            Assert.That((SceneViewRecorder.Width, SceneViewRecorder.Height), Is.EqualTo(size), "Recordings are always at the view's resolution.");
            var start = EditorApplication.timeSinceStartup;
            while (EditorApplication.timeSinceStartup - start < 2)
            {
                view.Repaint();
                yield return null;
            }
            SceneViewRecorder.Toggle(view);
            Assert.That(SceneViewRecorder.IsRecording, Is.False);
            while (!File.Exists(path) && SceneViewRecorder.LastError == null && EditorApplication.timeSinceStartup - start < 30) yield return null;
            Assert.That(SceneViewRecorder.LastError, Is.Null);
            Assert.That(File.Exists(path), Is.True);
            Assert.That(SceneViewRecorder.EncodedFrames, Is.GreaterThan(20), "About 30 fps for two seconds.");
            using (var playback = new WebMPlayback(path))
            {
                while (!playback.Ready && playback.Error == null && EditorApplication.timeSinceStartup - start < 50) yield return null;
                Assert.That(playback.Error, Is.Null);
                Assert.That((playback.Width, playback.Height), Is.EqualTo(size), "The file has the view's exact resolution.");
            }
            File.Delete(path);
        }
    }
}
