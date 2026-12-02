Shader "AgaViewer/SimpleGlasses"
{
    Properties
    {
        _Matcap ("Matcap", 2D) = "white" {}
        _GradTex ("Grad Tex", 2D) = "white" {}
        _Cutoff ("Cutoff", Range(0,1)) = 1
        _GlassColor ("Glass Color", Color) = (0.85,0.92,1,0.3)
        _MatcapCol ("Matcap Color", Color) = (1,1,1,0.5)
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent+22" "IgnoreProjector"="True" }

        Pass
        {
            Cull Back
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _Matcap;
            float4 _GlassColor;
            float4 _MatcapCol;
            float _Cutoff;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };

            struct v2f
            {
                float4 pos      : SV_POSITION;
                float2 matcapUV : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                float3 wn = UnityObjectToWorldNormal(v.normal);
                float3 vn = normalize(mul((float3x3)UNITY_MATRIX_V, wn));
                o.matcapUV = vn.xy * 0.5 + 0.5;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 mc = tex2D(_Matcap, i.matcapUV);
                float3 col = _GlassColor.rgb + mc.rgb * _MatcapCol.rgb * 0.5;
                float a = saturate(max(_GlassColor.a, 0.22) * _Cutoff);
                return fixed4(col, a);
            }
            ENDCG
        }
    }
}
