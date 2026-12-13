// 3D playback of a recording and its depth video. Kept identical to the web player's WebGL shaders (Web~/src/shaders.ts):
// change both together.
//
// Pass 0 (refine), once per video frame: the depth video is smaller and lossy, so each depth sample is rebuilt at color
// resolution as a joint bilateral filter of its neighbours, weighted by how close their color is to the pixel's. Depth edges
// snap to color edges and compression noise smooths out. Output: depth (0 far, 1 near) = R + B / 255 (16 bits in two 8-bit
// channels; linear, so filtering it stays exact), G = 1 where depth is known.
//
// Pass 1 (view), each displayed frame: the picture is a relief whose height is (depth - focus) * DepthScale frame heights,
// turned by small angles. A point at depth v moves by (v - focus) * Offset on screen, so each output pixel searches its
// ray, nearest depth first, for the surface that lands on it. At zero tilt Offset is zero and every pixel samples itself:
// the frame is exactly the video. Samples beyond the frame mirror back inside and blur with their distance outside, so
// turning never reveals an empty edge.
Shader "Hidden/NativeRuntimeRecorder/DepthView" {
    Properties { _MainTex("Color", 2D) = "black" {} _Depth("Depth luma", 2D) = "black" {} _Refined("Refined depth", 2D) = "black" {} }
    SubShader {
        ZTest Always Cull Off ZWrite Off
        HLSLINCLUDE
        #include "UnityCG.cginc"
        sampler2D _MainTex, _Depth, _Refined;
        float4 _MainTex_TexelSize, _Depth_TexelSize;
        // Offset: uv movement of a point one unit of depth in front of the focus. Focus: the depth that stays still.
        float4 _Offset;
        float _Focus, _Steps, _EdgeBlur, _Aspect, _FilterRadius, _ColorWeight;

        float3 Color(float2 uv) {
            float3 rgb = tex2Dlod(_MainTex, float4(uv, 0, 0)).rgb;
            #ifndef UNITY_COLORSPACE_GAMMA
            rgb = LinearToGammaSpace(rgb); // Compare colors as the web player does, in display space.
            #endif
            return rgb;
        }
        // Mirrors coordinates beyond 0-1 back into the frame.
        float2 Mirror(float2 uv) { float2 t = uv + 1; return abs(t - 2 * floor(t * .5) - 1); }
        ENDHLSL

        Pass {
            Name "Refine"
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img input) : SV_Target {
                float2 uv = input.uv;
                float3 center = Color(uv);
                float sum = 0, weight = 0;
                [unroll] for (int y = -1; y <= 1; ++y)
                [unroll] for (int x = -1; x <= 1; ++x) {
                    float2 tap = uv + float2(x, y) * _Depth_TexelSize.xy * _FilterRadius;
                    // The depth plane's rows are top-down.
                    float luma = (tex2Dlod(_Depth, float4(tap.x, 1 - tap.y, 0, 0)).r * 255 - 16) / 219;
                    float3 difference = Color(tap) - center;
                    float w = (x == 0 ? 1 : .6) * (y == 0 ? 1 : .6) * exp(-dot(difference, difference) * _ColorWeight) * step(8.0 / 219, luma);
                    sum += w * saturate((luma * 219 - 16) / 203);
                    weight += w;
                }
                float depth = weight > 1e-4 ? sum / weight : _Focus, high = floor(depth * 255) / 255;
                return float4(high, weight > 1e-4 ? 1 : 0, (depth - high) * 255, 1);
            }
            ENDHLSL
        }

        Pass {
            Name "View"
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float Depth(float2 uv) {
                float3 refined = tex2Dlod(_Refined, float4(Mirror(uv), 0, 0)).rgb;
                return lerp(_Focus, refined.r + refined.b / 255, refined.g);
            }
            float4 frag(v2f_img input) : SV_Target {
                float2 p = input.uv, offset = _Offset.xy, hit = p;
                float previousHeight = 0, previousDepth = 1;
                // Nearest depth first: the first surface found on the ray hides those behind it.
                for (int i = 0; i < 64; ++i) {
                    if (i >= (int)_Steps) break;
                    float depth = 1 - i / (_Steps - 1);
                    float2 s = p - (depth - _Focus) * offset;
                    float height = Depth(s) - depth;
                    if (height >= 0) {
                        float t = i == 0 ? 0 : previousHeight / (previousHeight - height);
                        hit = p - (lerp(previousDepth, depth, t) - _Focus) * offset;
                        break;
                    }
                    previousHeight = height; previousDepth = depth;
                    hit = s;
                }
                float2 outside = max(max(-hit, hit - 1), 0) * float2(_Aspect, 1);
                float radius = length(outside) * _EdgeBlur;
                float4 color = tex2Dlod(_MainTex, float4(Mirror(hit), 0, 0));
                if (radius > 1e-4) {
                    float2 r = radius * float2(1 / _Aspect, 1);
                    // Two rings of four, rotated against each other.
                    color += tex2Dlod(_MainTex, float4(Mirror(hit + r * float2(.5, 0)), 0, 0)) + tex2Dlod(_MainTex, float4(Mirror(hit - r * float2(.5, 0)), 0, 0))
                        + tex2Dlod(_MainTex, float4(Mirror(hit + r * float2(0, .5)), 0, 0)) + tex2Dlod(_MainTex, float4(Mirror(hit - r * float2(0, .5)), 0, 0))
                        + tex2Dlod(_MainTex, float4(Mirror(hit + r * float2(.7071, .7071)), 0, 0)) + tex2Dlod(_MainTex, float4(Mirror(hit - r * float2(.7071, .7071)), 0, 0))
                        + tex2Dlod(_MainTex, float4(Mirror(hit + r * float2(.7071, -.7071)), 0, 0)) + tex2Dlod(_MainTex, float4(Mirror(hit - r * float2(.7071, -.7071)), 0, 0));
                    color /= 9;
                }
                return float4(color.rgb, 1);
            }
            ENDHLSL
        }
    }
}
