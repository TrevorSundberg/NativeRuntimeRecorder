using System;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    // Draws a picture and its depth video in 3D (see DepthViewSettings and the DepthView shader), as the web player's renderer
    // does (Web~/src/renderer.ts): change both together. Once per video frame the depth is analyzed into textures; each displayed
    // frame what is behind and then the picture are drawn as meshes into the output, with a depth buffer of their own.
    internal sealed class DepthView : IDisposable
    {
        // Beyond the frame, the mesh of what is behind reaches this far (in frame widths and heights) for turning to uncover.
        const float Margin = .25f;
        const int RefinePass = 0, CellsPass = 1, CellColorsPass = 2, DownsamplePass = 3, BackPass = 4, BackMeshPass = 5, FrontMeshPass = 6;
        static readonly int DepthProperty = Shader.PropertyToID("_Depth"), RefinedProperty = Shader.PropertyToID("_Refined"),
            CellsProperty = Shader.PropertyToID("_Cells"), CellColorsProperty = Shader.PropertyToID("_CellColors"), BackProperty = Shader.PropertyToID("_Back"),
            DepthTexelProperty = Shader.PropertyToID("_DepthTexel"), GridProperty = Shader.PropertyToID("_Grid"), CellSizeProperty = Shader.PropertyToID("_CellSize"),
            TexelProperty = Shader.PropertyToID("_Texel"), FilterRadiusProperty = Shader.PropertyToID("_FilterRadius"),
            ColorWeightProperty = Shader.PropertyToID("_ColorWeight"), NoneProperty = Shader.PropertyToID("_None"), ThresholdProperty = Shader.PropertyToID("_Threshold"),
            ReachProperty = Shader.PropertyToID("_Reach"), EdgeBlurProperty = Shader.PropertyToID("_EdgeBlur"), AspectProperty = Shader.PropertyToID("_Aspect"),
            LayerProperty = Shader.PropertyToID("_Layer"), BiasProperty = Shader.PropertyToID("_Bias"), TurnProperty = Shader.PropertyToID("_Turn"),
            CameraProperty = Shader.PropertyToID("_Camera"), RangeProperty = Shader.PropertyToID("_Range"), ProjectionProperty = Shader.PropertyToID("_Projection"),
            MeshCornersProperty = Shader.PropertyToID("_MeshCorners"), MeshSpacingProperty = Shader.PropertyToID("_MeshSpacing"), MarginProperty = Shader.PropertyToID("_Margin"),
            SourceProperty = Shader.PropertyToID("_Source"), Blur2Property = Shader.PropertyToID("_Blur2"), Blur3Property = Shader.PropertyToID("_Blur3"),
            BlurScalesProperty = Shader.PropertyToID("_BlurScales"), HeightProperty = Shader.PropertyToID("_Height");

        readonly Material material;
        // The depth rebuilt at the picture's resolution; per cell, its depth range and edge, mean color, and what is behind it;
        // the cells' colors averaged by four and sixteen cells, for the blur beyond the frame.
        RenderTexture refined, cells, cellColors, back, blur2, blur3, depthBuffer;
        readonly int width, height, cell, frontCount, backCount;
        readonly Vector2 grid, cellSize, meshCorners, meshSpacing;
        bool analyzed;
        (float filterRadius, float colorWeight, float focus, float edgeThreshold, int reach) analyzedWith;

        internal DepthView(int width, int height)
        {
            this.width = width; this.height = height;
            material = new Material(Resources.Load<Shader>("NativeRuntimeRecorderDepthView"));
            // Cells of a few pixels: at most 320 across, so the mesh stays light at any resolution.
            cell = Math.Max(4, Mathf.CeilToInt(Math.Max(width, height) / 320f));
            grid = new Vector2(Mathf.CeilToInt((float)width / cell), Mathf.CeilToInt((float)height / cell));
            cellSize = new Vector2((float)cell / width, (float)cell / height);
            refined = Data(width, height, FilterMode.Bilinear, "Recording player depth");
            cells = Data((int)grid.x, (int)grid.y, FilterMode.Point, "Recording player depth cells");
            // Filtered: read at cell centers when filling in, and as the blur pyramid's first level.
            cellColors = Data((int)grid.x, (int)grid.y, FilterMode.Bilinear, "Recording player cell colors");
            blur2 = Data(Mathf.CeilToInt(grid.x / 4), Mathf.CeilToInt(grid.y / 4), FilterMode.Bilinear, "Recording player blur");
            blur3 = Data(Mathf.CeilToInt(grid.x / 16), Mathf.CeilToInt(grid.y / 16), FilterMode.Bilinear, "Recording player blur");
            back = Data((int)grid.x, (int)grid.y, FilterMode.Bilinear, "Recording player depth behind");
            depthBuffer = new RenderTexture(width, height, 24, RenderTextureFormat.Depth) { name = "Recording player depth buffer" };
            depthBuffer.Create();
            // The picture: six corners for each cell (a cell on an edge moves its corners on its own). What is behind: a coarser
            // grid reaching beyond the frame, as sparse as the web player's (which has 16-bit indices).
            frontCount = (int)(grid.x * grid.y) * 6;
            var spacing = 2;
            while (Corners(spacing).x * Corners(spacing).y > 65535) ++spacing;
            meshCorners = Corners(spacing);
            meshSpacing = cellSize * spacing;
            backCount = (int)((meshCorners.x - 1) * (meshCorners.y - 1)) * 6;
        }

        Vector2 Corners(int spacing) =>
            new(Mathf.CeilToInt((1 + 2 * Margin) / (cellSize.x * spacing)) + 1, Mathf.CeilToInt((1 + 2 * Margin) / (cellSize.y * spacing)) + 1);

        static RenderTexture Data(int width, int height, FilterMode filter, string name)
        {
            var texture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                { name = name, filterMode = filter, wrapMode = TextureWrapMode.Clamp };
            texture.Create();
            return texture;
        }

        /// <summary>This GPU can draw the view (it needs shader model 3.5); without it recordings show flat.</summary>
        internal bool Supported => material.shader.isSupported;

        /// <summary>A new video frame: analyze it again before the next draw.</summary>
        internal void Invalidate() => analyzed = false;

        /// <summary>Whether settings that change the analysis changed in place since it last ran, so the view needs redrawing.</summary>
        internal bool Stale(DepthViewSettings settings)
        {
            if (!analyzed || Key(settings) == analyzedWith) return false;
            analyzed = false;
            return true;
        }

        (float, float, float, float, int) Key(DepthViewSettings settings) => (settings.FilterRadius, settings.ColorWeight, settings.Focus,
            settings.EdgeThreshold, Math.Min(40, Math.Max(2, Mathf.CeilToInt(settings.Reach((float)width / height) * 1.25f * height / cell))));

        /// <summary>
        /// Draws the picture (color) turned by tilt into output, the same size. depthPlane is the depth frame's luma; farthest is
        /// the farthest depth it records (0 far to 1 near), or -1 if it records none.
        /// </summary>
        internal void Draw(DepthViewSettings settings, Vector2 tilt, Texture color, Texture depthPlane, float farthest, RenderTexture output)
        {
            // Set on every draw: a shader reload (an asset refresh in the Editor) resets the material.
            material.mainTexture = color;
            material.SetVector(GridProperty, grid);
            material.SetVector(CellSizeProperty, cellSize);
            material.SetFloat(ThresholdProperty, settings.EdgeThreshold);
            if (!analyzed || Key(settings) != analyzedWith) Analyze(settings, color, depthPlane, farthest);
            material.SetTexture(RefinedProperty, refined);
            material.SetTexture(CellsProperty, cells);
            material.SetTexture(BackProperty, back);
            material.SetTexture(CellColorsProperty, cellColors);
            material.SetTexture(Blur2Property, blur2);
            material.SetTexture(Blur3Property, blur3);
            material.SetVector(BlurScalesProperty, new Vector3(cell, (float)width / blur2.width, (float)width / blur3.width));
            material.SetFloat(HeightProperty, height);
            var aspect = (float)width / height;
            var view = new DepthViewSettings.Camera(settings, tilt, aspect);
            var range = 2 * (view.Focal + Mathf.Abs(settings.DepthScale)) + aspect;
            material.SetVector(TurnProperty, new Vector4(view.CosYaw, view.SinYaw, view.CosPitch, view.SinPitch));
            material.SetVector(CameraProperty, new Vector4(aspect, view.Focal, view.DepthScale, view.Focus));
            material.SetFloat(RangeProperty, range);
            // The shader works in OpenGL's clip space, as the web player's does.
            material.SetMatrix(ProjectionProperty, GL.GetGPUProjectionMatrix(Matrix4x4.identity, true));
            material.SetFloat(BiasProperty, .5f * settings.EdgeThreshold * Mathf.Abs(settings.DepthScale) / range + 1e-4f);
            material.SetFloat(EdgeBlurProperty, settings.EdgeBlur);
            material.SetFloat(AspectProperty, aspect);
            material.SetVector(MeshCornersProperty, meshCorners);
            material.SetVector(MeshSpacingProperty, meshSpacing);
            material.SetFloat(MarginProperty, Margin);
            Graphics.SetRenderTarget(output.colorBuffer, depthBuffer.depthBuffer);
            GL.Clear(true, true, Color.black);
            // What is hidden, a little farther in the depth buffer so the picture in front always wins where they meet; then,
            // over it whatever their depths, the pixels that are themselves behind (see the BackMesh pass).
            material.SetFloat(LayerProperty, 0);
            material.SetPass(BackMeshPass);
            Graphics.DrawProceduralNow(MeshTopology.Triangles, backCount);
            GL.Clear(true, false, Color.black);
            material.SetFloat(LayerProperty, 1);
            material.SetPass(BackMeshPass);
            Graphics.DrawProceduralNow(MeshTopology.Triangles, backCount);
            // The picture.
            material.SetPass(FrontMeshPass);
            Graphics.DrawProceduralNow(MeshTopology.Triangles, frontCount);
        }

        void Analyze(DepthViewSettings settings, Texture color, Texture depthPlane, float farthest)
        {
            var key = Key(settings);
            material.SetTexture(DepthProperty, depthPlane);
            material.SetVector(DepthTexelProperty, new Vector2(1f / depthPlane.width, 1f / depthPlane.height));
            material.SetFloat(FilterRadiusProperty, settings.FilterRadius);
            material.SetFloat(ColorWeightProperty, settings.ColorWeight);
            // Where a pixel records no depth (the sky, beyond what was drawn) it is as far as the farthest recorded, so the
            // horizon does not tear; a frame with none at all (blanked) is a flat picture at the focus.
            material.SetFloat(NoneProperty, farthest >= 0 ? farthest : settings.Focus);
            material.SetVector(TexelProperty, new Vector2(1f / width, 1f / height));
            material.SetFloat(ReachProperty, key.Item5);
            // The depth rebuilt at the picture's resolution, guided by its colors; each cell's depth range and mean color; then
            // what is behind each cell.
            Graphics.Blit(color, refined, material, RefinePass);
            material.SetTexture(RefinedProperty, refined);
            Graphics.Blit(color, cells, material, CellsPass);
            Graphics.Blit(color, cellColors, material, CellColorsPass);
            // The blur pyramid, from the cells' colors.
            material.SetTexture(SourceProperty, cellColors);
            material.SetVector(TexelProperty, new Vector2(1f / blur2.width, 1f / blur2.height));
            Graphics.Blit(color, blur2, material, DownsamplePass);
            material.SetTexture(SourceProperty, blur2);
            material.SetVector(TexelProperty, new Vector2(1f / blur3.width, 1f / blur3.height));
            Graphics.Blit(color, blur3, material, DownsamplePass);
            material.SetVector(TexelProperty, new Vector2(1f / width, 1f / height));
            material.SetTexture(CellsProperty, cells);
            material.SetTexture(CellColorsProperty, cellColors);
            Graphics.Blit(color, back, material, BackPass);
            analyzed = true; analyzedWith = key;
        }

        public void Dispose()
        {
            RecordingPlayer.ReleaseTexture(ref refined); RecordingPlayer.ReleaseTexture(ref cells); RecordingPlayer.ReleaseTexture(ref cellColors);
            RecordingPlayer.ReleaseTexture(ref back); RecordingPlayer.ReleaseTexture(ref blur2); RecordingPlayer.ReleaseTexture(ref blur3);
            RecordingPlayer.ReleaseTexture(ref depthBuffer);
            RecordingPlayer.Discard(material);
        }
    }
}
