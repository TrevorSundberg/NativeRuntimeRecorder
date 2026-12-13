using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NUnit.Framework;

namespace NativeRuntimeRecorder.Tests
{
    // Drives the encoder worker directly with CPU-filled frames; the GPU path is covered by the PlayMode test.
    public sealed class RecordingSessionTests
    {
        static readonly string Directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests");
        RecordingSession session;

        static string NewPath(string name) => Path.Combine(Directory, $"{name}-{Guid.NewGuid():N}");

        [OneTimeSetUp]
        public void RequireNativePlugin()
        {
            if (!RecordingSession.PlatformSupported) Assert.Ignore("No native plugin for this platform.");
            RecordingSession.ValidateNativeVersion();
        }

        void Create(int sampleRate = 48000, string path = null, int frameRate = 30, bool rolling = false, int recentSeconds = RecordingSession.DefaultRecentSeconds,
            int size = 32, int bitrate = 100, int threads = 1, KeyValuePair<string, string>[] tags = null, EncoderSettings? encoding = null, int height = 0,
            DepthFormat depth = null)
        {
            session = new RecordingSession(path ?? NewPath("ring") + ".webm", Directory, size, height > 0 ? height : size, frameRate, bitrate, threads, sampleRate, 0, rolling, recentSeconds, tags,
                RecordingSession.DefaultMinimumFrameRate, encoding, depth);
            Assert.That(SpinWait.SpinUntil(() => session.Ready || session.Finished, 5000), Is.True);
        }

        void Submit(long timestamp, byte[] pixels)
        {
            var frame = session.AcquireFrame(timestamp);
            Assert.That(frame, Is.Not.Null);
            frame.Pixels.CopyFrom(pixels);
            Volatile.Write(ref frame.State, 2);
        }

        void WaitEncoded(int count)
        {
            Assert.That(SpinWait.SpinUntil(() => session.EncodedFrames >= count || session.Finished, 5000), Is.True);
            Assert.That(session.Error, Is.Null);
        }

        void WaitFinished()
        {
            session.Stop();
            Assert.That(SpinWait.SpinUntil(() => session.Finished, 10000), Is.True);
        }

        static byte[] Gray(int size = 32)
        {
            var pixels = new byte[size * size * 3 / 2];
            Array.Fill(pixels, (byte)128);
            return pixels;
        }

        LogGuard log;

        [SetUp]
        public void SetUp() => log = new LogGuard();

        [TearDown]
        public void TearDown()
        {
            if (session != null)
            {
                // These tests reserve slots without submitting GPU requests.
                foreach (var frame in session.Frames)
                    if (frame.State == 1) frame.State = 3;
                session.Dispose();
                session = null;
            }
            log.AssertClean();
        }

        [Test]
        public void StatusSharesManualRecordingAndSmoothSavedFadeWithoutRenewingErrors()
        {
            var status = new RecordingStatus();
            status.Begin();
            status.UpdateProgress(true, 12000000L, 101.0);
            Assert.That(status.State, Is.EqualTo(RecordingStatus.Kind.Recording));
            Assert.That(status.Text, Is.EqualTo("Recording 00:12"));
            status.ShowSaved("clip.webm", 102.0);
            Assert.That(status.State, Is.EqualTo(RecordingStatus.Kind.Saved));
            Assert.That(status.Text, Is.EqualTo("Saved clip.webm"));
            status.UpdateProgress(true, 13000000L, 107.25);
            Assert.That(status.Opacity, Is.EqualTo(.5f));
            status.UpdateProgress(true, 14000000L, 108.0);
            Assert.That(status.State, Is.EqualTo(RecordingStatus.Kind.Recording));
            status.UpdateProgress(false, 14000000L, 109.0);
            Assert.That(status.State, Is.EqualTo(RecordingStatus.Kind.Hidden), "An idle rolling buffer has no recording indicator.");
            status.ShowSaved("recent.webm", 110.0);
            status.UpdateProgress(false, 15000000L, 115.25);
            Assert.That(status.Opacity, Is.EqualTo(.5f));
            status.UpdateProgress(false, 15000000L, 116.0);
            Assert.That(status.State, Is.EqualTo(RecordingStatus.Kind.Hidden));
            status.ShowError(160.0);
            status.ShowError(169.0);
            status.UpdateProgress(false, 0L, 170.0);
            Assert.That(status.State, Is.EqualTo(RecordingStatus.Kind.Hidden));
        }

