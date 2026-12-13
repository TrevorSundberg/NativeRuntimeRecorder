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
        [UnityTest, Timeout(60000)]
        public IEnumerator RecordsTheSceneViewWithTheActivePipeline()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            if (Application.isBatchMode) Assert.Ignore("Scene views do not render in batch mode.");
            var view = SceneView.lastActiveSceneView != null ? SceneView.lastActiveSceneView : EditorWindow.GetWindow<SceneView>();
            view.Focus();
            var path = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", $"scene-{Guid.NewGuid():N}.webm");
            Assert.That(SceneViewRecorder.Start(view, path), Is.True, SceneViewRecorder.LastError);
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
            File.Delete(path);
        }
    }
}
