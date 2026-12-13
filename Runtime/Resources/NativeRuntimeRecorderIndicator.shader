Shader "Hidden/NativeRuntimeRecorder/Indicator"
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
            struct Attributes { float4 vertex : POSITION; float2 uv : TEXCOORD0; float4 color : COLOR; };
            struct Varyings { float4 position : SV_POSITION; float2 uv : TEXCOORD0; float4 color : COLOR; };
            Varyings vert(Attributes input)
            {
                Varyings output;
                output.position = UnityObjectToClipPos(input.vertex);
                output.uv = input.uv;
                output.color = input.color;
                return output;
            }
            float4 frag(Varyings input) : SV_Target
            {
                // Antialiased disc filling the quad.
                float distance = length(input.uv - 0.5) * 2;
                float edge = fwidth(distance);
                return float4(input.color.rgb, input.color.a * (1 - smoothstep(1 - edge, 1, distance)));
            }
            ENDHLSL
        }
    }
}