        [Test]
        public void FullVideoRingDropsWithoutOverwritingPendingFrames()
        {
            Create();
            Assert.That(session.Error, Is.Null);
            var first = session.AcquireFrame(0L);
            for (var i = 1; i < 4; ++i) Assert.That(session.AcquireFrame(i * 33333L), Is.Not.Null);
            Assert.That(session.AcquireFrame(200000L), Is.Null);
            Assert.That(first.Timestamp, Is.EqualTo(0));
            Assert.That(first.State, Is.EqualTo(1));
            Assert.That(session.DroppedFrames, Is.EqualTo(1));
        }

        [Timeout(30000)]
        [TestCase(VideoRateControl.ConstantBitrate), TestCase(VideoRateControl.VariableBitrate), TestCase(VideoRateControl.ConstrainedQuality)]
        public void CompressionSettingsProduceDecodableRecordings(VideoRateControl rateControl)
        {
            var path = NewPath("compression") + ".webm";
            var encoding = EncoderSettings.Default;
            encoding.RateControl = (int)rateControl;
            encoding.Quality = 20;
            encoding.Speed = 6;
            encoding.KeyframeMilliseconds = 500;
            encoding.AudioKbps = 64;
            encoding.AudioComplexity = 10;
            encoding.Validate();
            Create(path: path, size: 64, bitrate: 300, encoding: encoding);
            var pixels = Gray(64);
            var samples = new float[1600];
            for (var i = 0; i < 60; ++i)
            {
                for (var n = 0; n < samples.Length; ++n) samples[n] = (float)Math.Sin((i * 1600 + n) * 2 * Math.PI * 440 / 48000) * .25f;
                session.PushAudioAt(samples, 1, i / 30.0, 48000, i / 30.0);
                Array.Fill(pixels, (byte)(i * 3), 0, 64 * 64);
                Submit(i * 1000000L / 30, pixels);
                WaitEncoded(i + 1);
            }
            WaitFinished();
            Assert.That(session.Error, Is.Null);
            var playback = new WebMPlayback(path);
            try
            {
                Assert.That(SpinWait.SpinUntil(() => playback.Ready || playback.Error != null, 10000), Is.True);
                Assert.That(playback.Error, Is.Null);
                Assert.That((playback.Width, playback.Height, playback.HasAudio), Is.EqualTo((64, 64, true)));
                Assert.That(playback.Duration, Is.EqualTo(2).Within(.2));
            }
            finally
            {
                playback.Dispose();
                File.Delete(path);
            }
        }

        [Test, Timeout(30000)]
        public void OddSizesEncodeAtExactlyTheirResolution()
        {
            // Any captured size records as-is: the GPU buffer is padded to whole 8x2 tiles, the encoder reads only the frame.
            Assert.That(RecordingCapture.FrameBytes(50, 27), Is.EqualTo(56 * 28 * 3 / 2));
            var path = NewPath("odd") + ".webm";
            Create(path: path, size: 50, height: 27, bitrate: 300);
            var pixels = new byte[RecordingCapture.FrameBytes(50, 27)];
            Array.Fill(pixels, (byte)128);
            var samples = new float[1600];
            for (var i = 0; i < 30; ++i)
            {
                session.PushAudioAt(samples, 1, i / 30.0, 48000, i / 30.0);
                Submit(i * 1000000L / 30, pixels);
                WaitEncoded(i + 1);
            }
            WaitFinished();
            Assert.That(session.Error, Is.Null);
            var playback = new WebMPlayback(path);
            try
            {
                Assert.That(SpinWait.SpinUntil(() => playback.Ready || playback.Error != null, 10000), Is.True);
                Assert.That(playback.Error, Is.Null);
                Assert.That((playback.Width, playback.Height), Is.EqualTo((50, 27)));
            }
            finally
            {
                playback.Dispose();
                File.Delete(path);
            }
        }

        [Test, Timeout(10000)]
        public void InvalidCompressionSettingsAreRejected()
        {
            var encoding = EncoderSettings.Default;
            encoding.Speed = 4;
            Assert.Throws<ArgumentOutOfRangeException>(() => encoding.Validate());
            Create(encoding: encoding);
            Assert.That(SpinWait.SpinUntil(() => session.Finished, 5000), Is.True);
            Assert.That(session.Error, Is.Not.Null, "The native encoder also rejects settings that skip managed validation.");
        }

