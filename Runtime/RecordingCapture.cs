using System;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;

namespace NativeRuntimeRecorder
{
    // Shared GPU path for the game framebuffer and the Editor's Scene view render target.
    // Independent of the render pipeline: it reads the finished screen or a camera's target texture.
    internal sealed class RecordingCapture : IDisposable
    {
        static readonly ProfilerMarker CaptureMarker = new("NativeRuntimeRecorder.CaptureAndReadback");
        readonly ComputeShader conversion;
        readonly ComputeBuffer pixels;
        readonly int width, height, frameRate;
        long nextCaptureFrame;
        internal RenderTexture Source { get; private set; }

        internal static bool IsSupported(out string error)
        {
            error = null;
            if (!RecordingSession.PlatformSupported)
                error = $"Native Runtime Recorder has no native plugin for {Application.platform}.";
            else if (!SystemInfo.supportsAsyncGPUReadback || !SystemInfo.supportsComputeShaders)
                error = "Recording requires asynchronous GPU readback and compute shaders on this graphics backend.";
            else
            {
                try { RecordingSession.ValidateNativeVersion(); }
                catch (DllNotFoundException exception) { error = exception.Message; }
                catch (EntryPointNotFoundException exception) { error = exception.Message; }
            }
            return error == null;
        }

        internal static void ValidateSettings(int width, int height, int frameRate, int bitrate, int threads, int minimumFrameRate = RecordingSession.DefaultMinimumFrameRate)
        {
            if (width < 16 || height < 16 || width % 8 != 0 || height % 2 != 0 || frameRate < 1 || frameRate > 120 || bitrate < 1 || threads < 1 ||
                minimumFrameRate < 1 || minimumFrameRate > frameRate)
                throw new ArgumentOutOfRangeException(nameof(width), "Use even dimensions (width divisible by 8), 1-120 fps, a minimum frame rate from 1 to the frame rate, and positive bitrate/thread count.");
        }

        internal RecordingCapture(int width, int height, int frameRate)
        {
            this.width = width; this.height = height; this.frameRate = frameRate;
            conversion = UnityEngine.Object.Instantiate(Resources.Load<ComputeShader>("NativeRuntimeRecorderI420"));
            pixels = new ComputeBuffer(width * height * 3 / 8, sizeof(uint));
            conversion.SetInt("Width", width);
            conversion.SetInt("Height", height);
            conversion.SetInt("LinearInput", QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
            conversion.SetBuffer(0, "Output", pixels);
        }

        internal void Capture(RecordingSession session, RenderTexture viewport = null, RecordingCursor cursor = null, Vector2? pointer = null)
        {
            if (!session.Ready || session.Stopping || session.Finished) return;
            var captureFrame = (long)(session.Elapsed * frameRate);
            if (captureFrame < nextCaptureFrame) return;
            session.SkippedFrames += (int)(captureFrame - nextCaptureFrame);
            nextCaptureFrame = captureFrame + 1;
            using var scope = CaptureMarker.Auto();
            var frame = session.AcquireFrame(captureFrame * 1000000 / frameRate);
            if (frame == null) return;
            var sourceWidth = viewport != null ? viewport.width : Screen.width;
            var sourceHeight = viewport != null ? viewport.height : Screen.height;
            if (Source == null || Source.width != sourceWidth || Source.height != sourceHeight)
            {
                ReleaseSource();
                Source = new RenderTexture(sourceWidth, sourceHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Source.Create();
                conversion.SetTexture(0, "Source", Source);
                conversion.SetInt("SourceWidth", sourceWidth);
                conversion.SetInt("SourceHeight", sourceHeight);
            }
            var previous = RenderTexture.active;
            if (viewport != null) Graphics.Blit(viewport, Source);
            else ScreenCapture.CaptureScreenshotIntoRenderTexture(Source);
            // Blit normalizes a camera texture to bottom-left UVs; the screenshot API uses
            // the graphics backend's framebuffer origin. The encoder always needs top-down rows.
            conversion.SetInt("FlipY", viewport != null || !SystemInfo.graphicsUVStartsAtTop ? 1 : 0);
            if (pointer.HasValue) cursor.Draw(Source, sourceWidth, sourceHeight, pointer.Value,
                viewport == null && SystemInfo.graphicsUVStartsAtTop);
            RenderTexture.active = previous;
            conversion.Dispatch(0, (width * height / 16 + 127) / 128, 1, 1);
            frame.Request = AsyncGPUReadback.RequestIntoNativeArray(ref frame.Pixels, pixels, frame.Completed);
        }

        void ReleaseSource()
        {
            if (Source == null) return;
            Source.Release();
            DestroyResource(Source);
            Source = null;
        }

        internal static void DestroyResource(UnityEngine.Object resource)
        {
            if (Application.isPlaying) UnityEngine.Object.Destroy(resource);
            else UnityEngine.Object.DestroyImmediate(resource);
        }

        public void Dispose()
        {
            pixels.Dispose();
            ReleaseSource();
            DestroyResource(conversion);
        }
    }
}
