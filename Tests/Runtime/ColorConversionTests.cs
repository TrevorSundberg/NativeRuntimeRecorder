using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace NativeRuntimeRecorder.Tests
{
    // The capture shader writes BT.709 limited-range I420: the Y plane, then U, then V, each row by row.
    public sealed class ColorConversionTests
    {
        [UnityTest]
        public IEnumerator ConvertsToBt709LimitedRangeInPlaneOrder()
        {
            if (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsAsyncGPUReadback) Assert.Ignore("Needs compute shaders and GPU readback.");
            var compute = Object.Instantiate(Resources.Load<ComputeShader>("NativeRuntimeRecorderI420"));
            var texture = new Texture2D(16, 16, TextureFormat.RGBA32, false, true);
            var colours = new Color[256];
            for (var y = 0; y < 16; ++y)
                for (var x = 0; x < 16; ++x)
                    colours[y * 16 + x] = new Color(x / 15f, y / 15f, (x + y) % 2);
            texture.SetPixels(colours); texture.Apply();
            var buffer = new ComputeBuffer(16 * 16 * 3 / 8, 4);
            try
            {
                foreach (var name in new[] { "Width", "Height", "FrameWidth", "FrameHeight", "SourceWidth", "SourceHeight" }) compute.SetInt(name, 16);
                compute.SetInt("FlipY", 0); compute.SetInt("LinearInput", 0);
                compute.SetTexture(0, "Source", texture); compute.SetBuffer(0, "Output", buffer);
                compute.Dispatch(0, 1, 1, 1);
                var request = AsyncGPUReadback.Request(buffer);
                while (!request.done) yield return null;
                Assert.That(request.hasError, Is.False);
                var bytes = request.GetData<byte>();
                for (var y = 0; y < 16; ++y)
                    for (var x = 0; x < 16; ++x)
                    {
                        var rgb = colours[y * 16 + x];
                        var expected = Mathf.RoundToInt(16 + (rgb.r * .2126f + rgb.g * .7152f + rgb.b * .0722f) * 219);
                        Assert.That(bytes[y * 16 + x], Is.EqualTo(expected).Within(1), $"Y({x},{y})");
                        if ((x & 1) != 0 || (y & 1) != 0) continue;
                        rgb = (rgb + colours[y * 16 + x + 1] + colours[(y + 1) * 16 + x] + colours[(y + 1) * 16 + x + 1]) * .25f;
                        var u = Mathf.RoundToInt(128 + (-rgb.r * .114572f - rgb.g * .385428f + rgb.b * .5f) * 224);
                        var v = Mathf.RoundToInt(128 + (rgb.r * .5f - rgb.g * .454153f - rgb.b * .045847f) * 224);
                        Assert.That(bytes[256 + y / 2 * 8 + x / 2], Is.EqualTo(u).Within(1), $"U({x},{y})");
                        Assert.That(bytes[320 + y / 2 * 8 + x / 2], Is.EqualTo(v).Within(1), $"V({x},{y})");
                    }
            }
            finally { buffer.Dispose(); Object.Destroy(compute); Object.Destroy(texture); }
        }
    }
}