        [Test, Timeout(30000)]
        public void WholeSessionWritesWebmWithVp9AndOpusTracks()
        {
            var path = NewPath("whole") + ".webm";
            Create(path: path);
            var pixels = Gray();
            var samples = new float[1600];
            for (var i = 0; i < 30; ++i)
            {
                session.PushAudioAt(samples, 1, i / 30.0, 48000, i / 30.0);
                pixels[0] = (byte)i;
                Submit(i * 1000000L / 30, pixels);
                WaitEncoded(i + 1);
            }
            WaitFinished();
            Assert.That(session.Error, Is.Null);
            var bytes = File.ReadAllBytes(path);
            Assert.That(bytes[..4], Is.EqualTo(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }), "EBML header");
            var text = Encoding.ASCII.GetString(bytes);
            Assert.That(text, Does.Contain("webm").And.Contain("V_VP9").And.Contain("A_OPUS").And.Contain("NativeRuntimeRecorder"));
            Assert.That(File.Exists(path + ".partial"), Is.False);
            File.Delete(path);
        }

        [Test, Timeout(30000)]
        public void TaggedProgressiveRecordingPlaysBackWithTheNativeDecoder()
        {
            var prefix = NewPath("tagged");
            Create(path: prefix, rolling: true, size: 64, bitrate: 300, tags: new[] { new KeyValuePair<string, string>("RECORDING_APP", "test-app-1") });
            var pixels = Gray(64);
            var samples = new float[1600];
            ProgressiveRecording recording = null;
            for (var i = 0; i < 90; ++i)
            {
                if (i == 10) recording = session.BeginRecording(prefix + "-manual.webm");
                if (i == 70) session.EndRecording();
                for (var n = 0; n < samples.Length; ++n) samples[n] = (float)Math.Sin((i * 1600 + n) * 2 * Math.PI * 440 / 48000) * .25f;
                session.PushAudioAt(samples, 1, i / 30.0, 48000, i / 30.0);
                Array.Fill(pixels, (byte)(i * 2), 0, 64 * 64);
                Submit(i * 1000000L / 30, pixels);
                WaitEncoded(i + 1);
            }
            Assert.That(SpinWait.SpinUntil(() => recording.IsCompleted || recording.FailedError != null, 10000), Is.True);
            WaitFinished();
            Assert.That(recording.FailedError, Is.Null);
            Assert.That(recording.Sealed, Is.EqualTo(0), "A small recording has no immutable upload parts beyond its header part.");
            var text = Encoding.ASCII.GetString(File.ReadAllBytes(recording.Path));
            Assert.That(text, Does.Contain("RECORDING_APP").And.Contain("test-app-1"));

            var playback = new WebMPlayback(recording.Path);
            Assert.That(SpinWait.SpinUntil(() => playback.Ready || playback.Error != null, 10000), Is.True);
            Assert.That(playback.Error, Is.Null);
            Assert.That((playback.Width, playback.Height, playback.HasAudio), Is.EqualTo((64, 64, true)));
            Assert.That(playback.Duration, Is.EqualTo(2).Within(.2));
            var y = new UnityEngine.Texture2D(64, 64, UnityEngine.TextureFormat.R8, false, true);
            var u = new UnityEngine.Texture2D(32, 32, UnityEngine.TextureFormat.R8, false, true);
            var v = new UnityEngine.Texture2D(32, 32, UnityEngine.TextureFormat.R8, false, true);
            try
            {
                playback.Seek(1);
                Assert.That(SpinWait.SpinUntil(() => playback.Upload(y, u, v), 5000), Is.True);
                // Frame 40 (one second after the recording began at frame 10) was filled with luma 80.
                Assert.That(y.GetPixelData<byte>(0)[64 * 32 + 32], Is.EqualTo(80).Within(6));
                var audio = new float[9600];
                Assert.That(SpinWait.SpinUntil(() => { playback.Request(1); return false; }, 200), Is.False);
                playback.ReadAudio(audio);
                var peak = 0f;
                foreach (var sample in audio) peak = Math.Max(peak, Math.Abs(sample));
                Assert.That(peak, Is.InRange(.15f, .4f));
            }
            finally
            {
                playback.Dispose();
                UnityEngine.Object.DestroyImmediate(y); UnityEngine.Object.DestroyImmediate(u); UnityEngine.Object.DestroyImmediate(v);
                File.Delete(recording.Path);
            }
        }

