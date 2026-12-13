using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// Default in-game indicator: a red dot with the recording time in the top-left corner, then the saved/failed
    /// message. It is drawn on the final screen after capture, so it is not part of the video and needs no UI system.
    /// </summary>
    public sealed class ScreenIndicator : IRecordingIndicator
    {
        Material disc;
        bool warmed;

        /// <summary>A dynamic font (an imported .ttf/.otf) to match your game's style; Unity's built-in font by default.</summary>
        public Font Font { get; set; }

        public void Present(RecordingStatus status)
        {
            if (status.State == RecordingStatus.Kind.Hidden || status.Opacity <= 0)
            {
                // Draw once, invisibly, so loading the shader, rasterizing glyphs and creating pipeline state
                // happen before the first recording instead of hitching its first frame.
                if (!warmed) Draw("Recording 00:00", RecordingStatus.Kind.Recording, 0);
                return;
            }
            Draw(status.Text, status.State, status.Opacity);
        }

        void Draw(string text, RecordingStatus.Kind state, float opacity)
        {
            warmed = true;
            if (Font == null) Font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (disc == null) disc = new Material(Resources.Load<Shader>("NativeRuntimeRecorderIndicator")) { hideFlags = HideFlags.HideAndDontSave };
            var size = Mathf.Max(12, Screen.height / 54);
            Font.RequestCharactersInTexture(text, size);
            var previous = RenderTexture.active;
            RenderTexture.active = null;
            GL.PushMatrix();
            GL.LoadPixelMatrix(0, Screen.width, Screen.height, 0);
            float x = size, y = size;
            var red = new Color(1, .25f, .2f, opacity);
            if (state == RecordingStatus.Kind.Recording)
            {
                disc.SetPass(0);
                GL.Begin(GL.QUADS);
                GL.Color(red);
                Quad(x, y, x + size * .75f, y + size * .75f, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
                GL.End();
                x += size * 1.25f;
            }
            Font.material.SetPass(0);
            GL.Begin(GL.QUADS);
            var baseline = y + size * .75f;
            Text(text, x + 1, baseline + 1, size, new Color(0, 0, 0, .6f * opacity));
            Text(text, x, baseline, size, state == RecordingStatus.Kind.Error ? red : new Color(1, 1, 1, opacity));
            GL.End();
            GL.PopMatrix();
            RenderTexture.active = previous;
        }

        void Text(string text, float x, float baseline, int size, Color color)
        {
            GL.Color(color);
            foreach (var character in text)
            {
                if (!Font.GetCharacterInfo(character, out var glyph, size)) continue;
                Quad(x + glyph.minX, baseline - glyph.maxY, x + glyph.maxX, baseline - glyph.minY,
                    glyph.uvTopLeft, glyph.uvTopRight, glyph.uvBottomRight, glyph.uvBottomLeft);
                x += glyph.advance;
            }
        }

        static void Quad(float left, float top, float right, float bottom, Vector2 topLeft, Vector2 topRight, Vector2 bottomRight, Vector2 bottomLeft)
        {
            GL.TexCoord(topLeft); GL.Vertex3(left, top, 0);
            GL.TexCoord(topRight); GL.Vertex3(right, top, 0);
            GL.TexCoord(bottomRight); GL.Vertex3(right, bottom, 0);
            GL.TexCoord(bottomLeft); GL.Vertex3(left, bottom, 0);
        }
    }
}
