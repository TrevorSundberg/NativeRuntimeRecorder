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
        static readonly ProfilerMarker DepthMarker = new("NativeRuntimeRecorder.Depth");
        static readonly int CameraDepthTextureId = Shader.PropertyToID("_CameraDepthTexture"), OutputId = Shader.PropertyToID("Output"),
            RemapId = Shader.PropertyToID("DepthRemap"), HasRemapId = Shader.PropertyToID("HasRemap"), CameraSizeId = Shader.PropertyToID("CameraSize"),
            InverseDistanceId = Shader.PropertyToID("InverseDistance"), OrthographicId = Shader.PropertyToID("Orthographic"),
            IsOrthographicId = Shader.PropertyToID("IsOrthographic"), FlipYId = Shader.PropertyToID("FlipY"), FitScaleId = Shader.PropertyToID("FitScale");
        static Texture2D noRemap;
        readonly ComputeShader conversion;
        readonly ComputeBuffer pixels;
        readonly int width, height, layoutWidth, layoutHeight, frameRate;
        long nextCaptureFrame;
        // The optional depth plane, converted at the end of the depth camera's rendering into the same buffer.
        readonly DepthFormat depth;
        readonly ComputeShader depthConversion;
        readonly CommandBuffer depthCommands;
        readonly int depthKernel, blankKernel, depthGroups;
        readonly LocalKeyword depthArray;
        int depthFrame = -1, depthCameraFrame = -1, firstDepthWaits;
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
            if (width < 16 || height < 16 || width > 16384 || height > 16384 || frameRate < 1 || frameRate > 120 || bitrate < 1 || threads < 1 ||
                minimumFrameRate < 1 || minimumFrameRate > frameRate)
                throw new ArgumentOutOfRangeException(nameof(width), "Use a 16-16384 pixel source, 1-120 fps, a minimum frame rate from 1 to the frame rate, and positive bitrate/thread count.");
        }

        // A window can be shrunk below what the encoder accepts; that is a temporary state, not a settings error.
        internal static bool IsRecordableSize(int width, int height, out string error)
        {
            error = width < 16 || height < 16 || width > 16384 || height > 16384
                ? "Cannot record this view: it must be 16-16384 pixels on each side." : null;
            return error == null;
        }

        // Frames are converted in 8x2 tiles, so the I420 buffer is padded to whole tiles; the encoder reads only width x height.
        internal static int FrameBytes(int width, int height) => ((width + 7) & ~7) * ((height + 1) & ~1) * 3 / 2;
        // The depth plane is luma only, padded the same way.
        internal static int DepthBytes(int width, int height) => ((width + 7) & ~7) * ((height + 1) & ~1);

        internal RecordingCapture(int width, int height, int frameRate, DepthFormat depth = null)
        {
            this.width = width; this.height = height; this.frameRate = frameRate; this.depth = depth;
            layoutWidth = (width + 7) & ~7; layoutHeight = (height + 1) & ~1;
            conversion = UnityEngine.Object.Instantiate(Resources.Load<ComputeShader>("NativeRuntimeRecorderI420"));
            pixels = new ComputeBuffer((FrameBytes(width, height) + (depth != null ? DepthBytes(depth.Width, depth.Height) : 0)) / 4, sizeof(uint));
            if (depth != null)
            {
                depthConversion = UnityEngine.Object.Instantiate(Resources.Load<ComputeShader>("NativeRuntimeRecorderDepth"));
                depthKernel = depthConversion.FindKernel("Depth"); blankKernel = depthConversion.FindKernel("Blank");
                depthArray = new LocalKeyword(depthConversion, "NRR_DEPTH_ARRAY");
                int depthLayoutWidth = (depth.Width + 7) & ~7, depthLayoutHeight = (depth.Height + 1) & ~1;
                depthGroups = (depthLayoutWidth / 4 * depthLayoutHeight + 63) / 64;
                depthLayout = new[] { FrameBytes(width, height) / 4, depthLayoutWidth, depthLayoutHeight, depth.Width, depth.Height };
                depthEncoding = new Vector4(depth.Far, 1 / Mathf.Log(depth.Far / depth.Near));
                SetDepthConstants(null);
                depthConversion.SetBuffer(blankKernel, OutputId, pixels);
                depthCommands = new CommandBuffer { name = "Record depth" };
                if (noRemap == null) noRemap = new Texture2D(1, 1, TextureFormat.RGHalf, false) { hideFlags = HideFlags.HideAndDontSave };
            }
            conversion.SetInt("Width", layoutWidth);
            conversion.SetInt("Height", layoutHeight);
            conversion.SetInt("FrameWidth", width);
            conversion.SetInt("FrameHeight", height);
            conversion.SetInt("LinearInput", QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
            conversion.SetBuffer(0, "Output", pixels);
        }

        internal void Capture(RecordingSession session, RenderTexture viewport = null, RecordingCursor cursor = null, Vector2? pointer = null)
        {
            if (!session.Ready || session.CaptureEnded || session.Finished) return;
            var captureFrame = (long)(session.Elapsed * frameRate);
            if (captureFrame < nextCaptureFrame) return;
            // The session can become ready between the depth camera's rendering and the capture: the first frame waits for the
            // camera's first conversion (two frames at most, in case it never renders), so no recording opens without depth.
            if (depth != null && depthFrame < 0 && firstDepthWaits++ < 2) return;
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
            conversion.Dispatch(0, (layoutWidth * layoutHeight / 16 + 127) / 128, 1, 1);
            // The depth camera did not render in this frame or the last (disabled, or another view is shown): no depth. A frame
            // that came later than predicted keeps the depth converted last, at most a capture interval old.
            if (depth != null && (Time.frameCount - depthCameraFrame > 1 || depthFrame < 0)) depthConversion.Dispatch(blankKernel, depthGroups, 1, 1);
            frame.Request = AsyncGPUReadback.RequestIntoNativeArray(ref frame.Pixels, pixels, frame.Completed);
        }

        internal bool HasDepth => depth != null;

        static readonly int[] DepthLayoutIds = { Shader.PropertyToID("OutputOffset"), Shader.PropertyToID("LayoutWidth"),
            Shader.PropertyToID("LayoutHeight"), Shader.PropertyToID("DepthWidth"), Shader.PropertyToID("DepthHeight") };
        static readonly int FarId = Shader.PropertyToID("Far"), LogScaleId = Shader.PropertyToID("LogScale");
        readonly int[] depthLayout;
        readonly Vector4 depthEncoding;

        // Every conversion sets its constants: a command buffer's dispatch does not see values set on the shader directly
        // unless an immediate dispatch happened to upload them first.
        void SetDepthConstants(CommandBuffer commands)
        {
            for (var i = 0; i < DepthLayoutIds.Length; ++i)
                if (commands != null) commands.SetComputeIntParam(depthConversion, DepthLayoutIds[i], depthLayout[i]);
                else depthConversion.SetInt(DepthLayoutIds[i], depthLayout[i]);
            if (commands != null)
            {
                commands.SetComputeFloatParam(depthConversion, FarId, depthEncoding.x);
                commands.SetComputeFloatParam(depthConversion, LogScaleId, depthEncoding.y);
            }
            else { depthConversion.SetFloat(FarId, depthEncoding.x); depthConversion.SetFloat(LogScaleId, depthEncoding.y); }
        }

        // Called as the depth camera renders. The lead, about one and a half frames, spans the time from the camera to the frame's
        // capture: pipelines record the conversion as the camera starts. Frames before a capture convert until it happens.
        internal bool WantsDepth(RecordingSession session)
        {
            if (depth == null || !session.Ready || session.CaptureEnded || session.Finished) return false;
            depthCameraFrame = Time.frameCount;
            var lead = Math.Min(.1, Math.Max(.004, 1.5 * Time.unscaledDeltaTime));
            return (long)((session.Elapsed + lead) * frameRate) >= nextCaptureFrame;
        }

        // Converts the depth camera's depth texture into this frame's depth plane, right after the camera rendered. A null
        // depthTexture (none yet) or blank records no depth.
        internal void ConvertDepth(Camera camera, Texture depthTexture, bool flipY, Texture remap, bool blank, ScriptableRenderContext? context)
        {
            using var scope = DepthMarker.Auto();
            var commands = depthCommands;
            commands.Clear();
            RecordDepth(commands, camera, depthTexture != null ? new RenderTargetIdentifier(depthTexture) : (RenderTargetIdentifier?)null,
                depthTexture != null && depthTexture.dimension == TextureDimension.Tex2DArray, flipY, remap, blank);
            if (context.HasValue)
            {
                // The pipeline has already submitted the camera.
                context.Value.ExecuteCommandBuffer(commands);
                context.Value.Submit();
            }
            else Graphics.ExecuteCommandBuffer(commands);
        }

        // The same, recorded into a command buffer that runs while the camera renders (the camera's own command buffer or a
        // render pipeline pass). array: the texture is an array (HDRP and single-pass XR), its first slice the camera's.
        internal void RecordDepth(CommandBuffer commands, Camera camera, RenderTargetIdentifier? depthTexture, bool array, bool flipY, Texture remap, bool blank)
        {
            depthFrame = Time.frameCount;
            SetDepthConstants(commands);
            if (blank || depthTexture == null)
            {
                commands.SetComputeBufferParam(depthConversion, blankKernel, OutputId, pixels);
                commands.DispatchCompute(depthConversion, blankKernel, depthGroups, 1, 1);
            }
            else
            {
                float near = camera.nearClipPlane, far = camera.farClipPlane;
                var reversed = SystemInfo.usesReversedZBuffer;
                // 1 / distance is linear in a perspective depth buffer; distance is linear in an orthographic one.
                commands.SetComputeVectorParam(depthConversion, InverseDistanceId, reversed
                    ? new Vector4((far - near) / (near * far), 1 / far) : new Vector4((near - far) / (near * far), 1 / near));
                commands.SetComputeVectorParam(depthConversion, OrthographicId, reversed ? new Vector4(far, near - far) : new Vector4(near, far - near));
                commands.SetComputeIntParam(depthConversion, IsOrthographicId, camera.orthographic ? 1 : 0);
                commands.SetComputeIntParam(depthConversion, FlipYId, flipY ? 1 : 0);
                commands.SetComputeVectorParam(depthConversion, CameraSizeId, new Vector4(camera.pixelWidth, camera.pixelHeight));
                var screen = DepthScreenSize?.Invoke() ?? new Vector2Int(Screen.width, Screen.height);
                commands.SetComputeVectorParam(depthConversion, FitScaleId, DepthFit(screen.x, screen.y));
                commands.SetComputeIntParam(depthConversion, HasRemapId, remap != null ? 1 : 0);
                commands.SetComputeTextureParam(depthConversion, depthKernel, RemapId, remap != null ? remap : noRemap);
                commands.SetComputeTextureParam(depthConversion, depthKernel, CameraDepthTextureId, depthTexture.Value);
                commands.SetKeyword(depthConversion, depthArray, array);
                commands.SetComputeBufferParam(depthConversion, depthKernel, OutputId, pixels);
                commands.DispatchCompute(depthConversion, depthKernel, depthGroups, 1, 1);
            }
        }

        // Tests stand in for a resized screen here (the Editor's Game view cannot be resized from a test).
        internal static Func<Vector2Int> DepthScreenSize;

        // A screen resized during a recording is fitted into the recording's size (see Capture), and its depth the same way:
        // the share of the recording's width and height the screen's picture fills.
        internal Vector4 DepthFit(int screenWidth, int screenHeight)
        {
            if (screenWidth <= 0 || screenHeight <= 0) return Vector4.one;
            float source = (float)screenWidth / screenHeight, target = (float)width / height;
            return new Vector4(Mathf.Min(1, source / target), Mathf.Min(1, target / source));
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
            if (depthConversion != null) DestroyResource(depthConversion);
            depthCommands?.Release();
        }
    }
}
