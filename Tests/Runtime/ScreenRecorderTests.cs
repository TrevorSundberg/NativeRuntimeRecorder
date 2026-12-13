using System.Collections;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace NativeRuntimeRecorder.Tests
{
    // End-to-end: render, GPU conversion, async readback, background encoding and the saved WebM.
    public sealed class ScreenRecorderTests
    {
        GameObject scene;

        [TearDown]
        public void TearDown()
        {
            Object.Destroy(scene);
            if (ScreenRecorder.Existing != null) Object.Destroy(ScreenRecorder.Existing.gameObject);
        }

        [UnityTest, Timeout(60000)]
        public IEnumerator RecordsScreenAndAudioWithoutBlockingTheMainThread()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Recording fixture", typeof(Camera), typeof(AudioListener));
            var camera = scene.GetComponent<Camera>();
            var speaker = new GameObject("Tone", typeof(AudioSource));
            speaker.transform.SetParent(scene.transform);
            camera.clearFlags = CameraClearFlags.SolidColor;
            var tone = new float[48000];
            for (var i = 0; i < tone.Length; ++i) tone[i] = Mathf.Sin(i * 2 * Mathf.PI * 440 / 48000) * .25f;
            var clip = AudioClip.Create("Tone", tone.Length, 1, 48000, false);
            clip.SetData(tone, 0);
            var source = speaker.GetComponent<AudioSource>();
            source.clip = clip;
            source.loop = true;
            source.Play();

            var recorder = ScreenRecorder.Instance;
            recorder.Width = 640;
            recorder.Height = 360;
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            var path = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", $"screen-{System.Guid.NewGuid():N}.webm");
            Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
            Assert.That(recorder.IsRecording, Is.True);

            var start = Time.realtimeSinceStartup;
            var frames = 0;
            while (Time.realtimeSinceStartup - start < 2)
            {
                camera.backgroundColor = Color.HSVToRGB(frames++ % 60 / 60f, 1, 1);
                yield return null;
            }
            Assert.That(recorder.Status.State, Is.EqualTo(RecordingStatus.Kind.Recording));
            Assert.That(recorder.Status.Seconds, Is.GreaterThanOrEqualTo(1));
            recorder.StopRecording();
            Assert.That(recorder.IsRecording, Is.False);
            while (saved == null && failed == null && Time.realtimeSinceStartup - start < 30) yield return null;

            Assert.That(failed, Is.Null);
            Assert.That(saved, Is.EqualTo(Path.GetFullPath(path)));
            Assert.That(recorder.EncodedFrames, Is.GreaterThan(30), "About 30 fps for two seconds.");
            Assert.That(recorder.ReadbackErrors, Is.Zero);
            Assert.That(frames, Is.GreaterThan(30), "Encoding must not stall the main thread.");
            var text = Encoding.ASCII.GetString(File.ReadAllBytes(saved));
            Assert.That(text, Does.Contain("V_VP9").And.Contain("A_OPUS"));
            Assert.That(recorder.Status.State, Is.EqualTo(RecordingStatus.Kind.Saved));
            File.Delete(saved);
        }

        [UnityTest, Timeout(60000)]
        public IEnumerator AlwaysRecordingSavesRecentHistoryWithoutStopping()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Recording fixture", typeof(Camera), typeof(AudioListener));
            var recorder = ScreenRecorder.Instance;
            recorder.Width = 320;
            recorder.Height = 180;
            recorder.AlwaysRecording = true;
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            var start = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - start < 1.5f) yield return null;
            Assert.That(recorder.IsBuffering, Is.True);
            Assert.That(recorder.IsRecording, Is.False);
            var path = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", $"recent-{System.Guid.NewGuid():N}.webm");
            Assert.That(recorder.SaveRecentTo(path), Is.True);
            while (saved == null && failed == null && Time.realtimeSinceStartup - start < 30) yield return null;
            Assert.That(failed, Is.Null);
            Assert.That(new FileInfo(saved).Length, Is.GreaterThan(1000));
            Assert.That(recorder.IsBuffering, Is.True, "Saving recent history keeps the buffer running.");
            recorder.AlwaysRecording = false;
            while (recorder.IsBusy && Time.realtimeSinceStartup - start < 30) yield return null;
            Assert.That(recorder.IsBusy, Is.False);
            Assert.That(recorder.LastError, Is.Null);
            File.Delete(saved);
        }
    }
}