        [Test, Timeout(30000)]
        public void SharedEncodedRingEvictsDuringLongManualRangesWhileRecentExportsContinue()
        {
            var prefix = NewPath("shared");
            Create(path: prefix, rolling: true, recentSeconds: 2);
            var pixels = Gray();
            var samples = new float[1600];
            long pinnedBytes = 0;
            for (var i = 0; i < 420; ++i)
            {
                if (i == 30) Assert.That(session.BeginRecording(prefix + "-manual.webm"), Is.Not.Null);
                if (i == 180 || i == 270) Assert.That(session.SaveRecent(prefix + "-recent-" + i + ".webm"), Is.True);
                if (i == 300)
                {
                    pinnedBytes = Interlocked.Read(ref session.BufferedBytes);
                    session.EndRecording();
                }
                for (var n = 0; n < samples.Length; ++n) samples[n] = (float)Math.Sin((i * 1600 + n) * 2 * Math.PI * 440 / 48000) * .25f;
                session.PushAudioAt(samples, 1, i / 30.0, 48000, i / 30.0);
                pixels[0] = (byte)i;
                Submit(i * 1000000L / 30, pixels);
                WaitEncoded(i + 1);
            }
            Assert.That(pinnedBytes, Is.LessThan(128 * 1024), "Progressive export must release old packets while manual recording continues.");
            Assert.That(session.BufferedBytes, Is.LessThan(128 * 1024));
            Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref session.PendingExports) == 0, 5000), Is.True);
            while (session.Saved.TryDequeue(out var saved)) Assert.That(saved.Error, Is.Null);
            foreach (var suffix in new[] { "-manual.webm", "-recent-180.webm", "-recent-270.webm" })
            {
                Assert.That(new FileInfo(prefix + suffix).Length, Is.GreaterThan(1000));
                File.Delete(prefix + suffix);
            }
            Assert.That(session.Stopping, Is.False, "Saving recent/manual ranges must leave the same encoder running.");
            Assert.That(session.AudioOverruns, Is.Zero);
        }

        [Test, Timeout(30000)]
        public void DepthVideoIsSavedBesideEachRecordingWithMatchingFramesAndPlaysInStep()
        {
            var prefix = NewPath("depth");
            var depth = new DepthFormat { Width = 24, Height = 16, Kbps = 60, Near = .5f, Far = 1000 };
            Create(path: prefix, rolling: true, size: 64, bitrate: 300, tags: new[] { new KeyValuePair<string, string>("RECORDING_APP", "depth-app") }, depth: depth);
            var colorBytes = RecordingCapture.FrameBytes(64, 64);
            Assert.That(session.ColorBytes, Is.EqualTo(colorBytes));
            var pixels = new byte[colorBytes + RecordingCapture.DepthBytes(24, 16)];
            Array.Fill(pixels, (byte)128);
            var samples = new float[1600];
            ProgressiveRecording recording = null;
            for (var i = 0; i < 90; ++i)
            {
                if (i == 10) recording = session.BeginRecording(prefix + "-manual.webm");
                if (i == 70) session.EndRecording();
                if (i == 80) Assert.That(session.SaveRecent(prefix + "-recent.webm"), Is.True);
                for (var n = 0; n < samples.Length; ++n) samples[n] = (float)Math.Sin((i * 1600 + n) * 2 * Math.PI * 440 / 48000) * .25f;
                session.PushAudioAt(samples, 1, i / 30.0, 48000, i / 30.0);
                Array.Fill(pixels, (byte)(i * 2), 0, 64 * 64);
                // Depth: the left half follows the frame number; the right half has no depth.
                for (var row = 0; row < 16; ++row)
                {
                    Array.Fill(pixels, (byte)(40 + i * 2), colorBytes + row * 24, 12);
                    Array.Fill(pixels, (byte)DepthVideo.NoDepthLuma, colorBytes + row * 24 + 12, 12);
                }
                Submit(i * 1000000L / 30, pixels);
                WaitEncoded(i + 1);
            }
            Assert.That(SpinWait.SpinUntil(() => recording.IsCompleted || recording.FailedError != null, 10000), Is.True);
            Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref session.PendingExports) == 0, 5000), Is.True);
            WaitFinished();
            Assert.That(recording.FailedError, Is.Null);
            while (session.Saved.TryDequeue(out var saved)) Assert.That(saved.Error, Is.Null);
            Assert.That(recording.DepthPath, Is.EqualTo(DepthVideo.PathFor(recording.Path)));
            foreach (var video in new[] { recording.Path, prefix + "-recent.webm" })
            {
                var depthPath = DepthVideo.Find(video);
                Assert.That(depthPath, Is.Not.Null, video + " has a depth video beside it.");
                Assert.That(File.Exists(depthPath + ".partial"), Is.False);
                var text = Encoding.ASCII.GetString(File.ReadAllBytes(depthPath));
                Assert.That(text, Does.Contain("V_VP9").And.Not.Contain("A_OPUS"), "The depth video is video only.");
                var tags = RecordingTags.Read(depthPath);
                Assert.That(tags, Does.Contain(new KeyValuePair<string, string>("RECORDING_APP", "depth-app")), "The depth video carries the recording's tags.");
                Assert.That(tags, Does.Contain(new KeyValuePair<string, string>(DepthVideo.FormatTag, DepthVideo.Format)));
                Assert.That(tags, Does.Contain(new KeyValuePair<string, string>(DepthVideo.FarTag, "1000")));
                Assert.That(RecordingTags.Read(video), Has.No.Member(new KeyValuePair<string, string>(DepthVideo.FormatTag, DepthVideo.Format)));
            }

            var playback = new WebMPlayback(recording.Path, recording.DepthPath);
            Assert.That(SpinWait.SpinUntil(() => playback.Ready || playback.Error != null, 10000), Is.True);
            Assert.That(playback.Error, Is.Null);
            Assert.That(playback.DepthError, Is.Null);
            Assert.That((playback.HasDepth, playback.DepthWidth, playback.DepthHeight), Is.EqualTo((true, 24, 16)));
            var y = new UnityEngine.Texture2D(64, 64, UnityEngine.TextureFormat.R8, false, true);
            var u = new UnityEngine.Texture2D(32, 32, UnityEngine.TextureFormat.R8, false, true);
            var v = new UnityEngine.Texture2D(32, 32, UnityEngine.TextureFormat.R8, false, true);
            var d = new UnityEngine.Texture2D(24, 16, UnityEngine.TextureFormat.R8, false, true);
            try
            {
                foreach (var second in new[] { 1.0, .2, 1.5 })
                {
                    playback.Seek(second);
                    Assert.That(SpinWait.SpinUntil(() => playback.Upload(y, u, v, d), 5000), Is.True);
                    var frame = 10 + (int)Math.Round(second * 30);
                    Assert.That(y.GetPixelData<byte>(0)[64 * 32 + 32], Is.EqualTo(frame * 2).Within(6), "Color at " + second);
                    var depthPixels = d.GetPixelData<byte>(0);
                    Assert.That(depthPixels[24 * 8 + 4], Is.EqualTo(40 + frame * 2).Within(6), "The depth frame matches the color frame at " + second);
                    Assert.That(depthPixels[24 * 8 + 20], Is.EqualTo(DepthVideo.NoDepthLuma).Within(4));
                }
            }
            finally
            {
                playback.Dispose();
                UnityEngine.Object.DestroyImmediate(y); UnityEngine.Object.DestroyImmediate(u); UnityEngine.Object.DestroyImmediate(v); UnityEngine.Object.DestroyImmediate(d);
                foreach (var video in new[] { recording.Path, prefix + "-recent.webm" }) { File.Delete(video); File.Delete(DepthVideo.PathFor(video)); }
            }
        }

        // A depth video left at a recording's name after that recording was deleted belongs to no recording: a new recording
        // with that name replaces it (with its own depth, or none), and an existing recording is never overwritten.
        [TestCase(true), TestCase(false), Timeout(30000)]
        public void NewRecordingReplacesAnOrphanedDepthVideoButNeverARecording(bool withDepth)
        {
            var prefix = NewPath("orphan");
            Create(path: prefix, rolling: true, size: 64, bitrate: 300, depth: withDepth ? new DepthFormat { Width = 24, Height = 16, Kbps = 60, Near = .5f, Far = 1000 } : null);
            var manual = prefix + "-manual.webm";
            var recent = prefix + "-recent.webm";
            var taken = prefix + "-taken.webm";
            foreach (var video in new[] { manual, recent, taken }) File.WriteAllText(DepthVideo.PathFor(video), "an earlier recording's depth");
            File.WriteAllText(taken, "an earlier recording");
            var pixels = new byte[session.ColorBytes + (withDepth ? RecordingCapture.DepthBytes(24, 16) : 0)];
            Array.Fill(pixels, (byte)128);
            var samples = new float[1600];
            ProgressiveRecording recording = null;
            for (var i = 0; i < 60; ++i)
            {
                if (i == 5) recording = session.BeginRecording(manual);
                if (i == 40) session.EndRecording();
                if (i == 50) { Assert.That(session.SaveRecent(recent), Is.True); Assert.That(session.SaveRecent(taken), Is.True); }
                session.PushAudioAt(samples, 1, i / 30.0, 48000, i / 30.0);
                Submit(i * 1000000L / 30, pixels);
                WaitEncoded(i + 1);
            }
            Assert.That(SpinWait.SpinUntil(() => recording.IsCompleted || recording.FailedError != null, 10000), Is.True);
            Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref session.PendingExports) == 0, 5000), Is.True);
            WaitFinished();
            Assert.That(recording.FailedError, Is.Null);
            var errors = new Dictionary<string, string>();
            while (session.Saved.TryDequeue(out var saved)) errors[saved.Path] = saved.Error;
            Assert.That(errors[manual], Is.Null);
            Assert.That(errors[recent], Is.Null);
            Assert.That(errors[taken], Does.Contain("already exists"), "An existing recording is never replaced.");
            Assert.That(File.ReadAllText(taken), Is.EqualTo("an earlier recording"));
            Assert.That(File.ReadAllText(DepthVideo.PathFor(taken)), Is.EqualTo("an earlier recording's depth"), "Nor its depth.");
            foreach (var video in new[] { manual, recent })
            {
                Assert.That(Encoding.ASCII.GetString(File.ReadAllBytes(video)), Does.Contain("V_VP9"));
                if (withDepth) Assert.That(RecordingTags.Read(DepthVideo.PathFor(video)), Does.Contain(new KeyValuePair<string, string>(DepthVideo.FormatTag, DepthVideo.Format)), "Its own depth video.");
                else Assert.That(DepthVideo.Find(video), Is.Null, "No earlier depth video taken for this recording's.");
            }
            foreach (var video in new[] { manual, recent, taken })
                foreach (var file in new[] { video, DepthVideo.PathFor(video), video + ".partial", DepthVideo.PathFor(video) + ".partial" })
                    if (File.Exists(file)) File.Delete(file);
        }

        [TestCase(24000), TestCase(44100), TestCase(48000), TestCase(96000)]
        public void AudioSamplesKeepDspTimelineAndChannels(int rate)
        {
            Create(rate);
            session.PushAudio(new[] { .2f, -.2f, .6f, -.6f }, 2, 100.0 / rate);
            session.ReadSample(99, out var l, out var r);
            Assert.That(l, Is.EqualTo(0f));
            session.ReadSample(100, out l, out r);
            Assert.That(l, Is.EqualTo(.2f));
            Assert.That(r, Is.EqualTo(-.2f));
            session.ReadSample(101, out l, out r);
            Assert.That(l, Is.EqualTo(.6f));
            Assert.That(r, Is.EqualTo(-.6f));
        }

        [Test]
        public void MonoIsDuplicatedAndAudioOverflowIsBounded()
        {
            Create();
            var samples = new float[1 << 18];
            samples[0] = .375f;
            session.PushAudio(samples, 1, 0.0);
            session.PushAudioAt(new[] { .8f }, 1, 6.0, 48000, 6.0);
            Assert.That(session.AudioOverruns, Is.EqualTo(1));
            Assert.That(session.audioWritten, Is.EqualTo(1 << 18));
            session.ReadSample(0, out var l, out var r);
            Assert.That(l, Is.EqualTo(.375f));
            Assert.That(r, Is.EqualTo(.375f));
        }

        [Test]
        public void AudioWaitsForLateCallbacksAndRecoversAfterDspPauseResetAndDeviceRateChange()
        {
            Create();
            var samples = new float[960];
            Array.Fill(samples, .25f);
            session.PushAudioAt(samples, 1, 0.0, 48000, 0.0);
            Assert.That(session.AudioReadyUntil(60000L, .06), Is.EqualTo(20000L),
                "A video frame must not permanently replace audio that is still arriving with silence.");
            Assert.That(session.AudioReadyUntil(200000L, .2), Is.EqualTo(100000L),
                "A missing listener has bounded latency and cannot grow the native video queue indefinitely.");
            session.ReadSample(959, out var value, out _);
            Assert.That(value, Is.EqualTo(.25f));
            session.PushAudioAt(samples, 1, .02, 48000, 5.0);
            session.ReadSample(240000, out value, out _);
            Assert.That(value, Is.EqualTo(.25f), "Audio resumes on the video timeline after DSP was suspended.");
            samples = new float[882];
            Array.Fill(samples, -.375f);
            session.PushAudioAt(samples, 1, 0.0, 44100, 6.0);
            session.ReadSample(288000, out value, out _);
            Assert.That(value, Is.EqualTo(-.375f), "A restarted 44.1kHz device remains audible in the original 48kHz session.");
            Assert.That(session.AudioClockCorrections, Is.EqualTo(2));
        }

        [Test]
        public void AudioRingKeepsSixMinuteTimelineAcrossWrapsPausesAndRateChanges()
        {
            Create();
            var rates = new[] { 48000, 44100, 96000 };
            var buffers = new float[rates.Length][];
            for (var i = 0; i < rates.Length; ++i)
            {
                buffers[i] = new float[rates[i] / 50];
                Array.Fill(buffers[i], .375f);
            }
            for (var block = 0; block < 18000; ++block)
            {
                var rate = block / 3000 % rates.Length;
                var elapsed = block * .02 + (block >= 3000 ? 3 : 0);
                var dsp = block * .02 - (block >= 6000 ? 120 : 0);
                session.PushAudioAt(buffers[rate], 1, dsp, rates[rate], elapsed);
                session.ReadSample((long)Math.Round(elapsed * 48000) + 959, out var l, out var r);
                Assert.That(l, Is.EqualTo(.375f), "Last sample of audio block " + block);
                Assert.That(r, Is.EqualTo(.375f));
            }
            Assert.That(session.AudioOverruns, Is.Zero);
            Assert.That(session.CapturedAudioSamples, Is.EqualTo(18000L * 960));
            Assert.That(session.AudioClockCorrections, Is.EqualTo(2));
        }

        [Test, Timeout(120000)]
        public void LongWebmRetainsAudioAfterClockSuspensionAndDeviceRestart()
        {
            var path = NewPath("long-audio") + ".webm";
            Create(path: path);
            var buffers = new[] { new float[960], new float[882] };
            for (var rate = 0; rate < buffers.Length; ++rate)
                for (var i = 0; i < buffers[rate].Length; ++i)
                    buffers[rate][i] = (float)Math.Sin(2 * Math.PI * 10 * i / buffers[rate].Length) * .25f;
            var pixels = Gray();
            for (var block = 0; block < 6000; ++block)
            {
                var restarted = block >= 3000;
                var elapsed = block * .02 + (block >= 1500 ? .75 : 0);
                var dsp = block * .02 - (restarted ? 60 : 0);
                session.PushAudioAt(buffers[restarted ? 1 : 0], 1, dsp, restarted ? 44100 : 48000, elapsed);
                if (block % 10 != 9) continue;
                Submit((long)Math.Round(elapsed * 1000000), pixels);
                WaitEncoded(block / 10 + 1);
            }
            WaitFinished();
            Assert.That(session.Error, Is.Null);
            Assert.That(session.EncodedFrames, Is.EqualTo(600));
            Assert.That(session.AudioOverruns, Is.Zero);
            Assert.That(session.AudioClockCorrections, Is.EqualTo(2));
            Assert.That(new FileInfo(path).Length, Is.GreaterThan(100000));
            File.Delete(path);
        }

        [TestCase(20), TestCase(24), TestCase(30), TestCase(60), Timeout(30000)]
        public void NormalFrameTimestampRoundingDoesNotModulateContinuousAudio(int frameRate)
        {
            Create(frameRate: frameRate);
            var samples = new float[12000]; Array.Fill(samples, .3f);
            session.PushAudioAt(samples, 1, 0.0, 48000, 0.0);
            var pixels = Gray();
            for (var i = 0; i < 4; ++i)
            {
                Submit(i * 1000000L / frameRate, pixels);
                WaitEncoded(i + 1);
                Assert.That(session.joinRemaining, Is.Zero, "Microsecond rounding is not an audible cut.");
            }
            Assert.That(session.videoTimestamp, Is.EqualTo(3000000L / frameRate).Within(2));
        }

        [TestCase(10), TestCase(15), Timeout(30000)]
        public void LowFpsCaptureCompactsToTwentyFpsWithMatchingAudioDuration(int captureRate)
        {
            Create();
            var samples = new float[48000]; Array.Fill(samples, .3f);
            session.PushAudioAt(samples, 1, 0.0, 48000, 0.0);
            var pixels = Gray();
            for (var i = 0; i < 10; ++i)
            {
                Submit(i * 1000000L / captureRate, pixels);
                WaitEncoded(i + 1);
            }
            session.StopTimestamp = 10000000L / captureRate;
            Thread.MemoryBarrier(); session.Stopping = session.CaptureEnded = true;
            Assert.That(SpinWait.SpinUntil(() => session.Finished, 5000), Is.True);
            Assert.That(session.Error, Is.Null);
            Assert.That(session.EncodedMicroseconds, Is.EqualTo(500000L));
            Assert.That(session.audioTimelineSamples, Is.EqualTo(24000L));
            Assert.That(session.AudioOverruns, Is.Zero);
        }

        // A stall cut to one frame at the minimum rate (1.5 frames at 30 fps) leaves every frame on the 1/30 s grid, as tools
        // that assume the nominal rate need: FFmpeg's strict decode rejected half-frame times (two frames in one slot).
        [TestCase(30), TestCase(24), TestCase(60), Timeout(30000)]
        public void StallsKeepEveryFrameOnTheFrameGrid(int frameRate)
        {
            Create(frameRate: frameRate);
            // Audio through the last frame, so encoding never waits for it in real time.
            session.PushAudioAt(new float[192000], 1, 0.0, 48000, 0.0);
            var pixels = Gray();
            var frames = new long[] { 0, 1, 2, 30, 31, 32, 33, 70, 71, 90, 91 };
            var times = new List<long>();
            for (var i = 0; i < frames.Length; ++i)
            {
                Submit(frames[i] * 1000000L / frameRate, pixels);
                WaitEncoded(i + 1);
                times.Add(session.videoTimestamp);
            }
            var slots = times.Select(time => time * frameRate / 1000000.0).ToList();
            Assert.That(slots.All(slot => Math.Abs(slot - Math.Round(slot)) < .001), Is.True, "On the grid: " + string.Join(", ", slots));
            for (var i = 1; i < slots.Count; ++i)
            {
                var step = Math.Round(slots[i]) - Math.Round(slots[i - 1]);
                Assert.That(step, Is.GreaterThanOrEqualTo(1), "One frame per slot: " + string.Join(", ", slots));
                // A stall's cut, on average one frame at the minimum frame rate, is at most a frame more than that.
                Assert.That(step, Is.LessThanOrEqualTo(Math.Ceiling(frameRate / (double)RecordingSession.DefaultMinimumFrameRate)), string.Join(", ", slots));
            }
            WaitFinished();
            File.Delete(session.Path);
        }

        [Test, Timeout(30000)]
        public void StallsCompactVideoAndAudioTogetherWithSoftJoinsAndBoundedStopTail()
        {
            Create(frameRate: 60);
            var samples = new float[105600];
            for (var i = 0; i < samples.Length; ++i) samples[i] = i < 96000 ? .6f : -.6f;
            session.PushAudioAt(samples, 1, 0.0, 48000, 0.0);
            var pixels = Gray();
            var times = new long[] { 0, 16667, 2016667, 2033334 };
            for (var i = 0; i < times.Length; ++i)
            {
                Submit(times[i], pixels);
                WaitEncoded(i + 1);
            }
            // Five frames: one, the stall cut to three (50 ms at 60 fps), and one.
            Assert.That(session.videoTimestamp, Is.EqualTo(83333L));
            Assert.That(session.audioTimelineSamples, Is.EqualTo(3999L));
            Assert.That(session.lastLeft, Is.EqualTo(-.6f).Within(.0001), "Resume uses post-stall audio, not the repeated pre-stall sound.");
            var pcm = session.opus;
            Assert.That(pcm[160 * 2], Is.GreaterThan(.59f));
            Assert.That(pcm[560 * 2], Is.EqualTo(-.6f).Within(.0001));
            for (var i = 320; i <= 560; ++i)
                Assert.That(Math.Abs(pcm[i * 2] - pcm[(i - 1) * 2]), Is.LessThan(.008), "Five-millisecond join has no hard waveform discontinuity.");
            session.StopTimestamp = 9000000L;
            Thread.MemoryBarrier(); session.Stopping = session.CaptureEnded = true;
            Assert.That(SpinWait.SpinUntil(() => session.Finished, 5000), Is.True);
            Assert.That(session.Error, Is.Null);
            Assert.That(session.EncodedMicroseconds, Is.EqualTo(133333L));
            Assert.That(session.audioTimelineSamples, Is.EqualTo(6399L));
            Assert.That(session.AudioOverruns, Is.Zero);
            File.Delete(session.Path);
        }

        [Test]
        public void MissingVideoFailsExplicitlyAndDoesNotPublishFinalFile()
        {
            Create();
            WaitFinished();
            Assert.That(session.Error, Does.Contain("No GPU frames"));
            Assert.That(File.Exists(session.Path), Is.False);
            File.Delete(session.Path + ".partial");
        }

        [Test]
        public void UnwritableDestinationSurfacesFailureWithoutThrowingOnMainThread()
        {
            var directory = NewPath("not-a-directory");
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(directory, "fixture");
            Create(path: Path.Combine(directory, "capture.webm"));
            Assert.That(session.Finished, Is.True);
            Assert.That(session.Error, Is.Not.Null.And.Not.Empty);
            File.Delete(directory);
        }
    }
}
