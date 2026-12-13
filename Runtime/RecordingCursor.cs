using System;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    // An arrow composited into the recording, since screen capture never contains the OS cursor.
    internal sealed class RecordingCursor : IDisposable
    {
        Material material;
        internal int Size = 28;
        internal static bool IsVisible => Cursor.visible && Cursor.lockState != CursorLockMode.Locked;

        // Pointer position in screen pixels (bottom-left origin), or null without a mouse.
        internal static Vector2? MousePosition()
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            return Input.mousePresent ? Input.mousePosition : null;
#elif NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            var mouse = UnityEngine.InputSystem.Mouse.current;
            return mouse == null ? null : mouse.position.ReadValue();
#else
            return null;
#endif
        }

        internal void Draw(RenderTexture target, int width, int height, Vector2 pointer, bool flipY = false)
        {
            material ??= new Material(Resources.Load<Shader>("NativeRuntimeRecorderCursor")) { hideFlags = HideFlags.HideAndDontSave };
            material.SetFloat("_Size", Size);
            var previous = RenderTexture.active;
            RenderTexture.active = target;
            GL.PushMatrix();
            GL.LoadPixelMatrix(0, width, flipY ? height : 0, flipY ? 0 : height);
            material.SetPass(0);
            var left = pointer.x - Size * .125f;
            var top = pointer.y + Size * .125f;
            GL.Begin(GL.QUADS);
            GL.TexCoord2(0, 0); GL.Vertex3(left, top, 0);
            GL.TexCoord2(1, 0); GL.Vertex3(left + Size, top, 0);
            GL.TexCoord2(1, 1); GL.Vertex3(left + Size, top - Size, 0);
            GL.TexCoord2(0, 1); GL.Vertex3(left, top - Size, 0);
            GL.End();
            GL.PopMatrix();
            RenderTexture.active = previous;
        }

        public void Dispose()
        {
            if (material != null) RecordingCapture.DestroyResource(material);
            material = null;
        }
    }
}
