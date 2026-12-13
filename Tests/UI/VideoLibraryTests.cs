using System;
using System.Collections;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace NativeRuntimeRecorder.Tests
{
    // The default video library over real recordings: listing, playback, upload status and consent.
    public sealed class VideoLibraryTests
    {
        sealed class FakeSharing : IRecordingSharing
        {
            public bool ConsentPending { get; set; } = true;
            public bool Consent { get; set; }
            public string ConsentMessage => "Share these?";
            public string Uploading;
            public void SetConsent(bool allowed) { Consent = allowed; ConsentPending = false; Changed?.Invoke(); }
            public SharingStatus GetStatus(string path) =>
                path == Uploading ? new SharingStatus(SharingState.Uploading, .5f) : Consent ? new SharingStatus(SharingState.Synced, 1) : default;
            public event Action Changed;
        }

        GameObject scene, library;
        string directory;
        LogGuard log;

        [SetUp]
        public void SetUp() => log = new LogGuard();

        [TearDown]
        public void TearDown()
        {
            RecordingLibrary.Sharing = null;
            UnityEngine.Object.Destroy(library);
            UnityEngine.Object.Destroy(scene);
            if (ScreenRecorder.Existing != null) UnityEngine.Object.Destroy(ScreenRecorder.Existing.gameObject);
            if (directory != null && Directory.Exists(directory)) Directory.Delete(directory, true);
            log.AssertClean();
        }

        static int Brightness(Texture texture)
        {
            var target = (RenderTexture)texture;
            var previous = RenderTexture.active;
            RenderTexture.active = target;
            var pixels = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false);
            pixels.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
            RenderTexture.active = previous;
            long sum = 0;
            var data = pixels.GetPixels32();
            foreach (var pixel in data) sum += pixel.r + pixel.g + pixel.b;
            UnityEngine.Object.Destroy(pixels);
            return (int)(sum / (3L * data.Length));
        }

        [Test]
        public void AvailabilityLimitsComponentsToTheEditorUnlessAlways()
        {
            Assert.That(Availability.EditorOnly.Allows(editor: true), Is.True);
            Assert.That(Availability.EditorOnly.Allows(editor: false), Is.False);
            Assert.That(Availability.Always.Allows(editor: false), Is.True);
            Assert.That(VideoLibraryComponent.Hotkey(KeyCode.F9, HotkeyModifiers.Control), Is.EqualTo("Ctrl+F9"));
        }

        [UnityTest, Timeout(90000)]
        public IEnumerator ListsPlaysAndSharesRecordings()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            scene = new GameObject("Library fixture", typeof(Camera), typeof(AudioListener));
            directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderLibrary-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var recorder = ScreenRecorder.Instance;
            string saved = null;
            recorder.Saved += path => saved = path;
            var paths = new[] { Path.Combine(directory, "older.webm"), Path.Combine(directory, "newer.webm") };
            var recordedSize = Vector2Int.zero;
            foreach (var path in paths)
            {
                saved = null;
                Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
                recordedSize = new Vector2Int(recorder.Width, recorder.Height);
                Assert.That(recorder.VideoKbps, Is.EqualTo(Mathf.RoundToInt(recorder.VideoBitsPerPixel * recorder.Width * recorder.Height * recorder.FrameRate / 1000f)).Within(1));
                var end = Time.realtimeSinceStartup + 1.2f;
                while (Time.realtimeSinceStartup < end) yield return null;
                recorder.StopRecording();
                while (saved == null) yield return null;
                while (recorder.IsBusy) yield return null;
            }
            File.SetLastWriteTime(paths[0], DateTime.Now.AddMinutes(-5));

            library = new GameObject("Video library");
            var component = library.AddComponent<VideoLibraryComponent>();
            component.Library.Directory = directory;
            var sharing = new FakeSharing { Uploading = Path.GetFullPath(paths[1]) };
            RecordingLibrary.Sharing = sharing;
            component.Open();
            Assert.That(component.IsOpen, Is.True);
            var view = component.View;
            // Rows bind after the first layout.
            var bound = Time.realtimeSinceStartup;
            while (view.Query<Label>(className: "nrr-row-name").ToList().Count(name => name.text.Length > 0) < 2 && Time.realtimeSinceStartup - bound < 5) yield return null;
            Assert.That(component.Library.Recordings.Select(file => file.Name), Is.EqualTo(new[] { "newer.webm", "older.webm" }));
            Assert.That(view.Selected?.Name, Is.EqualTo("newer.webm"), "The newest recording is selected.");

            // The consent banner asks first; status pills show upload progress.
            var consent = view.Q(className: "nrr-consent");
            Assert.That(consent.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
            Assert.That(consent.Q<Label>(className: "nrr-consent-text").text, Is.EqualTo("Share these?"));
            var pills = view.Query<Label>(className: "nrr-pill").ToList().Where(pill => pill.resolvedStyle.display == DisplayStyle.Flex).Select(pill => pill.text).ToList();
            Assert.That(pills, Is.EqualTo(new[] { "Uploading 50%" }));
            var allow = consent.Query<Button>().ToList().Single(button => button.text == "Allow uploads");
            using (var submit = NavigationSubmitEvent.GetPooled()) { submit.target = allow; allow.SendEvent(submit); }
            yield return null;
            Assert.That(sharing.Consent, Is.True);
            Assert.That(consent.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));

            // The selected recording loads paused; play advances it.
            var player = view.Player;
            var start = Time.realtimeSinceStartup;
            while (!player.Prepared && player.LastError == null && Time.realtimeSinceStartup - start < 10) yield return null;
            Assert.That(player.LastError, Is.Null);
            Assert.That(player.Prepared, Is.True);
            Assert.That(player.Playing, Is.False);
            Assert.That(player.Duration, Is.GreaterThan(.8));
            view.TogglePlaying();
            start = Time.realtimeSinceStartup;
            while (player.CurrentTime < .3 && Time.realtimeSinceStartup - start < 10) yield return null;
            Assert.That(player.Playing, Is.True);
            Assert.That(player.CurrentTime, Is.GreaterThan(.3));
            Assert.That(Brightness(player.Texture), Is.GreaterThan(8), "The preview shows the picture, not just a running clock.");
            Assert.That(new Vector2Int(player.Texture.width, player.Texture.height), Is.EqualTo(recordedSize), "The picture is at the recording's own resolution.");

            // Selecting another recording plays it; closing stops playback.
            view.Select(component.Library.Recordings[1]);
            Assert.That(view.Selected.Name, Is.EqualTo("older.webm"));
            start = Time.realtimeSinceStartup;
            while (!player.Playing && Time.realtimeSinceStartup - start < 10) yield return null;
            Assert.That(player.Playing, Is.True);
            component.Close();
            Assert.That(component.IsOpen, Is.False);
            Assert.That(player.IsOpen, Is.False);
            Assert.That(view.parent.style.display.value, Is.EqualTo(DisplayStyle.None));
        }
    }
}
