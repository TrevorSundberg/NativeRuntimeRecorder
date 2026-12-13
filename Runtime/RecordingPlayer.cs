using System;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Video;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// Plays a recording (or any video Unity supports) into <see cref="Texture"/>, for building an in-game video library.
    /// VP9/Opus WebM files, which Unity's VideoPlayer cannot decode on most platforms, use the recorder's own decoder on a
    /// worker thread; other formats fall back to Unity's VideoPlayer. Sources are file paths or http(s) URLs.
    /// </summary>
    [AddComponentMenu("Native Runtime Recorder/Recording Player")]
    public sealed class RecordingPlayer : MonoBehaviour
    {
        [SerializeField] bool autoplay = true, loop = true, muted;
        [SerializeField, Range(0, 1)] float volume = 1;

        /// <summary>Raised when playback state, duration or position (in 0.5% steps) changes.</summary>
        public event Action Changed;
        VideoPlayer player;
        AudioSource audioSource;
        AudioClip streamedAudio;
        WebMPlayback webm;
        static readonly int UProperty = Shader.PropertyToID("_U"), VProperty = Shader.PropertyToID("_V");
        Texture2D y, u, v;
        Material conversion;
        RenderTexture texture;
        UnityWebRequest download;
        string temporaryFile, source;
        bool opened, prepared, playing, wantPlaying, seeking;
        double baseTime, startedAt;
        int sourceRevision;
        float publishedPosition = -1;

        /// <summary>
        /// The video image at the video's own resolution: the same texture throughout, resized when a video of another size
        /// opens. Black when nothing is open.
        /// </summary>
        public Texture Texture => texture;
        public bool Autoplay { get => autoplay; set => autoplay = value; }
        public bool Loop { get => loop; set { loop = value; player.isLooping = value; } }
        public bool Muted { get => muted; set { muted = value; audioSource.mute = value; } }
        public float Volume { get => volume; set => volume = Mathf.Clamp01(value); }
        public bool IsOpen => opened;
        public bool Prepared => prepared;
        public bool Playing => playing;
        public bool Ended { get; private set; }
        public double Duration { get; private set; }
        public string LastError { get; private set; }
        /// <summary>Playback position from 0 to 1.</summary>
        public float Position => Duration > 0 ? (float)(CurrentTime / Duration) : 0;
        public double CurrentTime
        {
            get => !prepared ? baseTime : webm != null ? Math.Min(Duration, baseTime + (playing ? AudioSettings.dspTime - startedAt : 0)) : player.time;
            set
            {
                if (double.IsNaN(value) || double.IsInfinity(value)) throw new ArgumentOutOfRangeException(nameof(value));
                if (!prepared) return;
                Ended = false;
                baseTime = Math.Clamp(value, 0, Math.Max(0, Duration - .001));
                if (webm != null) { audioSource.Stop(); playing = false; seeking = true; webm.Seek(baseTime); }
                else { player.Pause(); playing = false; seeking = true; player.time = baseTime; }
                Publish();
            }
        }

        void Awake() => Initialize();

        // Awake/Update/OnDestroy do not run in edit mode, so the Editor's video library drives a hidden player through these.
        internal void Initialize()
        {
            if (texture != null) return;
            // Resized to each video; black and tiny until one opens.
            texture = new RenderTexture(1, 1, 0) { name = "Recording player" };
            texture.Create(); ClearTexture();
            conversion = new Material(Resources.Load<Shader>("NativeRuntimeRecorderVideo"));
            audioSource = gameObject.AddComponent<AudioSource>();
            audioSource.playOnAwake = false; audioSource.spatialBlend = 0; audioSource.mute = muted;
            player = gameObject.AddComponent<VideoPlayer>();
            player.playOnAwake = false; player.waitForFirstFrame = true; player.isLooping = loop;
            player.renderMode = VideoRenderMode.RenderTexture; player.targetTexture = texture;
            player.aspectRatio = VideoAspectRatio.FitInside;
            player.audioOutputMode = VideoAudioOutputMode.AudioSource; player.controlledAudioTrackCount = 1;
            player.SetTargetAudioSource(0, audioSource);
            player.prepareCompleted += PreparedUnity;
            player.loopPointReached += EndUnity;
            player.seekCompleted += SeekUnity;
            player.frameReady += FrameUnity;
            player.errorReceived += ErrorUnity;
        }

        /// <summary>Opens a local file path or an http(s) URL. Remote WebM files are downloaded to a temporary file first.</summary>
        public async void Open(string path)
        {
            Close();
            var request = sourceRevision;
            source = path; opened = true; wantPlaying = autoplay; LastError = null;
            try
            {
                var remote = Uri.TryCreate(path, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");
                if (Path.GetExtension(remote ? uri.AbsolutePath : path).Equals(".webm", StringComparison.OrdinalIgnoreCase))
                {
                    if (remote)
                    {
                        var file = Path.Combine(Application.temporaryCachePath, "video-" + Guid.NewGuid().ToString("N") + ".webm");
                        using var transfer = UnityWebRequest.Get(uri.AbsoluteUri);
                        transfer.downloadHandler = new DownloadHandlerFile(file) { removeFileOnAbort = true };
                        download = transfer;
                        try
                        {
                            var operation = transfer.SendWebRequest();
                            while (!operation.isDone) await System.Threading.Tasks.Task.Yield();
                            if (request != sourceRevision) return;
                            if (transfer.result != UnityWebRequest.Result.Success) throw new IOException(transfer.error);
                            temporaryFile = file; path = file;
                        }
                        finally
                        {
                            if (download == transfer) download = null;
                            if (temporaryFile != file && File.Exists(file)) File.Delete(file);
                        }
                    }
                    webm = new WebMPlayback(path);
                }
                else OpenUnity(path);
                Publish();
            }
            catch (Exception error) { if (request == sourceRevision) Fail(error.Message); }
        }

        void OpenUnity(string path)
        {
            audioSource.loop = false; audioSource.clip = null;
            player.sendFrameReadyEvents = true;
            player.url = path; player.Prepare();
        }
        void PreparedUnity(VideoPlayer sender)
        {
            if (!opened || webm != null) return;
            Duration = player.length;
            if (player.width != texture.width || player.height != texture.height)
            {
                player.targetTexture = null;
                Resize((int)player.width, (int)player.height);
                player.targetTexture = texture;
            }
            player.Play(); // Decode the first image even when autoplay is disabled.
        }
        void FrameUnity(VideoPlayer sender, long frame)
        {
            if (!opened || webm != null) return;
            player.sendFrameReadyEvents = false;
            prepared = true; seeking = false; playing = wantPlaying;
            if (!wantPlaying) player.Pause();
            Publish();
        }
        void EndUnity(VideoPlayer sender)
        {
            if (!loop) { Ended = true; playing = wantPlaying = false; }
            Publish();
        }
        void SeekUnity(VideoPlayer sender)
        {
            // Seek completion precedes presentation; decode the destination image before acknowledging it in FrameUnity.
            player.sendFrameReadyEvents = true;
            player.Play();
        }
        void ErrorUnity(VideoPlayer sender, string error) => Fail(error);
        void Fail(string error)
        {
            LastError = error; playing = wantPlaying = false; audioSource.Stop();
            Debug.LogWarning("Video playback failed: " + error, this); Publish();
        }

        public void Close()
        {
            ++sourceRevision;
            download?.Abort(); download = null;
            opened = prepared = playing = wantPlaying = seeking = false; Ended = false;
            audioSource.Stop(); player.Stop();
            webm?.Dispose(); webm = null;
            if (temporaryFile != null) { File.Delete(temporaryFile); temporaryFile = null; }
            baseTime = Duration = 0; source = null; LastError = null;
            ClearTexture(); Publish();
        }

        public void Play() => SetPlaying(true);
        public void Pause() => SetPlaying(false);
        public void SetPlaying(bool value)
        {
            if (!opened) return;
            wantPlaying = value;
            if (!prepared || seeking) return;
            if (value && Ended) { CurrentTime = 0; return; }
            if (playing == value) return;
            if (webm != null)
            {
                baseTime = CurrentTime; startedAt = AudioSettings.dspTime;
                if (value && webm.HasAudio) audioSource.UnPause();
                else audioSource.Pause();
            }
            else if (value) player.Play(); else player.Pause();
            playing = value; Publish();
        }

        /// <summary>Pauses and seeks to a position from 0 to 1.</summary>
        public void Seek(float position)
        {
            if (float.IsNaN(position)) throw new ArgumentOutOfRangeException(nameof(position));
            Pause(); CurrentTime = Mathf.Clamp01(position) * Math.Max(0, Duration - .05);
        }

        void Update() => Tick();

        internal void Tick()
        {
            if (!opened || LastError != null) return;
            audioSource.volume = volume;
            if (webm != null)
            {
                if (webm.Error != null) { Fail(webm.Error); return; }
                if (webm.Unsupported) { webm.Dispose(); webm = null; OpenUnity(temporaryFile ?? source); return; }
                if (!webm.Ready) return;
                PreparePlanes();
                if (webm.Upload(y, u, v))
                {
                    var previous = RenderTexture.active;
                    // Set on every frame: a shader reload (an asset refresh in the Editor) resets the material.
                    conversion.SetTexture(UProperty, u); conversion.SetTexture(VProperty, v);
                    Graphics.Blit(y, texture, conversion);
                    RenderTexture.active = previous;
                }
                if (!prepared || seeking)
                {
                    prepared = true; seeking = false; Duration = webm.Duration;
                    startedAt = AudioSettings.dspTime;
                    if (webm.HasAudio)
                    {
                        if (streamedAudio == null) streamedAudio = AudioClip.Create("WebM stereo", 48000, 2, 48000, true, ReadAudio);
                        audioSource.clip = streamedAudio; audioSource.loop = true;
                        audioSource.Play(); if (!wantPlaying) audioSource.Pause();
                    }
                    playing = wantPlaying; Publish();
                }
                if (playing)
                {
                    var time = CurrentTime;
                    if (time >= Duration)
                    {
                        if (loop) CurrentTime = 0;
                        else { baseTime = Duration; playing = wantPlaying = false; Ended = true; audioSource.Stop(); Publish(); }
                    }
                    else webm.Request(time);
                }
            }
            if (Math.Abs(Position - publishedPosition) >= .005f) Publish();
        }

        void PreparePlanes()
        {
            if (y != null && y.width == webm.Width && y.height == webm.Height) return;
            Discard(y); Discard(u); Discard(v);
            y = Plane(webm.Width, webm.Height); u = Plane((webm.Width + 1) / 2, (webm.Height + 1) / 2); v = Plane(u.width, u.height);
            Resize(webm.Width, webm.Height);
        }

        void Resize(int width, int height)
        {
            if (width < 1 || height < 1 || width == texture.width && height == texture.height) return;
            texture.Release();
            texture.width = width; texture.height = height;
            texture.Create(); ClearTexture();
        }
        static Texture2D Plane(int width, int height) => new(width, height, TextureFormat.R8, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        void ReadAudio(float[] data) { var decoder = webm; if (decoder != null) decoder.ReadAudio(data); else Array.Clear(data, 0, data.Length); }
        void ClearTexture()
        {
            var previous = RenderTexture.active; RenderTexture.active = texture;
            GL.Clear(false, true, Color.black); RenderTexture.active = previous;
        }
        void Publish()
        {
            publishedPosition = Position;
            Changed?.Invoke();
        }

        void OnDisable() { if (opened) Close(); }
        void OnDestroy() => Release();

        internal void Release()
        {
            if (texture == null) return;
            ++sourceRevision; opened = false;
            download?.Abort();
            webm?.Dispose(); webm = null;
            if (temporaryFile != null) { File.Delete(temporaryFile); temporaryFile = null; }
            Discard(streamedAudio); Discard(y); Discard(u); Discard(v); Discard(conversion);
            texture.Release(); Discard(texture); texture = null;
        }

        static void Discard(UnityEngine.Object target)
        {
            if (target == null) return;
            if (Application.isPlaying) Destroy(target); else DestroyImmediate(target);
        }
    }
}
