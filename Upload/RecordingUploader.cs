using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unity.Profiling;
using UnityEngine;

namespace NativeRuntimeRecorder.Upload
{
    public enum UploadState { Private, Recording, WaitingToSync, Preparing, Uploading, Validating, Synced, Rejected, WaitingToRetry, Paused, WaitingToSave, NotUploadable }

    /// <summary>One local recording and its cloud state. Main thread only.</summary>
    public sealed class RecordingUpload
    {
        public string Name { get; internal set; }
        public string Path { get; internal set; }
        public long Size { get; internal set; }
        public DateTime Modified => new(modified, DateTimeKind.Utc);
        public UploadState State { get; internal set; } = UploadState.Private;
        /// <summary>Upload progress from 0 to 1.</summary>
        public float Progress { get; internal set; }
        /// <summary>SHA-256 of the finished file, once hashed for upload.</summary>
        public string Hash { get; internal set; } = "";
        /// <summary>Why the recording was rejected or cannot be sent, or the last transfer error while retrying.</summary>
        public string Detail { get; internal set; }
        /// <summary>Its depth video, which uploads with it after the recording itself (see <see cref="DepthVideo"/>); null when none.</summary>
        public string DepthPath => source != null ? source.DepthPath : DepthVideo.Find(Path);
        internal long modified;
        internal double retryAt;
        internal int failures;
        internal ProgressiveRecording source;
        internal string uploadId;
        internal bool sessionKnown;
        internal readonly HashSet<int> received = new();
    }

    /// <summary>
    /// Consent-gated, resumable uploads of the recordings in <see cref="ScreenRecorder.OutputDirectory"/>. Manual recordings
    /// upload their sealed 8 MiB parts while still recording; other saved files upload after hashing. All network and file IO
    /// runs off the main thread. Configure it with <see cref="RecordingUploaderComponent"/> or <see cref="Configure"/>;
    /// without an endpoint and API key nothing is uploaded.
    /// </summary>
    [AddComponentMenu("")]
    public sealed class RecordingUploader : MonoBehaviour, IRecordingSharing
    {
        /// <summary>Tag written into recordings so the service can tell which app made them.</summary>
        public const string AppTag = "RECORDING_APP";
        /// <summary>Tag holding <see cref="KeyFingerprint"/> of the upload key, which the service checks against the uploading key.</summary>
        public const string KeyTag = "RECORDING_KEY";
        const int UploadPartSize = ProgressiveRecording.PartSize;
        static RecordingUploader instance;
        public static RecordingUploader Instance
        {
            get { if (instance == null) new GameObject("Recording Uploader").AddComponent<RecordingUploader>(); return instance; }
        }
        /// <summary>The uploader if one exists, without creating it.</summary>
        public static RecordingUploader Existing => instance;

        /// <summary>Raised when the list or any recording's state or progress changes.</summary>
        public event Action Changed;
        /// <summary>Raised when a recording is saved and the player was never asked for consent. Show UI, then call <see cref="SetConsent"/>.</summary>
        public event Action<RecordingUpload> ConsentRequested;
        /// <summary>Optional condition that pauses uploads while false (for example during online matches).</summary>
        public Func<bool> UploadAllowed { get; set; }
        /// <summary>Decides from a recording's tags whether the service would accept it. Recordings it refuses are marked
        /// Not uploadable and never sent. When unset, <see cref="HasUploadTags"/> decides. Set it to also accept tags of
        /// your own, such as those of recordings your game made before it used this uploader. Called on a worker thread.</summary>
        public Func<IReadOnlyList<KeyValuePair<string, string>>, bool> Uploadable { get; set; }
        public IReadOnlyList<RecordingUpload> Recordings => entries;
        public bool Configured => !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(apiKey);
        public bool Consent => !requireConsent || state.consent;
        public bool ConsentAsked => !requireConsent || state.consentAsked;
        public string AppId => appId;
        public string Directory => directory;
        /// <summary>Configured, consent is required, and the player has not answered yet.</summary>
        public bool ConsentPending => Configured && requireConsent && !state.consentAsked;
        public string ConsentMessage { get; set; } = DefaultConsentMessage;
        public const string DefaultConsentMessage = "May we upload your saved and future recordings? They may be shown publicly.";

