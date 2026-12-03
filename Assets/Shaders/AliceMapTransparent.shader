Shader "AgaViewer/Alice_Map_Transparent"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
        _Clip_Mask ("Clip Mask", 2D) = "white" {}
        _Color ("Color", Color) = (1,1,1,1)
        _BaseColor ("Base Color", Color) = (1,1,1,1)
        _EmissionColor ("Emission Color", Color) = (0,0,0,1)
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" "IgnoreProjector"="True" }

        Pass
        {
            Cull Off
            ZWrite Off
            Offset -1, -1
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _Clip_Mask;
            float4 _Color;
            float4 _BaseColor;
            float4 _EmissionColor;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
                float4 color  : COLOR;
            };

            struct v2f
            {
                float4 pos   : SV_POSITION;
                float2 uv    : TEXCOORD0;
                float4 color : COLOR;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.color = v.color;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 tex = tex2D(_MainTex, i.uv);
                fixed mask = tex2D(_Clip_Mask, i.uv).r;
                float3 tint = _Color.rgb * _BaseColor.rgb;
                if (dot(tint, float3(1,1,1)) < 0.01) tint = float3(1,1,1);
                float3 col = tex.rgb * tint + _EmissionColor.rgb;
                float a = tex.a * mask * _Color.a * _BaseColor.a;
                if (a < 0.01) discard;
                return fixed4(col, a);
            }
            ENDCG
        }
    }
}
