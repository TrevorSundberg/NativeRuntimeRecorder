using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        System.Action slowFrames;

        [SetUp]
        public void SetUp() => log = new LogGuard();

        [TearDown]
        public void TearDown()
        {
            slowFrames?.Invoke(); slowFrames = null;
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

        // Depth of the camera's own view in every pipeline: a wall across the top half 4.5 m away, nothing below. Blanking
        // part way through records no depth without interrupting the recording. Slow frames (10 ms between the camera and
        // the frame's capture) still record the depth of every captured frame.
        [UnityTest, Timeout(90000)]
        public IEnumerator DepthVideoRecordsTheCameraDepthUprightAndBlanksOnRequest()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Depth fixture", typeof(Camera), typeof(AudioListener));
            var camera = scene.GetComponent<Camera>();
            camera.tag = "MainCamera";
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.fieldOfView = 60;
            camera.nearClipPlane = .3f; camera.farClipPlane = 1000;
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.transform.SetParent(scene.transform);
            wall.transform.position = new Vector3(0, 1.5f, 5);
            wall.transform.localScale = new Vector3(40, 3, 1);
            var recorder = ScreenRecorder.Instance;
            recorder.RecordDepth = true;
            recorder.DepthCamera = camera;
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            void Slow(Camera rendered) { if (rendered == camera) System.Threading.Thread.Sleep(10); }
            void SlowPipeline(UnityEngine.Rendering.ScriptableRenderContext context, Camera rendered) => Slow(rendered);
            Camera.onPostRender += Slow;
            UnityEngine.Rendering.RenderPipelineManager.endCameraRendering += SlowPipeline;
            slowFrames = () => { Camera.onPostRender -= Slow; UnityEngine.Rendering.RenderPipelineManager.endCameraRendering -= SlowPipeline; };
            var path = TestPath("depth");
            Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
            Assert.That((recorder.DepthWidth, recorder.DepthHeight), Is.EqualTo((Mathf.RoundToInt(Screen.width * .5f), Mathf.RoundToInt(Screen.height * .5f))));
            // Blank once a second is encoded, and record a second more: the recording's own clock, however slowly it started.
            var start = Time.realtimeSinceStartup;
            while (recorder.EncodedSeconds < 1 && Time.realtimeSinceStartup - start < 20) yield return null;
            recorder.DepthBlanked = true;
            while (recorder.EncodedSeconds < 2 && Time.realtimeSinceStartup - start < 30) yield return null;
            recorder.StopRecording();
            slowFrames(); slowFrames = null;
            while (saved == null && failed == null && Time.realtimeSinceStartup - start < 40) yield return null;
            Assert.That(failed, Is.Null);
            Assert.That(recorder.ReadbackErrors, Is.Zero);
            var depthPath = DepthVideo.Find(saved);
            Assert.That(depthPath, Is.Not.Null);
            Assert.That(RecordingTags.Read(depthPath), Does.Contain(new KeyValuePair<string, string>(DepthVideo.NearTag, "0.5")));

            using (var playback = new WebMPlayback(saved, depthPath))
            {
                while (!playback.Ready && playback.Error == null && Time.realtimeSinceStartup - start < 60) yield return null;
                Assert.That(playback.Error, Is.Null);
                Assert.That(playback.DepthError, Is.Null);
                Assert.That(playback.HasDepth, Is.True);
                int width = playback.DepthWidth, height = playback.DepthHeight;
                var y = new Texture2D(playback.Width, playback.Height, TextureFormat.R8, false, true);
                var u = new Texture2D((playback.Width + 1) / 2, (playback.Height + 1) / 2, TextureFormat.R8, false, true);
                var v = new Texture2D(u.width, u.height, TextureFormat.R8, false, true);
                var d = new Texture2D(width, height, TextureFormat.R8, false, true);
                try
                {
                    // Rows are top-down. Eye depth 4.5 m: 32 + 203 * log(1000 / 4.5) / log(1000 / 0.5).
                    var expected = 32 + 203 * Mathf.Log(1000 / 4.5f) / Mathf.Log(2000);
                    // From the first frame, every 0.1 s: the wall's depth from the start until blanking began (where on the recording's clock depends on
                    // how quickly the session started), not one frame without it before then, and no depth from then on.
                    var samples = new List<(double time, int wall)>();
                    for (var time = 0.0; time < playback.Duration - .05; time += .1)
                    {
                        playback.Seek(time);
                        var sampled = Time.realtimeSinceStartup;
                        while (!playback.Upload(y, u, v, d) && Time.realtimeSinceStartup - sampled < 5) yield return null;
                        samples.Add((time, d.GetPixelData<byte>(0)[height / 4 * width + width / 2]));
                    }
                    var trace = string.Join(" ", samples.Select(s => $"{s.time:0.0}={s.wall}"));
                    var blanked = samples.FindIndex(s => s.wall < 24);
                    Assert.That(blanked, Is.GreaterThanOrEqualTo(5), "Half a second of depth before blanking: " + trace);
                    Assert.That(samples.Take(blanked).All(s => Mathf.Abs(s.wall - expected) <= 5), Is.True, "Depth in every frame until blanking: " + trace);
                    Assert.That(samples.Skip(blanked).All(s => s.wall < 24), Is.True, "No depth once blanked: " + trace);

                    playback.Seek(samples[blanked / 2].time);
                    var waited = Time.realtimeSinceStartup;
                    while (!playback.Upload(y, u, v, d) && Time.realtimeSinceStartup - waited < 5) yield return null;
                    var depth = d.GetPixelData<byte>(0);
                    Assert.That(depth[height / 4 * width + width / 2], Is.EqualTo(expected).Within(5), "The wall, in the top half.");
                    Assert.That(depth[height * 3 / 4 * width + width / 2], Is.EqualTo(DepthVideo.FarLuma).Within(4), "Nothing below: as far as recorded.");
                    Assert.That(depth[height / 4 * width + width / 8], Is.EqualTo(32 + 203 * Mathf.Log(1000 / 4.5f) / Mathf.Log(2000)).Within(5),
                        "Eye depth, not distance: the same across the wall.");

                    playback.Seek(samples[^1].time);
                    waited = Time.realtimeSinceStartup;
                    while (!playback.Upload(y, u, v, d) && Time.realtimeSinceStartup - waited < 5) yield return null;
                    depth = d.GetPixelData<byte>(0);
                    Assert.That(depth[height / 4 * width + width / 2], Is.EqualTo(DepthVideo.NoDepthLuma).Within(4), "Blanked frames have no depth.");
                    Assert.That(depth[height * 3 / 4 * width + width / 2], Is.EqualTo(DepthVideo.NoDepthLuma).Within(4));
                }
                finally { Object.Destroy(y); Object.Destroy(u); Object.Destroy(v); Object.Destroy(d); }
            }
            File.Delete(saved);
            File.Delete(depthPath);
        }

        // A screen resized during a manual recording is fitted into the recording's size, letterboxed (see Capture), and its
        // depth follows the same fit: here the screen becomes twice as tall, so its picture fills the middle half of the width.
        [UnityTest, Timeout(90000)]
        public IEnumerator DepthFollowsTheColorWhenTheScreenIsResizedDuringARecording()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Depth fixture", typeof(Camera), typeof(AudioListener));
            var camera = scene.GetComponent<Camera>();
            camera.tag = "MainCamera";
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.fieldOfView = 60;
            camera.nearClipPlane = .3f; camera.farClipPlane = 1000;
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.transform.SetParent(scene.transform);
            wall.transform.position = new Vector3(0, 0, 5);
            wall.transform.localScale = new Vector3(400, 400, 1);
            var recorder = ScreenRecorder.Instance;
            recorder.RecordDepth = true;
            recorder.DepthCamera = camera;
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            var path = TestPath("depth-resized");
            var start = Time.realtimeSinceStartup;
            double resizedAt = -1;
            try
            {
                Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
                while (recorder.EncodedSeconds < .6 && Time.realtimeSinceStartup - start < 20) yield return null;
                resizedAt = recorder.EncodedSeconds;
                RecordingCapture.DepthScreenSize = () => new Vector2Int(Screen.width, Screen.height * 2);
                while (recorder.EncodedSeconds < resizedAt + .6 && Time.realtimeSinceStartup - start < 30) yield return null;
                recorder.StopRecording();
            }
            finally { RecordingCapture.DepthScreenSize = null; }
            while (saved == null && failed == null && Time.realtimeSinceStartup - start < 40) yield return null;
            Assert.That(failed, Is.Null);
            var depthPath = DepthVideo.Find(saved);
            using (var playback = new WebMPlayback(saved, depthPath))
            {
                while (!playback.Ready && playback.Error == null && Time.realtimeSinceStartup - start < 60) yield return null;
                Assert.That(playback.DepthError, Is.Null);
                int width = playback.DepthWidth, height = playback.DepthHeight;
                var y = new Texture2D(playback.Width, playback.Height, TextureFormat.R8, false, true);
                var u = new Texture2D((playback.Width + 1) / 2, (playback.Height + 1) / 2, TextureFormat.R8, false, true);
                var v = new Texture2D(u.width, u.height, TextureFormat.R8, false, true);
                var d = new Texture2D(width, height, TextureFormat.R8, false, true);
                try
                {
                    var expected = 32 + 203 * Mathf.Log(1000 / 4.5f) / Mathf.Log(2000);
                    // Rows are top-down; the middle row, a column in the outer quarter and one in the middle half.
                    (int outer, int middle) Sample(double time)
                    {
                        playback.Seek(time);
                        var waited = Time.realtimeSinceStartup;
                        while (!playback.Upload(y, u, v, d) && Time.realtimeSinceStartup - waited < 5) { }
                        var plane = d.GetPixelData<byte>(0);
                        return (plane[height / 2 * width + width / 8], plane[height / 2 * width + width * 3 / 8]);
                    }
                    var before = Sample(.2);
                    Assert.That(before.outer, Is.EqualTo(expected).Within(5), "Before the resize, depth across the whole width.");
                    Assert.That(before.middle, Is.EqualTo(expected).Within(5));
                    var after = Sample(playback.Duration - .1);
                    Assert.That(after.outer, Is.EqualTo(DepthVideo.NoDepthLuma).Within(4), "After it, none in the letterbox beside the picture.");
                    Assert.That(after.middle, Is.EqualTo(expected).Within(5), "And the wall's depth in the picture.");
                }
                finally { Object.Destroy(y); Object.Destroy(u); Object.Destroy(v); Object.Destroy(d); }
            }
            File.Delete(saved);
            File.Delete(depthPath);
        }

        // GPU cost of the player's 3D view at 1080p, against a plain copy (what it draws straight on): written to the test log.
        [Test]
        public void DepthViewCostAt1080p()
        {
            const int width = 1920, height = 1080, repeats = 60;
            var settings = new DepthViewSettings();
            var color = new RenderTexture(width, height, 0);
            var output = new RenderTexture(width, height, 0);
            var depth = new Texture2D(width / 2, height / 2, TextureFormat.R8, false, true);
            var view = new DepthView(width, height);
            var active = RenderTexture.active;
            try
            {
                Assert.That(view.Supported, Is.True, "This GPU draws the 3D view.");
                // Slopes broken by edges every few dozen pixels: the analysis finds plenty of both.
                var levels = new byte[depth.width * depth.height];
                for (var i = 0; i < levels.Length; ++i) levels[i] = (byte)(32 + (i % depth.width * 7 + i / depth.width * 3) % 200);
                depth.SetPixelData(levels, 0); depth.Apply();
                Graphics.Blit(Texture2D.grayTexture, color);
                var tilt = new Vector2(1, .5f);
                double Milliseconds(System.Action draw)
                {
                    for (var round = 0; round < 2; ++round) // The first round warms up.
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        for (var i = 0; i < repeats; ++i) draw();
                        UnityEngine.Rendering.AsyncGPUReadback.Request(output, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
                        if (round == 1) return watch.Elapsed.TotalMilliseconds / repeats;
                    }
                    return 0;
                }
                var copy = Milliseconds(() => Graphics.Blit(color, output));
                var frame = Milliseconds(() => { view.Invalidate(); view.Draw(settings, tilt, color, depth, 0, output); });
                var turn = Milliseconds(() => view.Draw(settings, tilt, color, depth, 0, output));
                var report = $"1080p, {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType}): copy {copy:F3} ms, " +
                    $"new video frame (analysis and draw) {frame:F3} ms, each displayed frame while turning {turn:F3} ms";
                Debug.Log("[DepthViewCost] " + report);
                TestContext.WriteLine(report);
                Assert.That(frame, Is.LessThan(16), "The 3D view fits in a 60 Hz frame.");
            }
            finally { RenderTexture.active = active; view.Dispose(); color.Release(); output.Release(); Object.DestroyImmediate(depth); }
        }

        static Color32[] Pixels(Texture texture)
        {
            var target = (RenderTexture)texture;
            var previous = RenderTexture.active;
            RenderTexture.active = target;
            var copy = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false);
            copy.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
            RenderTexture.active = previous;
            var pixels = copy.GetPixels32();
            Object.Destroy(copy);
            return pixels;
        }

        static int Differences(Color32[] a, Color32[] b)
        {
            var count = 0;
            for (var i = 0; i < a.Length; ++i)
                if (Mathf.Abs(a[i].r - b[i].r) + Mathf.Abs(a[i].g - b[i].g) + Mathf.Abs(a[i].b - b[i].b) > 6) ++count;
            return count;
        }

        // The player opens a recording's depth video with it. Straight on, the 3D view is exactly the flat picture; turned,
        // the near wall moves against the far background; with 3D off it is flat again.
        [UnityTest, Timeout(90000)]
        public IEnumerator PlayerShowsDepthIn3DAndExactlyFlatStraightOn()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Depth fixture", typeof(Camera), typeof(AudioListener));
            var camera = scene.GetComponent<Camera>();
            camera.tag = "MainCamera";
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.2f, .4f, .9f);
            // HDRP draws its sky unless told to clear to the camera's color.
            var hdCamera = camera.GetComponent("HDAdditionalCameraData");
            if (hdCamera != null)
            {
                var mode = hdCamera.GetType().GetField("clearColorMode");
                mode.SetValue(hdCamera, System.Enum.ToObject(mode.FieldType, 1));
                hdCamera.GetType().GetField("backgroundColorHDR").SetValue(hdCamera, camera.backgroundColor);
            }
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.transform.SetParent(scene.transform);
            wall.transform.position = new Vector3(0, 0, 4);
            wall.transform.localScale = new Vector3(1.5f, 1.5f, .2f);
            var recorder = ScreenRecorder.Instance;
            recorder.RecordDepth = true;
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            Assert.That(recorder.StartRecordingTo(TestPath("player-depth")), Is.True, recorder.LastError);
            var start = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - start < 1.2f) yield return null;
            recorder.StopRecording();
            while (saved == null && failed == null && Time.realtimeSinceStartup - start < 30) yield return null;
            Assert.That(failed, Is.Null);

            var player = new GameObject("Player").AddComponent<RecordingPlayer>();
            player.transform.SetParent(scene.transform);
            player.Autoplay = false;
            player.DepthView.Smoothing = 0;
            player.Open(saved);
            while (!player.Prepared && player.LastError == null && Time.realtimeSinceStartup - start < 50) yield return null;
            Assert.That(player.LastError, Is.Null);
            Assert.That(player.HasDepth, Is.True);
            Assert.That(player.Depth3D, Is.True, "3D is on by default.");
            player.CurrentTime = .8;
            for (var i = 0; i < 20; ++i) yield return null;

            var straight = Pixels(player.Texture);
            player.Depth3D = false;
            yield return null; yield return null;
            var flat = Pixels(player.Texture);
            Assert.That(Differences(straight, flat), Is.Zero, "Straight on, the 3D view is the video itself.");

            player.Depth3D = true;
            player.TiltTarget = new Vector2(1, 0);
            yield return null; yield return null;
            Assert.That(player.Tilt, Is.EqualTo(new Vector2(1, 0)));
            var turned = Pixels(player.Texture);
            Assert.That(Differences(turned, flat), Is.GreaterThan(straight.Length / 500), "Turning moves the picture.");
            // The wall, across the middle row: turned, it is where the camera (as the shader's) puts its recorded depth. A pixel is
            // the wall's within a third of the way from its color (the middle of the picture) to the background's (the row's
            // start): HDRP glows around the bright wall, at the background's depth, and that glow is not the wall.
            int width = player.Texture.width, height = player.Texture.height, row = height / 2 * width;
            Color32 wallColor = flat[row + width / 2], backgroundColor = flat[row + 2];
            static int Distance(Color32 a, Color32 b) => (a.r - b.r) * (a.r - b.r) + (a.g - b.g) * (a.g - b.g) + (a.b - b.b) * (a.b - b.b);
            (float left, float right) Wall(Color32[] pixels)
            {
                float left = float.NaN, right = float.NaN;
                for (var x = 0; x < width; ++x)
                {
                    var pixel = pixels[row + x];
                    if (Distance(pixel, wallColor) * 9 < Distance(wallColor, backgroundColor)) { if (float.IsNaN(left)) left = (x + .5f) / width; right = (x + .5f) / width; }
                }
                return (left, right);
            }
            string Around(Color32[] pixels, float u)
            {
                var text = new System.Text.StringBuilder();
                for (int x = Mathf.Max(0, (int)(u * width) - 6), end = Mathf.Min(width, (int)(u * width) + 7); x < end; ++x)
                    text.Append(x).Append(':').Append(pixels[row + x].r).Append(',').Append(pixels[row + x].g).Append(',').Append(pixels[row + x].b).Append(' ');
                return text.ToString();
            }
            var flatWall = Wall(flat);
            var turnedWall = Wall(turned);
            var plane = (Texture2D)typeof(RecordingPlayer).GetField("depthPlane", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(player);
            var luma = plane.GetPixelData<byte>(0)[plane.height / 2 * plane.width + (int)((flatWall.left + flatWall.right) / 2 * plane.width)];
            var wallDepth = Mathf.Clamp01((luma - DepthVideo.FarLuma) / (float)(DepthVideo.NearLuma - DepthVideo.FarLuma));
            var view = new DepthViewSettings.Camera(player.DepthView, player.Tilt, (float)width / height);
            float Predicted(float u) => view.Project(new Vector2(u, .5f), wallDepth).x;
            Assert.That(wallDepth, Is.GreaterThan(player.DepthView.Focus), "The wall is nearer than the focus.");
            Assert.That(turnedWall.left, Is.EqualTo(Predicted(flatWall.left)).Within(3f / width),
                $"The wall's left edge turns with the camera. Flat: {Around(flat, flatWall.left)}; turned: {Around(turned, turnedWall.left)}");
            Assert.That(turnedWall.right, Is.EqualTo(Predicted(flatWall.right)).Within(3f / width),
                $"The wall's right edge turns with the camera. Flat: {Around(flat, flatWall.right)}; turned: {Around(turned, turnedWall.right)}");
            Assert.That(turnedWall.left, Is.LessThan(flatWall.left - 2f / width), "Nearer than the focus, the wall moves against the viewer.");
            int Dark(Color32[] pixels) { var dark = 0; foreach (var pixel in pixels) if (pixel.r + pixel.g + pixel.b < 10) ++dark; return dark; }
            Assert.That(Dark(turned), Is.LessThanOrEqualTo(Dark(flat) + straight.Length / 200), "Turning never reveals an empty edge.");

            player.DepthView.MaxAngle = 0;
            yield return null; yield return null;
            Assert.That(Differences(Pixels(player.Texture), flat), Is.Zero, "No angle is flat.");
            player.DepthView.MaxAngle = DepthViewSettings.Defaults.MaxAngle;
            player.Depth3D = false;
            yield return null; yield return null;
            Assert.That(Differences(Pixels(player.Texture), flat), Is.Zero, "3D off is flat.");
            player.Close();
            File.Delete(saved);
            File.Delete(DepthVideo.PathFor(saved));
        }

        // A bar sweeping across the view: wherever the player is (playing, seeked to during playback, paused, or back at the
        // start after looping) the depth it holds is of the frame it shows. The depth video decodes with the color frames at
        // the same media time, so there are no two clocks to drift apart and no frame shown before its depth.
        [UnityTest, Timeout(120000)]
        public IEnumerator PlayerDepthStaysOnTheShownFramePlayingSeekingPausedAndLooping()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Depth fixture", typeof(Camera), typeof(AudioListener));
            var camera = scene.GetComponent<Camera>();
            camera.tag = "MainCamera";
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.2f, .4f, .9f);
            camera.fieldOfView = 60;
            var hdCamera = camera.GetComponent("HDAdditionalCameraData");
            if (hdCamera != null)
            {
                var mode = hdCamera.GetType().GetField("clearColorMode");
                mode.SetValue(hdCamera, System.Enum.ToObject(mode.FieldType, 1));
                hdCamera.GetType().GetField("backgroundColorHDR").SetValue(hdCamera, camera.backgroundColor);
            }
            var bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
            bar.transform.SetParent(scene.transform);
            bar.transform.localScale = new Vector3(.8f, 1, .2f);
            var recorder = ScreenRecorder.Instance;
            recorder.RecordDepth = true;
            string saved = null, failed = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => failed = message;
            // Across the whole view (about 4.1 m each side at 4 m) in 1.2 s: a frame (1/30 s) moves it 2.4% of the width.
            float Sweep(float seconds) => Mathf.Clamp(-3.6f + 6 * seconds, -3.6f, 3.6f);
            bar.transform.position = new Vector3(Sweep(0), 0, 4);
            Assert.That(recorder.StartRecordingTo(TestPath("player-sync")), Is.True, recorder.LastError);
            var start = Time.realtimeSinceStartup;
            while (recorder.EncodedSeconds < 1.4 && Time.realtimeSinceStartup - start < 20)
            {
                bar.transform.position = new Vector3(Sweep(Time.realtimeSinceStartup - start), 0, 4);
                yield return null;
            }
            recorder.StopRecording();
            while (saved == null && failed == null && Time.realtimeSinceStartup - start < 40) yield return null;
            Assert.That(failed, Is.Null);

            var player = new GameObject("Player").AddComponent<RecordingPlayer>();
            player.transform.SetParent(scene.transform);
            player.Autoplay = false;
            player.Loop = true;
            player.DepthView.Smoothing = 0;
            player.Open(saved);
            while (!player.Prepared && player.LastError == null && Time.realtimeSinceStartup - start < 60) yield return null;
            Assert.That(player.LastError, Is.Null);
            Assert.That(player.HasDepth, Is.True);
            var depthField = typeof(RecordingPlayer).GetField("depthPlane", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var row = new Texture2D(player.Texture.width, 1, TextureFormat.RGBA32, false);
            var samples = new List<string>();
            var mismatches = new List<string>();
            float shownMin = 1, shownMax = 0;
            // Where the bar is across the middle row, 0 to 1: in the picture shown (straight on, the video itself) and in its depth.
            void Sample(string phase)
            {
                var previous = RenderTexture.active;
                RenderTexture.active = (RenderTexture)player.Texture;
                row.ReadPixels(new Rect(0, player.Texture.height / 2, row.width, 1), 0, 0);
                RenderTexture.active = previous;
                var pixels = row.GetPixels32();
                // The gray bar against the blue background, whatever the exposure, bloom or vignette.
                bool Bar(Color32 pixel) => pixel.r > pixel.b * .6f && pixel.r > 40;
                float sum = 0, count = 0;
                for (var x = 0; x < pixels.Length; ++x) if (Bar(pixels[x])) { sum += x; ++count; }
                var depth = (Texture2D)depthField.GetValue(player);
                var plane = depth.GetPixelData<byte>(0);
                var middle = depth.height / 2 * depth.width;
                float depthSum = 0, depthCount = 0;
                for (var x = 0; x < depth.width; ++x) if (plane[middle + x] > DepthVideo.FarLuma + 60) { depthSum += x; ++depthCount; }
                // A bar cut by the frame's edge has no center to compare.
                if (count < 8 || depthCount < 4 || Bar(pixels[0]) || Bar(pixels[^1]) || plane[middle] > DepthVideo.FarLuma + 60 || plane[middle + depth.width - 1] > DepthVideo.FarLuma + 60) return;
                float shown = (sum / count + .5f) / pixels.Length, depthAt = (depthSum / depthCount + .5f) / depth.width;
                shownMin = Mathf.Min(shownMin, shown); shownMax = Mathf.Max(shownMax, shown);
                var sample = $"{phase} {player.CurrentTime:0.000}s: {shown:0.000}/{depthAt:0.000}";
                samples.Add(sample);
                // Within half a frame's movement.
                if (Mathf.Abs(shown - depthAt) > .012f) mismatches.Add(sample);
            }

            player.Play();
            var wraps = 0;
            var last = 0.0;
            var playing = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - playing < 3.2f)
            {
                yield return null;
                if (player.CurrentTime < last - .3) ++wraps;
                last = player.CurrentTime;
                Sample("playing");
            }
            // Seeking while playing: straight to the new frame, still playing.
            player.CurrentTime = .5;
            for (var i = 0; i < 20; ++i) { yield return null; Sample("seeked"); }
            Assert.That(player.Playing, Is.True, "Seeking during playback keeps playing.");
            player.Pause();
            for (var i = 0; i < 10; ++i) { yield return null; Sample("paused"); }
            var trace = string.Join(" | ", samples);
            Debug.Log($"[PlayerDepthSync] {samples.Count} samples, {wraps} loops, bar {shownMin:0.00}-{shownMax:0.00}");
            Assert.That(mismatches, Is.Empty, "Depth of another frame than the one shown: " + trace);
            Assert.That(wraps, Is.GreaterThanOrEqualTo(1), "It looped: " + trace);
            Assert.That(samples.Count, Is.GreaterThan(40), trace);
            Assert.That(shownMax - shownMin, Is.GreaterThan(.5f), "The bar crossed the view: " + trace);
            Object.Destroy(row);
            player.Close();
            File.Delete(saved);
            File.Delete(DepthVideo.PathFor(saved));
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