        /// <summary>
        /// The upload key's fingerprint for the <see cref="KeyTag"/> tag: lowercase hex SHA-256 of "recording-key-v1\n" + key.
        /// Originals can be downloaded publicly, so the key itself is never written into a recording.
        /// </summary>
        public static string KeyFingerprint(string apiKey)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes("recording-key-v1\n" + apiKey));
            var text = new StringBuilder(hash.Length * 2);
            foreach (var value in hash) text.Append(value.ToString("x2"));
            return text.ToString();
        }

        public SharingStatus GetStatus(string path)
        {
            foreach (var entry in entries)
                if (string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase))
                    return new SharingStatus(Sharing(entry.State), entry.Progress, entry.Detail);
            return default;
        }

        internal static SharingState Sharing(UploadState state) => state switch
        {
            UploadState.Recording => SharingState.Recording,
            UploadState.WaitingToSync or UploadState.WaitingToSave => SharingState.WaitingToSync,
            UploadState.Preparing => SharingState.Preparing,
            UploadState.Uploading => SharingState.Uploading,
            UploadState.Validating => SharingState.Validating,
            UploadState.Synced => SharingState.Synced,
            UploadState.Rejected => SharingState.Rejected,
            UploadState.WaitingToRetry => SharingState.Retrying,
            UploadState.Paused => SharingState.Paused,
            UploadState.NotUploadable => SharingState.NotUploadable,
            _ => SharingState.Private,
        };

        sealed class CloudError : HttpRequestException
        {
            public readonly int Status;
            public readonly string Reason;
            public CloudError(int status, string reason = null) : base(reason ?? "Cloud returned HTTP " + status + ".")
            {
                Status = status; Reason = reason;
            }
        }
        [Serializable] sealed class Refusal { public string error, reason, detail; }
        [Serializable] internal sealed class Rejection { public string hash, reason; }
        [Serializable] internal sealed class FileState { public string name, uploadId, hash, depthHash; public long size, modified, depthSize; public bool notUploadable; }
        [Serializable] internal sealed class SavedState
        {
            public string clientId;
            public bool consent, consentAsked;
            public List<FileState> files = new();
            public List<string> synced = new(), rejected = new();
            public List<Rejection> rejections = new();

            internal string RejectionReason(string hash)
            {
                foreach (var rejection in rejections) if (rejection.hash == hash) return rejection.reason;
                return null;
            }
        }

        /// <summary>Where the upload state is saved; the Editor reads it to show upload status outside Play Mode.</summary>
        internal static string StatePath => System.IO.Path.Combine(Application.persistentDataPath, "NativeRuntimeRecorder", "uploads.json");
        [Serializable] sealed class Status
        {
            public bool complete, validating;
            public int chunkSize, nextPart, parallelParts;
            public int[] uploadedParts;
            public long size;
        }
        sealed class UploadProgress { internal long Bytes; }

        readonly List<RecordingUpload> entries = new();
        readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(30) };
        readonly UploadProgress uploadProgress = new();
        SavedState state = new();
        string statePath, directory, endpoint = "", apiKey = "", appId = "", keyFingerprint = "";
        bool requireConsent = true;
        CancellationTokenSource transfer, validationTransfer;
        bool running, scanning, rescan, lastEligible, progressiveAvailable = true;
        double nextScan, nextProgress;
        RecordingUpload uploading, checking;
        long depthUploadSize;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => instance = null;

        void Awake()
        {
            instance = this;
            DontDestroyOnLoad(gameObject);
            statePath = StatePath;
            if (File.Exists(statePath)) state = JsonUtility.FromJson<SavedState>(File.ReadAllText(statePath));
            // JsonUtility saves a null string as "": an empty upload ID means none, so found files upload by hash.
            foreach (var file in state.files) if (file.uploadId?.Length == 0) file.uploadId = null;
            if (string.IsNullOrEmpty(state.clientId)) { state.clientId = Guid.NewGuid().ToString("N"); Save(); }
            directory = ScreenRecorder.DefaultOutputDirectory();
            ScreenRecorder.Created += Attach;
            if (ScreenRecorder.Existing != null) Attach(ScreenRecorder.Existing);
        }

        /// <summary>Sets the service. An empty endpoint or key disables uploading.</summary>
        public void Configure(string endpoint, string apiKey, string appId = "", bool requireConsent = true)
        {
            this.endpoint = endpoint?.Trim().TrimEnd('/') ?? ""; this.apiKey = apiKey?.Trim() ?? ""; this.appId = appId?.Trim() ?? "";
            this.requireConsent = requireConsent;
            keyFingerprint = Configured ? KeyFingerprint(this.apiKey) : "";
            RecordingLibrary.Sharing = Configured ? this : RecordingLibrary.Sharing == (IRecordingSharing)this ? null : RecordingLibrary.Sharing;
            // Unity's Mono HttpClient uses HttpWebRequest: three parts plus a status request.
            if (Configured) ServicePointManager.FindServicePoint(new Uri(this.endpoint)).ConnectionLimit = 4;
            if (ScreenRecorder.Existing != null) Attach(ScreenRecorder.Existing);
            lastEligible = !Eligible;
            Refresh();
        }

        void Attach(ScreenRecorder recorder)
        {
            recorder.RecordingStarted -= RecordingStarted; recorder.Saved -= RecordingSaved;
            recorder.RecordingStarted += RecordingStarted; recorder.Saved += RecordingSaved;
            if (appId.Length > 0) recorder.Tags[AppTag] = appId; else recorder.Tags.Remove(AppTag);
            if (keyFingerprint.Length > 0) recorder.Tags[KeyTag] = keyFingerprint; else recorder.Tags.Remove(KeyTag);
            // A buffer that started before the uploader was configured would save recordings the service rejects.
            recorder.ApplyTags();
        }

        public void SetConsent(bool allowed)
        {
            state.consent = allowed; state.consentAsked = true; Save();
            if (!allowed) { transfer?.Cancel(); validationTransfer?.Cancel(); }
            foreach (var entry in entries)
                if (entry.State != UploadState.Synced && entry.State != UploadState.Rejected) entry.State = Consent ? UploadState.WaitingToSync : UploadState.Private;
            lastEligible = !Eligible;
            Publish();
        }

        bool InDirectory(string path) => System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) == System.IO.Path.GetFullPath(directory);

        void RecordingStarted(ProgressiveRecording source)
        {
            SyncDirectory();
            if (!InDirectory(source.Path)) return;
            var entry = new RecordingUpload
            {
                Name = System.IO.Path.GetFileName(source.Path), Path = source.Path, source = source,
                uploadId = progressiveAvailable ? Guid.NewGuid().ToString("N") : null,
                State = Consent ? UploadState.Recording : UploadState.Private,
            };
            FileRecord(entry.Name).uploadId = entry.uploadId; Save();
            entries.Insert(0, entry);
            Publish();
        }

        void RecordingSaved(string path)
        {
            SyncDirectory();
            Refresh();
            if (ConsentAsked || !InDirectory(path)) return;
            var entry = entries.Find(value => value.Path == path);
            if (entry != null) ConsentRequested?.Invoke(entry);
        }

        internal const string NotUploadableDetail = "Recorded without this game's upload tags (before uploads were set up), so the service would refuse it.";

        /// <summary>Whether <paramref name="tags"/> include a RECORDING_KEY tag and, when the uploader has an app ID, this
        /// app's RECORDING_APP tag: what the service requires. Any key fingerprint is accepted, because after a key
        /// rotation the service still accepts recordings made with an older key it allows.</summary>
        public bool HasUploadTags(IReadOnlyList<KeyValuePair<string, string>> tags)
        {
            bool key = false, app = appId.Length == 0;
            foreach (var tag in tags)
            {
                key |= tag.Key == KeyTag && tag.Value.Length > 0;
                app |= tag.Key == AppTag && tag.Value == appId;
            }
            return key && app;
        }

        bool Tagged(IReadOnlyList<KeyValuePair<string, string>> tags) => (Uploadable ?? HasUploadTags)(tags);

        static bool ReadyToUpload(RecordingUpload entry)
        {
            if (entry.source == null || entry.source.IsCompleted) return true;
            if (entry.source.FailedError != null || entry.uploadId == null) return false;
            return entry.source.Sealed / UploadPartSize > entry.received.Count + 1;
        }

        bool Eligible => Configured && Consent && (UploadAllowed?.Invoke() ?? true);

        /// <summary>Rescans the recording directory.</summary>
        public async void Refresh()
        {
            if (scanning) { rescan = true; return; }
            scanning = true;
            try
            {
                var folder = directory;
                var files = await Task.Run(() => System.IO.Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles("*.webm") : Array.Empty<FileInfo>());
                if (this == null) return;
                var found = new HashSet<string>(StringComparer.Ordinal);
                var depthSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files) if (DepthVideo.IsDepthPath(file.Name)) depthSizes[file.Name] = file.Length;
                foreach (var file in files)
                {
                    // Exports appear as .webm only after atomic finalization. A depth video uploads with its recording.
                    if (file.Length == 0 || DepthVideo.IsDepthPath(file.Name)) continue;
                    found.Add(file.FullName);
                    var entry = entries.Find(value => value.Path == file.FullName);
                    if (entry?.source != null)
                    {
                        entry.Size = file.Length; entry.modified = file.LastWriteTimeUtc.Ticks;
                        continue;
                    }
                    if (entry != null && entry.Size == file.Length && entry.modified == file.LastWriteTimeUtc.Ticks) continue;
                    if (entry != null) entries.Remove(entry);
                    var saved = FileRecord(file.Name);
                    entry = new RecordingUpload
                    {
                        Name = file.Name, Path = file.FullName, Size = file.Length, modified = file.LastWriteTimeUtc.Ticks,
                        State = Consent ? UploadState.WaitingToSync : UploadState.Private, uploadId = saved.uploadId,
                    };
                    // A cached hash is keyed by identity and immutable size/time; the service still verifies it.
                    if (saved.size == entry.Size && saved.modified == entry.modified)
                    {
                        if (saved.notUploadable) { entry.State = UploadState.NotUploadable; entry.Detail = NotUploadableDetail; }
                        else if (saved.hash?.Length == 64)
                        {
                            entry.Hash = saved.hash;
                            // Synced only with its depth video, when it has one.
                            var depthSynced = !depthSizes.TryGetValue(System.IO.Path.GetFileName(DepthVideo.PathFor(file.Name)), out var depthSize) ||
                                saved.depthHash?.Length == 64 && saved.depthSize == depthSize && (state.synced.Contains(saved.depthHash) || state.rejected.Contains(saved.depthHash));
                            if (state.synced.Contains(entry.Hash) && depthSynced) { entry.State = UploadState.Synced; entry.Progress = 1; }
                            else if (state.rejected.Contains(entry.Hash)) { entry.State = UploadState.Rejected; entry.Detail = state.RejectionReason(entry.Hash); }
                        }
                    }
                    entries.Add(entry);
                }
                entries.RemoveAll(entry => (entry.source == null || entry.source.IsCompleted) && !found.Contains(entry.Path));
                entries.Sort((a, b) => b.modified.CompareTo(a.modified));
                Publish();
            }
            catch (Exception error) { if (this != null) Warn("library", error); }
            finally { scanning = false; if (rescan && this != null) { rescan = false; Refresh(); } }
        }

        // Follows the recorder's OutputDirectory, which games may change at any time.
        void SyncDirectory()
        {
            var recorder = ScreenRecorder.Existing;
            if (recorder == null || recorder.OutputDirectory == directory) return;
            directory = recorder.OutputDirectory;
            Refresh();
        }

        static readonly ProfilerMarker UpdateMarker = new("NativeRuntimeRecorder.Upload");

        void Update()
        {
            using var scope = UpdateMarker.Auto();
            SyncDirectory();
            if (uploading != null && Time.realtimeSinceStartupAsDouble >= nextProgress)
            {
                nextProgress = Time.realtimeSinceStartupAsDouble + .25;
                var progress = (float)Math.Min(1, (double)Interlocked.Read(ref uploadProgress.Bytes) / Math.Max(1, depthUploadSize > 0 ? depthUploadSize : uploading.Size));
                if (progress != uploading.Progress) { uploading.Progress = progress; Publish(); }
            }
            var eligible = Eligible;
            if (!eligible) { transfer?.Cancel(); validationTransfer?.Cancel(); }
            if (eligible != lastEligible)
            {
                lastEligible = eligible;
                foreach (var entry in entries)
                    if (entry.State != UploadState.Synced && entry.State != UploadState.Rejected && entry.State != UploadState.Uploading &&
                        entry.State != UploadState.NotUploadable)
                    {
                        if (eligible && entry.State != UploadState.Validating) entry.retryAt = 0;
                        entry.State = !Consent ? UploadState.Private : eligible ? (entry.source != null && !entry.source.IsCompleted ? UploadState.Recording : UploadState.WaitingToSync) : UploadState.Paused;
                    }
                Publish();
            }
            if (!eligible || scanning) return;
            // Plain loops: this runs every frame and must not allocate.
            var now = Time.realtimeSinceStartupAsDouble;
            if (checking == null)
                foreach (var entry in entries)
                    if (entry.State == UploadState.Validating && entry.retryAt <= now) { Upload(entry, true); break; }
            if (running) return;
            if (now >= nextScan) { nextScan = now + 60; Refresh(); return; }
            foreach (var entry in entries)
                if (entry.State != UploadState.Synced && entry.State != UploadState.Rejected && entry.State != UploadState.Validating &&
                    entry.State != UploadState.NotUploadable && entry != checking && ReadyToUpload(entry) && entry.retryAt <= now) { Upload(entry); break; }
        }

        async void Upload(RecordingUpload entry, bool checkOnly = false)
        {
            var operation = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
            if (checkOnly) { checking = entry; validationTransfer = operation; }
            else { running = true; transfer = operation; }
            var cancellation = operation.Token;
            try
            {
                if (!checkOnly) { entry.State = UploadState.Preparing; Publish(); }
                RequireEligible(cancellation);
                var growing = entry.source != null && !entry.source.IsCompleted;
                // The service rejects recordings without this app's tags (for example, ones saved before uploads were set
                // up), so those are never sent.
                if (!checkOnly && !(entry.source != null ? Tagged(entry.source.Tags) : await Task.Run(() => Tagged(RecordingTags.Read(entry.Path)), cancellation)))
                {
                    var saved = FileRecord(entry.Name);
                    saved.notUploadable = true; saved.size = entry.Size; saved.modified = entry.modified; Save();
                    entry.State = UploadState.NotUploadable; entry.Detail = NotUploadableDetail;
                    return;
                }
                if (!growing && entry.source != null)
                {
                    var file = new FileInfo(entry.Path);
                    entry.Size = file.Length; entry.modified = file.LastWriteTimeUtc.Ticks;
                }
                // Finalized files stay write-locked through hashing and transfer; the native writer
                // guarantees that sealed ranges of a growing file never change.
                using var stream = growing ? null : new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 128 * 1024, true);
                if (stream != null && stream.Length != entry.Size) { Refresh(); return; }
                if (!growing && entry.Hash.Length == 0)
                {
                    entry.Hash = await Task.Run(() => Hash(stream, cancellation), cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    var saved = FileRecord(entry.Name);
                    saved.hash = entry.Hash; saved.size = entry.Size; saved.modified = entry.modified; Save();
                }
                if (state.synced.Contains(entry.Hash)) { await Finish(entry, checkOnly, cancellation); return; }
                RequireEligible(cancellation);
                var route = "/api/videos/" + (entry.uploadId != null && !checkOnly ? "uploads/" + entry.uploadId : entry.Hash);
                var status = entry.sessionKnown && !checkOnly
                    ? new Status { chunkSize = UploadPartSize, nextPart = 1, parallelParts = 3, uploadedParts = new List<int>(entry.received).ToArray() }
                    : await Request(HttpMethod.Post, route + "/upload", Json(UploadBody(entry.Name, entry.uploadId == null || checkOnly ? entry.Size : 0)), cancellation);
                if (!status.complete && !status.validating)
                {
                    // Expired staging rejoins the ordinary resumable outbox.
                    if (checkOnly) { entry.State = UploadState.WaitingToSync; entry.retryAt = 0; return; }
                    var chunkSize = status.chunkSize;
                    if ((entry.uploadId != null && chunkSize != UploadPartSize) || chunkSize < 5 * 1024 * 1024 || chunkSize > 16 * 1024 * 1024)
                        throw new InvalidDataException("Invalid cloud chunk size.");
                    var part = status.nextPart;
                    var available = growing ? entry.source.Sealed : entry.Size;
                    var partCount = (int)((available + chunkSize - 1) / chunkSize);
                    if (growing) entry.Size = available;
                    if (part < 1 || part > partCount + 1) throw new InvalidDataException("Invalid cloud upload position.");
                    var received = new HashSet<int>();
                    if (status.uploadedParts != null && status.uploadedParts.Length > 0)
                        foreach (var number in status.uploadedParts)
                            if (number < 1 || number > partCount || !received.Add(number)) throw new InvalidDataException("Invalid cloud part receipt.");
                    for (var number = 1; number < part; ++number) received.Add(number);
                    entry.received.Clear(); entry.received.UnionWith(received); entry.sessionKnown = true;
                    long acknowledged = 0;
                    foreach (var number in received) acknowledged += Math.Min(chunkSize, entry.Size - (long)(number - 1) * chunkSize);
                    Interlocked.Exchange(ref uploadProgress.Bytes, acknowledged);
                    entry.State = UploadState.Uploading; entry.Progress = (float)((double)acknowledged / Math.Max(1, entry.Size)); uploading = entry; Publish();
                    var concurrency = Math.Clamp(status.parallelParts, 1, 3);
                    var nextPart = growing ? 1 : 0; // Part one holds headers that change until the file is finalized.
                    var sourcePath = growing ? entry.source.PartialPath : entry.Path;
                    async Task SendParts()
                    {
                        while (true)
                        {
                            var number = Interlocked.Increment(ref nextPart);
                            if (number > partCount) return;
                            if (received.Contains(number)) continue;
                            var offset = (long)(number - 1) * chunkSize;
                            await Request(HttpMethod.Put, route + "/parts/" + number,
                                new UploadContent(sourcePath, offset, Math.Min(chunkSize, available - offset), uploadProgress, cancellation), cancellation).ConfigureAwait(false);
                            lock (entry.received) entry.received.Add(number);
                        }
                    }
                    await Task.Run(async () =>
                    {
                        var tasks = new Task[concurrency];
                        for (var worker = 0; worker < tasks.Length; ++worker) tasks[worker] = SendParts();
                        await Task.WhenAll(tasks).ConfigureAwait(false);
                    }, cancellation);
                    uploading = null;
                    if (growing) { entry.State = UploadState.Recording; return; }
                    entry.Progress = 1;
                    RequireEligible(cancellation);
                    status = await Request(HttpMethod.Post, route + "/complete", Json("{\"hash\":\"" + entry.Hash + "\",\"size\":" + entry.Size + "}"), cancellation);
                }
                if (status.validating)
                {
                    entry.State = UploadState.Validating; entry.Progress = 1;
                    entry.retryAt = Time.realtimeSinceStartupAsDouble + 3;
                    return;
                }
                if (!status.complete || status.size != entry.Size) throw new InvalidDataException("Cloud did not confirm the video.");
                state.synced.Add(entry.Hash); Save();
                entry.failures = 0; entry.Detail = null;
                await Finish(entry, checkOnly, cancellation);
            }
            // HttpClient disposal can surface a different exception while shutting down.
            catch (Exception) when (cancellation.IsCancellationRequested)
            {
                entry.sessionKnown = false;
                if (this != null) entry.State = Consent ? UploadState.Paused : UploadState.Private;
            }
            catch (CloudError error) when (error.Status == 404 && entry.uploadId != null && !entry.sessionKnown)
            {
                // Services without progressive uploads accept only finished files, uploaded by hash.
                progressiveAvailable = false;
                entry.uploadId = null;
                FileRecord(entry.Name).uploadId = null; Save();
                entry.State = entry.source != null && !entry.source.IsCompleted ? UploadState.WaitingToSave : UploadState.WaitingToSync;
            }
            catch (Exception error)
            {
                entry.sessionKnown = false;
                if (error is CloudError { Status: 415 } refused)
                {
                    state.rejected.Add(entry.Hash);
                    state.rejections.Add(new Rejection { hash = entry.Hash, reason = refused.Reason });
                    Save();
                    entry.State = UploadState.Rejected; entry.Detail = refused.Reason;
                    Debug.LogWarning($"Recording upload rejected ({entry.Name}): {refused.Reason ?? "no reason given"}");
                    return;
                }
                if (error is CloudError { Status: 422 }) entry.Hash = "";
                entry.State = UploadState.WaitingToRetry; entry.Detail = error.Message;
                entry.retryAt = Time.realtimeSinceStartupAsDouble + Math.Min(300, 5 * Math.Pow(2, Math.Min(entry.failures++, 6)));
                // Being offline is routine: the upload resumes by itself, so this is information, not a warning.
                Debug.Log($"Recording upload will retry ({entry.Name}): {error.Message}");
            }
            finally
            {
                operation.Dispose();
                if (checkOnly) { checking = null; validationTransfer = null; }
                else { uploading = null; transfer = null; running = false; }
                if (this != null) Publish();
            }
        }

        // The recording is confirmed; its depth video (if any) follows, and only then is the entry synced, so a recording and its
        // depth video share one entry and one status.
        async Task Finish(RecordingUpload entry, bool checkOnly, CancellationToken cancellation)
        {
            var depth = entry.DepthPath;
            var result = depth != null ? await SyncDepth(entry, depth, checkOnly, cancellation) : DepthResult.Done;
            if (result == DepthResult.Done) { entry.State = UploadState.Synced; entry.Progress = 1; }
            else if (result == DepthResult.Validating)
            {
                entry.State = UploadState.Validating; entry.Progress = 1;
                entry.retryAt = Time.realtimeSinceStartupAsDouble + 3;
            }
            // A status check found the depth video unsent: the next upload sends it.
            else { entry.State = UploadState.WaitingToSync; entry.retryAt = 0; }
        }

        enum DepthResult { Done, Validating, Unsent }

        // Uploads the depth video by its hash, naming the recording it belongs to. Done once the service has it (or refused it:
        // the recording stays shared without 3D). A status check (checkOnly) never sends parts.
        async Task<DepthResult> SyncDepth(RecordingUpload entry, string path, bool checkOnly, CancellationToken cancellation)
        {
            var saved = FileRecord(entry.Name);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 128 * 1024, true);
            var size = stream.Length;
            if (saved.depthHash?.Length != 64 || saved.depthSize != size)
            {
                saved.depthHash = await Task.Run(() => Hash(stream, cancellation), cancellation);
                saved.depthSize = size; Save();
            }
            var hash = saved.depthHash;
            if (state.synced.Contains(hash) || state.rejected.Contains(hash)) return DepthResult.Done;
            RequireEligible(cancellation);
            var route = "/api/videos/" + hash;
            var body = UploadBody(System.IO.Path.GetFileName(path), size, entry.Hash);
            try
            {
                var status = await Request(HttpMethod.Post, route + "/upload", Json(body), cancellation);
                if (!status.complete && !status.validating)
                {
                    if (checkOnly) return DepthResult.Unsent;
                    var chunkSize = status.chunkSize;
                    if (chunkSize < 5 * 1024 * 1024 || chunkSize > 16 * 1024 * 1024) throw new InvalidDataException("Invalid cloud chunk size.");
                    var partCount = (int)((size + chunkSize - 1) / chunkSize);
                    var received = new HashSet<int>(status.uploadedParts ?? Array.Empty<int>());
                    for (var number = 1; number < status.nextPart; ++number) received.Add(number);
                    entry.State = UploadState.Uploading; entry.Progress = 0; uploading = entry;
                    Interlocked.Exchange(ref uploadProgress.Bytes, 0);
                    depthUploadSize = size; Publish();
                    for (var number = 1; number <= partCount; ++number)
                    {
                        if (received.Contains(number)) continue;
                        var offset = (long)(number - 1) * chunkSize;
                        await Request(HttpMethod.Put, route + "/parts/" + number,
                            new UploadContent(path, offset, Math.Min(chunkSize, size - offset), uploadProgress, cancellation), cancellation);
                    }
                    uploading = null; depthUploadSize = 0;
                    RequireEligible(cancellation);
                    status = await Request(HttpMethod.Post, route + "/complete", Json("{\"hash\":\"" + hash + "\",\"size\":" + size + "}"), cancellation);
                }
                if (status.validating) return DepthResult.Validating;
                if (!status.complete || status.size != size) throw new InvalidDataException("Cloud did not confirm the depth video.");
                state.synced.Add(hash); Save();
                return DepthResult.Done;
            }
            catch (CloudError refused) when (refused.Status == 415)
            {
                state.rejected.Add(hash);
                state.rejections.Add(new Rejection { hash = hash, reason = refused.Reason });
                Save();
                entry.Detail = "Depth video rejected: " + (refused.Reason ?? "no reason given");
                Debug.LogWarning($"Depth video upload rejected ({entry.Name}): {refused.Reason ?? "no reason given"}");
                return DepthResult.Done;
            }
            finally { if (uploading == entry) { uploading = null; depthUploadSize = 0; } }
        }

        string UploadBody(string name, long size, string depthOf = null)
        {
            var body = new StringBuilder("{\"name\":").Append(Quote(name)).Append(",\"size\":").Append(size)
                .Append(",\"clientId\":\"").Append(state.clientId).Append("\",\"consentVersion\":1");
            if (appId.Length > 0) body.Append(",\"app\":").Append(Quote(appId));
            if (depthOf != null) body.Append(",\"depthOf\":\"").Append(depthOf).Append('"');
            return body.Append('}').ToString();
        }

        internal static string Quote(string value)
        {
            var result = new StringBuilder("\"");
            foreach (var c in value)
                if (c == '"' || c == '\\') result.Append('\\').Append(c);
                else if (c < ' ') result.Append("\\u").Append(((int)c).ToString("x4"));
                else result.Append(c);
            return result.Append('"').ToString();
        }

        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        internal static string Hash(Stream stream, CancellationToken cancellation)
        {
            stream.Position = 0;
            using var hash = SHA256.Create();
            var buffer = new byte[128 * 1024]; int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) != 0) { cancellation.ThrowIfCancellationRequested(); hash.TransformBlock(buffer, 0, read, buffer, 0); }
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
        }

        void RequireEligible(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Eligible) throw new OperationCanceledException(cancellation);
        }

        async Task<Status> Request(HttpMethod method, string route, HttpContent content, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, endpoint + route) { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                if (status != 415) throw new CloudError(status);
                // A rejection names its reason so the player (and the developer) can see why.
                var refusal = JsonUtility.FromJson<Refusal>(await response.Content.ReadAsStringAsync().ConfigureAwait(false) is { Length: > 0 } body && body[0] == '{' ? body : "{}");
                // For example "Recording key tag (RECORDING_KEY) missing (key_missing)".
                var reason = string.IsNullOrEmpty(refusal.detail) ? refusal.reason ?? refusal.error
                    : string.IsNullOrEmpty(refusal.reason) ? refusal.detail : refusal.detail + " (" + refusal.reason + ")";
                throw new CloudError(status, reason);
            }
            return JsonUtility.FromJson<Status>(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        FileState FileRecord(string name)
        {
            var saved = state.files.Find(value => value.name == name);
            if (saved == null) state.files.Add(saved = new FileState { name = name });
            return saved;
        }

        void Save()
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(statePath));
            state.files.RemoveAll(value => !File.Exists(System.IO.Path.Combine(directory, value.name)) &&
                !entries.Exists(entry => entry.Name == value.name));
            File.WriteAllText(statePath + ".tmp", JsonUtility.ToJson(state));
            File.Copy(statePath + ".tmp", statePath, true);
            File.Delete(statePath + ".tmp");
        }

        void Publish() => Changed?.Invoke();
        static void Warn(string name, Exception error) => Debug.LogWarning("Recording upload warning (" + name + "): " + error.Message);

        void OnDestroy()
        {
            ScreenRecorder.Created -= Attach;
            if (RecordingLibrary.Sharing == (IRecordingSharing)this) RecordingLibrary.Sharing = null;
            transfer?.Cancel(); validationTransfer?.Cancel(); http.Dispose();
            if (instance == this) instance = null;
        }

        // Fixed memory per in-flight part; network IO never resumes on Unity's main thread.
        sealed class UploadContent : HttpContent
        {
            readonly string path;
            readonly long offset, length;
            readonly UploadProgress progress;
            readonly CancellationToken cancellation;
            internal UploadContent(string path, long offset, long length, UploadProgress progress, CancellationToken cancellation)
            {
                this.path = path; this.offset = offset; this.length = length; this.progress = progress; this.cancellation = cancellation;
            }
            protected override bool TryComputeLength(out long value) { value = length; return true; }
            protected override async Task SerializeToStreamAsync(Stream destination, TransportContext context)
            {
                using var source = Open(path);
                source.Position = offset;
                var buffer = new byte[65536];
                var remaining = length;
                while (remaining > 0)
                {
                    var count = await source.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, remaining), cancellation).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException();
                    await destination.WriteAsync(buffer, 0, count, cancellation).ConfigureAwait(false);
                    Interlocked.Add(ref progress.Bytes, count);
                    remaining -= count;
                }
            }
            static FileStream Open(string path)
            {
                try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, true); }
                catch (FileNotFoundException) when (path.EndsWith(".partial", StringComparison.Ordinal))
                {
                    // Finalization can atomically rename between selecting and opening a part.
                    return new FileStream(path.Substring(0, path.Length - 8), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, true);
                }
            }
        }
    }
}
