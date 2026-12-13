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
        [Tooltip("Show recordings that have a depth video in 3D, turning with TiltTarget.")]
        [SerializeField] bool depth3D = true;
        [SerializeField] DepthViewSettings depthView = new();

        /// <summary>Raised when playback state, duration or position (in 0.5% steps) changes.</summary>
        public event Action Changed;
        VideoPlayer player;
        AudioSource audioSource;
        AudioClip streamedAudio;
        WebMPlayback webm;
        static readonly int UProperty = Shader.PropertyToID("_U"), VProperty = Shader.PropertyToID("_V"), DepthProperty = Shader.PropertyToID("_Depth"),
            RefinedProperty = Shader.PropertyToID("_Refined"), OffsetProperty = Shader.PropertyToID("_Offset"), FocusProperty = Shader.PropertyToID("_Focus"),
            StepsProperty = Shader.PropertyToID("_Steps"), EdgeBlurProperty = Shader.PropertyToID("_EdgeBlur"), AspectProperty = Shader.PropertyToID("_Aspect"),
            FilterRadiusProperty = Shader.PropertyToID("_FilterRadius"), ColorWeightProperty = Shader.PropertyToID("_ColorWeight");
        Texture2D y, u, v, depthPlane;
        Material conversion, depthViewMaterial;
        RenderTexture texture;
        // With a depth video: the decoded picture, and its depth rebuilt at the picture's resolution, which the 3D view combines.
        RenderTexture color, refined;
        bool refinedCurrent, composeNeeded;
        Vector2 tilt;
        // What the output shows, to redraw only when something changed (the tilt, or a setting changed in place).
        (Vector2 offset, float focus, float edgeBlur, int steps) shown = (new Vector2(float.NaN, 0), 0, 0, 0);
        (float filterRadius, float colorWeight, float focus) refinedWith;
        double lastTiltUpdate;
        string depthSource;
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
        /// <summary>The open recording has a depth video, so it can be shown in 3D.</summary>
        public bool HasDepth => webm != null && webm.HasDepth && webm.Ready;
        /// <summary>Show recordings that have a depth video in 3D (the default). Off shows them flat, like any other video.</summary>
        public bool Depth3D { get => depth3D; set { if (depth3D == value) return; depth3D = value; composeNeeded = true; Publish(); } }
        /// <summary>How the 3D view looks and moves. Changes apply on the next frame.</summary>
        public DepthViewSettings DepthView { get => depthView; set { depthView = value ?? new DepthViewSettings(); composeNeeded = true; } }
        /// <summary>
        /// Where the view should turn, -1 to 1 on each axis (+x: as if the viewer moved right, +y: up), such as the pointer's
        /// position over the picture; zero is straight on. The view follows it smoothly (<see cref="DepthViewSettings.Smoothing"/>).
        /// </summary>
        public Vector2 TiltTarget { get; set; }
        /// <summary>The current, smoothed turn. At zero the picture is exactly the video's.</summary>
        public Vector2 Tilt => tilt;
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

        /// <summary>Opens a local file path or an http(s) URL. Remote WebM files are downloaded to a temporary file first. A local
        /// recording's depth video (<c>Name.depth.webm</c>, see <see cref="DepthVideo"/>) opens with it.</summary>
        public void Open(string path) => Open(path, null);

        /// <summary>Opens a recording and its depth video (a path or URL; null finds a local one beside the recording).</summary>
        public async void Open(string path, string depthPath)
        {
            Close();
            var request = sourceRevision;
            source = path; opened = true; wantPlaying = autoplay; LastError = null;
            try
            {
                var remote = Uri.TryCreate(path, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");
                var webmSource = Path.GetExtension(remote ? uri.AbsolutePath : path).Equals(".webm", StringComparison.OrdinalIgnoreCase);
                if (webmSource || depthPath != null)
                {
                    if (remote)
                    {
                        var file = await Download(uri.AbsoluteUri, request);
                        if (file == null) return;
                        temporaryFile = file; path = file;
                    }
                    else depthPath ??= DepthVideo.Find(path);
                    if (depthPath != null && Uri.TryCreate(depthPath, UriKind.Absolute, out var depthUri) && (depthUri.Scheme == "http" || depthUri.Scheme == "https"))
                    {
                        // The depth video is small; without it the recording still plays, flat.
                        try { depthPath = await Download(depthUri.AbsoluteUri, request); }
                        catch (IOException error) { Debug.LogWarning("Depth video unavailable: " + error.Message, this); depthPath = null; }
                        if (request != sourceRevision) return;
                        depthSource = depthPath;
                    }
                    webm = new WebMPlayback(path, depthPath);
                }
                else OpenUnity(path);
                Publish();
            }
            catch (Exception error) { if (request == sourceRevision) Fail(error.Message); }
        }

        // Downloads to a temporary file; null when a newer Open or Close replaced the request.
        async System.Threading.Tasks.Task<string> Download(string url, int request)
        {
            var file = Path.Combine(Application.temporaryCachePath, "video-" + Guid.NewGuid().ToString("N") + ".webm");
            using var transfer = UnityWebRequest.Get(url);
            transfer.downloadHandler = new DownloadHandlerFile(file) { removeFileOnAbort = true };
            download = transfer;
            var kept = false;
            try
            {
                var operation = transfer.SendWebRequest();
                while (!operation.isDone) await System.Threading.Tasks.Task.Yield();
                if (request != sourceRevision) return null;
                if (transfer.result != UnityWebRequest.Result.Success) throw new IOException(transfer.error);
                kept = true;
                return file;
            }
            finally
            {
                if (download == transfer) download = null;
                if (!kept && File.Exists(file)) File.Delete(file);
            }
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
            if (depthSource != null) { File.Delete(depthSource); depthSource = null; }
            refinedCurrent = false; tilt = Vector2.zero; shown.offset = new Vector2(float.NaN, 0);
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
                if (webm.Upload(y, u, v, depthPlane))
                {
                    var previous = RenderTexture.active;
                    // Set on every frame: a shader reload (an asset refresh in the Editor) resets the material.
                    conversion.SetTexture(UProperty, u); conversion.SetTexture(VProperty, v);
                    // With depth the picture goes to its own texture, which the 3D view composes into the output.
                    Graphics.Blit(y, webm.HasDepth ? color : texture, conversion);
                    RenderTexture.active = previous;
                    refinedCurrent = false; composeNeeded = true;
                }
                if (webm.HasDepth) Compose();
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
            if (webm.HasDepth && (depthPlane == null || depthPlane.width != webm.DepthWidth || depthPlane.height != webm.DepthHeight))
            {
                Discard(depthPlane);
                depthPlane = Plane(webm.DepthWidth, webm.DepthHeight);
                if (depthViewMaterial == null) depthViewMaterial = new Material(Resources.Load<Shader>("NativeRuntimeRecorderDepthView"));
            }
            if (webm.HasDepth && (color == null || color.width != webm.Width || color.height != webm.Height))
            {
                ReleaseTexture(ref color); ReleaseTexture(ref refined);
                color = new RenderTexture(webm.Width, webm.Height, 0) { name = "Recording player color" };
                refined = new RenderTexture(webm.Width, webm.Height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "Recording player depth" };
                color.Create(); refined.Create();
                refinedCurrent = false;
            }
            if (y != null && y.width == webm.Width && y.height == webm.Height) return;
            Discard(y); Discard(u); Discard(v);
            y = Plane(webm.Width, webm.Height); u = Plane((webm.Width + 1) / 2, (webm.Height + 1) / 2); v = Plane(u.width, u.height);
            Resize(webm.Width, webm.Height);
        }

        // Follows TiltTarget and draws the picture, in 3D when it is turned. Straight on (or with 3D off) it is a plain copy.
        void Compose()
        {
            var now = Time.realtimeSinceStartupAsDouble;
            var elapsed = (float)Math.Min(.1, now - lastTiltUpdate);
            lastTiltUpdate = now;
            var target = depth3D ? Vector2.ClampMagnitude(new Vector2(Mathf.Clamp(TiltTarget.x, -1, 1), Mathf.Clamp(TiltTarget.y, -1, 1)), 1.5f) : Vector2.zero;
            tilt = depthView.Smoothing > 0 ? Vector2.Lerp(tilt, target, 1 - Mathf.Exp(-elapsed / depthView.Smoothing)) : target;
            if ((tilt - target).sqrMagnitude < 1e-8f) tilt = target;
            var offset = depthView.Offset(tilt, (float)color.width / color.height);
            var view = (offset, depthView.Focus, depthView.EdgeBlur, depthView.Steps(offset, color.width, color.height));
            var refine = (depthView.FilterRadius, depthView.ColorWeight, depthView.Focus);
            if (refine != refinedWith) { refinedWith = refine; refinedCurrent = false; composeNeeded = true; }
            if (!composeNeeded && view.Equals(shown)) return;
            composeNeeded = false; shown = view;
            var previous = RenderTexture.active;
            if (offset == Vector2.zero) Graphics.Blit(color, texture);
            else
            {
                var material = depthViewMaterial;
                if (!refinedCurrent)
                {
                    material.SetTexture(DepthProperty, depthPlane);
                    material.SetFloat(FilterRadiusProperty, depthView.FilterRadius);
                    material.SetFloat(ColorWeightProperty, depthView.ColorWeight);
                    material.SetFloat(FocusProperty, depthView.Focus);
                    Graphics.Blit(color, refined, material, 0);
                    refinedCurrent = true;
                }
                material.SetTexture(RefinedProperty, refined);
                material.SetVector(OffsetProperty, offset);
                material.SetFloat(FocusProperty, depthView.Focus);
                material.SetFloat(StepsProperty, view.Item4);
                material.SetFloat(EdgeBlurProperty, depthView.EdgeBlur);
                material.SetFloat(AspectProperty, (float)color.width / color.height);
                Graphics.Blit(color, texture, material, 1);
            }
            RenderTexture.active = previous;
        }

        static void ReleaseTexture(ref RenderTexture target)
        {
            if (target == null) return;
            target.Release(); Discard(target); target = null;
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
            if (depthSource != null) { File.Delete(depthSource); depthSource = null; }
            Discard(streamedAudio); Discard(y); Discard(u); Discard(v); Discard(depthPlane); Discard(conversion); Discard(depthViewMaterial);
            ReleaseTexture(ref color); ReleaseTexture(ref refined);
            texture.Release(); Discard(texture); texture = null;
        }

        static void Discard(UnityEngine.Object target)
        {
            if (target == null) return;
            if (Application.isPlaying) Destroy(target); else DestroyImmediate(target);
        }
    }
}
