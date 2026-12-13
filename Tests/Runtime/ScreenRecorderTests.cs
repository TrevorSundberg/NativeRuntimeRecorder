using System.Collections;
using System.Collections.Generic;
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
        LogGuard log;

        [SetUp]
        public void SetUp() => log = new LogGuard();

        [TearDown]
        public void TearDown()
        {
            Object.Destroy(scene);
            if (ScreenRecorder.Existing != null) Object.Destroy(ScreenRecorder.Existing.gameObject);
            log.AssertClean();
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
            var screen = (Screen.width, Screen.height);
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            var path = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", $"screen-{System.Guid.NewGuid():N}.webm");
            Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
            Assert.That(recorder.IsRecording, Is.True);
            Assert.That((recorder.Width, recorder.Height), Is.EqualTo(screen), "Recordings are always at the screen's resolution.");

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
            using (var playback = new WebMPlayback(saved))
            {
                while (!playback.Ready && playback.Error == null && Time.realtimeSinceStartup - start < 50) yield return null;
                Assert.That(playback.Error, Is.Null);
                Assert.That((playback.Width, playback.Height), Is.EqualTo(screen), "The file has the screen's exact resolution.");
            }
            File.Delete(saved);
        }

        static void PlayTone(GameObject parent)
        {
            var speaker = new GameObject("Tone", typeof(AudioSource));
            speaker.transform.SetParent(parent.transform);
            var tone = new float[48000];
            for (var i = 0; i < tone.Length; ++i) tone[i] = Mathf.Sin(i * 2 * Mathf.PI * 440 / 48000) * .25f;
            var clip = AudioClip.Create("Tone", tone.Length, 1, 48000, false);
            clip.SetData(tone, 0);
            var source = speaker.GetComponent<AudioSource>();
            source.clip = clip;
            source.loop = true;
            source.Play();
        }

        static string TestPath(string name) => Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", $"{name}-{System.Guid.NewGuid():N}.webm");

        // Regression: the second recording of a session reattaches the audio tap, and starting it while
        // the first file is still finalizing succeeds.
        [UnityTest, Timeout(90000)]
        public IEnumerator BackToBackRecordingsBothKeepTheirAudio()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Recording fixture", typeof(Camera), typeof(AudioListener));
            PlayTone(scene);
            var recorder = ScreenRecorder.Instance;
            var saved = new List<string>();
            string failed = null;
            recorder.Saved += saved.Add;
            recorder.Failed += message => failed = message;
            var paths = new[] { TestPath("first"), TestPath("second") };
            var start = Time.realtimeSinceStartup;
            foreach (var path in paths)
            {
                Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
                var begin = Time.realtimeSinceStartup;
                while (Time.realtimeSinceStartup - begin < 1.5f) yield return null;
                recorder.StopRecording();
            }
            while (saved.Count < 2 && failed == null && Time.realtimeSinceStartup - start < 60) yield return null;
            Assert.That(failed, Is.Null);
            Assert.That(saved, Is.EquivalentTo(new[] { Path.GetFullPath(paths[0]), Path.GetFullPath(paths[1]) }));
            var y = new Texture2D(Screen.width, Screen.height, TextureFormat.R8, false, true);
            var u = new Texture2D((Screen.width + 1) / 2, (Screen.height + 1) / 2, TextureFormat.R8, false, true);
            var v = new Texture2D(u.width, u.height, TextureFormat.R8, false, true);
            try
            {
                foreach (var path in saved)
                {
                    using var playback = new WebMPlayback(path);
                    while (!playback.Ready && playback.Error == null && Time.realtimeSinceStartup - start < 80) yield return null;
                    Assert.That(playback.Error, Is.Null);
                    Assert.That(playback.HasAudio, Is.True);
                    playback.Seek(.75);
                    while (!playback.Upload(y, u, v) && Time.realtimeSinceStartup - start < 80) yield return null;
                    var audio = new float[9600];
                    for (var wait = Time.realtimeSinceStartup; Time.realtimeSinceStartup - wait < .2f;) { playback.Request(.75); yield return null; }
                    playback.ReadAudio(audio);
                    var peak = 0f;
                    foreach (var sample in audio) peak = Mathf.Max(peak, Mathf.Abs(sample));
                    Assert.That(peak, Is.GreaterThan(.05f), $"{Path.GetFileName(path)} is silent.");
                }
            }
            finally
            {
                Object.Destroy(y); Object.Destroy(u); Object.Destroy(v);
                foreach (var path in saved) File.Delete(path);
            }
        }

        [UnityTest, Timeout(60000)]
        public IEnumerator FramePacingAppliesWhileBufferingAndRestoresOnlyUnchangedValues()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Recording fixture", typeof(Camera), typeof(AudioListener));
            var original = (Application.targetFrameRate, QualitySettings.vSyncCount);
            var saved = new List<string>();
            try
            {
                Application.targetFrameRate = 50;
                QualitySettings.vSyncCount = 1;
                var recorder = ScreenRecorder.Instance;
                recorder.Saved += saved.Add;
                recorder.Apply(new RecorderOptions { TargetFrameRate = 40, DisableVSync = true });
                Assert.That((Application.targetFrameRate, QualitySettings.vSyncCount), Is.EqualTo((50, 1)), "Nothing changes until recording starts.");
                var start = Time.realtimeSinceStartup;

                Assert.That(recorder.StartRecordingTo(TestPath("pacing")), Is.True, recorder.LastError);
                Assert.That((Application.targetFrameRate, QualitySettings.vSyncCount), Is.EqualTo((40, 0)));
                yield return null;
                recorder.StopRecording();
                while (recorder.IsBusy && Time.realtimeSinceStartup - start < 30) yield return null;
                Assert.That((Application.targetFrameRate, QualitySettings.vSyncCount), Is.EqualTo((50, 1)));

                Assert.That(recorder.StartRecordingTo(TestPath("pacing")), Is.True, recorder.LastError);
                Application.targetFrameRate = 75;
                yield return null;
                recorder.StopRecording();
                while (recorder.IsBusy && Time.realtimeSinceStartup - start < 30) yield return null;
                Assert.That((Application.targetFrameRate, QualitySettings.vSyncCount), Is.EqualTo((75, 1)), "The game's own change wins.");
            }
            finally
            {
                (Application.targetFrameRate, QualitySettings.vSyncCount) = original;
                foreach (var path in saved) File.Delete(path);
            }
        }

        // Stopping before the first frame is encoded (a quick double press) still saves a playable file, with no warning.
        [UnityTest, Timeout(60000)]
        public IEnumerator RecordingStoppedImmediatelyIsStillPlayable()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Recording fixture", typeof(Camera), typeof(AudioListener));
            var recorder = ScreenRecorder.Instance;
            var saved = new List<string>();
            string failed = null;
            recorder.Saved += saved.Add;
            recorder.Failed += message => failed = message;
            var paths = new[] { TestPath("instant"), TestPath("again") };
            foreach (var path in paths)
            {
                Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
                recorder.StopRecording();
                Assert.That(recorder.IsRecording, Is.False);
            }
            var start = Time.realtimeSinceStartup;
            while (recorder.IsBusy && Time.realtimeSinceStartup - start < 30) yield return null;
            Assert.That(failed, Is.Null);
            Assert.That(saved, Is.EquivalentTo(new[] { Path.GetFullPath(paths[0]), Path.GetFullPath(paths[1]) }));
            foreach (var path in saved)
            {
                using (var playback = new WebMPlayback(path))
                {
                    while (!playback.Ready && playback.Error == null && Time.realtimeSinceStartup - start < 40) yield return null;
                    Assert.That(playback.Error, Is.Null);
                    Assert.That(playback.Ready, Is.True);
                    Assert.That(playback.HasAudio, Is.True);
                }
                File.Delete(path);
            }
        }

        [UnityTest, Timeout(60000)]
        public IEnumerator AlwaysRecordingSavesRecentHistoryWithoutStopping()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Recording fixture", typeof(Camera), typeof(AudioListener));
            var recorder = ScreenRecorder.Instance;
            recorder.AlwaysRecording = true;
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            var start = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - start < 1.5f) yield return null;
            Assert.That(recorder.IsBuffering, Is.True);
            Assert.That(recorder.IsRecording, Is.False);
            // Tags set after the buffer started (an uploader configured late) must still reach saved recordings.
            recorder.Tags["RECORDING_APP"] = "late-app";
            recorder.ApplyTags();
            start = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - start < 1.5f) yield return null;
            Assert.That(recorder.IsBuffering, Is.True);
            var path = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", $"recent-{System.Guid.NewGuid():N}.webm");
            Assert.That(recorder.SaveRecentTo(path), Is.True);
            while (saved == null && failed == null && Time.realtimeSinceStartup - start < 30) yield return null;
            Assert.That(failed, Is.Null);
            Assert.That(new FileInfo(saved).Length, Is.GreaterThan(1000));
            Assert.That(RecordingTags.Read(saved), Does.Contain(new KeyValuePair<string, string>("RECORDING_APP", "late-app")));
            Assert.That(recorder.IsBuffering, Is.True, "Saving recent history keeps the buffer running.");
            recorder.AlwaysRecording = false;
            while (recorder.IsBusy && Time.realtimeSinceStartup - start < 30) yield return null;
            Assert.That(recorder.IsBusy, Is.False);
            Assert.That(recorder.LastError, Is.Null);
            File.Delete(saved);
        }
    }
}
