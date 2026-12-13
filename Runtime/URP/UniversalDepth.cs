using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NativeRuntimeRecorder.Universal
{
    // Depth recording in URP (render graph). URP's camera depth texture exists only within the camera's render graph, so the
    // conversion runs there, as one small compute pass after post-processing, on frames that will be captured. The pass asks
    // URP for the depth texture, which URP then makes even where the renderer does not otherwise need it.
    static class UniversalDepth
    {
        static readonly DepthPass Pass = new();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Register()
        {
            RenderPipelineManager.beginCameraRendering -= BeginCamera;
            RenderPipelineManager.beginCameraRendering += BeginCamera;
        }

        static void BeginCamera(ScriptableRenderContext context, Camera camera)
        {
            var universal = GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset;
            ScreenRecorder.PipelineConvertsDepth = universal;
            var recorder = ScreenRecorder.Existing;
            if (!universal || recorder == null || !recorder.WantsDepthFrom(camera)) return;
            camera.GetUniversalAdditionalCameraData().scriptableRenderer?.EnqueuePass(Pass);
        }

        sealed class DepthPass : ScriptableRenderPass
        {
            sealed class Data
            {
                public TextureHandle Depth;
                public Camera Camera;
            }

            public DepthPass()
            {
                profilingSampler = new ProfilingSampler("Record depth");
                renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var depth = frameData.Get<UniversalResourceData>().cameraDepthTexture;
                if (!depth.IsValid()) return;
                using var builder = renderGraph.AddUnsafePass<Data>("Record depth", out var data, profilingSampler);
                data.Depth = depth;
                data.Camera = frameData.Get<UniversalCameraData>().camera;
                builder.UseTexture(depth);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (Data pass, UnsafeGraphContext context) =>
                {
                    var recorder = ScreenRecorder.Existing;
                    if (recorder == null) return;
                    RTHandle depth = pass.Depth;
                    recorder.ConvertDepth(CommandBufferHelpers.GetNativeCommandBuffer(context.cmd), pass.Camera, depth,
                        depth.rt != null && depth.rt.dimension == TextureDimension.Tex2DArray);
                });
            }
        }
    }
}
