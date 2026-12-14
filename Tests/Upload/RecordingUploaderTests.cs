using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NativeRuntimeRecorder.Upload;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace NativeRuntimeRecorder.Tests
{
    // Records high-entropy video so the file passes two sealed 8 MiB parts while recording, against an
    // in-process service that speaks the progressive upload protocol. The parts received while recording
    // plus those received after must reassemble the final file byte for byte.
    public sealed class RecordingUploaderTests
    {
        sealed class FakeService : IDisposable
        {
            readonly HttpListener listener = new();
            readonly Thread thread;
            internal readonly string Origin;
            // Each upload's parts, by upload ID or hash; Parts is the most recently started upload's.
            readonly ConcurrentDictionary<string, ConcurrentDictionary<int, byte[]>> uploads = new();
            internal volatile ConcurrentDictionary<int, byte[]> Parts = new();
            internal readonly ConcurrentDictionary<int, long> PartTimes = new();
            internal readonly ConcurrentQueue<string> Errors = new();
            internal volatile string Authorization, App, CompletedHash, Rejection;
            // False imitates a service from before progressive uploads: only finished files, uploaded by hash.
            internal volatile bool Progressive = true;
            // False keeps answering status checks with "validating".
            internal volatile bool Validated = true;
            // Part uploads wait while this is reset.
            internal readonly ManualResetEventSlim PartGate = new(true);
            internal readonly ConcurrentQueue<string> Checked = new();
            internal readonly ConcurrentDictionary<string, long> Stored = new();
            // Each upload's depth video parts, by upload ID or hash; DepthParts is the most recently started upload's.
            readonly ConcurrentDictionary<string, ConcurrentDictionary<int, byte[]>> depthUploads = new();
            internal volatile ConcurrentDictionary<int, byte[]> DepthParts = new();
            // The depth video each completion declared, by recording hash.
            internal readonly ConcurrentDictionary<string, (string hash, long size)> CompletedDepth = new();
            internal readonly ConcurrentQueue<string> Completed = new();
            internal int MissingProgressive, NotFound;
            internal long CompletedSize;
            readonly Stopwatch clock = Stopwatch.StartNew();
            internal long Now => clock.ElapsedMilliseconds;

            internal FakeService()
            {
                var socket = new TcpListener(IPAddress.Loopback, 0);
                socket.Start();
                var port = ((IPEndPoint)socket.LocalEndpoint).Port;
                socket.Stop();
                Origin = $"http://127.0.0.1:{port}";
                listener.Prefixes.Add(Origin + "/");
                listener.Start();
                thread = new Thread(Serve) { IsBackground = true };
                thread.Start();
            }

            void Serve()
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = listener.GetContext(); } catch { return; }
                    // Concurrently, so one held part upload does not stall other requests.
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { Handle(context); }
                        catch (Exception error) { Errors.Enqueue(error.ToString()); Reply(context, 500, "{}"); }
                    });
                }
            }

            void Handle(HttpListenerContext context)
            {
                var request = context.Request;
                Authorization = request.Headers["Authorization"];
                using var memory = new MemoryStream();
                request.InputStream.CopyTo(memory);
                var body = memory.ToArray();
                var path = request.Url.AbsolutePath;
                // Progressive uploads use /api/videos/uploads/<id>/...; finished files use /api/videos/<hash>/... .
                // A recording's depth video uploads in its session: /depth/parts/<n>.
                var match = Regex.Match(path, "^/api/videos/(?:uploads/([a-f0-9]{32})|([a-f0-9]{64}))/(upload|(depth/)?parts/([0-9]+)|complete)$");
                var progressive = match.Groups[1].Success;
                var key = progressive ? match.Groups[1].Value : match.Groups[2].Value;
                var parts = uploads.GetOrAdd(key, _ => new ConcurrentDictionary<int, byte[]>());
                var depthParts = depthUploads.GetOrAdd(key, _ => new ConcurrentDictionary<int, byte[]>());
                if (!match.Success || progressive && !Progressive)
                {
                    if (progressive) Interlocked.Increment(ref MissingProgressive);
                    Interlocked.Increment(ref NotFound);
                    Reply(context, 404, "{}");
                }
                else if (match.Groups[3].Value == "upload" && !progressive)
                {
                    // Starts a finished file's upload, or reports what became of it.
                    var hash = match.Groups[2].Value;
                    Checked.Enqueue(hash);
                    if (Encoding.UTF8.GetString(body).Contains("depthOf")) Errors.Enqueue("A depth video uploaded on its own");
                    if (Rejection != null) Reply(context, 415, Rejection);
                    else if (Stored.TryGetValue(hash, out var size))
                        Reply(context, Validated ? 200 : 202, Validated ? "{\"complete\":true,\"size\":" + size + "}" : "{\"validating\":true,\"size\":" + size + "}");
                    else Reply(context, 200, Plan(parts, depthParts));
                }
                else if (match.Groups[3].Value == "upload")
                {
                    App = Regex.Match(Encoding.UTF8.GetString(body), "\"app\":\"([^\"]*)\"").Groups[1].Value;
                    Reply(context, 200, Plan(parts, depthParts));
                }
                else if (match.Groups[5].Success)
                {
                    PartGate.Wait();
                    var number = int.Parse(match.Groups[5].Value);
                    var depth = match.Groups[4].Success;
                    var received = depth ? depthParts : parts;
                    if (body.Length == 0 || body.Length > 8388608) Errors.Enqueue("Bad part length " + body.Length);
                    if (received.TryGetValue(number, out var prior) && !prior.SequenceEqual(body)) Errors.Enqueue((depth ? "Depth part " : "Part ") + number + " changed");
                    received[number] = body;
                    if (!depth) PartTimes.TryAdd(number, Now);
                    Reply(context, 200, "{\"receivedPart\":" + number + "}");
                }
                else
                {
                    var json = Encoding.UTF8.GetString(body);
                    // The recording's hash and size come first; the depth video, if any, follows as "depth":{"hash","size"}.
                    CompletedHash = Regex.Match(json, "\"hash\":\"([a-f0-9]{64})\"").Groups[1].Value;
                    CompletedSize = long.Parse(Regex.Match(json, "\"size\":([0-9]+)").Groups[1].Value);
                    var declared = Regex.Match(json, "\"depth\":\\{\"hash\":\"([a-f0-9]{64})\",\"size\":([0-9]+)\\}");
                    if (declared.Success)
                    {
                        CompletedDepth[CompletedHash] = (declared.Groups[1].Value, long.Parse(declared.Groups[2].Value));
                        if (depthParts.Values.Sum(part => (long)part.Length) != CompletedDepth[CompletedHash].size) Errors.Enqueue("Depth parts do not add up to the declared size");
                    }
                    else if (!depthParts.IsEmpty) Errors.Enqueue("Depth parts sent but no depth video declared");
                    Stored[CompletedHash] = CompletedSize;
                    Completed.Enqueue(CompletedHash);
                    Reply(context, 202, "{\"validating\":true,\"size\":" + CompletedSize + "}");
                }
            }

            string Plan(ConcurrentDictionary<int, byte[]> parts, ConcurrentDictionary<int, byte[]> depthParts)
            {
                Parts = parts; DepthParts = depthParts;
                return "{\"complete\":false,\"chunkSize\":8388608,\"nextPart\":1,\"parallelParts\":3,\"uploadedParts\":[" +
                    string.Join(",", parts.Keys.OrderBy(key => key)) + "],\"depthParts\":[" + string.Join(",", depthParts.Keys.OrderBy(key => key)) + "]}";
            }

            static void Reply(HttpListenerContext context, int status, string json)
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                context.Response.Close();
            }

            public void Dispose() { PartGate.Set(); listener.Close(); thread.Join(1000); }
        }

        sealed class Noise : MonoBehaviour
        {
            Texture2D texture;
            byte[] bytes;
            readonly System.Random random = new(1);
            void Awake()
            {
                texture = new Texture2D(240, 135, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
                bytes = new byte[240 * 135 * 4];
            }
            void Update() { random.NextBytes(bytes); texture.LoadRawTextureData(bytes); texture.Apply(false); }
            void OnGUI() { if (Event.current.type == EventType.Repaint) GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), texture); }
            void OnDestroy() => Destroy(texture);
        }

        GameObject scene;
        FakeService service;
        string directory;
        LogGuard log;

        [SetUp]
        public void SetUp() => log = new LogGuard();

        [TearDown]
        public void TearDown()
        {
            Object.Destroy(scene);
            if (RecordingUploader.Existing != null) Object.Destroy(RecordingUploader.Existing.gameObject);
            if (ScreenRecorder.Existing != null) Object.Destroy(ScreenRecorder.Existing.gameObject);
            service?.Dispose();
            log.AssertClean();
        }

        [UnityTest, Timeout(120000)]
        public IEnumerator UploadsSealedPartsWhileRecordingAndReassemblesTheFinalFile()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            service = new FakeService();
            directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", "upload-" + Guid.NewGuid().ToString("N"));
            scene = new GameObject("Upload fixture", typeof(Camera), typeof(AudioListener), typeof(Noise));

            var recorder = ScreenRecorder.Instance;
            recorder.OutputDirectory = directory;
            var uploader = RecordingUploader.Instance;
            uploader.Configure(service.Origin, "test-key", "test-app_1.0", requireConsent: false);
            Assert.That(recorder.Tags[RecordingUploader.AppTag], Is.EqualTo("test-app_1.0"));
            string saved = null;
            recorder.Saved += path => saved = path;
            recorder.Failed += message => Assert.Fail(message);
            Assert.That(recorder.StartRecording(), Is.True, recorder.LastError);

            // About 13 Mbit/s: two sealed parts take roughly ten seconds.
            var start = Time.realtimeSinceStartup;
            while (!service.Parts.ContainsKey(2) && Time.realtimeSinceStartup - start < 45) yield return null;
            Assert.That(service.Parts.Keys, Has.Member(2), $"Part two should upload while recording ({new FileInfo(recorder.LastPath + ".partial").Length} bytes written, " +
                $"{string.Join(", ", uploader.Recordings.Select(value => value.Name + " " + value.State))}).");
            Assert.That(service.Parts.Keys, Has.No.Member(1), "Part one holds headers that change until finalized.");
            var stoppedAt = service.Now;
            recorder.StopRecording();

            while (saved == null) yield return null;
            var entry = uploader.Recordings.First(value => value.Path == saved);
            while (entry.State != UploadState.Synced && entry.State != UploadState.Rejected && entry.State != UploadState.WaitingToRetry && Time.realtimeSinceStartup - start < 100)
                yield return null;
            Assert.That(service.Errors, Is.Empty);
            Assert.That(entry.State, Is.EqualTo(UploadState.Synced));
            Assert.That(service.Authorization, Is.EqualTo("Bearer test-key"));
            Assert.That(service.App, Is.EqualTo("test-app_1.0"));
            Assert.That(service.PartTimes[2], Is.LessThan(stoppedAt));

            var file = File.ReadAllBytes(saved);
            var reassembled = service.Parts.OrderBy(part => part.Key).SelectMany(part => part.Value).ToArray();
            Assert.That(reassembled.Length, Is.EqualTo(file.Length));
            Assert.That(reassembled.SequenceEqual(file), Is.True, "Sealed parts changed after upload.");
            using (var sha = SHA256.Create())
                Assert.That(service.CompletedHash, Is.EqualTo(BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant()));
            // The service checks RECORDING_KEY against the uploading key; this is its documented format for "test-key".
            const string fingerprint = "237b69abeafe69e117ffb09a04831c0efc9fb9ed64409a55a50f229825345bff";
            Assert.That(RecordingUploader.KeyFingerprint("test-key"), Is.EqualTo(fingerprint));
            Assert.That(Encoding.ASCII.GetString(file), Does.Contain("RECORDING_APP").And.Contain("test-app_1.0")
                .And.Contain(RecordingUploader.KeyTag).And.Contain(fingerprint).And.Not.Contain("test-key"));
            Assert.That(RecordingLibrary.Sharing, Is.SameAs(uploader));
            Directory.Delete(directory, true);
        }

        // A recording's depth video is part of its entry and of its upload: its parts go in the recording's own session after
        // the recording's, and one completion names both, so the service accepts or refuses the pair together. The library and
        // uploader list the recording alone.
        [UnityTest, Timeout(120000)]
        public IEnumerator DepthVideoUploadsInItsRecordingsSessionAsOneEntry()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            service = new FakeService();
            directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", "upload-" + Guid.NewGuid().ToString("N"));
            scene = new GameObject("Upload fixture", typeof(Camera), typeof(AudioListener));
            scene.tag = "MainCamera";
            var recorder = ScreenRecorder.Instance;
            recorder.OutputDirectory = directory;
            recorder.RecordDepth = true;
            var uploader = RecordingUploader.Instance;
            uploader.Configure(service.Origin, "test-key", "test-app_1.0", requireConsent: false);
            var saved = new System.Collections.Generic.List<string>();
            recorder.Saved += saved.Add;
            yield return Record(recorder, Path.Combine(directory, "deep.webm"), saved);
            var depthPath = DepthVideo.PathFor(saved[0]);
            Assert.That(File.Exists(depthPath), Is.True);

            yield return WaitFor(() => uploader.Recordings.Any(value => value.Path == saved[0]), 10);
            var entry = uploader.Recordings.First(value => value.Path == saved[0]);
            Assert.That(entry.DepthPath, Is.EqualTo(depthPath));
            yield return WaitFor(() => entry.State is UploadState.Synced or UploadState.Rejected or UploadState.WaitingToRetry, 60);
            Assert.That(entry.State, Is.EqualTo(UploadState.Synced), Describe(uploader));
            Assert.That(uploader.Recordings.Count(value => value.Path.StartsWith(directory)), Is.EqualTo(1), "The depth video has no entry of its own.");
            var depth = File.ReadAllBytes(depthPath);
            string depthHash;
            using (var stream = File.OpenRead(depthPath)) depthHash = RecordingUploader.Hash(stream, default);
            Assert.That(service.Completed.ToArray(), Is.EqualTo(new[] { entry.Hash }), "One completion, for the pair.");
            Assert.That(service.CompletedDepth.TryGetValue(entry.Hash, out var declared), Is.True, "The completion names the depth video.");
            Assert.That(declared, Is.EqualTo((depthHash, (long)depth.Length)));
            Assert.That(service.DepthParts.OrderBy(part => part.Key).SelectMany(part => part.Value).SequenceEqual(depth), Is.True,
                "Its parts, sent in the recording's session, reassemble it.");
            Assert.That(service.Checked.Distinct(), Is.EqualTo(new[] { entry.Hash }), "Nothing is uploaded or checked under the depth video's own hash.");
            Assert.That(service.Errors, Is.Empty);

            var library = new RecordingLibrary(directory);
            library.Refresh();
            yield return WaitFor(() => library.Recordings.Count > 0, 10);
            Assert.That(library.Recordings.Select(value => value.Path), Is.EqualTo(new[] { saved[0] }));
            Assert.That(library.Recordings[0].DepthPath, Is.EqualTo(depthPath));
            Directory.Delete(directory, true);
        }

        // Files without this app's tags are never sent unless Uploadable accepts their tags, and a rejection keeps the
        // service's reason for the player to see.
        [UnityTest, Timeout(120000)]
        public IEnumerator UntaggedFilesStayLocalAndRejectionsExplainWhy()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            service = new FakeService { Rejection = "{\"error\":\"Recording validation failed\",\"reason\":\"key_mismatch\",\"detail\":\"Recording key does not match\"}" };
            directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", "upload-" + Guid.NewGuid().ToString("N"));
            scene = new GameObject("Upload fixture", typeof(Camera), typeof(AudioListener));
            log.Allow("Recording upload rejected");
            var recorder = ScreenRecorder.Instance;
            recorder.OutputDirectory = directory;
            var saved = new System.Collections.Generic.List<string>();
            recorder.Saved += saved.Add;
            var paths = new[] { Path.Combine(directory, "untagged.webm"), Path.Combine(directory, "legacy.webm"), Path.Combine(directory, "tagged.webm") };
            for (var i = 0; i < paths.Length; ++i)
            {
                // The first two recordings predate the uploader, like recordings saved before uploads were set up. The
                // second carries a tag of the game's own that the service also accepts.
                if (i == 1) recorder.Tags["LEGACY_MARKER"] = "yes";
                if (i == 2)
                {
                    var configured = RecordingUploader.Instance;
                    configured.Uploadable = tags => configured.HasUploadTags(tags) || tags.Any(tag => tag.Key == "LEGACY_MARKER" && tag.Value == "yes");
                    configured.Configure(service.Origin, "test-key", "test-app_1.0", requireConsent: false);
                }
                Assert.That(recorder.StartRecordingTo(paths[i]), Is.True, recorder.LastError);
                var begin = Time.realtimeSinceStartup;
                while (Time.realtimeSinceStartup - begin < 1.2f) yield return null;
                recorder.StopRecording();
                while (saved.Count <= i && Time.realtimeSinceStartup - begin < 30) yield return null;
                while (recorder.IsBusy) yield return null;
            }
            var uploader = RecordingUploader.Instance;
            uploader.Refresh();
            RecordingUpload Entry(string name) => uploader.Recordings.FirstOrDefault(entry => entry.Name == name);
            var start = Time.realtimeSinceStartup;
            while ((Entry("untagged.webm")?.State != UploadState.NotUploadable || Entry("legacy.webm")?.State != UploadState.Rejected ||
                Entry("tagged.webm")?.State != UploadState.Rejected) && Time.realtimeSinceStartup - start < 60) yield return null;
            var untagged = Entry("untagged.webm");
            var legacy = Entry("legacy.webm");
            var tagged = Entry("tagged.webm");
            Assert.That(RecordingTags.Read(untagged.Path).Select(tag => tag.Key), Has.None.EqualTo(RecordingUploader.KeyTag));
            var tags = RecordingTags.Read(tagged.Path);
            Assert.That(tags, Does.Contain(new System.Collections.Generic.KeyValuePair<string, string>(RecordingUploader.KeyTag, RecordingUploader.KeyFingerprint("test-key"))));
            Assert.That(tags, Does.Contain(new System.Collections.Generic.KeyValuePair<string, string>(RecordingUploader.AppTag, "test-app_1.0")));
            Assert.That(untagged?.State, Is.EqualTo(UploadState.NotUploadable), string.Join(", ", uploader.Recordings.Select(value => value.Name + " " + value.State)));
            Assert.That(untagged.Hash, Is.Empty, "An untagged file is not even hashed for upload.");
            Assert.That(uploader.GetStatus(untagged.Path).State, Is.EqualTo(SharingState.NotUploadable));
            Assert.That(legacy.State, Is.EqualTo(UploadState.Rejected), "A recording the Uploadable predicate accepts is sent.");
            Assert.That(tagged.State, Is.EqualTo(UploadState.Rejected));
            Assert.That(tagged.Detail, Is.EqualTo("Recording key does not match (key_mismatch)"));
            var status = uploader.GetStatus(tagged.Path);
            Assert.That((status.State, status.Label, status.Detail), Is.EqualTo((SharingState.Rejected, "Rejected", tagged.Detail)));
            Assert.That(service.Checked.Distinct(), Is.EquivalentTo(new[] { legacy.Hash, tagged.Hash }));
            Assert.That(service.Errors, Is.Empty);
            Directory.Delete(directory, true);
        }

        IEnumerator Record(ScreenRecorder recorder, string path, System.Collections.Generic.List<string> saved)
        {
            var count = saved.Count;
            Assert.That(recorder.StartRecordingTo(path), Is.True, recorder.LastError);
            var begin = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - begin < 1.2f) yield return null;
            recorder.StopRecording();
            while (saved.Count == count && Time.realtimeSinceStartup - begin < 30) yield return null;
            Assert.That(saved, Has.Count.EqualTo(count + 1), recorder.LastError);
        }

        static IEnumerator WaitFor(Func<bool> condition, float seconds)
        {
            var start = Time.realtimeSinceStartup;
            while (!condition() && Time.realtimeSinceStartup - start < seconds) yield return null;
        }

        static string Describe(RecordingUploader uploader) => string.Join(", ", uploader.Recordings.Select(value => value.Name + " " + value.State + " " + value.Detail));

        // A service without progressive uploads still receives every finished recording, uploaded by hash.
        [UnityTest, Timeout(120000)]
        public IEnumerator ServicesWithoutProgressiveUploadsReceiveFinishedRecordings()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            service = new FakeService { Progressive = false };
            directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", "upload-" + Guid.NewGuid().ToString("N"));
            scene = new GameObject("Upload fixture", typeof(Camera), typeof(AudioListener));
            var recorder = ScreenRecorder.Instance;
            recorder.OutputDirectory = directory;
            var uploader = RecordingUploader.Instance;
            uploader.Configure(service.Origin, "test-key", "test-app_1.0", requireConsent: false);
            var saved = new System.Collections.Generic.List<string>();
            recorder.Saved += saved.Add;
            yield return Record(recorder, Path.Combine(directory, "finished.webm"), saved);
            var entry = uploader.Recordings.First(value => value.Path == saved[0]);
            yield return WaitFor(() => entry.State is UploadState.Synced or UploadState.Rejected or UploadState.WaitingToRetry, 60);
            Assert.That(entry.State, Is.EqualTo(UploadState.Synced), Describe(uploader));
            Assert.That(service.MissingProgressive, Is.EqualTo(1), "Only the first upload tries the progressive route.");
            var file = File.ReadAllBytes(saved[0]);
            Assert.That(service.Parts.OrderBy(part => part.Key).SelectMany(part => part.Value).SequenceEqual(file), Is.True);
            Assert.That(service.CompletedHash, Is.EqualTo(entry.Hash));
            Assert.That(service.Errors, Is.Empty);
            Directory.Delete(directory, true);
        }

        // Recordings found in the folder (made before uploads were set up, or copied there) have no progressive upload. After
        // the uploader restarts they still upload by hash, and the progressive route stays available for new recordings.
        [UnityTest, Timeout(120000)]
        public IEnumerator FoundRecordingsUploadByHashAfterRestart()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            service = new FakeService();
            directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", "upload-" + Guid.NewGuid().ToString("N"));
            scene = new GameObject("Upload fixture", typeof(Camera), typeof(AudioListener));
            var recorder = ScreenRecorder.Instance;
            recorder.OutputDirectory = directory;
            var saved = new System.Collections.Generic.List<string>();
            recorder.Saved += saved.Add;
            yield return Record(recorder, Path.Combine(directory, "found.webm"), saved);

            var uploader = RecordingUploader.Instance;
            uploader.UploadAllowed = () => false;
            uploader.Configure(service.Origin, "test-key", "test-app_1.0", requireConsent: false);
            yield return WaitFor(() => uploader.Recordings.Any(value => value.Path == saved[0]), 10);
            uploader.SetConsent(true); // Saves the found file's record.
            Object.Destroy(uploader.gameObject);
            yield return null;

            uploader = RecordingUploader.Instance;
            uploader.Uploadable = _ => true; // Recorded before the uploader set its tags.
            uploader.Configure(service.Origin, "test-key", "test-app_1.0", requireConsent: false);
            yield return WaitFor(() => uploader.Recordings.Any(value => value.Path == saved[0]), 10);
            var entry = uploader.Recordings.First(value => value.Path == saved[0]);
            yield return WaitFor(() => entry.State is UploadState.Synced or UploadState.Rejected or UploadState.WaitingToRetry, 60);
            Assert.That(entry.State, Is.EqualTo(UploadState.Synced), Describe(uploader));
            Assert.That(service.NotFound, Is.Zero, "A found recording has no progressive upload to resume.");
            Assert.That(service.CompletedHash, Is.EqualTo(entry.Hash));
            Assert.That(service.Errors, Is.Empty);
            Directory.Delete(directory, true);
        }

        // Checking on a recording the service is still validating does not wait for another recording's upload.
        [UnityTest, Timeout(120000)]
        public IEnumerator ValidationFinishesWhileAnotherRecordingUploads()
        {
            if (!ScreenRecorder.IsSupported(out var error)) Assert.Ignore(error);
            service = new FakeService { Validated = false };
            directory = Path.Combine(Path.GetTempPath(), "NativeRuntimeRecorderTests", "upload-" + Guid.NewGuid().ToString("N"));
            scene = new GameObject("Upload fixture", typeof(Camera), typeof(AudioListener));
            var recorder = ScreenRecorder.Instance;
            recorder.OutputDirectory = directory;
            var uploader = RecordingUploader.Instance;
            uploader.Configure(service.Origin, "test-key", "test-app_1.0", requireConsent: false);
            var saved = new System.Collections.Generic.List<string>();
            recorder.Saved += saved.Add;
            yield return Record(recorder, Path.Combine(directory, "first.webm"), saved);
            var first = uploader.Recordings.First(value => value.Path == saved[0]);
            yield return WaitFor(() => first.State == UploadState.Validating, 30);
            Assert.That(first.State, Is.EqualTo(UploadState.Validating), Describe(uploader));

            service.PartGate.Reset();
            yield return Record(recorder, Path.Combine(directory, "second.webm"), saved);
            var second = uploader.Recordings.First(value => value.Path == saved[1]);
            yield return WaitFor(() => second.State == UploadState.Uploading, 30);
            Assert.That(second.State, Is.EqualTo(UploadState.Uploading), Describe(uploader));
            service.Validated = true;
            yield return WaitFor(() => first.State == UploadState.Synced, 15);
            Assert.That(first.State, Is.EqualTo(UploadState.Synced), Describe(uploader));
            Assert.That(second.State, Is.EqualTo(UploadState.Uploading), "The second upload is still held.");

            service.PartGate.Set();
            yield return WaitFor(() => second.State is UploadState.Synced or UploadState.Rejected or UploadState.WaitingToRetry, 30);
            Assert.That(second.State, Is.EqualTo(UploadState.Synced), Describe(uploader));
            Assert.That(service.Errors, Is.Empty);
            Directory.Delete(directory, true);
        }
    }
}
