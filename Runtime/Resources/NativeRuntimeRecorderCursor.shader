Shader "Hidden/NativeRuntimeRecorder/Cursor"
{
    SubShader
    {
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float _Size;
            struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
            Varyings vert(appdata_base input)
            {
                Varyings output;
                output.position = UnityObjectToClipPos(input.vertex);
                output.uv = input.texcoord.xy;
                return output;
            }
            void edge(float2 p, float2 a, float2 b, inout float distance, inout float sign)
            {
                float2 d = b - a;
                distance = min(distance, length(p - a - d * saturate(dot(p - a, d) / dot(d, d))));
                if ((a.y > p.y) != (b.y > p.y))
                    if ((d.x * (p.y - a.y) > d.y * (p.x - a.x)) == (d.y > 0)) sign = -sign;
            }
            float4 frag(Varyings input) : SV_Target
            {
                // Original arrow outline; the tip at (4,4) is the input hotspot.
                float2 p = input.uv * 32;
                float distance = 32, sign = 1;
                edge(p, float2(4,4), float2(4,24), distance, sign);
                edge(p, float2(4,24), float2(9,19.5), distance, sign);
                edge(p, float2(9,19.5), float2(13,28), distance, sign);
                edge(p, float2(13,28), float2(17,26), distance, sign);
                edge(p, float2(17,26), float2(13,18), distance, sign);
                edge(p, float2(13,18), float2(22,18), distance, sign);
                edge(p, float2(22,18), float2(4,4), distance, sign);
                distance *= sign;
                float aa = 16 / _Size;
                float outline = 32 / _Size;
                float alpha = 1 - smoothstep(-aa, aa, distance);
                float fill = 1 - smoothstep(-outline - aa, -outline + aa, distance);
                return float4(lerp(float3(.025,.025,.025), float3(1,1,1), fill), alpha);
            }
            ENDHLSL
        }
    }
}
