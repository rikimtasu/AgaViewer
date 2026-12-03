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
            float _AgaStyleMode;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv     : TEXCOORD0;
                float4 color  : COLOR;
            };

            struct v2f
            {
                float4 pos      : SV_POSITION;
                float2 uv       : TEXCOORD0;
                float3 worldPos : TEXCOORD1;
                float3 wn       : TEXCOORD2;
                float4 color    : COLOR;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldPos = wp.xyz;
                o.wn = UnityObjectToWorldNormal(v.normal);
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

                if (_AgaStyleMode > 0.5)
                {
                    float lum = dot(col, float3(0.2126, 0.7152, 0.0722));
                    float brightSurface = smoothstep(0.18, 0.55, lum);
                    float camDist = length(_WorldSpaceCameraPos.xyz - i.worldPos);
                    float fogAmt = smoothstep(12.0, 68.0, camDist) * 0.12 * brightSurface;
                    col = lerp(col, float3(0.86, 0.90, 0.97), fogAmt);
                    col = lerp(float3(lum, lum, lum), col, 1.05);
                }

                return fixed4(col, a);
            }
            ENDCG
        }
    }
}
