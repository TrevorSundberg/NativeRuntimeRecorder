Shader "Hidden/NativeRuntimeRecorder/Video" {
    Properties { _MainTex("Y", 2D) = "black" {} _U("U", 2D) = "gray" {} _V("V", 2D) = "gray" {} }
    SubShader {
        Pass {
            ZTest Always Cull Off ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex, _U, _V;
            float4 frag(v2f_img input) : SV_Target {
                float2 uv = float2(input.uv.x, 1 - input.uv.y);
                float y = (tex2D(_MainTex, uv).r - 16.0 / 255) * (255.0 / 219);
                float u = (tex2D(_U, uv).r - 128.0 / 255) * (255.0 / 224);
                float v = (tex2D(_V, uv).r - 128.0 / 255) * (255.0 / 224);
                // The recorder writes BT.709 limited-range I420.
                float3 rgb = saturate(float3(y + 1.5748*v, y - .187324*u - .468124*v, y + 1.8556*u));
                #ifndef UNITY_COLORSPACE_GAMMA
                rgb = GammaToLinearSpace(rgb);
                #endif
                return float4(rgb, 1);
            }
            ENDHLSL
        }
    }
}
