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
            internal readonly ConcurrentDictionary<int, byte[]> Parts = new();
            internal readonly ConcurrentDictionary<int, long> PartTimes = new();
            internal readonly ConcurrentQueue<string> Errors = new();
            internal volatile string Authorization, App, CompletedHash;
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
                    try { Handle(context); }
                    catch (Exception error) { Errors.Enqueue(error.ToString()); Reply(context, 500, "{}"); }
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
                Match match;
                if ((match = Regex.Match(path, "^/api/videos/uploads/[a-f0-9]{32}/upload$")).Success)
                {
                    App = Regex.Match(Encoding.UTF8.GetString(body), "\"app\":\"([^\"]*)\"").Groups[1].Value;
                    Reply(context, 200, "{\"complete\":false,\"chunkSize\":8388608,\"nextPart\":1,\"parallelParts\":3,\"uploadedParts\":[" +
                        string.Join(",", Parts.Keys.OrderBy(key => key)) + "]}");
                }
                else if ((match = Regex.Match(path, "^/api/videos/uploads/[a-f0-9]{32}/parts/([0-9]+)$")).Success)
                {
                    var number = int.Parse(match.Groups[1].Value);
                    if (body.Length == 0 || body.Length > 8388608) Errors.Enqueue("Bad part length " + body.Length);
                    if (Parts.TryGetValue(number, out var prior) && !prior.SequenceEqual(body)) Errors.Enqueue("Part " + number + " changed");
                    Parts[number] = body; PartTimes.TryAdd(number, Now);
                    Reply(context, 200, "{\"receivedPart\":" + number + "}");
                }
                else if (Regex.IsMatch(path, "^/api/videos/uploads/[a-f0-9]{32}/complete$"))
                {
                    var json = Encoding.UTF8.GetString(body);
                    CompletedHash = Regex.Match(json, "\"hash\":\"([a-f0-9]{64})\"").Groups[1].Value;
                    CompletedSize = long.Parse(Regex.Match(json, "\"size\":([0-9]+)").Groups[1].Value);
                    Reply(context, 202, "{\"validating\":true,\"size\":" + CompletedSize + "}");
                }
                else if (Regex.IsMatch(path, "^/api/videos/[a-f0-9]{64}/upload$"))
                    Reply(context, 200, "{\"complete\":true,\"size\":" + CompletedSize + "}");
                else Reply(context, 404, "{}");
            }

            static void Reply(HttpListenerContext context, int status, string json)
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                context.Response.Close();
            }

            public void Dispose() { listener.Close(); thread.Join(1000); }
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

        [TearDown]
        public void TearDown()
        {
            Object.Destroy(scene);
            if (RecordingUploader.Existing != null) Object.Destroy(RecordingUploader.Existing.gameObject);
            if (ScreenRecorder.Existing != null) Object.Destroy(ScreenRecorder.Existing.gameObject);
            service?.Dispose();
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
            Assert.That(Encoding.ASCII.GetString(file), Does.Contain("RECORDING_APP").And.Contain("test-app_1.0"));
            Directory.Delete(directory, true);
        }
    }
}
